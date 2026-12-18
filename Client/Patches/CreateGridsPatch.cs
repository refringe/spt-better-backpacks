using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using SPT.Reflection.Patching;
using UnityEngine;

namespace BetterBackpacks.Patches
{
    /// <summary>Creates backpack grids with the dynamic <see cref="GeneratedGridsView"/> template.</summary>
    internal class CreateGridsPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(
                typeof(ContainedGridsView),
                nameof(ContainedGridsView.CreateGrids),
                new[] { typeof(Item), typeof(ContainedGridsView) }
            );
        }

        /// <summary>Instantiates the dynamic template for backpacks with a static layout component.</summary>
        [PatchPrefix]
        private static bool Prefix(
            Item item,
            ContainedGridsView containedGridsTemplate,
            ref ContainedGridsView __result
        )
        {
            // Only backpacks; everything else is out of scope for this mod.
            if (item is not Backpack)
            {
                return true;
            }

            // Backpacks without a static layout component already use the dynamic template.
            var layoutComponent = item.GetItemComponent<GridLayoutComponent>();
            if (layoutComponent == null)
            {
                return true;
            }

            // Instantiate the dynamic template, bypassing the static rig layout prefab.
            __result = Object.Instantiate(containedGridsTemplate);
            return false;
        }
    }
}
