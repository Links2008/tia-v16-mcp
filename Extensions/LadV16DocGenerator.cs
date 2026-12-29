using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
        private static string ScopeText(string scope) => scope switch {
            "GlobalVariable" => "全局", "LocalVariable" => "局部", "type" => "类型", _ => scope
        };
        private static string AccessText(string access) => access switch {
            "read" => "读取", "write" => "写入", "readWrite" => "读写", "watch" => "监控", "typeUse" => "类型引用", _ => access
        };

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
            public int Offset { get; set; }
            public string ExpectedSelectionSha256 { get; set; } = "";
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
                    offset = new { type = "integer", minimum = 0, description = "各明细表共用的起始偏移。按 page.nextOffset 继续，直到 hasMore=false。" },
                    expectedSelectionSha256 = new { type = "string", pattern = "^[0-9a-fA-F]{64}$", description = "后续页传回首页 selectionSha256，核验文件集合、连接映射和解析范围。" },
                    maxTableRows = new { type = "integer", minimum = 1, maximum = 1000, @default = 300 }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (input.Offset < 0 || input.MaxTableRows < 1 || input.MaxTableRows > 1000)
                throw new ArgumentException("offset 应为非负整数，maxTableRows 范围为 1..1000。");
            if (input.ProjectName != null && input.ProjectName.Length > 256)
                throw new ArgumentException("projectName 不得超过 256 个字符。");
            if ((input.Resources?.Length ?? 0) > 256)
                throw new ArgumentException("resources 最多 256 份。大工程可用 xref_session_v16 分批建立索引。");

            var sessionGaps = Array.Empty<string>();
            var parsedList = new List<LadV16CrossReferences.ParsedResource>();
            var mapDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out var snap, out var smap, out sessionGaps))
                    throw new ArgumentException("找不到指定会话或会话已过期: " + input.SessionId);
                parsedList.AddRange(snap);
                foreach (var kv in smap) mapDict[kv.Key] = kv.Value;
            }
            int nodeCounter = 0;
            foreach (var r in input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>())
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Xml)) throw new ArgumentException("Every resource must include non-empty V16 XML.");
                parsedList.Add(LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter));
            }
            if (parsedList.Count == 0)
                throw new ArgumentException("请通过 sessionId 或 resources 提供至少 1 份 V16 导出资源。");

            mapDict = LadV16CrossReferences.MergeMappings(input.Mappings, mapDict);

            parsedList = parsedList.OrderBy(r => r.DeviceId, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
            if (parsedList.Select(r => r.DeviceId + "\n" + r.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != parsedList.Count)
                throw new ArgumentException("同一 deviceId 和 path 存在重复资源。请核对版本并仅传入一次。");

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

            var gaps = new HashSet<string>(sessionGaps, StringComparer.OrdinalIgnoreCase);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDecls, mapDict, gaps);

            string projTitle = string.IsNullOrWhiteSpace(input.ProjectName) ? "TIA-V16-Project" : input.ProjectName.Trim();
            foreach (var resource in parsedList) gaps.UnionWith(resource.Limitations);
            var limitations = gaps.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var hash = TextListDocument.Hash(JsonSerializer.Serialize(new {
                project = projTitle, input.IncludeMermaid,
                files = parsedList.Select(r => new { r.DeviceId, r.Path, r.Sha256 }),
                mappings = mapDict.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => new { m.Key, m.Value }),
                limitations
            }, ExtensionWire.Options));
            if (args.TryGetProperty("expectedSelectionSha256", out _) && !string.Equals(hash, input.ExpectedSelectionSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("expectedSelectionSha256 不匹配。工程文件、映射或文档范围已变化，请从 offset=0 重新取页。");

            var order = StringComparer.Ordinal;
            var edges = callEdges.OrderBy(e => e.Caller, order).ThenBy(e => e.Callee, order).ToArray();
            blocks = blocks.OrderBy(x => x.Device, order).ThenBy(x => x.Kind, order).ThenBy(x => x.Name, order).ToList();
            ioTags = ioTags.OrderBy(x => x.Device, order).ThenBy(x => x.Address, order).ThenBy(x => x.Name, order).ToList();
            dbFields = dbFields.OrderBy(x => x.Device, order).ThenBy(x => x.Field, order).ToList();
            hmiRows = hmiRows.OrderBy(x => x.HmiId, order).ThenBy(x => x.Screen, order).ThenBy(x => x.Control, order).ToList();
            var sites = parsedList.SelectMany(r => r.PlcRows)
                .Where(r => r.Access != "declaration" && r.Access != "call" && r.Symbol.Length > 0)
                .OrderBy(r => r.PlcId, order).ThenBy(r => r.Symbol, order).ThenBy(r => r.Path, order).ThenBy(r => r.Network, order).ToList();
            int total = new[] { sites.Count, parsedList.Count, blocks.Count, ioTags.Count, dbFields.Count, hmiRows.Count,
                input.IncludeMermaid ? edges.Length : 0, limitations.Length }.Max();
            int safetyCount = blocks.Count(b => b.IsSafety);
            var overview = new (string label, int count)[] {
                ("解析资源总数", parsedList.Count), ("程序块 / DB / UDT", blocks.Count), ("PLC 变量声明（I/O 与 M 区）", ioTags.Count),
                ("DB / UDT 数据字典字段", dbFields.Count), ("块调用关系", callEdges.Count), ("HMI 绑定", hmiRows.Count),
                ("信号引用位置", sites.Count), ("安全相关资源数（只读）", safetyCount), ("解析限制", gaps.Count)
            };
            var summary = new {
                resourceCount = parsedList.Count, signalSiteCount = sites.Count, blockCount = blocks.Count,
                ioTagCount = ioTags.Count, dbFieldCount = dbFields.Count, callEdgeCount = callEdges.Count,
                hmiBindingCount = hmiRows.Count, safetyBlockCount = safetyCount
            };
            int offset = input.Offset;
            int take = input.IncludeMermaid && edges.Length > 120 ? Math.Min(120, input.MaxTableRows) : input.MaxTableRows;
            bool payloadLimited = false;
            while (true)
            {
                bool more = (long)offset + take < total;
                bool truncated = offset > 0 || more;
                var page = new LadV16DocumentPage(projTitle, input.IncludeHtml, offset, take, hash);
                if (truncated)
                    page.Note(offset >= total ? "本页超出明细范围，请从 offset=0 重新读取。"
                        : $"本页仅列出各明细表第 {offset + 1}–{Math.Min((long)offset + take, total)} 项。汇总数字覆盖全部输入。" +
                            (more ? $"请继续获取下一页，offset={offset + take}。" : "这是最后一页。"));
                if (gaps.Count > 0) page.Note($"有 {gaps.Count} 项解析限制，结论只适用于已识别的资料。");
                if (!parsedList.Any(r => r.HasProgramBody))
                    page.Note("未提供可识别的程序块，程序引用未检查。");
                if (hmiInputs.Count == 0) page.Note("未提供画面或 HMI 变量，屏端绑定未检查。");
                else if (!hmiRows.Any(r => r.Screen.Length != 0)) page.Note("未找到画面控件绑定。变量表上的连接请单独核对。");
                page.Table("overview", "工程总览", new[] { "指标", "数量" }, overview,
                    pair => new[] { pair.label, pair.count.ToString(CultureInfo.InvariantCulture) }, overview: true);
                if (input.IncludeMermaid)
                    page.Table("calls", "程序调用关系", new[] { "调用方", "被调用块" }, edges,
                        e => new[] { e.Caller, e.Callee }, diagram: true);
                page.Table("blocks", "程序块与数据结构清单", new[] { "PLC", "类型", "名称", "编号", "访问模式", "安全标记" },
                    blocks, b => new[] { b.Device, b.Kind, b.Name, b.Number, b.Layout, b.IsSafety ? "F-Safety" : "—" });
                page.Table("tags", "PLC 变量与 I/O 点表", new[] { "PLC", "符号名", "逻辑地址", "数据类型" },
                    ioTags, t => new[] { t.Device, t.Name, t.Address, t.DataType });
                page.Table("fields", "GlobalDB / UDT 数据字典", new[] { "PLC", "所属块", "字段路径", "数据类型" },
                    dbFields, f => new[] { f.Device, f.DbName, f.Field, f.DataType });
                page.Table("bindings", "HMI 绑定矩阵", new[] { "HMI", "画面或变量表", "控件", "HMI 变量", "连接", "PLC", "PLC 符号", "状态" },
                    hmiRows, h => new[] { h.HmiId, h.Screen.Length == 0 ? h.Path : h.Screen, h.Control, h.Tag, h.Connection, h.PlcId, h.Symbol, h.Status });
                page.Table("sites", "维护交接与信号索引", new[] { "PLC", "符号", "作用域", "访问", "块或监控表", "网络", "UID", "来源" },
                    sites, r => new[] { r.PlcId, r.Symbol, ScopeText(r.Scope), AccessText(r.Access), r.Block, r.Network, r.Uid, r.Path });
                page.Table("files", "文件版本清单", new[] { "设备", "资源路径", "SHA-256" },
                    parsedList, r => new[] { r.DeviceId, r.Path, r.Sha256 });
                page.Table("gaps", "解析限制", new[] { "未覆盖的资源或引用" }, limitations, gap => new[] { gap });
                page.Note("仅列出已提供导出的静态引用。监控表中的信号标为“监控”（watch）。未找到引用时，仍须检查外部或间接写入。");
                var result = ExtensionWire.Json(new {
                    format = "tia-plc-engineering-docs-v16-v1", projectName = projTitle, summary,
                    truncated, limitationCount = gaps.Count, selectionSha256 = hash,
                    page = new { offset, input.MaxTableRows, effectiveRows = take, payloadLimited, hasMore = more,
                        nextOffset = more ? (int?)(offset + take) : null },
                    markdown = page.Markdown, html = page.Html, readOnly = true, nativeCompileVerified = false
                });
                if (Encoding.UTF8.GetByteCount(result.GetRawText()) <= 896 * 1024) return result;
                if (take == 1) throw new ArgumentException("单条文档过大，请缩小资源选择或关闭 includeHtml。");
                payloadLimited = true;
                take = Math.Max(1, take / 2);
            }
        }
    }
}
