using System.Collections.Generic;
using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using SPT.Reflection.Patching;
using UnityEngine;
using UnityEngine.UI;

namespace BetterBackpacks.Patches
{
    /// <summary>Repacks backpack grids wider than <see cref="MaxColumns"/> cells using BSSF bin packing.</summary>
    internal class ContainedGridsViewShowPatch : ModulePatch
    {
        /// <summary>Maximum number of cell columns before grids must wrap.</summary>
        private const int MaxColumns = 6;

        /// <summary>Pixel width of a single inventory cell (CellSize 62 + BorderSize 1).</summary>
        private const int CellStep = 63;

        /// <summary>Pixel gap reserved between grids on all sides.</summary>
        private const float GridSpacing = 5f;

        /// <summary>Effectively infinite bin height.</summary>
        private const float BinMaxHeight = 100000f;

        protected override MethodBase GetTargetMethod()
        {
            return AccessTools.Method(
                typeof(ContainedGridsView),
                nameof(ContainedGridsView.Show),
                new[]
                {
                    typeof(CompoundItem),
                    typeof(ItemContext),
                    typeof(GridView[]),
                    typeof(SlotView[]),
                    typeof(ItemController),
                    typeof(FilterPanel),
                    typeof(ItemUiContext),
                    typeof(bool),
                }
            );
        }

        /// <summary>Rectangle tracking a placed grid or free space within the packing bin.</summary>
        private readonly struct PackingRect
        {
            public readonly float X;
            public readonly float Y;
            public readonly float W;
            public readonly float H;

            public PackingRect(float x, float y, float w, float h)
            {
                X = x;
                Y = y;
                W = w;
                H = h;
            }

            public float Right => X + W;
            public float Bottom => Y + H;

            /// <summary>Returns <c>true</c> if this rectangle fully contains <paramref name="other"/>.</summary>
            public bool Contains(PackingRect other)
            {
                return X <= other.X && Y <= other.Y && Right >= other.Right && Bottom >= other.Bottom;
            }

            /// <summary>Returns <c>true</c> if this rectangle overlaps <paramref name="other"/>.</summary>
            public bool Overlaps(PackingRect other)
            {
                return X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
            }
        }

        /// <summary>Repositions the shown grid views when their width exceeds <see cref="MaxColumns"/>.</summary>
        [PatchPostfix]
        private static void Postfix(ContainedGridsView __instance, CompoundItem compoundItem)
        {
            // Only repack backpacks; everything else is out of scope for this mod.
            if (compoundItem is not Backpack)
            {
                return;
            }

            // Collect the grid views that were initialized with grid data.
            var activeViews = CollectActiveGridViews(__instance.GridViews);
            if (activeViews == null)
            {
                return;
            }

            // Keep the default single-row layout when all grids fit side by side.
            int totalCellWidth = 0;
            foreach (var gv in activeViews)
            {
                totalCellWidth += gv.Grid.GridWidth;
            }

            if (totalCellWidth <= MaxColumns)
            {
                return;
            }

            // Disable the prefab's layout group that arranges grids in a single row.
            var existingLayout = __instance.GetComponent<LayoutGroup>();
            if (existingLayout != null)
            {
                existingLayout.enabled = false;
            }

            // Run the BSSF algorithm and position each grid view.
            PackGridViews(activeViews, out float totalWidth, out float totalHeight);

            // Update the container's size and layout element to the packed dimensions.
            var containerRt = (RectTransform)__instance.transform;
            containerRt.sizeDelta = new Vector2(totalWidth, totalHeight);
            SetLayoutElementSize(__instance, totalWidth, totalHeight);

            // Resize the parent to fit the repacked content.
            ResizeParent(__instance, containerRt);
        }

        /// <summary>Returns the grid views that hold grid data, or <c>null</c> when fewer than two do.</summary>
        private static List<GridView> CollectActiveGridViews(GridView[] gridViews)
        {
            if (gridViews == null || gridViews.Length <= 1)
            {
                return null;
            }

            var active = new List<GridView>(gridViews.Length);
            foreach (var gv in gridViews)
            {
                if (gv != null && gv.Grid != null)
                {
                    active.Add(gv);
                }
            }

            return active.Count > 1 ? active : null;
        }

        /// <summary>Positions all grid views using the Maximal Rectangles BSSF algorithm.</summary>
        /// <param name="activeViews">The grid views to pack.</param>
        /// <param name="totalWidth">Receives the total pixel width of all placed grids.</param>
        /// <param name="totalHeight">Receives the total pixel height of all placed grids.</param>
        private static void PackGridViews(List<GridView> activeViews, out float totalWidth, out float totalHeight)
        {
            totalWidth = 0f;
            totalHeight = 0f;

            // Bin width fits MaxColumns 1-wide grids of CellStep + 1 pixels with GridSpacing gaps between them.
            float binWidth = MaxColumns * (CellStep + 1) + (MaxColumns - 1) * GridSpacing;

            // Initialize with a single free rectangle spanning the entire bin.
            var freeRects = new List<PackingRect> { new PackingRect(0f, 0f, binWidth, BinMaxHeight) };

            // Sort grids by area descending, breaking ties by height descending.
            var sorted = new List<GridView>(activeViews);
            sorted.Sort(
                (a, b) =>
                {
                    int areaA = a.Grid.GridWidth * a.Grid.GridHeight;
                    int areaB = b.Grid.GridWidth * b.Grid.GridHeight;
                    if (areaB != areaA)
                    {
                        return areaB.CompareTo(areaA);
                    }
                    return b.Grid.GridHeight.CompareTo(a.Grid.GridHeight);
                }
            );

            foreach (var gv in sorted)
            {
                var rt = (RectTransform)gv.transform;
                float pixelW = rt.sizeDelta.x;
                float pixelH = rt.sizeDelta.y;

                // Pick the free rectangle whose shorter leftover side is smallest (BSSF).
                int bestIdx = FindBestFreeRect(freeRects, pixelW, pixelH);

                // Skip this grid if no free rectangle can contain it.
                if (bestIdx < 0)
                {
                    continue; // This should not happen. kek
                }

                float pixelX = freeRects[bestIdx].X;
                float pixelY = freeRects[bestIdx].Y;

                // Anchor the grid view to the top-left and set its position.
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(pixelX, -pixelY);

                // The placed area is padded by GridSpacing on the right and bottom edges.
                var placed = new PackingRect(pixelX, pixelY, pixelW + GridSpacing, pixelH + GridSpacing);

                // Split the free rectangles overlapping the placed area, then prune the contained ones.
                SplitAndPruneFreeRects(freeRects, placed);

                // Track the actual content size (without the padding).
                float rightEdge = pixelX + pixelW;
                float bottomEdge = pixelY + pixelH;
                if (rightEdge > totalWidth)
                {
                    totalWidth = rightEdge;
                }
                if (bottomEdge > totalHeight)
                {
                    totalHeight = bottomEdge;
                }
            }
        }

        /// <summary>Returns the index of the best-short-side-fit free rectangle, or <c>-1</c> if none fits.</summary>
        private static int FindBestFreeRect(List<PackingRect> freeRects, float width, float height)
        {
            int bestIdx = -1;
            float bestShortSide = float.MaxValue;
            float bestLongSide = float.MaxValue;

            for (int i = 0; i < freeRects.Count; i++)
            {
                var fr = freeRects[i];
                if (width > fr.W || height > fr.H)
                {
                    continue;
                }

                float leftoverH = fr.W - width;
                float leftoverV = fr.H - height;
                float shortSide = Mathf.Min(leftoverH, leftoverV);
                float longSide = Mathf.Max(leftoverH, leftoverV);

                if (shortSide < bestShortSide || (shortSide == bestShortSide && longSide < bestLongSide))
                {
                    bestIdx = i;
                    bestShortSide = shortSide;
                    bestLongSide = longSide;
                }
            }

            return bestIdx;
        }

        /// <summary>Splits free rectangles around the placed area, then prunes those contained in another.</summary>
        private static void SplitAndPruneFreeRects(List<PackingRect> freeRects, PackingRect placed)
        {
            var candidates = new List<PackingRect>(freeRects.Count * 2);

            // Split: keep non-overlapping free rectangles and replace the others with up to four fragments.
            for (int i = 0; i < freeRects.Count; i++)
            {
                var fr = freeRects[i];
                if (!fr.Overlaps(placed))
                {
                    candidates.Add(fr);
                    continue;
                }

                // Right fragment: the portion of the free rect to the right of the placed area.
                if (placed.Right < fr.Right)
                {
                    candidates.Add(new PackingRect(placed.Right, fr.Y, fr.Right - placed.Right, fr.H));
                }

                // Left fragment: the portion to the left.
                if (placed.X > fr.X)
                {
                    candidates.Add(new PackingRect(fr.X, fr.Y, placed.X - fr.X, fr.H));
                }

                // Bottom fragment: the portion below.
                if (placed.Bottom < fr.Bottom)
                {
                    candidates.Add(new PackingRect(fr.X, placed.Bottom, fr.W, fr.Bottom - placed.Bottom));
                }

                // Top fragment: the portion above.
                if (placed.Y > fr.Y)
                {
                    candidates.Add(new PackingRect(fr.X, fr.Y, fr.W, placed.Y - fr.Y));
                }
            }

            // Prune: keep only the free rectangles not contained within another one.
            freeRects.Clear();
            for (int i = 0; i < candidates.Count; i++)
            {
                bool contained = false;
                for (int j = 0; j < candidates.Count; j++)
                {
                    if (i != j && candidates[j].Contains(candidates[i]))
                    {
                        contained = true;
                        break;
                    }
                }

                if (!contained)
                {
                    freeRects.Add(candidates[i]);
                }
            }
        }

        /// <summary>Sets the view's <see cref="LayoutElement"/> size, adding the component if missing.</summary>
        private static void SetLayoutElementSize(ContainedGridsView instance, float width, float height)
        {
            var layoutElement = instance.GetComponent<LayoutElement>();
            if (layoutElement == null)
            {
                layoutElement = instance.gameObject.AddComponent<LayoutElement>();
            }

            layoutElement.minWidth = width;
            layoutElement.minHeight = height;
            layoutElement.preferredWidth = width;
            layoutElement.preferredHeight = height;
        }

        /// <summary>Pushes the new container size to the parent.</summary>
        private static void ResizeParent(ContainedGridsView instance, RectTransform containerRt)
        {
            var parent = instance.transform.parent;
            if (parent == null)
            {
                return;
            }

            var gridWindow = parent.GetComponent<GridWindow>();
            if (gridWindow != null)
            {
                ResizeGridWindow((RectTransform)parent, containerRt);
            }
            else
            {
                // Schedule a deferred layout rebuild rather than forcing an immediate one.
                LayoutRebuilder.MarkLayoutForRebuild((RectTransform)parent);
            }
        }

        /// <summary>Grows a <see cref="GridWindow"/> to fit the repacked content using world corners.</summary>
        private static void ResizeGridWindow(RectTransform windowRt, RectTransform containerRt)
        {
            // Measure the window's top-left corner in world space.
            var windowCorners = new Vector3[4];
            windowRt.GetWorldCorners(windowCorners);
            float windowTop = windowCorners[1].y;
            float windowLeft = windowCorners[0].x;

            // Measure the container's bottom-right corner after resizing.
            var containerCorners = new Vector3[4];
            containerRt.GetWorldCorners(containerCorners);
            float containerBottom = containerCorners[0].y;
            float containerRight = containerCorners[3].x;

            // Expand the window to span from its top-left to the container's bottom-right plus padding.
            const float padding = 5f;
            float neededWidth = containerRight - windowLeft + padding;
            float neededHeight = windowTop - containerBottom + padding;

            windowRt.sizeDelta = new Vector2(
                Mathf.Max(windowRt.sizeDelta.x, neededWidth),
                Mathf.Max(windowRt.sizeDelta.y, neededHeight)
            );
        }
    }
}
