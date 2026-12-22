using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 生产级 TIA Portal V16 静态安全门禁与可打印交付验收报告（纯内存只读，支持离线和原生模式）。
    /// </summary>
    internal static class LadV16ProductionAudit
    {
        private static readonly Regex AbsoluteOutputOrMemory = new Regex(
            @"(?<![A-Za-z0-9_])%[QM][BWD]?[0-9]+(?:\.[0-7])?(?![A-Za-z0-9_])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex SliceSuffix = new Regex(
            @"^(?<base>.+)\.%[XBWD][0-9]+$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex SclAssignment = new Regex(
            @"(?<lhs>(?:""[^""\r\n]+""|[A-Za-z_][A-Za-z0-9_]*)(?:\.(?:""[^""\r\n]+""|[A-Za-z_][A-Za-z0-9_]*|%[XBWD][0-9]+))*)\s*:=",
            RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex SclBlockHeader = new Regex(
            @"^\s*(?:FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK)\s+(?:""(?<q>[^""\r\n]+)""|(?<u>[A-Za-z_][A-Za-z0-9_]*))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline,
            TimeSpan.FromMilliseconds(200));

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public LadV16CrossReferences.Mapping[] Mappings { get; set; } = Array.Empty<LadV16CrossReferences.Mapping>();
            public string ProjectName { get; set; } = "TIA-V16-Project";
            public bool IncludeHtmlReport { get; set; }
            public string ReportCulture { get; set; } = "zh-CN";
        }

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "resources" },
                properties = new
                {
                    resources = new
                    {
                        type = "array",
                        minItems = 1,
                        maxItems = 256,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "deviceId", "path", "xml" },
                            properties = new
                            {
                                deviceId = name,
                                path = name,
                                xml = new { type = "string", maxLength = 4194304 }
                            }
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
                    projectName = new { type = "string", maxLength = 256, description = "用于交付报告展示的工程名称。" },
                    includeHtmlReport = new { type = "boolean", @default = false, description = "为 true 时额外返回可直接打印签核的独立 HTML 生产验收报告。" },
                    reportCulture = new { type = "string", maxLength = 32, @default = "zh-CN", description = "报告显示语言（zh-CN 或 en）。" }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (input.Resources == null || input.Resources.Length == 0 || input.Resources.Length > 256)
                throw new ArgumentException("production_safety_audit_v16 需要 1..256 份导出资源。");

            var blockers = new List<object>();
            var warnings = new List<object>();
            var allPlcRows = new List<LadV16CrossReferences.XrefRow>();
            var allDecls = new List<(string plc, string name, string address)>();
            var hmiInputs = new List<HmiResourceInput>();
            var safetyResources = new List<string>();
            var absoluteAddressHits = new List<object>();
            var untitledNetworks = new List<object>();

            int nodeCounter = 0;
            foreach (var r in input.Resources)
            {
                if (!LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("资源的 deviceId 和 path 必须为非空且合法字符串。");
                if (r.Xml == null || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("单个资源内容不能超过 4 MiB。");

                // 1. 检测安全程序块或 S7_Failsafe 源码（提示禁止自动修改，仅做只读审计）
                if (IsSafetyResource(r.Xml))
                {
                    safetyResources.Add(r.Path);
                    warnings.Add(new
                    {
                        code = "safety_block_present",
                        severity = "warning",
                        deviceId = r.DeviceId,
                        path = r.Path,
                        message = $"资源 {r.Path} 包含 F-CPU 安全程序或 S7_Failsafe 标记；SafetyGuard 已强制锁定为只读，严禁通过 MCP 自动修改。"
                    });
                }

                // 2. 检测绝对物理输出/位存储硬编码（%Q / %M）
                foreach (Match match in AbsoluteOutputOrMemory.Matches(r.Xml).Cast<Match>().Take(32))
                {
                    var hit = new
                    {
                        code = "direct_absolute_address",
                        severity = "warning",
                        deviceId = r.DeviceId,
                        path = r.Path,
                        address = match.Value,
                        message = $"资源 {r.Path} 直接使用了未符号化的绝对地址 {match.Value}，生产交付建议改为 PLC 变量表符号引用。"
                    };
                    absoluteAddressHits.Add(hit);
                    if (warnings.Count < 128) warnings.Add(hit);
                }

                // 3. 解析交叉引用（支持 SimaticML XML 与纯文本 .scl 源文件）及非空 LAD/FBD 网络标题完备性
                if (r.Xml.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    var parsed = LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter);
                    allPlcRows.AddRange(parsed.PlcRows);
                    allDecls.AddRange(parsed.Declarations);
                    if (parsed.IsHmi && parsed.HmiInput != null) hmiInputs.Add(parsed.HmiInput);
                    CheckUntitledNetworks(r, untitledNetworks, warnings);
                }
                else
                {
                    ParsePlainSclWrites(r, allPlcRows);
                }
            }

            // 4. 多写冲突（同一全局符号被多处不同块/网络写入）与 Slice 位片重叠覆盖检查
            var writeRows = allPlcRows
                .Where(row => !string.IsNullOrEmpty(row.Symbol)
                    && (string.Equals(row.Access, "write", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(row.Access, "read_write", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            var multiWriterCount = 0;
            foreach (var group in writeRows.GroupBy(r => r.PlcId + "\n" + r.Symbol, StringComparer.OrdinalIgnoreCase))
            {
                var sites = group
                    .Select(r => $"{r.Block}#{r.Network}({r.Path})")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (sites.Length > 1)
                {
                    multiWriterCount++;
                    var first = group.First();
                    blockers.Add(new
                    {
                        code = "multi_writer_conflict",
                        severity = "blocker",
                        plcId = first.PlcId,
                        symbol = first.Symbol,
                        sites,
                        message = $"符号 {first.Symbol} 在 {sites.Length} 处不同块/网络被并发写入，存在多写覆盖与抢占风险。"
                    });
                }
            }

            var sliceOverlapCount = 0;
            var writtenBases = new HashSet<string>(
                writeRows.Select(r => r.PlcId + "\n" + r.Symbol),
                StringComparer.OrdinalIgnoreCase);
            var seenSliceConflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in writeRows)
            {
                var m = SliceSuffix.Match(row.Symbol);
                if (!m.Success) continue;
                string baseSymbol = m.Groups["base"].Value;
                string baseKey = row.PlcId + "\n" + baseSymbol;
                if (writtenBases.Contains(baseKey) && seenSliceConflicts.Add(row.PlcId + "\n" + row.Symbol))
                {
                    sliceOverlapCount++;
                    blockers.Add(new
                    {
                        code = "slice_word_write_overlap",
                        severity = "blocker",
                        plcId = row.PlcId,
                        symbol = row.Symbol,
                        baseSymbol,
                        path = row.Path,
                        message = $"位片写入 {row.Symbol} 与整字写入 {baseSymbol} 共存，存在高低字节或状态位相互覆盖风险。"
                    });
                }
            }

            // 5. HMI 绑定一致性与断链检查
            var mapDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in input.Mappings ?? Array.Empty<LadV16CrossReferences.Mapping>())
            {
                if (LadV16CrossReferences.Valid(m.HmiId) && LadV16CrossReferences.Valid(m.Connection) && LadV16CrossReferences.Valid(m.PlcId))
                    mapDict[m.HmiId + "\n" + m.Connection] = m.PlcId;
            }
            var gaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDecls, mapDict, gaps);
            int brokenHmiCount = 0;
            foreach (var hmi in hmiRows.Where(r => r.Status == "unmapped" || r.Status == "unresolved" || r.Status == "ambiguous"))
            {
                brokenHmiCount++;
                blockers.Add(new
                {
                    code = "hmi_binding_" + hmi.Status,
                    severity = "blocker",
                    hmiId = hmi.HmiId,
                    screen = hmi.Screen,
                    control = hmi.Control,
                    tag = hmi.Tag,
                    controllerSymbol = hmi.ControllerSymbol,
                    message = $"HMI 画面 {hmi.Screen} 控件 {hmi.Control} 绑定变量 {hmi.Tag} 状态异常（{hmi.Status}），请核对 PLC 符号与连接映射。"
                });
            }

            bool passed = blockers.Count == 0;
            string riskLevel = blockers.Count > 0 ? "high" : warnings.Count > 0 ? "medium" : "low";
            string? htmlReport = input.IncludeHtmlReport
                ? RenderHtmlReport(input.ProjectName, input.ReportCulture, input.Resources.Length, riskLevel, blockers, warnings)
                : null;

            return ExtensionWire.Json(new
            {
                ok = true,
                projectName = input.ProjectName,
                passed,
                riskLevel,
                resourceCount = input.Resources.Length,
                blockerCount = blockers.Count,
                warningCount = warnings.Count,
                checks = new
                {
                    multiWriterConflicts = multiWriterCount,
                    sliceWriteOverlaps = sliceOverlapCount,
                    brokenHmiBindings = brokenHmiCount,
                    safetyBlocksDetected = safetyResources.Count,
                    directAbsoluteAddresses = absoluteAddressHits.Count,
                    untitledNetworks = untitledNetworks.Count
                },
                blockers = blockers.Take(64).ToArray(),
                warnings = warnings.Take(64).ToArray(),
                htmlReport,
                readOnly = true,
                nativeCompileVerified = false,
                note = "静态安全门禁仅核对导出 XML/SCL 的冲突、安全边界、HMI 绑定与交付规范，不能替代博途编译与现场安全验收。"
            });
        }

        /// <summary>
        /// 解析纯文本 .scl 源文件中的赋值目标（包括位片 .%X/.%B/.%W/.%D），纳入多写与位片重叠审计。
        /// </summary>
        private static void ParsePlainSclWrites(LadV16CrossReferences.Resource r, List<LadV16CrossReferences.XrefRow> rows)
        {
            var header = SclBlockHeader.Match(r.Xml);
            string block = header.Success
                ? (header.Groups["q"].Success ? header.Groups["q"].Value : header.Groups["u"].Value)
                : r.Path;
            int lineNo = 0;
            foreach (string rawLine in r.Xml.Split('\n'))
            {
                lineNo++;
                string line = rawLine;
                int commentAt = line.IndexOf("//", StringComparison.Ordinal);
                if (commentAt >= 0) line = line.Substring(0, commentAt);
                foreach (Match m in SclAssignment.Matches(line).Cast<Match>().Take(16))
                {
                    string lhs = m.Groups["lhs"].Value.Replace("\"", "").Trim();
                    if (string.IsNullOrEmpty(lhs) || lhs.StartsWith("#", StringComparison.Ordinal)) continue;
                    rows.Add(new LadV16CrossReferences.XrefRow
                    {
                        PlcId = r.DeviceId,
                        Path = r.Path,
                        Block = block,
                        Network = "L" + lineNo,
                        Language = "SCL",
                        Scope = "GlobalVariable",
                        Symbol = lhs,
                        Access = "write"
                    });
                }
            }
        }

        private static bool IsSafetyResource(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            if (text.IndexOf("S7_Failsafe", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("<ProgrammingLanguage>F_", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("F_LAD", StringComparison.Ordinal) >= 0
                || text.IndexOf("F_FBD", StringComparison.Ordinal) >= 0
                || text.IndexOf("F_DB", StringComparison.Ordinal) >= 0
                || text.IndexOf("F_STL", StringComparison.Ordinal) >= 0)
            {
                return true;
            }
            return false;
        }

        private static void CheckUntitledNetworks(LadV16CrossReferences.Resource r, List<object> hits, List<object> warnings)
        {
            if (!r.Xml.TrimStart().StartsWith("<", StringComparison.Ordinal)) return;
            XDocument doc;
            try { doc = TransferFiles.Xml(r.Xml); } catch { return; }
            var units = doc.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.CompileUnit").Take(256);
            foreach (var unit in units)
            {
                var source = unit.Element("AttributeList")?.Element("NetworkSource");
                if (source == null || !source.HasElements) continue;
                var hasTitle = unit.Elements("ObjectList")
                    .Elements("MultilingualText")
                    .Where(m => (string?)m.Attribute("CompositionName") == "Title")
                    .Descendants("Text")
                    .Any(t => !string.IsNullOrWhiteSpace(t.Value));
                if (!hasTitle)
                {
                    var netId = (string?)unit.Attribute("ID") ?? "?";
                    var item = new
                    {
                        code = "untitled_network",
                        severity = "warning",
                        deviceId = r.DeviceId,
                        path = r.Path,
                        networkId = netId,
                        message = $"资源 {r.Path} 中的非空网络 ID={netId} 缺少标题说明，建议生产交付前补充。"
                    };
                    hits.Add(item);
                    if (warnings.Count < 128) warnings.Add(item);
                }
            }
        }

        private static string EscapeHtml(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length);
            foreach (char ch in value)
            {
                switch (ch)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&#39;"); break;
                    default: sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }

        private static string RenderHtmlReport(
            string projectName,
            string culture,
            int resourceCount,
            string riskLevel,
            List<object> blockers,
            List<object> warnings)
        {
            bool zh = string.IsNullOrWhiteSpace(culture) || culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var rows = new StringBuilder();
            void AppendRows(IEnumerable<object> items, string level, string css)
            {
                foreach (var obj in items.Take(64))
                {
                    var el = ExtensionWire.Json(obj);
                    string code = el.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    string msg = el.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    rows.Append("<tr><td><span class=\"tag ").Append(css).Append("\">").Append(EscapeHtml(level))
                        .Append("</span></td><td><code>").Append(EscapeHtml(code))
                        .Append("</code></td><td>").Append(EscapeHtml(msg)).Append("</td></tr>");
                }
            }
            AppendRows(blockers, zh ? "阻断" : "Blocker", "err");
            AppendRows(warnings, zh ? "警告" : "Warning", "warn");
            if (rows.Length == 0)
            {
                rows.Append("<tr><td><span class=\"tag ok\">").Append(zh ? "通过" : "Pass")
                    .Append("</span></td><td><code>clean</code></td><td>")
                    .Append(zh ? "未检出静态红线阻断或警告项" : "No static safety blockers or warnings detected.")
                    .Append("</td></tr>");
            }

            string title = zh ? "西门子 TIA Portal V16 生产安全审查与交付验收报告" : "Siemens TIA Portal V16 Production Safety & Handover Report";
            string safeProject = EscapeHtml(string.IsNullOrWhiteSpace(projectName) ? "TIA-V16-Project" : projectName);
            string generatedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            return "<!DOCTYPE html><html lang=\"" + (zh ? "zh-CN" : "en") + "\"><head><meta charset=\"utf-8\"/><title>"
                + title + " - " + safeProject
                + "</title><style>"
                + "body{font-family:'Microsoft YaHei','Segoe UI',system-ui,sans-serif;color:#1e293b;background:#f8fafc;margin:0;padding:24px;line-height:1.55}"
                + ".sheet{max-width:960px;margin:0 auto;background:#fff;border:1px solid #cbd5e1;border-radius:8px;padding:28px 32px}"
                + "h1{margin:0 0 8px;font-size:21px;color:#0f172a}h2{margin:22px 0 10px;font-size:15px;border-left:4px solid #008781;padding-left:10px}"
                + ".meta{background:#f1f5f9;border-radius:6px;padding:12px 16px;font-size:13px}"
                + ".kpi{display:grid;grid-template-columns:repeat(4,1fr);gap:12px;margin-top:14px}"
                + ".card{border:1px solid #e2e8f0;border-radius:6px;padding:10px 12px}.card .l{font-size:12px;color:#64748b}.card .v{font-size:18px;font-weight:700}"
                + "table{width:100%;border-collapse:collapse;font-size:13px;margin-top:8px}th,td{border:1px solid #cbd5e1;padding:7px 10px;text-align:left}th{background:#f1f5f9}"
                + "code{font-family:Consolas,monospace;font-size:12px;background:#f1f5f9;padding:1px 4px;border-radius:3px}"
                + ".tag{display:inline-block;padding:2px 7px;border-radius:4px;font-size:12px;font-weight:600}.tag.ok{background:#dcfce7;color:#166534}.tag.warn{background:#fef9c3;color:#854d0e}.tag.err{background:#fee2e2;color:#991b1b}"
                + ".sign{display:grid;grid-template-columns:repeat(3,1fr);gap:16px;margin-top:14px}.sign div{border-bottom:1px solid #94a3b8;padding:18px 4px 6px;font-size:13px;color:#475569}"
                + "@media print{body{background:#fff;padding:0}.sheet{border:none;padding:0}}</style></head><body><div class=\"sheet\">"
                + "<h1>" + title + "</h1>"
                + "<div class=\"meta\"><strong>" + (zh ? "工程：" : "Project: ") + "</strong>" + safeProject
                + " &nbsp;|&nbsp; <strong>UTC:</strong> " + generatedUtc + "</div>"
                + "<div class=\"kpi\">"
                + "<div class=\"card\"><div class=\"l\">" + (zh ? "审查资源数" : "Resources") + "</div><div class=\"v\">" + resourceCount + "</div></div>"
                + "<div class=\"card\"><div class=\"l\">" + (zh ? "风险等级" : "Risk Level") + "</div><div class=\"v\">" + EscapeHtml(riskLevel) + "</div></div>"
                + "<div class=\"card\"><div class=\"l\">" + (zh ? "红线阻断" : "Blockers") + "</div><div class=\"v\">" + blockers.Count + "</div></div>"
                + "<div class=\"card\"><div class=\"l\">" + (zh ? "交付警告" : "Warnings") + "</div><div class=\"v\">" + warnings.Count + "</div></div>"
                + "</div><h2>" + (zh ? "一、静态安全门禁明细" : "1. Static Safety Gate Findings") + "</h2>"
                + "<table><thead><tr><th style=\"width:76px\">" + (zh ? "级别" : "Level") + "</th><th style=\"width:200px\">"
                + (zh ? "规则项" : "Rule") + "</th><th>" + (zh ? "说明" : "Detail") + "</th></tr></thead><tbody>" + rows + "</tbody></table>"
                + "<h2>" + (zh ? "二、现场 SAT 验收签核" : "2. Site Acceptance Sign-Off") + "</h2>"
                + "<div class=\"sign\"><div>" + (zh ? "编写 / 调试：" : "Author / Commissioning:") + "</div><div>"
                + (zh ? "工艺 / 安全复核：" : "Safety Reviewer:") + "</div><div>" + (zh ? "批准与日期：" : "Approved & Date:") + "</div></div>"
                + "</div></body></html>";
        }
    }
}
