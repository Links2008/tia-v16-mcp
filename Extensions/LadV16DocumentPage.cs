using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace SiemensMCPServer.Extensions
{
    // A single row source feeds a Markdown document and optional standalone, script-free HTML.
    internal sealed class LadV16DocumentPage
    {
        private readonly StringBuilder markdown = new StringBuilder();
        private readonly StringBuilder? html;
        private readonly StringBuilder navigation = new StringBuilder();
        private readonly string title;
        private readonly int offset;
        private readonly int limit;

        internal LadV16DocumentPage(string project, bool includeHtml, int offset, int limit, string hash)
        {
            this.offset = offset;
            this.limit = limit;
            title = project + " — TIA Portal V16 PLC 工程技术说明书";
            markdown.AppendLine("# " + Md(title)).AppendLine().AppendLine("资料指纹 SHA-256 `" + hash + "`").AppendLine();
            if (includeHtml)
            {
                html = new StringBuilder();
                html.Append("<header><div class=\"label\">TIA PORTAL V16 &nbsp; / &nbsp; PLC 工程技术说明书</div>")
                    .Append("<h1>").Append(H(project)).Append("</h1><div class=\"hash\">资料指纹 SHA-256 <code>")
                    .Append(hash).Append("</code></div><div class=\"find\">按 <kbd>Ctrl</kbd> + <kbd>F</kbd> 查找符号、地址或文件名</div></header>");
            }
        }

        private static string H(string value) => WebUtility.HtmlEncode(value ?? "");
        private static string Md(string value) => H(value).Replace("`", "&#96;").Replace("|", "&#124;")
            .Replace("[", "&#91;").Replace("]", "&#93;").Replace("\r", " ").Replace("\n", " ");

        internal void Note(string text)
        {
            markdown.AppendLine("> " + Md(text)).AppendLine();
            html?.Append("<p class=\"note\">").Append(H(text)).Append("</p>");
        }

        private void Heading(string id, string heading)
        {
            markdown.AppendLine("## " + heading).AppendLine();
            navigation.Append("<a href=\"#").Append(id).Append("\">").Append(heading).Append("</a>");
            html?.Append("<h2 id=\"").Append(id).Append("\">").Append(heading)
                .Append("<a class=\"top\" href=\"#start\" aria-label=\"回到页首\">↑ 页首</a></h2>");
        }

        internal void Table<T>(string id, string heading, string[] columns, IReadOnlyList<T> rows,
            Func<T, string[]> fields, bool overview = false, bool diagram = false)
        {
            int first = overview ? 0 : offset;
            int count = overview ? rows.Count : Math.Min(limit, rows.Count - first);
            if (count <= 0) return;
            Heading(id, heading);
            if (!overview && (first > 0 || count < rows.Count))
            {
                string range = $"第 {first + 1}–{first + count} 项，共 {rows.Count} 项";
                markdown.AppendLine(range).AppendLine();
                html?.Append("<p class=\"range\">").Append(range).Append("</p>");
            }
            if (diagram)
                markdown.AppendLine("```mermaid").AppendLine("flowchart LR");
            else
                markdown.AppendLine("| " + string.Join(" | ", columns) + " |")
                    .AppendLine("| " + string.Join(" | ", columns.Select(_ => "---")) + " |");
            if (overview)
                html?.Append("<dl class=\"metrics\">");
            else if (html != null)
            {
                html.Append("<div class=\"grid\" tabindex=\"0\" role=\"region\" aria-labelledby=\"").Append(id)
                    .Append("\"><table aria-label=\"").Append(H(heading)).Append("\"><thead><tr>");
                foreach (string column in columns) html.Append("<th scope=\"col\">").Append(H(column)).Append("</th>");
                html.Append("</tr></thead><tbody>");
            }
            for (int index = first; index < first + count; index++)
            {
                string[] values = fields(rows[index]);
                if (diagram) markdown.AppendLine("  " + Node(values[0]) + " --> " + Node(values[1]));
                else markdown.AppendLine("| " + string.Join(" | ", values.Select(Md)) + " |");
                if (html == null) continue;
                if (overview)
                {
                    html.Append("<div><dt>").Append(H(values[0])).Append("</dt><dd>").Append(H(values[1])).Append("</dd></div>");
                    continue;
                }
                html.Append("<tr>");
                foreach (string value in values)
                    html.Append("<td>").Append(H(value)).Append("</td>");
                html.Append("</tr>");
            }
            if (diagram) markdown.AppendLine("```");
            markdown.AppendLine();
            html?.Append(overview ? "</dl>" : "</tbody></table></div>");
        }

        private static string Node(string value)
        {
            var id = new StringBuilder("n_");
            foreach (byte b in Encoding.UTF8.GetBytes(value)) id.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return id + "[\"" + Md(value) + "\"]";
        }

        internal string Markdown => markdown.ToString();
        internal string? Html => html == null ? null :
            "<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"/>" +
            "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\"/>" +
            "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"/><title>" + H(title) + "</title>" +
            "<style>" + Styles + "</style></head><body><main id=\"start\"><nav aria-label=\"目录\">" + navigation +
            "</nav>" + html + "</main></body></html>";

        private const string Styles = @"
*{box-sizing:border-box}
html{scroll-padding-top:60px}
body{margin:0;color:#163342;background:#edf3f5;font:14px/1.55 'Segoe UI','Microsoft YaHei',sans-serif}
main{max-width:1190px;margin:18px auto 42px;padding:0 34px 36px;background:white;border-top:5px solid #007870}
nav{position:sticky;top:0;z-index:3;display:flex;align-items:center;gap:21px;height:49px;background:white;
overflow-x:auto;white-space:nowrap;border-bottom:1px solid #c9d9de;scrollbar-width:thin;font-size:13px}
a{color:#006b65;text-underline-offset:4px;text-decoration-color:#8bbcb6}
a:hover{text-decoration-color:currentColor}
:focus-visible{outline:2px solid #006b65;outline-offset:-2px}
header{padding:29px 0 0;overflow-wrap:anywhere}
.label{font-weight:600;font-size:13px;color:#006b65;letter-spacing:.07em}
h1{font-size:30px;line-height:1.3;margin:6px 0 12px}
h2{display:flex;align-items:center;gap:10px;margin:30px 0 12px;font-size:18px;border-left:4px solid #007870;padding-left:10px;break-after:avoid}
.top{margin-left:auto;font-size:12px;font-weight:400;white-space:nowrap}
.hash,.range,.find{color:#486271;font-size:12px}
.find{margin-top:10px}
kbd{font:12px Consolas,monospace;border-radius:3px;border:1px solid #bed0d3;padding:1px 4px;background:#f8fbfc}
.note{padding:9px 12px;background:#f2f7f8;border-left:3px solid #7394a1;overflow-wrap:anywhere}
.metrics{display:grid;grid-template-columns:repeat(3,1fr);gap:1px;background:#d6e2e5;border:1px solid #d6e2e5;margin:0}
.metrics div{display:flex;align-items:center;justify-content:space-between;gap:8px;padding:10px 15px;background:#f7fafb}
dt{font-size:13px;color:#385564}
dd{color:#005c57;font-variant-numeric:tabular-nums;font-weight:650;font-size:20px;margin:0}
table{border-collapse:separate;border-spacing:0;width:100%;font-variant-numeric:tabular-nums;border-top:1px solid #cfdbdf;border-left:1px solid #cfdbdf}
th,td{text-align:left;vertical-align:top;padding:7px 11px;border-right:1px solid #cfdbdf;border-bottom:1px solid #cfdbdf;overflow-wrap:anywhere}
th{position:sticky;top:49px;background:#e4eeef;color:#143942;white-space:nowrap;z-index:1}
tr:nth-child(even){background:#f7fafb}
tbody tr:hover{background:#eaf7f5}
td:only-child{color:#784800}
td:first-child{min-width:5em}
.grid[aria-labelledby=sites] td:is(:nth-child(3),:nth-child(4),:nth-child(6),:nth-child(7)){min-width:4.75em}
.grid[aria-labelledby=sites] td:nth-child(4){min-width:6em}
.grid[aria-labelledby=sites] td:last-child{color:#45616e;font-size:.94em}
#files~.grid td:nth-child(3){font:12px/1.5 Consolas,monospace}
@media screen and (max-width:900px){
main{padding:0 16px 24px;margin:0}h1{font-size:24px}.grid{overflow:auto;max-height:75vh;scroll-padding:37px 0 0}
table{font-size:13px;width:max-content;min-width:100%}th{top:0}td{max-width:260px;padding:7px 9px}
.metrics{grid-template-columns:repeat(2,1fr)}.metrics div{padding:8px 10px}dd{font-size:18px}}
@media screen and (max-width:510px){.metrics{grid-template-columns:1fr}.metrics div{padding:5px 12px}dd{font-size:16px}}
@media print{@page{margin:14mm}body{background:white;font-size:9pt}main{border:0;margin:0;padding:0;max-width:none}
nav,.top,.find{display:none}header{padding:0}h1{font-size:18pt}h2{font-size:12pt}.grid{overflow:visible}
.metrics{break-inside:avoid}.metrics div{padding:4px 6px}dt{font-size:8pt}dd{font-size:11pt}
tr{break-inside:avoid}thead{display:table-header-group}td,th{position:static;padding:4px 5px}th{white-space:nowrap}code{overflow-wrap:anywhere}}";
    }
}
