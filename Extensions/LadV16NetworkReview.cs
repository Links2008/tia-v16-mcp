using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16NetworkReview
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed class Input
        {
            [JsonRequired] public string BeforeXml { get; set; } = "";
            [JsonRequired] public string AfterXml { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 10;
        }

        internal static object Schema()
        {
            var xml = new { type = "string", minLength = 1, maxLength = 4194304 };
            return new { type = "object", additionalProperties = false, required = new[] { "beforeXml", "afterXml" },
                properties = new { beforeXml = xml, afterXml = xml, offset = new { type = "integer", minimum = 0 },
                    maxItems = new { type = "integer", minimum = 1, maximum = 30, @default = 10 } } };
        }

        private static string Endpoint(LadV16Network n, XElement pin)
        {
            if (pin.Name.LocalName == "Powerrail") return "┃";
            if (pin.Attribute("UId") == null) return pin.Name.LocalName;
            var id = LadV16Network.Uid(pin);
            if (pin.Name.LocalName == "IdentCon" && n.Accesses.TryGetValue(id, out var access))
            {
                string label = string.Join(".", access.Descendants().Where(x => x.Name.LocalName == "Component")
                    .Select(x => (string?)x.Attribute("Name")));
                return (string?)access.Attribute("Scope") + " " + (label.Length > 0 ? label : access.Value) + " #" + id;
            }
            if (pin.Name.LocalName != "NameCon" || !n.Parts.TryGetValue(id, out var part)) return pin.Name.LocalName + " #" + id;
            string kind = LadV16Network.Kind(part);
            string name = (string?)pin.Attribute("Name") ?? "";
            bool negated = part.Elements().Any(e => e.Name.LocalName == "Negated" && (string?)e.Attribute("Name") == name);
            return (negated ? "NOT " : "") + kind + " #" + id + "." + name;
        }

        private static string[] Lines(LadV16Network? n)
        {
            if (n == null) return Array.Empty<string>();
            return n.Ports.Values.Distinct().Select(w => string.Join(" ── ", w.Elements().Select(pin => Endpoint(n, pin)))).ToArray();
        }

        // Show only provably simple series networks as rungs. Never linearize branches or calls.
        private static string Series(LadV16Network? n)
        {
            if (n == null || n.Issues.Count != 0) return "";
            var wire = n.Ports.Values.Distinct().UniquePowerrail();
            var seen = new HashSet<string>();
            var result = new StringBuilder("┃");
            while (wire != null && wire.Elements().Count() == 2)
            {
                var pin = wire.Elements().UniqueInputPin();
                if (pin == null) return "";
                string id = LadV16Network.Uid(pin);
                if (!seen.Add(id) || !n.Parts.TryGetValue(id, out var part)) return "";
                string kind = LadV16Network.Kind(part);
                var operands = n.References.Where(r => r.PartUid == id && r.Pin == "operand").ToArray();
                if (operands.Length != 1 || (kind != "Contact" && kind != "Coil")) return "";
                var symbol = operands[0].Symbol;
                bool neg = part.Elements().Any(e => e.Name.LocalName == "Negated" && (string?)e.Attribute("Name") == "operand");
                string label = (symbol.Scope == "LocalVariable" ? "#" : "") + string.Join(".", symbol.Components);
                result.Append("──").Append(kind == "Contact" ? (neg ? "[/]" : "[ ]") : (neg ? "(/)" : "( )")).Append(" ").Append(label);
                if (kind == "Coil") return seen.Count == n.Parts.Count ? result.Append("──┃").ToString() : "";
                if (!n.Ports.TryGetValue(id + ":out", out wire)) return "";
            }
            return "";
        }

        private static XElement? UniquePowerrail(this IEnumerable<XElement> wires)
        {
            var rails = wires.Where(w => w.Elements().Any(p => p.Name.LocalName == "Powerrail")).Take(2).ToArray();
            return rails.Length == 1 ? rails[0] : null;
        }

        private static XElement? UniqueInputPin(this IEnumerable<XElement> pins)
        {
            var inputs = pins.Where(p => p.Name.LocalName == "NameCon" && (string?)p.Attribute("Name") == "in").Take(2).ToArray();
            return inputs.Length == 1 ? inputs[0] : null;
        }

        private static void Panel(StringBuilder html, string title, string rung, string[] wires, string[] other, string style)
        {
            var known = new HashSet<string>(other, StringComparer.Ordinal);
            html.Append("<td><b>").Append(WebUtility.HtmlEncode(title)).Append("</b><pre>").Append(WebUtility.HtmlEncode(rung)).Append("</pre>");
            foreach (var row in wires)
                html.Append("<div class='").Append(known.Contains(row) ? "" : style).Append("'>").Append(WebUtility.HtmlEncode(row)).Append("</div>");
            html.Append("</td>");
        }

        internal static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 30) throw new ArgumentException("Invalid page.");
            var before = new LadV16Document(input.BeforeXml).AnalysisGraph();
            var after = new LadV16Document(input.AfterXml).AnalysisGraph();
            if (before.BlockId != after.BlockId) throw new ArgumentException("Compare exports of the same named block.");
            var rows = new List<object>();
            var html = new StringBuilder("<!doctype html><meta charset=utf-8><title>V16 LAD</title><style>body{font:14px/1.6 sans-serif;color:#153b48}table{width:100%;table-layout:fixed}td{vertical-align:top;padding:12px;border:1px solid #ccd}div,pre{white-space:pre-wrap;overflow-wrap:anywhere;padding:3px}.new{background:#d5f5e6}.old{background:#ffe7db}th{text-align:left;background:#edf3f6}</style>");
            html.Append("<h2>").Append(WebUtility.HtmlEncode(before.BlockId)).Append("</h2><p>按网络位置比较。颜色标记接线文本差异，UID 重排也会改变颜色。复杂分支仅显示端点。未验证运行行为。</p><table>");
            int total = Math.Max(before.Networks.Count, after.Networks.Count);
            for (int i = input.Offset; i < total && rows.Count < input.MaxItems; i++)
            {
                var left = before.Networks.ElementAtOrDefault(i);
                var right = after.Networks.ElementAtOrDefault(i);
                string state = left == null ? "added" : right == null ? "removed" : left.ContentSignature() == right.ContentSignature() ? "unchanged" : "changed";
                var oldLines = Lines(left); var newLines = Lines(right);
                html.Append("<tr><th colspan=2>Network ").Append(i + 1).Append(" · ").Append(state).Append("</th></tr><tr>");
                Panel(html, "原版 / Before " + left?.Id, Series(left), oldLines, newLines, "old");
                Panel(html, "新版 / After " + right?.Id, Series(right), newLines, oldLines, "new");
                html.Append("</tr>");
                rows.Add(new { number = i + 1, state, beforeId = left?.Id, afterId = right?.Id,
                    removed = oldLines.Except(newLines).ToArray(), added = newLines.Except(oldLines).ToArray(),
                    beforeIssues = left?.Issues, afterIssues = right?.Issues });
                if (html.Length > 500000) throw new ArgumentException("Review fewer networks.");
            }
            return ExtensionWire.Json(new { readOnly = true, nativeCompileVerified = false, runtimeVerified = false,
                beforeSha256 = before.SourceSha256, afterSha256 = after.SourceSha256,
                headerChanged = before.HeaderSignature != after.HeaderSignature, matchBy = "position", total, rows,
                nextOffset = input.Offset + rows.Count < total ? (int?)(input.Offset + rows.Count) : null,
                html = html.Append("</table>").ToString() });
        }
    }
}
