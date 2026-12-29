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
using static SiemensMCPServer.Extensions.LadV16Io;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 生产环境第二阶段只读分析工具：电气 I/O 点表三方一致性核验（io_table_audit_v16）与防篡改基线漂移比对（baseline_drift_audit_v16）。
    /// </summary>
    internal static class LadV16ProductionTools
    {
        private const long MaxBatchTotalChars = 64L * 1024 * 1024;

        private static readonly Regex PhysicalIoAddr = new Regex(
            @"^%[IQ](?:X[0-9]+\.[0-7]|[BWDL][0-9]+|[0-9]+(?:\.[0-7])?)(?::P)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex TimeLiteral = new Regex(
            @"(?:T|TIME|S5T|S5TIME)#[0-9A-Za-z_\.]+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class IoAuditInput
        {
            public string ExpectedSelectionSha256 { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 64;
            [JsonRequired] public string IoCsv { get; set; } = "";
            public int[]? SourceRows { get; set; }
            public string PlcId { get; set; } = "";
            public string SessionId { get; set; } = "";
            public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public LadV16CrossReferences.Mapping[] Mappings { get; set; } = Array.Empty<LadV16CrossReferences.Mapping>();
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class DriftInput
        {
            public string ExpectedSelectionSha256 { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 64;
            [JsonRequired] public LadV16CrossReferences.Resource[] BaselineResources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            [JsonRequired] public LadV16CrossReferences.Resource[] CurrentResources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
        }

        public static object IoSchema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            var res = new
            {
                type = "array",
                minItems = 1,
                maxItems = 256,
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "deviceId", "path", "xml" },
                    properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } }
                }
            };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "ioCsv" },
                properties = new
                {
                    expectedSelectionSha256 = LadV16AuditPage.HashSchema,
                    offset = new { type = "integer", minimum = 0, description = "每类明细共用的起始偏移量。保持输入不变，按 nextOffset 翻页。" },
                    maxItems = new { type = "integer", minimum = 1, maximum = 256, @default = 64 },
                    plcId = new { type = "string", minLength = 1, maxLength = 512,
                        description = "在多站会话中只比对指定 PLC 的声明、程序与绑定。省略时同名或同地址的多站匹配会列为歧义。" },
                    sourceRows = new { type = "array", minItems = 1, maxItems = 16384, uniqueItems = true,
                        items = new { type = "integer", minimum = 1, maximum = 1048576 },
                        description = "可选。合并 read_io_workbook_v16 的全部 sourceRows，与 CSV 数据记录逐条对应，不含表头。诊断将使用原工作表行号。" },
                    ioCsv = new { type = "string", minLength = 1, maxLength = 2097152, description = "电气图纸导出的标准 CSV 点表（支持逗号/分号/制表符分隔及中英文表头：符号/变量名、地址、数据类型、注释）。" },
                    sessionId = new { type = "string", maxLength = 64, description = "可选：引用已建立的 xref_session_v16 会话 ID，零重解析地核验整仓千块级工程（可与 resources 二选一或合并）。" },
                    resources = res,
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
                    }
                }
            };
        }

        public static object DriftSchema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            var res = new
            {
                type = "array",
                minItems = 1,
                maxItems = 256,
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "deviceId", "path", "xml" },
                    properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } }
                }
            };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "baselineResources", "currentResources" },
                properties = new
                {
                    expectedSelectionSha256 = LadV16AuditPage.HashSchema,
                    offset = new { type = "integer", minimum = 0, description = "按 page.nextOffset 翻页，每页的 riskCounts 均为全量统计。" },
                    maxItems = new { type = "integer", minimum = 1, maximum = 256, @default = 64 },
                    baselineResources = res,
                    currentResources = res
                }
            };
        }

        /// <summary>
        /// 执行电气点表 CSV ↔ PLC 变量表/程序（XML + SCL）↔ HMI 绑定三方一致性核验。
        /// </summary>
        public static JsonElement RunIoAudit(JsonElement args)
        {
            var input = ExtensionWire.Parse<IoAuditInput>(args);
            if (args.TryGetProperty("plcId", out _) && !LadV16CrossReferences.Valid(input.PlcId))
                throw new ArgumentException("plcId 必须是有效的 PLC deviceId。");
            bool Selected(string plc) => string.IsNullOrEmpty(input.PlcId) || string.Equals(plc, input.PlcId, StringComparison.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(input.IoCsv) || input.IoCsv.Length > 2 * 1024 * 1024)
                throw new ArgumentException("ioCsv 不能为空且不能超过 2 MiB。");
            var sessionGaps = Array.Empty<string>();
            var sessionParsed = new List<LadV16CrossReferences.ParsedResource>();
            var sessionMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out sessionParsed, out sessionMappings, out sessionGaps))
                    throw new ArgumentException("找不到指定的 xref_session_v16 会话或会话已过期: " + input.SessionId);
            }
            var directResources = input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>();
            if (directResources.Length > 256)
                throw new ArgumentException("单次直接传入的 resources 不能超过 256 份（更大工程请使用 sessionId）。");
            if (sessionParsed.Count == 0 && directResources.Length == 0)
                throw new ArgumentException("io_table_audit_v16 需要提供有效 sessionId 或 1..256 份 resources。");
            sessionParsed = sessionParsed.OrderBy(r => r.DeviceId, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
            directResources = directResources.OrderBy(r => r?.DeviceId, StringComparer.Ordinal)
                .ThenBy(r => r?.Path, StringComparer.Ordinal).ThenBy(r => r?.Xml, StringComparer.Ordinal).ToArray();

            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 256)
                throw new ArgumentException("offset >= 0, maxItems = 1..256");
            var rows = ParseCsvRows(input.IoCsv);
            if (rows.Count < 2) throw new ArgumentException("ioCsv 至少需要表头和 1 行数据。");
            if (rows.Count > 16385) throw new ArgumentException("ioCsv 最多支持 16384 行点表数据。");

            if (args.TryGetProperty("sourceRows", out _) && (input.SourceRows == null || input.SourceRows.Length != rows.Count - 1 ||
                input.SourceRows.Any(n => n < 1 || n > 1048576) || input.SourceRows.Distinct().Count() != input.SourceRows.Length))
                throw new ArgumentException($"sourceRows 必须与 {rows.Count - 1} 条 CSV 数据逐条对应，行号为 1..1048576 且不可重复。");

            bool hasReplacementChar = input.IoCsv.IndexOf('\uFFFD') >= 0;

            var columns = Columns(rows[0]);
            int Column(string name) => columns.TryGetValue(name, out int index) ? index : -1;
            int symCol = Column("symbol"), addrCol = Column("address"), typeCol = Column("type"), cmtCol = Column("comment");
            if (symCol < 0 && addrCol < 0)
                throw new ArgumentException("CSV 缺少符号列或地址列（支持表头：符号/变量名/symbol/name/地址/address）。");

            var sheetBySymbol = new Dictionary<string, (int row, string address, string dataType, string comment, bool addressOnly)>(StringComparer.OrdinalIgnoreCase);
            var sheetByAddress = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var duplicateRows = new List<object>();
            var duplicateAddresses = new List<object>();

            for (int r = 1; r < rows.Count; r++)
            {
                CheckWidth(rows[r], rows[0].cols.Length);
                int lineNo = input.SourceRows?[r - 1] ?? rows[r].lineNo;
                var cols = rows[r].cols;
                string sym = symCol >= 0 && symCol < cols.Length ? cols[symCol].Trim().Trim('"') : "";
                string addr = addrCol >= 0 && addrCol < cols.Length ? NormalizeAddress(cols[addrCol]) : "";
                string dtype = typeCol >= 0 && typeCol < cols.Length ? cols[typeCol].Trim() : "";
                string cmt = cmtCol >= 0 && cmtCol < cols.Length ? cols[cmtCol].Trim() : "";
                if (sym.Length == 0 && addr.Length == 0) throw new ArgumentException($"CSV 第 {lineNo} 行同时缺少变量名和地址。");
                string key = sym.Length > 0 ? sym : addr;
                if (sheetBySymbol.ContainsKey(key))
                {
                    duplicateRows.Add(new { row = lineNo, existingRow = sheetBySymbol[key].row, symbol = key, address = addr, reason = "点表重复定义" });
                    continue;
                }
                sheetBySymbol[key] = (lineNo, addr, dtype, cmt, sym.Length == 0);
                if (addr.Length > 0)
                {
                    string baseAddr = StripPeripheralSuffix(addr);
                    if (sheetByAddress.TryGetValue(baseAddr, out var prevSym) && !string.Equals(prevSym, key, StringComparison.OrdinalIgnoreCase))
                    {
                        duplicateAddresses.Add(new
                        {
                            row = lineNo,
                            address = addr,
                            symbol = key,
                            existingSymbol = prevSym,
                            existingRow = sheetBySymbol[prevSym].row,
                            message = $"电气点表中物理地址 {addr} 同时分配给了 {prevSym} 与 {key}，存在严重接线冲突。"
                        });
                    }
                    else
                    {
                        sheetByAddress[baseAddr] = key;
                    }
                }
            }

            // 同步检出电气 CSV 点表内的跨位宽物理地址重叠（如 %QW0 与 %Q1.0、%MW10 与 %M10.0）
            var sheetRanges = new List<(char Area, long StartBit, long EndBit, int Row, string Symbol, string Addr)>();
            foreach (var kv in sheetBySymbol)
            {
                if (LadV16ProductionAudit.TryParseMemoryBitRange(kv.Value.address, out char area, out long sBit, out long eBit))
                    sheetRanges.Add((area, sBit, eBit, kv.Value.row, kv.Key, kv.Value.address));
            }
            int comparisons = 0;
            foreach (var grp in sheetRanges.GroupBy(x => x.Area))
            {
                var ordered = grp.OrderBy(x => x.StartBit).ThenBy(x => x.EndBit).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var a = ordered[i];
                    for (int j = i + 1; j < ordered.Count; j++)
                    {
                        var b = ordered[j];
                        if (b.StartBit > a.EndBit) break;
                        if (++comparisons > 250000 || duplicateAddresses.Count > 50000)
                            throw new ArgumentException("Too many overlapping addresses. Review repeated address ranges first.");
                        if (string.Equals(StripPeripheralSuffix(a.Addr), StripPeripheralSuffix(b.Addr), StringComparison.OrdinalIgnoreCase)) continue;
                        duplicateAddresses.Add(new
                        {
                            row = b.Row,
                            address = b.Addr,
                            symbol = b.Symbol,
                            existingSymbol = a.Symbol,
                            existingRow = a.Row,
                            existingAddress = a.Addr,
                            overlapKind = "cross_width_overlap",
                            message = $"电气点表中物理地址 {b.Addr}({b.Symbol}) 与 {a.Addr}({a.Symbol}) 存在跨位宽位区间重叠。"
                        });
                    }
                }
            }

            // 按 (plcId, symbol) 隔离存储，避免多 PLC 同名变量互相覆写
            var plcDeclsBySymbol = new Dictionary<string, List<(string plc, string address, string dataType)>>(StringComparer.OrdinalIgnoreCase);
            var seenPlcDeclKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allDeclsList = new List<(string plc, string name, string address, string dataType)>();
            if (sheetBySymbol.Count == 0) throw new ArgumentException("No usable I/O rows.");
            var declarations = new List<(string plc, string name, string addr, string type, string path)>();
            var evidenceGaps = new HashSet<string>(StringComparer.Ordinal);
            var programDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedExactSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedRootSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiInputs = new List<HmiResourceInput>();
            long totalChars = 0;
            int nodeCounter = 0;

            void AddUsedSymbol(string plc, string sym)
            {
                if (string.IsNullOrWhiteSpace(sym)) return;
                usedExactSymbols.Add(plc + "\n" + sym);
                int cut = sym.IndexOfAny(new[] { '.', '[' });
                usedRootSymbols.Add(plc + "\n" + (cut > 0 ? sym.Substring(0, cut) : sym));
            }

            void ConsumeParsedIo(LadV16CrossReferences.ParsedResource parsed)
            {
                allDeclsList.AddRange(parsed.Declarations);
                if (!parsed.IsHmi && !Selected(parsed.DeviceId)) return;
                foreach (string limit in parsed.Limitations) evidenceGaps.Add(limit);

                if (parsed.HasProgramBody) programDevices.Add(parsed.DeviceId);
                if (parsed.Kind == "PlcTagTable")
                    foreach (var d in parsed.TagDeclarations)
                        declarations.Add((d.plc, d.name, NormalizeAddress(d.address), d.dataType, parsed.Path));
                else
                    foreach (var d in parsed.Declarations)
                        declarations.Add((d.plc, d.name, NormalizeAddress(d.address), d.dataType, parsed.Path));
                foreach (var row in parsed.PlcRows)
                {
                    if (row.Access != "declaration" && row.Scope != "LocalVariable" && row.Access != "call" && row.Access != "watch" && row.Access != "typeUse")
                        AddUsedSymbol(parsed.DeviceId, row.Symbol);
                }
                if (parsed.IsHmi && parsed.HmiInput != null) hmiInputs.Add(parsed.HmiInput);
            }

            foreach (var sp in sessionParsed) ConsumeParsedIo(sp);

            foreach (var r in directResources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("资源的 deviceId 和 path 必须为非空且合法字符串。");
                if (string.IsNullOrWhiteSpace(r.Xml) || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("单个资源内容不能为空或超过 4 MiB。");
                if ((totalChars += r.Xml.Length) > MaxBatchTotalChars)
                    throw new ArgumentException("单次核验资源总大小不能超过 64 MiB。");

                if (r.Xml.TrimStart('\uFEFF').TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    var parsed = LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter);
                    ConsumeParsedIo(parsed);
                }
                else
                {
                    if (!Selected(r.DeviceId)) continue;
                    // 纳入纯文本 .scl 源文件中的符号引用，避免误报 unusedInLogic
                    var scl = LadV16ProductionAudit.AnalyzePlainScl(r);
                    if (scl.HasProgramBody && scl.CoverageIssue.Length == 0) programDevices.Add(r.DeviceId);
                    if (scl.CoverageIssue.Length != 0) evidenceGaps.Add(r.DeviceId + "/" + r.Path + ":" + scl.CoverageIssue);
                    foreach (string s in scl.ReferencedGlobalSymbols) AddUsedSymbol(r.DeviceId, s);
                }
            }

            if (!string.IsNullOrEmpty(input.PlcId) && declarations.Count == 0)
                throw new ArgumentException("找不到 plcId 指定站的 PLC 声明，请核对 deviceId 并提供变量表或全局 DB。");

            // Compare all variants before de-duplication. A stale export must never win by input order.
            var conflicts = new List<object>();
            var ambiguous = new List<object>();
            var comparer = StringComparer.OrdinalIgnoreCase;
            var groups = declarations.Where(d => !string.IsNullOrWhiteSpace(d.name))
                .OrderBy(d => d.plc, StringComparer.Ordinal).ThenBy(d => d.name, StringComparer.Ordinal)
                .ThenBy(d => d.path, StringComparer.Ordinal).ThenBy(d => d.addr, StringComparer.Ordinal)
                .ThenBy(d => d.type, StringComparer.Ordinal).GroupBy(d => d.plc + "\n" + d.name, comparer);
            foreach (var group in groups)
            {
                seenPlcDeclKeys.Add(group.Key);
                var variants = group.GroupBy(d => StripPeripheralSuffix(d.addr) + "\n" + d.type, comparer).ToArray();
                foreach (var variant in variants)
                {
                    var d = variant.First();
                    if (!plcDeclsBySymbol.TryGetValue(d.name, out var entries))
                        plcDeclsBySymbol[d.name] = entries = new List<(string, string, string)>();
                    entries.Add((d.plc, d.addr, d.type));
                }
                if (variants.Length > 1)
                    foreach (var d in group)
                        conflicts.Add(new { plcId = d.plc, symbol = d.name, address = d.addr, dataType = d.type, d.path });
            }
            // A drawing may contain addresses only. Resolve the actual symbol
            // per PLC, without treating an unknown named tag as an address alias.
            var byAddress = plcDeclsBySymbol.SelectMany(kv => kv.Value.Select(d =>
                    (name: kv.Key, d.plc, d.address, d.dataType)))
                .Where(d => d.address.Length > 0)
                .ToLookup(d => StripPeripheralSuffix(d.address), comparer);
            var missingInPlc = new List<object>();
            var addressMismatches = new List<object>();
            var dataTypeMismatches = new List<object>();
            var unusedInLogic = new List<object>();

            foreach (var kv in sheetBySymbol)
            {
                string sym = kv.Key;
                var entry = kv.Value;
                var plcEntries = entry.addressOnly
                    ? byAddress[StripPeripheralSuffix(entry.address)].ToArray()
                    : plcDeclsBySymbol.TryGetValue(sym, out var named)
                        ? named.Select(d => (name: sym, d.plc, d.address, d.dataType)).ToArray()
                        : Array.Empty<(string name, string plc, string address, string dataType)>();
                if (plcEntries.Length != 0)
                {
                    var stations = plcEntries.Select(t => t.plc).Distinct(comparer).ToArray();
                    if (stations.Length > 1 || entry.addressOnly && plcEntries.Select(t => t.name).Distinct(comparer).Count() > 1)
                        ambiguous.Add(new { symbol = sym, row = entry.row, plcIds = stations,
                            candidates = plcEntries.Select(t => new { plcId = t.plc, symbol = t.name }).Distinct().Take(32).ToArray() });
                    foreach (var plc in plcEntries)
                    {
                        if (entry.address.Length != 0 && plc.address.Length == 0)
                            evidenceGaps.Add(plc.plc + ":" + plc.name + ":missing_plc_address");
                        if (entry.dataType.Length != 0 && plc.dataType.Length == 0)
                            evidenceGaps.Add(plc.plc + ":" + plc.name + ":missing_plc_type");
                        if (entry.address.Length > 0 && plc.address.Length > 0
                            && !string.Equals(StripPeripheralSuffix(entry.address), StripPeripheralSuffix(plc.address), StringComparison.OrdinalIgnoreCase))
                        {
                            addressMismatches.Add(new
                            {
                                row = entry.row, symbol = plc.name,
                                sheetAddress = entry.address,
                                plcAddress = plc.address,
                                plcId = plc.plc,
                                message = $"变量 {plc.name} 的电气图纸地址 ({entry.address}) 与 PLC({plc.plc}) 变量表地址 ({plc.address}) 不一致。"
                            });
                        }
                        if (entry.dataType.Length > 0 && plc.dataType.Length > 0
                            && !string.Equals(entry.dataType, plc.dataType, StringComparison.OrdinalIgnoreCase))
                        {
                            dataTypeMismatches.Add(new
                            {
                                row = entry.row, symbol = plc.name,
                                sheetDataType = entry.dataType,
                                plcDataType = plc.dataType,
                                plcId = plc.plc,
                                message = $"变量 {plc.name} 的电气图纸数据类型 ({entry.dataType}) 与 PLC({plc.plc}) 声明类型 ({plc.dataType}) 不一致。"
                            });
                        }
                    }
                }
                else
                {
                    missingInPlc.Add(new
                    {
                        row = entry.row,
                        symbol = sym,
                        sheetAddress = entry.address,
                        dataType = entry.dataType,
                        comment = entry.comment
                    });
                }

                if (plcEntries.Length == 0)
                {
                    unusedInLogic.Add(new { row = entry.row, symbol = sym, sheetAddress = entry.address, comment = entry.comment, status = "undeclared" });
                    continue;
                }
                foreach (var declaration in plcEntries.GroupBy(t => t.plc + "\n" + t.name, comparer))
                {
                    var plc = declaration.First();
                    if (!usedExactSymbols.Contains(declaration.Key) && !usedRootSymbols.Contains(declaration.Key))
                        unusedInLogic.Add(new { row = entry.row, plcId = plc.plc, symbol = plc.name, sheetAddress = entry.address, comment = entry.comment,
                            status = programDevices.Contains(plc.plc) ? "no_reference_in_supplied_files" : "not_checked" });
                }
            }

            // 找出 PLC 变量表声明了物理 %I/%Q 地址但点表里漏登的条目
            var undeclaredPhysicalInPlc = new List<object>();
            foreach (var kv in plcDeclsBySymbol)
            {
                string sym = kv.Key;
                foreach (var entry in kv.Value)
                {
                    string addr = entry.address;
                    string baseAddr = StripPeripheralSuffix(addr);
                    if (addr.Length > 0 && PhysicalIoAddr.IsMatch(addr)
                        && !sheetBySymbol.ContainsKey(sym)
                        && !sheetByAddress.ContainsKey(baseAddr))
                    {
                        undeclaredPhysicalInPlc.Add(new
                        {
                            plcId = entry.plc,
                            symbol = sym,
                            plcAddress = addr,
                            message = $"PLC({entry.plc}) 变量表包含物理 I/O {sym} ({addr})，但电气点表未登记。"
                        });
                    }
                }
            }

            // 核对 HMI 画面绑定状态（合并会话映射与显式 mappings，先计算真实总数再截断输出）
            var mapDict = LadV16CrossReferences.MergeMappings(input.Mappings, sessionMappings);
            var gaps = new HashSet<string>(sessionGaps, StringComparer.OrdinalIgnoreCase);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDeclsList, mapDict, gaps)
                .Where(h => h.PlcId.Length == 0 || Selected(h.PlcId)).ToList();
            bool hasScreenBindings = hmiRows.Any(h => h.Screen.Length != 0);
            var brokenHmiAll = hmiRows
                .Where(h => h.Status == "unmapped" || h.Status == "unresolved" || h.Status == "ambiguous")
                .ToList();

            bool consistent = !hasReplacementChar && conflicts.Count == 0 && ambiguous.Count == 0 && duplicateRows.Count == 0
                && duplicateAddresses.Count == 0
                && missingInPlc.Count == 0
                && addressMismatches.Count == 0
                && dataTypeMismatches.Count == 0
                && undeclaredPhysicalInPlc.Count == 0
                && brokenHmiAll.Count == 0;

            int largest = new[] { conflicts.Count, ambiguous.Count, duplicateRows.Count, duplicateAddresses.Count,
                missingInPlc.Count, addressMismatches.Count, dataTypeMismatches.Count, undeclaredPhysicalInPlc.Count,
                unusedInLogic.Count, brokenHmiAll.Count }.Max();
            gaps.UnionWith(evidenceGaps);
            var uncheckedDevices = declarations.Select(d => d.plc).Distinct(comparer).Where(d => !programDevices.Contains(d)).OrderBy(d => d).ToArray();
            bool incomplete = programDevices.Count == 0 || uncheckedDevices.Length != 0 || !hasScreenBindings ||
                gaps.Count != 0 || symCol < 0 || addrCol < 0 || typeCol < 0 ||
                sheetBySymbol.Values.Any(r => r.addressOnly || r.address.Length == 0 || r.dataType.Length == 0);
            var limitations = gaps.OrderBy(g => g, StringComparer.Ordinal).ToArray();
            string selectionSha256 = LadV16AuditPage.Pin(args, new {
                ioCsvSha256 = TextListDocument.Hash(input.IoCsv), input.PlcId, input.SourceRows
            }, sessionParsed, directResources, mapDict, limitations);
            largest = Math.Max(largest, Math.Max(limitations.Length, uncheckedDevices.Length));
            return LadV16AuditPage.Render(input.Offset, input.MaxItems, largest, (take, page) => ExtensionWire.Json(new
            {
                ok = true,
                consistent,
                plcId = string.IsNullOrEmpty(input.PlcId) ? null : input.PlcId,
                verdict = !consistent ? "differences" : incomplete ? "incomplete" : "matched_supplied_evidence",
                scope = "Consistency covers supplied declarations and resolved evidence only. No runtime verification.",
                coverage = new {
                    program = programDevices.Count == 0 ? "not_provided" : uncheckedDevices.Length > 0 ? "partial" : "supplied",
                    uncheckedDeviceCount = uncheckedDevices.Length,
                    uncheckedDevices = uncheckedDevices.Skip(input.Offset).Take(take).ToArray(),
                    hmi = hmiInputs.Count == 0 ? "not_provided" : hmiRows.Count == 0 ? "no_binding_evidence" : !hasScreenBindings ? "tag_table_only" : "supplied",
                    limitationCount = gaps.Count,
                    limitations = limitations.Skip(input.Offset).Take(take).ToArray()
                },
                page, selectionSha256,
                conflictingDeclarations = conflicts.Skip(input.Offset).Take(take).ToArray(),
                ambiguousSymbols = ambiguous.Skip(input.Offset).Take(take).ToArray(),
                rowSource = input.SourceRows == null ? "csv" : "worksheet",
                sheetRows = sheetBySymbol.Count,
                plcDeclaredCount = seenPlcDeclKeys.Count,
                encodingWarning = hasReplacementChar ? "检测到 UTF-8 替换字符 (\\uFFFD)，原始 CSV 可能为 GBK/ANSI 编码，请先转为 UTF-8 后复核。" : null,
                counts = new
                {
                    conflictingDeclarations = conflicts.Count,
                    ambiguousSymbols = ambiguous.Count,
                    duplicateRows = duplicateRows.Count,
                    duplicateAddresses = duplicateAddresses.Count,
                    missingInPlcDeclarations = missingInPlc.Count,
                    addressMismatches = addressMismatches.Count,
                    dataTypeMismatches = dataTypeMismatches.Count,
                    undeclaredPhysicalInPlc = undeclaredPhysicalInPlc.Count,
                    unusedInLogic = unusedInLogic.Count,
                    brokenHmiBindings = brokenHmiAll.Count
                },
                duplicateRows = duplicateRows.Skip(input.Offset).Take(take).ToArray(),
                duplicateAddresses = duplicateAddresses.Skip(input.Offset).Take(take).ToArray(),
                missingInPlcDeclarations = missingInPlc.Skip(input.Offset).Take(take).ToArray(),
                addressMismatches = addressMismatches.Skip(input.Offset).Take(take).ToArray(),
                dataTypeMismatches = dataTypeMismatches.Skip(input.Offset).Take(take).ToArray(),
                undeclaredPhysicalInPlc = undeclaredPhysicalInPlc.Skip(input.Offset).Take(take).ToArray(),
                unusedInLogic = unusedInLogic.Skip(input.Offset).Take(take).ToArray(),
                brokenHmiBindings = brokenHmiAll
                    .Select(h => (object)new { h.HmiId, h.PlcId, h.Path, h.Screen, h.Control, h.Tag, h.ControllerSymbol, h.Status })
                    .Skip(input.Offset).Take(take)
                    .ToArray(),
                readOnly = true,
                nativeCompileVerified = false
            }));
        }

        private sealed class ParsedDriftResource
        {
            public LadV16CrossReferences.Resource Resource = null!;
            public string RawSha = "";
            public string SemanticSha = "";
            public XDocument? Document;
            public bool IsSafety;
        }

        /// <summary>
        /// 单趟完成基线漂移资源的 XML 解析、语义哈希与安全属性判定，消除对同一变更 XML 重复执行 4 次 DOM 解析。
        /// </summary>
        private static ParsedDriftResource ParseDriftResource(LadV16CrossReferences.Resource r)
        {
            string text = r.Xml ?? "";
            string rawSha = TextListDocument.Hash(text);
            if (text.TrimStart('\uFEFF').TrimStart().StartsWith("<", StringComparison.Ordinal) ||
                r.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var doc = TransferFiles.Xml(text);
                    bool safety = SafetyGuard.IsSafetyXml(doc, out _);
                    string semSha;
                    if (doc.Root != null)
                    {
                        foreach (var info in doc.Root.Elements().Where(e => e.Name.LocalName == "DocumentInfo").ToArray())
                            info.Remove();
                        // Drop indentation only. Literal text (including whitespace-only values), mixed
                        // content, CDATA and elements marked xml:space="preserve" remain significant.
                        foreach (var el in doc.Root.DescendantsAndSelf().Where(e => e.HasElements))
                        {
                            var runs = el.Nodes().OfType<XText>().ToArray();
                            if (runs.Length == 0 || runs.Any(t => t is XCData || !string.IsNullOrWhiteSpace(t.Value)) ||
                                el.AncestorsAndSelf().Attributes(XNamespace.Xml + "space").FirstOrDefault()?.Value == "preserve")
                                continue;
                            foreach (var run in runs) run.Remove();
                        }
                        semSha = TextListDocument.Hash(doc.Root.ToString(SaveOptions.DisableFormatting));
                    }
                    else
                    {
                        semSha = TextListDocument.Hash(text.Replace("\r\n", "\n").Trim());
                    }
                    return new ParsedDriftResource { Resource = r, RawSha = rawSha, SemanticSha = semSha, Document = doc, IsSafety = safety };
                }
                catch (System.Xml.XmlException ex)
                {
                    throw new ArgumentException($"XML 解析失败 {r.DeviceId}/{r.Path}，第 {ex.LineNumber} 行第 {ex.LinePosition} 列。请重新导出完整文件。", ex);
                }
            }
            return new ParsedDriftResource
            {
                Resource = r,
                RawSha = rawSha,
                SemanticSha = TextListDocument.Hash(text.Replace("\r\n", "\n").Trim()),
                Document = null,
                IsSafety = SafetyGuard.IsSafetySource(text, out _)
            };
        }

        private sealed class SemanticMetrics
        {
            public Dictionary<string, int> NegatedInterlocks { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public int TotalNegated => NegatedInterlocks.Values.Sum();
            public HashSet<string> Constants { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> AbsOutputs { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static void Increment(Dictionary<string, int> map, string key)
        {
            map[key] = map.TryGetValue(key, out int count) ? count + 1 : 1;
        }

        private static SemanticMetrics ExtractSemanticMetrics(ParsedDriftResource parsedRes)
        {
            var r = parsedRes.Resource;
            var metrics = new SemanticMetrics();
            string text = r.Xml ?? "";

            if (parsedRes.Document != null)
            {
                try
                {
                    var doc = parsedRes.Document;
                    // 仅从非 TagTable 的代码区单趟提取绝对地址、时间常量与逐触点常闭互锁指纹（零二次解析）
                    bool isTagTable = doc.Root?.Elements().Any(e => e.Name.LocalName == "SW.Tags.PlcTagTable") == true;
                    if (!isTagTable)
                    {
                        foreach (var unit in doc.Descendants().Where(e => e.Name.LocalName == "SW.Blocks.CompileUnit"))
                        {
                            foreach (var tok in unit.Descendants().Where(e => e.Name.LocalName == "Token" || e.Name.LocalName == "Address"))
                            {
                                if (tok.Name.LocalName == "Address")
                                {
                                    // Address metadata attached to a symbol is not a hardcoded operand.
                                    if (tok.Parent?.Name.LocalName == "Access" &&
                                        !tok.Parent.Elements().Any(e => e.Name.LocalName == "Symbol"))
                                    {
                                        var formatted = LadV16CrossReferences.AbsoluteAddress(tok);
                                        if (formatted.Length > 0) metrics.AbsOutputs.Add(formatted);
                                    }
                                    continue;
                                }
                                string candidate = (string?)tok.Attribute("Text") ?? tok.Value;
                                if (!string.IsNullOrEmpty(candidate) && candidate.IndexOf('%') >= 0)
                                {
                                    foreach (Match am in LadV16ProductionAudit.AbsoluteOutputOrMemory.Matches(candidate))
                                        metrics.AbsOutputs.Add(NormalizeAddress(am.Value));
                                }
                            }
                            string netId = (string?)unit.Attribute("ID") ?? "?";
                            foreach (var st in unit.Descendants().Where(e => e.Name.LocalName == "StructuredText"))
                            {
                                // V16 exports SCL NOT and its operand in separate nodes.
                                var scl = LadV16ProductionAudit.AnalyzePlainScl(new LadV16CrossReferences.Resource
                                {
                                    DeviceId = r.DeviceId, Path = "Net" + netId, Xml = LadV16CrossReferences.StructuredTextBody(st)
                                });
                                foreach (string neg in scl.NegatedExpressions) Increment(metrics.NegatedInterlocks, neg);
                            }
                            var flg = unit.Descendants().FirstOrDefault(e => e.Name.LocalName == "FlgNet");
                            if (flg != null)
                            {
                                XNamespace ns = flg.Name.Namespace;
                                var parts = new Dictionary<string, XElement>(StringComparer.Ordinal);
                                var partsEl = flg.Element(ns + "Parts");
                                if (partsEl != null)
                                {
                                    foreach (var p in partsEl.Elements())
                                    {
                                        string uid = (string?)p.Attribute("UId") ?? "";
                                        if (uid.Length > 0 && !parts.ContainsKey(uid)) parts[uid] = p;
                                    }
                                }
                                var operandByPartUid = new Dictionary<string, string>(StringComparer.Ordinal);
                                var wiresEl = flg.Element(ns + "Wires");
                                if (wiresEl != null)
                                {
                                    foreach (var w in wiresEl.Elements(ns + "Wire"))
                                    {
                                        var ident = w.Elements(ns + "IdentCon").FirstOrDefault();
                                        if (ident == null) continue;
                                        string aUid = (string?)ident.Attribute("UId") ?? "";
                                        if (!parts.TryGetValue(aUid, out var acc)) continue;
                                        var symEl = acc.Element(ns + "Symbol");
                                        if (symEl == null) continue;
                                        string sym = string.Join(".", symEl.Elements().Where(x => x.Name.LocalName == "Component").Select(x => (string?)x.Attribute("Name") ?? ""));
                                        foreach (var nc in w.Elements(ns + "NameCon"))
                                        {
                                            if (string.Equals((string?)nc.Attribute("Name"), "operand", StringComparison.OrdinalIgnoreCase))
                                            {
                                                string pUid = (string?)nc.Attribute("UId") ?? "";
                                                if (pUid.Length > 0) operandByPartUid[pUid] = sym;
                                            }
                                        }
                                    }
                                }

                                foreach (var neg in flg.Descendants(ns + "Negated"))
                                {
                                    if (!string.Equals((string?)neg.Attribute("Name"), "operand", StringComparison.OrdinalIgnoreCase)) continue;
                                    string pUid = (string?)neg.Parent?.Attribute("UId") ?? "";
                                    string opSym = operandByPartUid.TryGetValue(pUid, out var s) && s.Length > 0 ? s : ("uid:" + pUid);
                                    Increment(metrics.NegatedInterlocks, "Net" + netId + ":" + opSym);
                                }
                            }
                        }

                        foreach (var c in doc.Descendants().Where(e => e.Name.LocalName == "ConstantValue"))
                        {
                            string v = c.Value.Trim();
                            if (v.Length > 0 && v.Length <= 64) metrics.Constants.Add(v);
                        }
                        foreach (var nsNode in doc.Descendants().Where(e => e.Name.LocalName == "NetworkSource"))
                        {
                            foreach (Match m in TimeLiteral.Matches(nsNode.Value))
                                metrics.Constants.Add(m.Value.ToUpperInvariant());
                        }
                    }
                }
                catch (RegexMatchTimeoutException ex)
                {
                    throw new ArgumentException($"基线分析超时 {r.DeviceId}/{r.Path}。请按单块导出并重新核对。", ex);
                }
            }
            else
            {
                string stripped = SafetyGuard.StripSourceCommentsAndStrings(text);
                var scl = LadV16ProductionAudit.AnalyzePlainScl(r);
                foreach (string addr in scl.AbsoluteAddresses)
                    metrics.AbsOutputs.Add(addr.ToUpperInvariant());
                foreach (string neg in scl.NegatedExpressions)
                    Increment(metrics.NegatedInterlocks, neg);
                foreach (Match m in TimeLiteral.Matches(stripped))
                    metrics.Constants.Add(m.Value.ToUpperInvariant());
            }

            return metrics;
        }

        // Only unusually large findings need multiple rows. Keep risk counts per finding while
        // providing every changed name/value. Size by characters to also bound JSON escapes.
        private static IEnumerable<(int offset, int take, int total)> DetailWindows(
            IReadOnlyList<string> first, IReadOnlyList<string>? second = null)
        {
            int total = Math.Max(first.Count, second?.Count ?? 0);
            for (int offset = 0; offset < total;)
            {
                int take = 0, chars = 0;
                while (offset + take < total)
                {
                    int i = offset + take;
                    int size = (i < first.Count ? first[i].Length : 0)
                        + (second != null && i < second.Count ? second[i].Length : 0) + 8;
                    if (take > 0 && chars + size > 48 * 1024) break;
                    take++;
                    chars += size;
                }
                yield return (offset, take, total);
                offset += take;
            }
        }

        /// <summary>
        /// 对比受控基线与现场导出资源，输出面向生产安全的防篡改漂移风险报告。
        /// </summary>
        public static JsonElement RunBaselineDrift(JsonElement args)
        {
            var input = ExtensionWire.Parse<DriftInput>(args);
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 256)
                throw new ArgumentException("offset >= 0, maxItems = 1..256");
            if (input.BaselineResources == null || input.BaselineResources.Length == 0 || input.BaselineResources.Length > 256)
                throw new ArgumentException("baselineResources 须包含 1..256 份资源。");
            if (input.CurrentResources == null || input.CurrentResources.Length == 0 || input.CurrentResources.Length > 256)
                throw new ArgumentException("currentResources 须包含 1..256 份资源。");

            long totalChars = 0;
            var baseMap = new Dictionary<string, ParsedDriftResource>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in input.BaselineResources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("baselineResources 包含非法 deviceId 或 path。");
                if (string.IsNullOrWhiteSpace(r.Xml) || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("baselineResources 中单个资源不能超过 4 MiB。");
                if ((totalChars += r.Xml.Length) > MaxBatchTotalChars)
                    throw new ArgumentException("基线漂移比对总资源大小不能超过 64 MiB。");
                string key = r.DeviceId + "\n" + r.Path;
                if (baseMap.ContainsKey(key))
                    throw new ArgumentException("baselineResources 包含重复路径: " + r.Path);
                baseMap[key] = ParseDriftResource(r);
            }

            var currMap = new Dictionary<string, ParsedDriftResource>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in input.CurrentResources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("currentResources 包含非法 deviceId 或 path。");
                if (string.IsNullOrWhiteSpace(r.Xml) || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("currentResources 中单个资源不能超过 4 MiB。");
                if ((totalChars += r.Xml.Length) > MaxBatchTotalChars)
                    throw new ArgumentException("基线漂移比对总资源大小不能超过 64 MiB。");
                string key = r.DeviceId + "\n" + r.Path;
                if (currMap.ContainsKey(key))
                    throw new ArgumentException("currentResources 包含重复路径: " + r.Path);
                currMap[key] = ParseDriftResource(r);
            }

            // Pin raw exports as well as paths, independently of the order supplied on a retry.
            var selectionSha256 = LadV16AuditPage.VerifyPin(args, TextListDocument.Hash(JsonSerializer.Serialize(new {
                baseline = baseMap.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { p.Key, p.Value.RawSha }),
                current = currMap.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new { p.Key, p.Value.RawSha })
            }, ExtensionWire.Options)));
            var findings = new List<object>();
            int high = 0, medium = 0, low = 0;

            var allKeys = baseMap.Keys.Union(currMap.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var key in allKeys)
            {
                bool inBase = baseMap.TryGetValue(key, out var b);
                bool inCurr = currMap.TryGetValue(key, out var c);
                if (inBase && !inCurr)
                {
                    bool safety = b!.IsSafety;
                    if (safety) high++; else medium++;
                    findings.Add(new
                    {
                        severity = safety ? "high" : "medium",
                        code = safety ? "safety_resource_removed" : "resource_removed",
                        deviceId = b.Resource.DeviceId,
                        path = b.Resource.Path,
                        message = safety
                            ? $"现场工程删除了基线中的安全程序块 {b.Resource.Path}！"
                            : $"现场工程删除了基线资源 {b.Resource.Path}。"
                    });
                    continue;
                }
                if (!inBase && inCurr)
                {
                    bool safety = c!.IsSafety;
                    if (safety) high++; else medium++;
                    findings.Add(new
                    {
                        severity = safety ? "high" : "medium",
                        code = safety ? "safety_resource_added" : "resource_added",
                        deviceId = c.Resource.DeviceId,
                        path = c.Resource.Path,
                        message = safety
                            ? $"现场工程新增了基线外的安全程序块 {c.Resource.Path}，须经过安全认证复核。"
                            : $"现场工程新增了基线外的资源 {c.Resource.Path}。"
                    });
                    continue;
                }

                // 语义哈希一致时（例如仅 TIA 重导出导致 <DocumentInfo> 时间戳或缩进变化）不再误报漂移
                if (string.Equals(b!.SemanticSha, c!.SemanticSha, StringComparison.Ordinal)) continue;

                bool beforeSafety = b.IsSafety;
                bool afterSafety = c.IsSafety;
                int beforeFindings = findings.Count;

                if (beforeSafety || afterSafety)
                {
                    high++;
                    findings.Add(new
                    {
                        severity = "high",
                        code = "safety_resource_modified",
                        deviceId = c.Resource.DeviceId,
                        path = c.Resource.Path,
                        message = $"安全程序资源 {c.Resource.Path} 内容与受控基线不一致，严禁未经安全评审继续运行！"
                    });
                }

                var bm = ExtractSemanticMetrics(b);
                var cm = ExtractSemanticMetrics(c);

                // 按 (网络/块, 触点/条件) 集合级比对常闭/NOT 互锁删减，防止“删急停+别处加无关常闭”绕过总数对比
                var removedInterlocks = new List<string>();
                foreach (var kv in bm.NegatedInterlocks)
                {
                    cm.NegatedInterlocks.TryGetValue(kv.Key, out int afterCount);
                    if (afterCount < kv.Value)
                        removedInterlocks.Add(kv.Key);
                }
                if (removedInterlocks.Count > 0)
                {
                    high++;
                    removedInterlocks.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (var part in DetailWindows(removedInterlocks))
                        findings.Add(new
                        {
                            severity = "high",
                            code = "negated_interlock_reduced",
                            deviceId = c.Resource.DeviceId,
                            path = c.Resource.Path,
                            beforeNegatedCount = bm.TotalNegated,
                            afterNegatedCount = cm.TotalNegated,
                            detailOffset = part.offset, detailTotal = part.total,
                            removedInterlocks = removedInterlocks.Skip(part.offset).Take(part.take).ToArray(),
                            message = $"资源 {c.Resource.Path} 中删减了原有常闭/NOT 互锁条件 ({removedInterlocks.Count} 项)，疑似存在互锁或安全条件被旁路风险。"
                        });
                }

                var newAbs = cm.AbsOutputs.Except(bm.AbsOutputs, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                if (newAbs.Length > 0)
                {
                    high++;
                    foreach (var part in DetailWindows(newAbs))
                        findings.Add(new
                        {
                            severity = "high",
                            code = "new_absolute_output_or_memory",
                            deviceId = c.Resource.DeviceId,
                            path = c.Resource.Path,
                            detailOffset = part.offset, detailTotal = part.total,
                            addedAddresses = newAbs.Skip(part.offset).Take(part.take).ToArray(),
                            message = $"资源 {c.Resource.Path} 新增了基线中不存在的绝对地址写入/引用 ({newAbs.Length} 项)。"
                        });
                }

                var removedConst = bm.Constants.Except(cm.Constants, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                var addedConst = cm.Constants.Except(bm.Constants, StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                if (removedConst.Length > 0 || addedConst.Length > 0)
                {
                    medium++;
                    foreach (var part in DetailWindows(removedConst, addedConst))
                        findings.Add(new
                        {
                            severity = "medium",
                            code = "timer_or_constant_changed",
                            deviceId = c.Resource.DeviceId,
                            path = c.Resource.Path,
                            detailOffset = part.offset, detailTotal = part.total,
                            removed = removedConst.Skip(part.offset).Take(part.take).ToArray(),
                            added = addedConst.Skip(part.offset).Take(part.take).ToArray(),
                            message = $"资源 {c.Resource.Path} 的时间设定值或常量字面量发生变化，请核对节拍与保护阈值。"
                        });
                }

                if (findings.Count == beforeFindings)
                {
                    low++;
                    findings.Add(new
                    {
                        severity = "low",
                        code = "non_critical_resource_modified",
                        deviceId = c.Resource.DeviceId,
                        path = c.Resource.Path,
                        message = $"资源 {c.Resource.Path} 存在文本或非关键逻辑变更，未触发高/中风险篡改规则。"
                    });
                }
            }

            bool drifted = findings.Count > 0;
            string riskLevel = high > 0 ? "high" : medium > 0 ? "medium" : low > 0 ? "low" : "none";
            string beforeManifest = TextListDocument.Hash(string.Join("\n", baseMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Key + "=" + k.Value.SemanticSha)));
            string afterManifest = TextListDocument.Hash(string.Join("\n", currMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Key + "=" + k.Value.SemanticSha)));

            return LadV16AuditPage.Render(input.Offset, input.MaxItems, findings.Count, (take, page) => ExtensionWire.Json(new
            {
                ok = true,
                drifted,
                selectionSha256, page,
                riskLevel,
                beforeResourceCount = baseMap.Count,
                afterResourceCount = currMap.Count,
                beforeManifestSha256 = beforeManifest,
                afterManifestSha256 = afterManifest,
                riskCounts = new { high, medium, low },
                findingCount = high + medium + low,
                findingRowCount = findings.Count,
                findingsTruncated = input.Offset > 0 || findings.Count > take,
                findings = findings.Skip(input.Offset).Take(take).ToArray(),
                readOnly = true,
                nativeCompileVerified = false
            }));
        }
    }
}
