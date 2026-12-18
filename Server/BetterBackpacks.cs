using System.Linq;
using BetterBackpacks.Models;
using BetterBackpacks.Services;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Web;

namespace BetterBackpacks;

public record ModMetadata : IModMetadata, IModBlazorMetadata
{
    public string ModGuid { get; init; } = "com.refringe.betterbackpacks";
    public string Name { get; init; } = "BetterBackpacks";
    public string Author { get; init; } = "Refringe";
    public List<string>? Contributors { get; init; } = ["Josh Mate"];
    public SemanticVersioning.Version Version { get; init; } = new("1.1.0");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~4.1.0");
    public bool HasPrepatcher { get; init; }

    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";

    public string? WWWRootUrl { get; init; }
    public string? HomePage { get; init; } = "/better-backpacks";
    public string? HomePageDescription { get; init; } = "Configure backpack grid sizes.";
}

// Runs just before profiles load, which is the last point at which other mods can add items.
[Injectable(TypePriority = OnLoadOrder.SaveCallbacks - 1)]
public class BetterBackpacksPlugin(
    ISptLogger<BetterBackpacksPlugin> logger,
    TemplateTable templateTable,
    ItemHelper itemHelper,
    ConfigService configService,
    HttpServerHelper httpServerHelper
) : IOnLoad
{
    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        ApplyConfig();

        var backendUrl = httpServerHelper.GetBackendUrl();
        logger.Info($"[BetterBackpacks] Web config: {backendUrl}/better-backpacks");

        return Task.CompletedTask;
    }

    private const int MaxGridWidth = 6;

    public void ApplyConfig()
    {
        var items = templateTable.Items;
        var configuredCount = 0;
        var dynamicCount = 0;
        var config = configService.Config;
        var increasePercent = config.CustomIncreasePercent;
        var debug = config.Debug;

        foreach (var (id, item) in items)
        {
            if (!itemHelper.IsOfBaseclass(id, BaseClasses.BACKPACK))
            {
                continue;
            }

            // Skip the endless backpack (Terraplane), which has a massive grid by design.
            if (id == ItemTpl.BACKPACK_MYSTERY_RANCH_TERRAPLANE)
            {
                continue;
            }

            if (item.Properties?.Grids == null || !item.Properties.Grids.Any())
            {
                continue;
            }

            var templateId = id.ToString();

            if (config.Backpacks.TryGetValue(templateId, out var backpackConfig))
            {
                if (ApplyConfiguredBackpack(id, item, backpackConfig))
                {
                    if (debug)
                    {
                        var grids = string.Join(", ", backpackConfig.Grids.Select(g => $"{g.CellsH}x{g.CellsV}"));
                        logger.Info($"[BetterBackpacks] {item.Name} ({templateId}): configured [{grids}]");
                    }
                    configuredCount++;
                }
            }
            else if (increasePercent > 0)
            {
                var before = debug
                    ? item.Properties.Grids.Select(g => $"{g.Properties?.CellsH}x{g.Properties?.CellsV}").ToList()
                    : null;

                if (ApplyDynamicIncrease(item, increasePercent))
                {
                    if (debug)
                    {
                        var after = string.Join(
                            ", ",
                            item.Properties.Grids.Select(g => $"{g.Properties?.CellsH}x{g.Properties?.CellsV}")
                        );
                        logger.Info(
                            $"[BetterBackpacks] {item.Name} ({templateId}): dynamic +{increasePercent}% [{string.Join(", ", before!)}] -> [{after}]"
                        );
                    }
                    dynamicCount++;
                }
            }
        }

        logger.Success($"[BetterBackpacks] Modified {configuredCount} configured + {dynamicCount} dynamic backpacks.");
    }

    private bool ApplyConfiguredBackpack(object id, TemplateItem item, BackpackConfig backpackConfig)
    {
        var gridConfigs = backpackConfig.Grids;

        if (gridConfigs.Count == 0)
        {
            return false;
        }

        var grids = item.Properties!.Grids!.ToList();

        // Add grids when config specifies more than vanilla (grid-split bags).
        if (grids.Count < gridConfigs.Count)
        {
            var template = grids[0];
            while (grids.Count < gridConfigs.Count)
            {
                grids.Add(
                    new Grid
                    {
                        Name = $"grid_{grids.Count}",
                        Id = $"{id}_grid_{grids.Count}",
                        Parent = template.Parent,
                        Prototype = template.Prototype,
                        Properties = new GridProperties
                        {
                            CellsH = 1,
                            CellsV = 1,
                            Filters = [],
                            MinCount = template.Properties?.MinCount,
                            MaxCount = template.Properties?.MaxCount,
                            MaxWeight = template.Properties?.MaxWeight,
                            IsSortingTable = template.Properties?.IsSortingTable,
                        },
                    }
                );
            }

            item.Properties.Grids = grids;
        }
        else if (grids.Count > gridConfigs.Count)
        {
            grids = grids.Take(gridConfigs.Count).ToList();
            item.Properties.Grids = grids;
        }

        for (var i = 0; i < grids.Count; i++)
        {
            var props = grids[i].Properties;
            if (props == null)
            {
                continue;
            }

            props.CellsH = gridConfigs[i].CellsH;
            props.CellsV = gridConfigs[i].CellsV;

            if (gridConfigs[i].RemoveFilters)
            {
                props.Filters = [];
            }
        }

        return true;
    }

    private static bool ApplyDynamicIncrease(TemplateItem item, int increasePercent)
    {
        var modified = false;

        foreach (var grid in item.Properties!.Grids!)
        {
            var props = grid.Properties;
            if (props?.CellsH == null || props.CellsV == null)
            {
                continue;
            }

            var (newH, newV) = CalculateIncreasedGrid(props.CellsH.Value, props.CellsV.Value, increasePercent);

            if (newH != props.CellsH || newV != props.CellsV)
            {
                props.CellsH = newH;
                props.CellsV = newV;
                modified = true;
            }
        }

        return modified;
    }

    /// <summary>Returns the smallest grid that meets the increase within <see cref="MaxGridWidth"/>.</summary>
    private static (int CellsH, int CellsV) CalculateIncreasedGrid(int cellsH, int cellsV, int increasePercent)
    {
        var currentCells = cellsH * cellsV;
        var targetCells = (int)Math.Ceiling(currentCells * (1.0 + increasePercent / 100.0));

        // Start from the current width, capped at the maximum.
        var startWidth = Math.Min(cellsH, MaxGridWidth);
        var bestW = startWidth;
        var bestV = (int)Math.Ceiling((double)targetCells / startWidth);
        var bestTotal = bestW * bestV;

        for (var w = startWidth + 1; w <= MaxGridWidth; w++)
        {
            var h = (int)Math.Ceiling((double)targetCells / w);
            var total = w * h;

            if (total >= targetCells && total < bestTotal)
            {
                bestW = w;
                bestV = h;
                bestTotal = total;
            }
        }

        return (bestW, bestV);
    }
}
