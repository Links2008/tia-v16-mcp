using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ClassicGridSpec
    {
        [JsonRequired] public ClassicLayoutBounds Region { get; set; } = null!;
        public int? Columns { get; set; }
        public int Gap { get; set; } = 12;

        internal static object Schema() => new
        {
            type = "object", additionalProperties = false, required = new[] { "region" },
            properties = new
            {
                region = new { type = "object", additionalProperties = false, required = new[] { "left", "top", "width", "height" }, properties = new
                {
                    left = new { type = "integer", minimum = 0, maximum = 16383 }, top = new { type = "integer", minimum = 0, maximum = 16383 },
                    width = new { type = "integer", minimum = 1, maximum = 16384 }, height = new { type = "integer", minimum = 1, maximum = 16384 }
                } },
                columns = new { type = "integer", minimum = 1, maximum = 16, description = "省略时选择当前区域容得下的最大列数。" },
                gap = new { type = "integer", minimum = 0, maximum = 256, @default = 12 }
            }
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ClassicNamedGrid
    {
        [JsonRequired] public string[] Names { get; set; } = Array.Empty<string>();
        [JsonRequired] public ClassicGridSpec Grid { get; set; } = null!;

        internal static object Schema() => new { type = "array", maxItems = 16, items = new
        {
            type = "object", additionalProperties = false, required = new[] { "names", "grid" }, properties = new
            {
                names = new { type = "array", minItems = 1, maxItems = 500, uniqueItems = true, items = new { type = "string", maxLength = 128 } },
                grid = ClassicGridSpec.Schema()
            }
        } };
    }

    internal sealed partial class ClassicXmlDocument
    {
        private const int DrawingItemLimit = 500;

        private ClassicLayoutBounds DrawingCanvas()
        {
            if (resource.Name != "Hmi.Screen.Screen") throw new ArgumentException("绘制检查需要完整的经典 HMI 画面。");
            return new ClassicLayoutBounds { Width = Dimension("Width"), Height = Dimension("Height") };

            int Dimension(string name)
            {
                var fields = resource.Elements("AttributeList").Elements(name).ToArray();
                if (fields.Length != 1 || fields[0].HasElements || fields[0].HasAttributes
                    || !int.TryParse(fields[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size < 1 || size > 16384)
                    throw new ArgumentException("画面需要明确的 1..16384 像素宽高。");
                return size;
            }
        }

        private bool OnDrawingPlane(LayoutItem item)
        {
            XElement? owner = item.Node.Parent?.Parent;
            return owner == resource || owner?.Name == "Hmi.Screen.ScreenLayer" && owner.Parent?.Name == "ObjectList" && owner.Parent.Parent == resource;
        }

        private static long Right(ClassicLayoutBounds b) => (long)b.Left + b.Width;
        private static long Bottom(ClassicLayoutBounds b) => (long)b.Top + b.Height;
        private static bool ContainsBounds(ClassicLayoutBounds outer, ClassicLayoutBounds inner) =>
            outer.Left <= inner.Left && outer.Top <= inner.Top && Right(outer) >= Right(inner) && Bottom(outer) >= Bottom(inner);

        private static bool DrawingOverlap(LayoutItem earlier, ClassicLayoutBounds a, LayoutItem later, ClassicLayoutBounds b)
        {
            if (earlier.Node.Name == "Hmi.Screen.Line" || later.Node.Name == "Hmi.Screen.Line") return false;
            return DrawingOverlap(a, b, earlier.Node.Name == "Hmi.Screen.Rectangle" && earlier.Node.Parent == later.Node.Parent);
        }

        private static bool DrawingOverlap(ClassicLayoutBounds a, ClassicLayoutBounds b, bool canBeBackdrop)
        {
            if (Math.Max(a.Left, b.Left) >= Math.Min(Right(a), Right(b)) || Math.Max(a.Top, b.Top) >= Math.Min(Bottom(a), Bottom(b)))
                return false;
            // 同一图层中先绘制、完整包住内容的矩形允许用作底板。
            return !(canBeBackdrop && ContainsBounds(a, b));
        }

        private void PlaceGrid(IReadOnlyList<LayoutItem> items, ClassicGridSpec grid, Dictionary<string, ClassicLayoutBounds> after)
        {
            var region = grid.Region;
            if (region == null || region.Width <= 0 || region.Height <= 0 || !ContainsBounds(DrawingCanvas(), region))
                throw new ArgumentException("网格区域必须完整位于画面内，且宽高为正数。");
            int maxColumns = Math.Min(items.Count, 16);
            if (grid.Gap < 0 || grid.Gap > 256 || grid.Columns < 1 || grid.Columns > maxColumns)
                throw new ArgumentException("网格间距须为 0..256 像素，指定列数须为 1..16 且不超过控件数。");
            if (items.Any(i => !OnDrawingPlane(i) || i.Bounds == null || i.Node.Name == "Hmi.Screen.Line" || i.Node.Descendants().Any(IsLayoutItem))
                || items.Select(i => i.Node.Parent).Distinct().Count() != 1)
                throw new NotSupportedException("网格仅移动同一画布或图层上的独立矩形控件，线段、控件组及未知几何需单独处理。");

            int minimum = grid.Columns ?? 1;
            for (int columns = grid.Columns ?? maxColumns; columns >= minimum; columns--)
            {
                var widths = new int[columns];
                var heights = new int[(items.Count + columns - 1) / columns];
                for (int i = 0; i < items.Count; i++)
                {
                    var bounds = items[i].Bounds!;
                    widths[i % columns] = Math.Max(widths[i % columns], bounds.Width);
                    heights[i / columns] = Math.Max(heights[i / columns], bounds.Height);
                }
                if (widths.Sum() + (widths.Length - 1) * grid.Gap > region.Width || heights.Sum() + (heights.Length - 1) * grid.Gap > region.Height)
                    continue;
                int top = region.Top;
                for (int row = 0; row < heights.Length; row++)
                {
                    int left = region.Left;
                    for (int column = 0; column < columns && row * columns + column < items.Count; column++)
                    {
                        var item = items[row * columns + column];
                        var bounds = item.Bounds!.Copy();
                        bounds.Left = left;
                        bounds.Top = top;
                        after[item.XPath] = bounds;
                        left += widths[column] + grid.Gap;
                    }
                    top += heights[row] + grid.Gap;
                }
                return;
            }
            throw new ArgumentException("当前网格区域放不下指定控件。请扩大区域或减少间距。");
        }

        private void CheckGridCollisions(LayoutItem[] layout, Dictionary<string, ClassicLayoutBounds> after)
        {
            var items = layout.Where(OnDrawingPlane).Where(i => i.Node.Name != "Hmi.Screen.Line").ToArray();
            if (items.Any(i => i.Bounds == null)) throw new InvalidOperationException("画布含未知控件几何，无法核验网格避让。");
            for (int i = 0; i < items.Length; i++)
            {
                var a = items[i];
                bool firstMoves = after.TryGetValue(a.XPath, out var aBounds);
                for (int j = i + 1; j < items.Length; j++)
                {
                    var b = items[j];
                    bool secondMoves = after.TryGetValue(b.XPath, out var bBounds);
                    if ((firstMoves || secondMoves) && DrawingOverlap(a, aBounds ?? a.Bounds!, b, bBounds ?? b.Bounds!))
                        throw new InvalidOperationException("网格位置发生重叠，涉及 " + a.Name + " / " + b.Name);
                }
            }
        }

        internal string ArrangeNamedGrids(ClassicNamedGrid[] grids)
        {
            if (grids.Length < 1 || grids.Length > 16) throw new ArgumentException("每张画面允许 1..16 组网格。");
            var layout = LayoutItems(DrawingItemLimit);
            var byName = layout.ToDictionary(i => i.Name, StringComparer.OrdinalIgnoreCase);
            var selected = new List<LayoutItem>();
            var after = new Dictionary<string, ClassicLayoutBounds>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in grids)
            {
                if (group == null || group.Grid == null || group.Names == null || group.Names.Length < 1 || group.Names.Length > DrawingItemLimit)
                    throw new ArgumentException("每组网格需要明确的控件名称和区域。");
                var items = new List<LayoutItem>();
                foreach (string name in group.Names)
                {
                    if (name == null || !seen.Add(name) || !byName.TryGetValue(name, out var item))
                        throw new ArgumentException("网格包含未知或重复的控件名称。");
                    items.Add(item);
                }
                PlaceGrid(items, group.Grid, after);
                selected.AddRange(items);
            }
            CheckGridCollisions(layout, after);
            var edits = GeometryEdits(selected, after, out _);
            return edits.Length == 0 ? document.ToString(SaveOptions.DisableFormatting) : Edit(edits);
        }
    }
}
