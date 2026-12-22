using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ClassicDrawingInspection
    {
        [JsonRequired] public string Xml { get; set; } = "";
        public string Culture { get; set; } = "zh-CN";
        public string? LayerXPath { get; set; }
        public ClassicDrawingAttachment[]? Attachments { get; set; }
    }

    internal sealed partial class ClassicXmlDocument
    {
        private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

        /// <summary>
        /// 解析画面 SVG 绘制预览使用的语言区域：优先使用显式请求语言，其次采用工程首个激活语言，最后回退为 zh-CN。
        /// </summary>
        internal static string ResolveDrawingCulture(string? requested, IEnumerable<string>? activeCultures)
        {
            if (!string.IsNullOrWhiteSpace(requested))
            {
                string trimmed = requested!.Trim();
                if (trimmed.Length > 128) throw new ArgumentException("预览语言长度不能超过 128 字符。");
                return trimmed;
            }
            if (activeCultures != null)
            {
                foreach (string culture in activeCultures)
                {
                    if (!string.IsNullOrWhiteSpace(culture) && culture.Trim().Length <= 128)
                        return culture.Trim();
                }
            }
            return "zh-CN";
        }

        private static string? DrawingColor(XElement node, string name)
        {
            var fields = node.Elements("AttributeList").Elements(name).ToArray();
            if (fields.Length != 1 || fields[0].HasElements || fields[0].HasAttributes) return null;
            string value = fields[0].Value.Trim();
            if (value.Length == 7 && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit)) return value;
            string[] pieces = value.Split(',');
            var rgb = new byte[3];
            if (pieces.Length != 3) return null;
            for (int i = 0; i < 3; i++)
                if (!byte.TryParse(pieces[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out rgb[i])) return null;
            return "#" + string.Concat(rgb.Select(v => v.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private static double DrawingContrast(string first, string second)
        {
            double Luminance(string color)
            {
                double Channel(int offset)
                {
                    double value = int.Parse(color.Substring(offset, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
                    return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
                }
                return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
            }
            double a = Luminance(first), b = Luminance(second);
            return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
        }

        private static string ShortDrawingText(string value)
        {
            var elements = StringInfo.GetTextElementEnumerator(value);
            var output = new StringBuilder();
            for (int count = 0; elements.MoveNext(); count++)
            {
                if (count == 120) return output + "…";
                output.Append(elements.GetTextElement());
            }
            return output.ToString();
        }

        private static string DrawingCaption(LayoutItem item, string culture)
        {
            var compositions = item.Node.Elements("ObjectList").Elements("MultilingualText");
            var released = item.Node.Name == "Hmi.Screen.Button"
                ? compositions.Where(e => (string?)e.Attribute("CompositionName") == "TextOff").ToArray()
                : Array.Empty<XElement>();
            var captions = released.Length == 0
                ? compositions.Where(e => (string?)e.Attribute("CompositionName") == "Text")
                : released;
            var texts = captions.Elements("ObjectList").Elements("MultilingualTextItem").ToArray();
            var matching = texts.Where(t => string.Equals(t.Element("AttributeList")?.Element("Culture")?.Value, culture, StringComparison.OrdinalIgnoreCase)).ToArray();
            XElement? text = matching.Length == 1 ? matching[0].Element("AttributeList")?.Element("Text")
                : matching.Length == 0 && texts.Length == 1 ? texts[0].Element("AttributeList")?.Element("Text") : null;
            if (texts.Length == 0)
            {
                var fields = item.Node.Elements("AttributeList").Elements("Text").ToArray();
                if (fields.Length == 1) text = fields[0];
            }
            if (text == null) return "";
            var caption = new CaptionField { Text = text };
            ParseCaption(caption);
            if (caption.UnsupportedReason != null) return "";
            XElement? body = caption.EncodedBody ?? text.Element("body");
            if (body == null) return ShortDrawingText(text.Value.Replace("\r\n", "\n").Replace('\r', '\n'));

            var content = new StringBuilder();
            bool first = true;
            foreach (var paragraph in body.Elements("p"))
            {
                if (!first) content.Append('\n');
                first = false;
                foreach (var node in paragraph.DescendantNodes())
                {
                    if (node is XText value) content.Append(value.Value.Replace('\r', ' ').Replace('\n', ' '));
                    else if (node is XElement element && element.Name == "br") content.Append('\n');
                }
            }
            return ShortDrawingText(content.ToString());
        }

        private static string DrawingLabel(LayoutItem item, string caption)
        {
            if (caption.Length != 0) return caption;
            if (item.Node.Name == "Hmi.Screen.IOField")
            {
                var properties = item.Node.Elements("ObjectList").Elements("Hmi.Screen.Property")
                    .Where(p => (string?)p.Attribute("CompositionName") == "Properties" &&
                        (string?)p.Element("AttributeList")?.Element("Name") == "ProcessValue").Take(2).ToArray();
                IEnumerable<XElement> linkOwners = item.Node.Elements("LinkList");
                if (properties.Length != 0)
                {
                    var dynamics = properties.SelectMany(p => p.Elements("ObjectList").Elements()).Take(2).ToArray();
                    if (properties.Length != 1 || dynamics.Length != 1 || dynamics[0].Name != "Hmi.Dynamic.TagConnectionDynamic" ||
                        (string?)dynamics[0].Attribute("CompositionName") != "Dynamic" ||
                        !string.Equals((string?)dynamics[0].Element("AttributeList")?.Element("Indirect"), "false", StringComparison.OrdinalIgnoreCase))
                        return ShortDrawingText(item.Name);
                    linkOwners = dynamics[0].Elements("LinkList");
                }
                var links = linkOwners.Elements("Tag").Take(2).ToArray();
                string? tag = links.Length == 1 && (string?)links[0].Attribute("TargetID") == "@OpenLink"
                    ? links[0].Element("Name")?.Value : null;
                if (!string.IsNullOrWhiteSpace(tag)) return "[" + ShortDrawingText(tag!) + "]";
            }
            return ShortDrawingText(item.Name);
        }

        private static int? DrawingInteger(XElement[] fields)
        {
            return fields.Length == 1 && !fields[0].HasAttributes && fields[0].Nodes().All(n => n is XText)
                && int.TryParse(fields[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;
        }

        internal static bool TryDrawingGroupOffset(XElement group, out int left, out int top)
        {
            left = top = 0;
            var attributes = group.Elements("AttributeList").ToArray();
            if (attributes.Length != 1 || string.IsNullOrEmpty(ObjectNameField(group)?.Value)) return false;
            var leftFields = attributes[0].Elements("Left").ToArray();
            var topFields = attributes[0].Elements("Top").ToArray();
            if (leftFields.Length == 0 && topFields.Length == 0) return true;
            if (DrawingInteger(leftFields) is not int x || DrawingInteger(topFields) is not int y
                || x < -LayoutLimit || x > LayoutLimit || y < -LayoutLimit || y > LayoutLimit) return false;
            left = x;
            top = y;
            return true;
        }

        public object InspectDrawing(string culture, string sourceSha256, string? layerXPath = null, ClassicDrawingAttachment[]? attachments = null)
        {
            if (string.IsNullOrWhiteSpace(culture) || culture.Length > 128) throw new ArgumentException("预览语言不能为空或超过 128 字符。");
            if (layerXPath != null && (layerXPath.Length == 0 || layerXPath.Length > 4096)) throw new ArgumentException("图层路径必须是返回的精确路径，长度限 4096 字符。");
            var canvas = DrawingCanvas();
            var items = LayoutItems(DrawingItemLimit);
            var assets = new ClassicDrawingAttachments(attachments);
            var rootChildren = resource.Elements("ObjectList").Elements().ToArray();
            var layerNodes = rootChildren.Where(node => node.Name == "Hmi.Screen.ScreenLayer").Take(65).ToArray();
            if (layerNodes.Length > 64) throw new ArgumentException("绘制预览最多检查 64 个图层。");
            var layers = layerNodes.Select(node => new { node, xPath = Path(node), name = ObjectNameField(node)?.Value ?? "",
                index = DrawingInteger(node.Elements("AttributeList").Elements("Index").ToArray()) }).ToArray();
            if (layers.Any(layer => layer.name.Length > 512)) throw new ArgumentException("图层名称长度限 512 字符。");
            bool useIndex = layers.Length > 0 && layers.All(layer => layer.index >= 0) && layers.Select(layer => layer.index).Distinct().Count() == layers.Length;
            if (useIndex) layers = layers.OrderBy(layer => layer.index).ToArray();
            XElement? selectedLayer = layers.SingleOrDefault(layer => layer.xPath == layerXPath)?.node;
            if (layerXPath != null && selectedLayer == null) throw new ArgumentException("图层路径必须是当前画面返回的精确路径。");
            var counts = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["unsupportedGeometry"] = 0, ["outOfBounds"] = 0, ["overlap"] = 0, ["smallButton"] = 0, ["lowContrast"] = 0, ["captionUnavailable"] = 0,
                ["missingAttachment"] = 0, ["unsupportedImageReference"] = 0
            };
            var issues = new List<object>();
            var highlighted = new HashSet<XElement>();
            int detailBytes = 0, fallbackShapes = 0;
            void Issue(string code, LayoutItem item, LayoutItem? other = null)
            {
                counts[code]++;
                highlighted.Add(item.Node);
                if (other != null) highlighted.Add(other.Node);
                if (issues.Count >= 64) return;
                var issue = new { code, name = item.Name, xPath = item.XPath, otherName = other?.Name, otherXPath = other?.XPath };
                int size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(issue, JsonDefaults.Options));
                if (detailBytes + size > 128 * 1024) return;
                issues.Add(issue);
                detailBytes += size;
            }

            string screenName = ObjectNameField(resource)?.Value ?? Name;
            var svg = new XElement(Svg + "svg", new XAttribute("width", canvas.Width), new XAttribute("height", canvas.Height),
                new XAttribute("viewBox", "0 0 " + canvas.Width.ToString(CultureInfo.InvariantCulture) + " " + canvas.Height.ToString(CultureInfo.InvariantCulture)),
                new XAttribute("role", "img"), new XAttribute("aria-label", screenName), new XAttribute("overflow", "hidden"));
            svg.Add(new XElement(Svg + "title", screenName));
            var definitions = new XElement(Svg + "defs");
            svg.Add(definitions);
            svg.Add(new XElement(Svg + "rect", new XAttribute("width", canvas.Width), new XAttribute("height", canvas.Height),
                new XAttribute("fill", DrawingColor(resource, "BackColor") ?? "#eff3f7")));

            var remaining = items.ToDictionary(item => item.Node);
            var visible = new List<(LayoutItem Item, XElement Group, XElement Plane)>();
            int renderedGroups = 0;
            void Visit(XElement node, XElement parent, XElement plane, int left, int top)
            {
                if (!remaining.TryGetValue(node, out var item)) return;
                remaining.Remove(node);
                var group = new XElement(Svg + "g", new XElement(Svg + "title", ShortDrawingText(item.Name)));
                if (node.Name == "Hmi.Screen.Group")
                {
                    if (!TryDrawingGroupOffset(node, out int x, out int y)) { Issue("unsupportedGeometry", item); return; }
                    parent.Add(group);
                    renderedGroups++;
                    foreach (var child in node.Elements("ObjectList").Elements()) Visit(child, group, plane, left + x, top + y);
                    return;
                }
                if (item.Bounds == null) { Issue("unsupportedGeometry", item); return; }
                var bounds = item.Bounds;
                bounds.Left += left;
                bounds.Top += top;
                if (item.Endpoints is int[] points)
                {
                    points[0] += left; points[1] += top;
                    points[2] += left; points[3] += top;
                }
                parent.Add(group);
                visible.Add((item, group, plane));
            }

            int layerSlot = 0;
            foreach (var node in rootChildren)
            {
                if (node.Name != "Hmi.Screen.ScreenLayer")
                {
                    if (selectedLayer == null) Visit(node, svg, resource, 0, 0);
                    continue;
                }
                var layer = layers[layerSlot++];
                if (selectedLayer != null && selectedLayer != layer.node) continue;
                var group = new XElement(Svg + "g", new XElement(Svg + "title", ShortDrawingText(layer.name)));
                svg.Add(group);
                foreach (var child in layer.node.Elements("ObjectList").Elements()) Visit(child, group, layer.node, 0, 0);
            }
            foreach (var item in remaining.Values.Where(item => selectedLayer == null || item.Node.Ancestors().Contains(selectedLayer)))
                Issue("unsupportedGeometry", item);

            var styles = new (string? Foreground, string? Background, string? Caption)[visible.Count];
            for (int i = 0; i < visible.Count; i++)
            {
                var item = visible[i].Item;
                var bounds = item.Bounds!;
                string kind = item.Node.Name.LocalName;
                if (!ContainsBounds(canvas, bounds)) Issue("outOfBounds", item);
                if (kind == "Hmi.Screen.Button" && (bounds.Width < 44 || bounds.Height < 44)) Issue("smallButton", item);
                string? caption = kind is "Hmi.Screen.Button" or "Hmi.Screen.TextField" ? DrawingCaption(item, culture) : null;
                if (caption == "") Issue("captionUnavailable", item);
                string? foreground = DrawingColor(item.Node, "ForeColor"), background = DrawingColor(item.Node, "BackColor");
                styles[i] = (foreground, background, caption);
                if (kind is "Hmi.Screen.Button" or "Hmi.Screen.TextField" or "Hmi.Screen.IOField"
                    && foreground != null && background != null && DrawingContrast(foreground, background) < 4.5) Issue("lowContrast", item);
            }
            var overlapItems = visible.Where(row => row.Item.Node.Name.LocalName != "Hmi.Screen.Line").ToArray();
            for (int i = 0; i < overlapItems.Length; i++)
            {
                var first = overlapItems[i];
                bool backdrop = first.Item.Node.Name.LocalName == "Hmi.Screen.Rectangle";
                var bounds = first.Item.Bounds!;
                for (int j = i + 1; j < overlapItems.Length; j++)
                {
                    var second = overlapItems[j];
                    if (DrawingOverlap(bounds, second.Item.Bounds!, backdrop && first.Plane == second.Plane))
                        Issue("overlap", first.Item, second.Item);
                }
            }
            var assetIds = new Dictionary<string, string>(StringComparer.Ordinal);
            int index = 0;
            foreach (var (item, group, _) in visible)
            {
                var bounds = item.Bounds!;
                string kind = item.Node.Name.LocalName;
                var (explicitForeground, explicitBackground, staticCaption) = styles[index];
                string foreground = explicitForeground ?? "#21313d";
                string fill = explicitBackground ?? (kind == "Hmi.Screen.Button" ? "#e4ecf3" : "#f9fbfc");
                if (kind == "Hmi.Screen.Line")
                {
                    var points = item.Endpoints!;
                    group.Add(new XElement(Svg + "line", new XAttribute("x1", points[0]), new XAttribute("y1", points[1]),
                        new XAttribute("x2", points[2]), new XAttribute("y2", points[3]), new XAttribute("stroke", explicitForeground ?? "#81919e"), new XAttribute("stroke-width", 1)));
                }
                else
                {
                    var (asset, imageIssue) = assets.Resolve(item.Node);
                    if (imageIssue != null) Issue(imageIssue, item);
                    bool ellipse = kind == "Hmi.Screen.Circle" || kind == "Hmi.Screen.Ellipse";
                    bool caption = kind is "Hmi.Screen.Button" or "Hmi.Screen.IOField" or "Hmi.Screen.TextField";
                    bool known = caption || ellipse || kind == "Hmi.Screen.Rectangle" || asset != null;
                    if (!known) fallbackShapes++;
                    if (ellipse)
                        group.Add(new XElement(Svg + "ellipse", new XAttribute("cx", bounds.Left + bounds.Width / 2.0), new XAttribute("cy", bounds.Top + bounds.Height / 2.0),
                            new XAttribute("rx", bounds.Width / 2.0), new XAttribute("ry", bounds.Height / 2.0), new XAttribute("fill", fill), new XAttribute("stroke", "#9aabb8")));
                    else if (kind != "Hmi.Screen.TextField" || explicitBackground != null)
                    {
                        var rectangle = new XElement(Svg + "rect", new XAttribute("x", bounds.Left), new XAttribute("y", bounds.Top), new XAttribute("width", bounds.Width),
                            new XAttribute("height", bounds.Height), new XAttribute("fill", known ? fill : "#f3f5f7"),
                            new XAttribute("stroke", kind == "Hmi.Screen.TextField" ? "none" : "#b7c5ce"));
                        if (kind == "Hmi.Screen.Button") rectangle.Add(new XAttribute("rx", 4));
                        if (!known) rectangle.Add(new XAttribute("stroke-dasharray", "4 3"));
                        group.Add(rectangle);
                    }
                    if (asset != null)
                    {
                        if (!assetIds.TryGetValue(asset.Sha256, out string? id))
                        {
                            id = "drawing-image-" + assetIds.Count.ToString(CultureInfo.InvariantCulture);
                            assetIds.Add(asset.Sha256, id);
                            definitions.Add(new XElement(Svg + "symbol", new XAttribute("id", id),
                                new XAttribute("viewBox", FormattableString.Invariant($"0 0 {asset.Width} {asset.Height}")),
                                new XAttribute("preserveAspectRatio", "xMidYMid meet"),
                                new XElement(Svg + "image", new XAttribute("width", asset.Width), new XAttribute("height", asset.Height), new XAttribute("href", asset.DataUri))));
                        }
                        asset.Used = true;
                        group.Add(new XElement(Svg + "use", new XAttribute("href", "#" + id), new XAttribute("x", bounds.Left),
                            new XAttribute("y", bounds.Top), new XAttribute("width", bounds.Width), new XAttribute("height", bounds.Height)));
                    }
                    if (caption || !known)
                    {
                        string clipId = "caption-" + index.ToString(CultureInfo.InvariantCulture);
                        definitions.Add(new XElement(Svg + "clipPath", new XAttribute("id", clipId), new XElement(Svg + "rect",
                            new XAttribute("x", bounds.Left + 6), new XAttribute("y", bounds.Top), new XAttribute("width", Math.Max(0, bounds.Width - 12)), new XAttribute("height", bounds.Height))));
                        var attributes = item.Node.Element("AttributeList");
                        string? horizontal = attributes?.Element("HorizontalAlignment")?.Value;
                        string? vertical = attributes?.Element("VerticalAlignment")?.Value;
                        bool centered = horizontal == "Center" || horizontal == null && kind == "Hmi.Screen.Button";
                        bool right = horizontal == "Right";
                        var fonts = item.Node.Elements("ObjectList").Elements("Hmi.Globalization.MultiLingualFont")
                            .Where(f => (string?)f.Attribute("CompositionName") == "Font")
                            .Elements("ObjectList").Elements("Hmi.Globalization.FontItem").Elements("AttributeList")
                            .Where(f => string.Equals(f.Element("Culture")?.Value, culture, StringComparison.OrdinalIgnoreCase))
                            .Take(2).ToArray();
                        var font = fonts.Length == 1 ? fonts[0] : null;
                        double fontSize = kind == "Hmi.Screen.TextField" && bounds.Height >= 36 ? Math.Min(26, bounds.Height * 0.55) : 16;
                        if (font != null && DrawingInteger(font.Elements("FontSize").ToArray()) is int size && size >= 1 && size <= 512)
                            fontSize = size;
                        string families = kind == "Hmi.Screen.IOField" ? "Consolas, Microsoft YaHei, monospace" : "Microsoft YaHei, Segoe UI, sans-serif";
                        string? family = font?.Element("FontFamily")?.Value.Trim();
                        if (!string.IsNullOrEmpty(family) && family!.Length <= 96 && family.All(c => char.IsLetterOrDigit(c) || c == ' ' || c == '-'))
                            families = family + ", " + families;
                        string? style = font?.Element("FontStyle")?.Value;
                        bool bold = style == "Bold" || style == null && (centered || fontSize >= 20);
                        double x = centered ? bounds.Left + bounds.Width / 2.0 : right ? bounds.Left + bounds.Width - 10 : bounds.Left + 10;
                        double TextTop(double height)
                        {
                            double remainingHeight = Math.Max(0, bounds.Height - height);
                            return bounds.Top + (vertical == "Top" ? 0 : vertical == "Bottom" ? remainingHeight : remainingHeight / 2);
                        }
                        var text = new XElement(Svg + "text", new XAttribute("x", x),
                            new XAttribute("y", TextTop(fontSize) + fontSize / 2), new XAttribute("dominant-baseline", "central"), new XAttribute("text-anchor", centered ? "middle" : right ? "end" : "start"),
                            new XAttribute("font-family", families), new XAttribute("font-style", style == "Italic" ? "italic" : "normal"),
                            new XAttribute("font-size", fontSize), new XAttribute("font-weight", bold ? "600" : "400"), new XAttribute("fill", foreground),
                            new XAttribute("clip-path", "url(#" + clipId + ")"));
                        string label = DrawingLabel(item, staticCaption ?? DrawingCaption(item, culture));
                        if (!label.Contains('\n')) text.Add(label);
                        else
                        {
                            string[] lines = label.Split('\n');
                            double lineHeight = fontSize * 1.2;
                            double firstY = TextTop(lines.Length * lineHeight) + lineHeight / 2;
                            int visibleLines = Math.Min(lines.Length, (int)Math.Ceiling(bounds.Height / lineHeight));
                            for (int line = 0; line < visibleLines; line++)
                                text.Add(new XElement(Svg + "tspan", new XAttribute("x", x), new XAttribute("y", firstY + line * lineHeight), lines[line]));
                        }
                        group.Add(text);
                    }
                }
                index++;
            }
            foreach (var item in visible.Select(row => row.Item).Where(i => highlighted.Contains(i.Node)))
            {
                var bounds = item.Bounds!;
                svg.Add(new XElement(Svg + "rect", new XAttribute("x", bounds.Left), new XAttribute("y", bounds.Top), new XAttribute("width", Math.Max(1, bounds.Width)),
                    new XAttribute("height", Math.Max(1, bounds.Height)), new XAttribute("fill", "none"), new XAttribute("stroke", "#b93821"), new XAttribute("stroke-width", 2), new XAttribute("stroke-dasharray", "5 3")));
            }
            var layerRows = layers.Select(layer => new { layer.name, layer.xPath, layer.index }).ToArray();
            var attachmentRows = assets.Summary();
            string? preview = svg.ToString(SaveOptions.DisableFormatting);
            int svgBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(preview, JsonDefaults.Options));
            int catalogBytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { layerRows, attachmentRows }, JsonDefaults.Options));
            if (svgBytes > 720 * 1024 || svgBytes + detailBytes + catalogBytes > 950 * 1024) preview = null;
            return new
            {
                format = "classic-hmi-drawing-v1", name = screenName, canvas, sourceSha256, culture, totalItems = items.Length, renderedItems = visible.Count,
                selectedItems = selectedLayer == null ? items.Length : items.Count(item => item.Node.Ancestors().Contains(selectedLayer)),
                renderedGroups, layerXPath, layerOrder = useIndex ? "index" : "xml",
                layers = layerRows, attachments = attachmentRows, embeddedImages = preview == null ? 0 : assetIds.Count,
                placeholderShapes = fallbackShapes, issueCounts = counts, issues, detailsLimited = issues.Count < counts.Values.Sum(),
                svg = preview, previewAvailable = preview != null, nativeRenderVerified = false, projectChanged = false,
                scope = "模拟预览按显式组偏移累加坐标，图层按完整唯一的 Index 或 XML 顺序绘制。图片使用调用者提供的静态 PNG/JPEG。动态状态、旋转及设备字体需原生环境验收。"
            };
        }
    }
}
