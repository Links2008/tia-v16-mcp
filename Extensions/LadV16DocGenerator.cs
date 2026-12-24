using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 工业 PLC 工程交付技术文档一键生成器（generate_plc_docs_v16）：
    /// 支持直接挂接 xref_session_v16 会话（零重解析）或导出资源数组，
    /// 一键产出含 Mermaid 调用架构图、块清单、完整 I/O 点表、DB/UDT 数据字典、HMI 绑定矩阵的
    /// Markdown 与可选可打印 HTML 工程技术说明书。
    /// </summary>
    internal static class LadV16DocGenerator
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            public string ProjectName { get; set; } = "TIA-V16-Project";
            public string SessionId { get; set; } = "";
            public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public LadV16CrossReferences.Mapping[] Mappings { get; set; } = Array.Empty<LadV16CrossReferences.Mapping>();
            public bool IncludeHtml { get; set; } = false;
            public bool IncludeMermaid { get; set; } = true;
            public int MaxTableRows { get; set; } = 300;
        }

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            return new
            {
                type = "object",
                additionalProperties = false,
                properties = new
                {
                    projectName = new { type = "string", maxLength = 256, @default = "TIA-V16-Project" },
                    sessionId = new { type = "string", maxLength = 64, description = "可选：引用 xref_session_v16 会话 ID 零重解析生成全站文档。" },
                    resources = new
                    {
                        type = "array",
                        maxItems = 256,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "deviceId", "path", "xml" },
                            properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } }
                        }
                    },
                    mappings = new
                    {
                        type = "array",
                        maxItems = 256,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "hmiId", "connection", "plcId" },
                            properties = new { hmiId = name, connection = name, plcId = name }
                        }
                    },
                    includeHtml = new { type = "boolean", @default = false, description = "是否同步返回可打印 HTML 工程技术说明书。" },
                    includeMermaid = new { type = "boolean", @default = true, description = "是否在 Markdown 中生成 Mermaid 块调用架构图。" },
                    maxTableRows = new { type = "integer", minimum = 10, maximum = 1000, @default = 300 }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            int maxRows = input.MaxTableRows < 10 || input.MaxTableRows > 1000 ? 300 : input.MaxTableRows;

            var parsedList = new List<LadV16CrossReferences.ParsedResource>();
            var mapDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out var snap, out var smap))
                    throw new ArgumentException("找不到指定会话或会话已过期: " + input.SessionId);
                parsedList.AddRange(snap);
                foreach (var kv in smap) mapDict[kv.Key] = kv.Value;
            }
            int nodeCounter = 0;
            foreach (var r in input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>())
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Xml)) continue;
                parsedList.Add(LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter));
            }
            if (parsedList.Count == 0)
                throw new ArgumentException("请通过 sessionId 或 resources 提供至少 1 份 V16 导出资源。");

            foreach (var m in input.Mappings ?? Array.Empty<LadV16CrossReferences.Mapping>())
            {
                if (LadV16CrossReferences.Valid(m.HmiId) && LadV16CrossReferences.Valid(m.Connection) && LadV16CrossReferences.Valid(m.PlcId))
                    mapDict[m.HmiId + "\n" + m.Connection] = m.PlcId;
            }

            // 汇总工程结构
            var blocks = new List<(string Device, string Kind, string Name, string Number, string Layout, bool IsSafety)>();
            var ioTags = new List<(string Device, string Name, string Address, string DataType)>();
            var dbFields = new List<(string Device, string DbName, string Field, string DataType)>();
            var callEdges = new HashSet<(string Caller, string Callee)>();
            var allDecls = new List<(string plc, string name, string address, string dataType)>();
            var hmiInputs = new List<HmiResourceInput>();

            foreach (var res in parsedList)
            {
                if (res.IsHmi && res.HmiInput != null)
                {
                    hmiInputs.Add(res.HmiInput);
                    continue;
                }
                allDecls.AddRange(res.Declarations);
                if (res.Kind == "OB" || res.Kind == "FB" || res.Kind == "FC" || res.Kind == "GlobalDB" || res.Kind == "InstanceDB" || res.Kind == "PlcStruct")
                {
                    blocks.Add((res.DeviceId, res.Kind, res.BlockName, res.BlockNumber, res.MemoryLayout, res.IsSafety));
                }
                foreach (var td in res.TagDeclarations)
                    ioTags.Add((td.plc, td.name, td.address, td.dataType));
                if (res.Kind == "GlobalDB" || res.Kind == "PlcStruct")
                {
                    foreach (var row in res.PlcRows)
                    {
                        if (string.Equals(row.Access, "declaration", StringComparison.OrdinalIgnoreCase) && row.Symbol.IndexOf('.') > 0)
                            dbFields.Add((res.DeviceId, res.BlockName, row.Symbol, row.Detail));
                    }
                }
                foreach (var row in res.PlcRows)
                {
                    if (string.Equals(row.Access, "call", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(row.Scope, "block", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrEmpty(row.Block) && !string.IsNullOrEmpty(row.Symbol))
                    {
                        callEdges.Add((res.DeviceId + "/" + row.Block, res.DeviceId + "/" + row.Symbol));
                    }
                }
            }

            var gaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDecls, mapDict, gaps);

            string projTitle = string.IsNullOrWhiteSpace(input.ProjectName) ? "TIA-V16-Project" : input.ProjectName.Trim();
            var md = new StringBuilder();
            md.AppendLine("# " + MdCell(projTitle) + " — TIA Portal V16 PLC 工程技术说明书");
            md.AppendLine();
            md.AppendLine("## 1. 工程总览");
            md.AppendLine();
            md.AppendLine("| 指标 | 数量 |");
            md.AppendLine("| :--- | ---: |");
            md.AppendLine("| 解析资源总数 | " + parsedList.Count + " |");
            md.AppendLine("| 程序块 / DB / UDT | " + blocks.Count + " |");
            md.AppendLine("| PLC 变量声明（I/O 与 M 区） | " + ioTags.Count + " |");
            md.AppendLine("| DB / UDT 数据字典字段 | " + dbFields.Count + " |");
            md.AppendLine("| 块调用边数 | " + callEdges.Count + " |");
            md.AppendLine("| HMI 画面绑定数 | " + hmiRows.Count + " |");
            md.AppendLine("| 安全相关资源数（只读） | " + blocks.Count(b => b.IsSafety) + " |");
            md.AppendLine();

            if (input.IncludeMermaid && callEdges.Count > 0)
            {
                md.AppendLine("## 2. 程序调用架构图");
                md.AppendLine();
                md.AppendLine("```mermaid");
                md.AppendLine("flowchart LR");
                foreach (var edge in callEdges.OrderBy(e => e.Caller, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Callee, StringComparer.OrdinalIgnoreCase).Take(120))
                {
                    md.AppendLine("  " + MermaidId(edge.Caller) + "[\"" + EscapeMermaid(edge.Caller) + "\"] --> " + MermaidId(edge.Callee) + "[\"" + EscapeMermaid(edge.Callee) + "\"]");
                }
                md.AppendLine("```");
                md.AppendLine();
            }

            md.AppendLine("## 3. 程序块与数据结构清单");
            md.AppendLine();
            md.AppendLine("| PLC | 类型 | 名称 | 编号 | 访问模式 | 安全标记 |");
            md.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
            foreach (var b in blocks.OrderBy(x => x.Device).ThenBy(x => x.Kind).ThenBy(x => x.Name).Take(maxRows))
            {
                md.AppendLine($"| {MdCell(b.Device)} | {MdCell(b.Kind)} | `{MdCell(b.Name)}` | {MdCell(b.Number)} | {MdCell(b.Layout)} | {(b.IsSafety ? "F-Safety" : "-")} |");
            }
            md.AppendLine();

            if (ioTags.Count > 0)
            {
                md.AppendLine("## 4. PLC 变量与 I/O 点表");
                md.AppendLine();
                md.AppendLine("| PLC | 符号名 | 逻辑地址 | 数据类型 |");
                md.AppendLine("| :--- | :--- | :--- | :--- |");
                foreach (var t in ioTags.OrderBy(x => x.Device).ThenBy(x => x.Address).ThenBy(x => x.Name).Take(maxRows))
                {
                    md.AppendLine($"| {MdCell(t.Device)} | `{MdCell(t.Name)}` | `{MdCell(t.Address)}` | {MdCell(t.DataType)} |");
                }
                md.AppendLine();
            }

            if (dbFields.Count > 0)
            {
                md.AppendLine("## 5. GlobalDB / UDT 数据字典");
                md.AppendLine();
                md.AppendLine("| PLC | 所属块 | 字段路径 | 数据类型 |");
                md.AppendLine("| :--- | :--- | :--- | :--- |");
                foreach (var f in dbFields.OrderBy(x => x.Device).ThenBy(x => x.Field).Take(maxRows))
                {
                    md.AppendLine($"| {MdCell(f.Device)} | `{MdCell(f.DbName)}` | `{MdCell(f.Field)}` | {MdCell(f.DataType)} |");
                }
                md.AppendLine();
            }

            if (hmiRows.Count > 0)
            {
                md.AppendLine("## 6. HMI 画面绑定矩阵");
                md.AppendLine();
                md.AppendLine("| HMI | 画面 | 控件 | HMI 变量 | 连接 | PLC 符号 | 状态 |");
                md.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- | :--- |");
                foreach (var h in hmiRows.OrderBy(x => x.Screen).ThenBy(x => x.Control).Take(maxRows))
                {
                    md.AppendLine($"| {MdCell(h.HmiId)} | {MdCell(h.Screen)} | {MdCell(h.Control)} | `{MdCell(h.Tag)}` | {MdCell(h.Connection)} | `{MdCell(h.Symbol)}` | {MdCell(h.Status)} |");
                }
                md.AppendLine();
            }

            var sites = parsedList.SelectMany(r => r.PlcRows)
                .Where(r => r.Access != "declaration" && r.Access != "call" && r.Symbol.Length > 0)
                .OrderBy(r => r.PlcId).ThenBy(r => r.Symbol).ThenBy(r => r.Path).ThenBy(r => r.Network).ToList();
            md.AppendLine("## 7. 维护交接与信号索引");
            md.AppendLine();
            md.AppendLine("仅列出已提供导出的静态引用。无引用记录不能排除外部或间接写入。");
            if (!blocks.Any(b => b.Kind == "FC" || b.Kind == "FB" || b.Kind == "OB")) md.AppendLine("- 未提供可识别的程序块，程序引用未检查。");
            if (hmiInputs.Count == 0) md.AppendLine("- 未提供画面或 HMI 变量，屏端绑定未检查。");
            md.AppendLine();
            md.AppendLine("| PLC | 符号 | 访问 | 块 | 网络 | UID | 来源 |");
            md.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var r in sites.Take(maxRows))
                md.AppendLine($"| {MdCell(r.PlcId)} | {MdCell(r.Symbol)} | {MdCell(r.Access)} | {MdCell(r.Block)} | {MdCell(r.Network)} | {MdCell(r.Uid)} | {MdCell(r.Path)} |");
            md.AppendLine();
            md.AppendLine("### 文件版本清单");
            foreach (var r in parsedList.OrderBy(r => r.DeviceId).ThenBy(r => r.Path).Take(maxRows))
                md.AppendLine($"- {MdCell(r.DeviceId)} / {MdCell(r.Path)} · SHA-256 `{MdCell(r.Sha256)}`");
            md.AppendLine();
            foreach (var resource in parsedList)
                foreach (var gap in resource.Limitations) gaps.Add(gap);
            bool truncated = sites.Count > maxRows || parsedList.Count > maxRows || blocks.Count > maxRows || ioTags.Count > maxRows || dbFields.Count > maxRows || hmiRows.Count > maxRows ||
                (input.IncludeMermaid && callEdges.Count > 120);
            if (truncated) md.AppendLine("> 部分表格或调用图已截断，汇总数字包含所有已解析条目。");
            if (gaps.Count > 0)
            {
                md.AppendLine("## 解析限制");
                foreach (string gap in gaps.OrderBy(x => x, StringComparer.Ordinal).Take(100))
                    md.AppendLine("- " + MdCell(gap));
            }
            string markdown = md.ToString();
            string? html = input.IncludeHtml ? RenderSimpleHtml(projTitle, blocks.Count, ioTags.Count, dbFields.Count, hmiRows.Count, markdown) : null;

            return ExtensionWire.Json(new
            {
                format = "tia-plc-engineering-docs-v16-v1",
                projectName = projTitle,
                summary = new
                {
                    resourceCount = parsedList.Count,
                    signalSiteCount = sites.Count,
                    blockCount = blocks.Count,
                    ioTagCount = ioTags.Count,
                    dbFieldCount = dbFields.Count,
                    callEdgeCount = callEdges.Count,
                    hmiBindingCount = hmiRows.Count,
                    safetyBlockCount = blocks.Count(b => b.IsSafety)
                },
                truncated,
                limitationCount = gaps.Count,
                markdown,
                html,
                readOnly = true,
                nativeCompileVerified = false
            });
        }

        private static string MdCell(string? s) => WebUtility.HtmlEncode(s ?? "").Replace("`", "&#96;").Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

        private static string EscapeMermaid(string s) => WebUtility.HtmlEncode(s ?? "").Replace("`", "&#96;").Replace("\"", "'").Replace("\r", "").Replace("\n", " ");

        private static string MermaidId(string name)
        {
            var sb = new StringBuilder("n_");
            foreach (byte value in Encoding.UTF8.GetBytes(name))
                sb.Append(value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static string RenderSimpleHtml(string title, int blocks, int tags, int fields, int hmi, string markdown)
        {
            return "<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"/>"
                + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline';\"/>"
                + "<title>" + WebUtility.HtmlEncode(title) + " - PLC 技术说明书</title>"
                + "<style>body{font-family:'Microsoft YaHei','Segoe UI',sans-serif;max-width:980px;margin:24px auto;padding:0 20px;color:#1e293b;line-height:1.6}"
                + ".kpi{display:flex;gap:14px;margin:12px 0 20px}.card{flex:1;border:1px solid #cbd5e1;border-radius:6px;padding:10px 14px;background:#f8fafc}"
                + "pre{white-space:pre-wrap;background:#f8fafc;border:1px solid #e2e8f0;padding:16px;border-radius:6px;font-family:Consolas,monospace;font-size:12.5px}</style>"
                + "</head><body><h1>" + WebUtility.HtmlEncode(title) + " — TIA Portal V16 工程技术说明书</h1>"
                + $"<div class=\"kpi\"><div class=\"card\">块/DB/UDT: <b>{blocks}</b></div><div class=\"card\">I/O变量: <b>{tags}</b></div><div class=\"card\">DB字段: <b>{fields}</b></div><div class=\"card\">HMI绑定: <b>{hmi}</b></div></div>"
                + "<pre>" + WebUtility.HtmlEncode(markdown) + "</pre></body></html>";
        }
    }
}
