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
    /// 生产环境第二阶段只读分析工具：电气 I/O 点表三方一致性核验（io_table_audit_v16）与防篡改基线漂移比对（baseline_drift_audit_v16）。
    /// </summary>
    internal static class LadV16ProductionTools
    {
        private const long MaxBatchTotalChars = 64L * 1024 * 1024;

        private static readonly Regex PhysicalIoAddr = new Regex(
            @"^%[IQ](?:X[0-9]+\.[0-7]|[BWD][0-9]+|[0-9]+(?:\.[0-7])?)(?::P)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex TimeLiteral = new Regex(
            @"(?:T|TIME|S5T|S5TIME)#[0-9A-Za-z_\.]+",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class IoAuditInput
        {
            [JsonRequired] public string IoCsv { get; set; } = "";
            public string SessionId { get; set; } = "";
            public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public LadV16CrossReferences.Mapping[] Mappings { get; set; } = Array.Empty<LadV16CrossReferences.Mapping>();
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class DriftInput
        {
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
                    baselineResources = res,
                    currentResources = res
                }
            };
        }

        private static char DetectDelimiter(string clean)
        {
            int endOfFirstLine = clean.IndexOf('\n');
            string header = endOfFirstLine >= 0 ? clean.Substring(0, endOfFirstLine) : clean;
            int commas = 0, semis = 0, tabs = 0;
            bool inQuotes = false;
            foreach (char ch in header)
            {
                if (ch == '"') inQuotes = !inQuotes;
                else if (!inQuotes)
                {
                    if (ch == ',') commas++;
                    else if (ch == ';') semis++;
                    else if (ch == '\t') tabs++;
                }
            }
            if (semis > commas && semis >= tabs && semis > 0) return ';';
            if (tabs > commas && tabs > semis && tabs > 0) return '\t';
            return ',';
        }

        /// <summary>
        /// 严格按 RFC 4180 解析 CSV 行：支持自动探测 ,/;/\t 分隔符、仅在字段起始位置进入引号模式（保留 2" 等英寸符）、
        /// 拦截未闭合引号并保留原始 1-based 行号。
        /// </summary>
        private static List<(int lineNo, string[] cols)> ParseCsvRows(string text)
        {
            var rows = new List<(int, string[])>();
            string clean = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            char delimiter = DetectDelimiter(clean);
            var row = new List<string>();
            var cell = new StringBuilder();
            bool inQuotes = false;
            bool atFieldStart = true;
            int currentLineNo = 1;
            int rowStartLine = 1;

            for (int i = 0; i < clean.Length; i++)
            {
                char ch = clean[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < clean.Length && clean[i + 1] == '"')
                        {
                            cell.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        if (ch == '\n') currentLineNo++;
                        cell.Append(ch);
                    }
                }
                else
                {
                    if (ch == '"' && atFieldStart)
                    {
                        inQuotes = true;
                        atFieldStart = false;
                    }
                    else if (ch == delimiter)
                    {
                        row.Add(cell.ToString().Trim());
                        cell.Clear();
                        atFieldStart = true;
                    }
                    else if (ch == '\n')
                    {
                        row.Add(cell.ToString().Trim());
                        cell.Clear();
                        if (row.Any(c => c.Length > 0)) rows.Add((rowStartLine, row.ToArray()));
                        row.Clear();
                        currentLineNo++;
                        rowStartLine = currentLineNo;
                        atFieldStart = true;
                    }
                    else
                    {
                        if (!char.IsWhiteSpace(ch)) atFieldStart = false;
                        cell.Append(ch);
                    }
                }
            }
            if (inQuotes) throw new ArgumentException("ioCsv 包含未闭合的双引号字段，请检查引号转义格式。");
            row.Add(cell.ToString().Trim());
            if (row.Any(c => c.Length > 0)) rows.Add((rowStartLine, row.ToArray()));
            return rows;
        }

        private static string? ColumnRole(string header)
        {
            string h = header.Trim().TrimStart('\uFEFF').ToLowerInvariant();
            return h switch
            {
                "symbol" or "name" or "tag" or "变量名" or "符号" or "符号名" or "标签" => "symbol",
                "address" or "addr" or "io" or "地址" or "点位" or "逻辑地址" or "plc地址" => "address",
                "datatype" or "type" or "数据类型" or "类型" => "type",
                "comment" or "description" or "label" or "注释" or "描述" or "说明" => "comment",
                _ => null
            };
        }

        private static readonly Regex AddrDeInputPattern = new Regex(@"^E[XBWD]?[0-9]", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex AddrDeOutputPattern = new Regex(@"^A[XBWD]?[0-9]", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex AddrBarePrefixPattern = new Regex(@"^[IQM][XBWD]?[0-9]", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex AddrBitXPattern = new Regex(@"^%[IQM]X[0-9]+\.[0-7](?::P)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        private static string NormalizeAddress(string raw)
        {
            string s = (raw ?? "").Trim().ToUpperInvariant();
            if (s.Length == 0) return "";
            // 兼容德标图纸前缀 E(Eingang=%I) / A(Ausgang=%Q)
            if (AddrDeInputPattern.IsMatch(s)) s = "%I" + s.Substring(1);
            else if (AddrDeOutputPattern.IsMatch(s)) s = "%Q" + s.Substring(1);
            else if (!s.StartsWith("%", StringComparison.Ordinal) && AddrBarePrefixPattern.IsMatch(s)) s = "%" + s;
            // 统一 %IX0.0 / %QX0.0 / %MX0.0 与 %I0.0 / %Q0.0 / %M0.0 的等价位写法
            if (AddrBitXPattern.IsMatch(s))
                s = s.Substring(0, 2) + s.Substring(3);
            return s;
        }

        private static string StripPeripheralSuffix(string normalizedAddr)
        {
            return normalizedAddr.EndsWith(":P", StringComparison.OrdinalIgnoreCase)
                ? normalizedAddr.Substring(0, normalizedAddr.Length - 2)
                : normalizedAddr;
        }

        /// <summary>
        /// 执行电气点表 CSV ↔ PLC 变量表/程序（XML + SCL）↔ HMI 绑定三方一致性核验。
        /// </summary>
        public static JsonElement RunIoAudit(JsonElement args)
        {
            var input = ExtensionWire.Parse<IoAuditInput>(args);
            if (string.IsNullOrWhiteSpace(input.IoCsv) || input.IoCsv.Length > 2 * 1024 * 1024)
                throw new ArgumentException("ioCsv 不能为空且不能超过 2 MiB。");
            var sessionParsed = new List<LadV16CrossReferences.ParsedResource>();
            var sessionMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out sessionParsed, out sessionMappings))
                    throw new ArgumentException("找不到指定的 xref_session_v16 会话或会话已过期: " + input.SessionId);
            }
            var directResources = input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>();
            if (directResources.Length > 256)
                throw new ArgumentException("单次直接传入的 resources 不能超过 256 份（更大工程请使用 sessionId）。");
            if (sessionParsed.Count == 0 && directResources.Length == 0)
                throw new ArgumentException("io_table_audit_v16 需要提供有效 sessionId 或 1..256 份 resources。");

            var rows = ParseCsvRows(input.IoCsv);
            if (rows.Count < 2) throw new ArgumentException("ioCsv 至少需要表头和 1 行数据。");
            if (rows.Count > 4097) throw new ArgumentException("ioCsv 最多支持 4096 行点表数据。");

            bool hasReplacementChar = input.IoCsv.IndexOf('\uFFFD') >= 0;

            int symCol = -1, addrCol = -1, typeCol = -1, cmtCol = -1;
            var headerCols = rows[0].cols;
            for (int i = 0; i < headerCols.Length; i++)
            {
                switch (ColumnRole(headerCols[i]))
                {
                    case "symbol" when symCol < 0: symCol = i; break;
                    case "address" when addrCol < 0: addrCol = i; break;
                    case "type" when typeCol < 0: typeCol = i; break;
                    case "comment" when cmtCol < 0: cmtCol = i; break;
                }
            }
            if (symCol < 0 && addrCol < 0)
                throw new ArgumentException("CSV 缺少符号列或地址列（支持表头：符号/变量名/symbol/name/地址/address）。");

            var sheetBySymbol = new Dictionary<string, (int row, string address, string dataType, string comment)>(StringComparer.OrdinalIgnoreCase);
            var sheetByAddress = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var duplicateRows = new List<object>();
            var duplicateAddresses = new List<object>();

            for (int r = 1; r < rows.Count; r++)
            {
                int lineNo = rows[r].lineNo;
                var cols = rows[r].cols;
                string sym = symCol >= 0 && symCol < cols.Length ? cols[symCol].Trim().Trim('"') : "";
                string addr = addrCol >= 0 && addrCol < cols.Length ? NormalizeAddress(cols[addrCol]) : "";
                string dtype = typeCol >= 0 && typeCol < cols.Length ? cols[typeCol].Trim() : "";
                string cmt = cmtCol >= 0 && cmtCol < cols.Length ? cols[cmtCol].Trim() : "";
                if (sym.Length == 0 && addr.Length == 0) continue;
                string key = sym.Length > 0 ? sym : addr;
                if (sheetBySymbol.ContainsKey(key))
                {
                    duplicateRows.Add(new { row = lineNo, symbol = key, address = addr, reason = "点表重复定义" });
                    continue;
                }
                sheetBySymbol[key] = (lineNo, addr, dtype, cmt);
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
                        if (string.Equals(StripPeripheralSuffix(a.Addr), StripPeripheralSuffix(b.Addr), StringComparison.OrdinalIgnoreCase)) continue;
                        duplicateAddresses.Add(new
                        {
                            row = b.Row,
                            address = b.Addr,
                            symbol = b.Symbol,
                            existingSymbol = a.Symbol,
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
            var allDeclsList = new List<(string plc, string name, string address)>();
            var usedExactSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedRootSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiInputs = new List<HmiResourceInput>();
            long totalChars = 0;
            int nodeCounter = 0;

            void AddUsedSymbol(string sym)
            {
                if (string.IsNullOrWhiteSpace(sym)) return;
                usedExactSymbols.Add(sym);
                int cut = sym.IndexOfAny(new[] { '.', '[' });
                usedRootSymbols.Add(cut > 0 ? sym.Substring(0, cut) : sym);
            }

            void ConsumeParsedIo(LadV16CrossReferences.ParsedResource parsed)
            {
                allDeclsList.AddRange(parsed.Declarations);

                var typeLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var td in parsed.TagDeclarations)
                {
                    if (!string.IsNullOrWhiteSpace(td.name) && !string.IsNullOrWhiteSpace(td.dataType))
                        typeLookup[td.plc + "\n" + td.name] = td.dataType;
                }

                foreach (var d in parsed.Declarations)
                {
                    if (string.IsNullOrWhiteSpace(d.name)) continue;
                    string uniq = d.plc + "\n" + d.name;
                    if (!seenPlcDeclKeys.Add(uniq)) continue;
                    typeLookup.TryGetValue(uniq, out string? dt);
                    if (!plcDeclsBySymbol.TryGetValue(d.name, out var list))
                    {
                        list = new List<(string, string, string)>();
                        plcDeclsBySymbol[d.name] = list;
                    }
                    list.Add((d.plc, NormalizeAddress(d.address), dt ?? ""));
                }
                foreach (var row in parsed.PlcRows)
                {
                    if (!string.Equals(row.Access, "declaration", StringComparison.OrdinalIgnoreCase))
                        AddUsedSymbol(row.Symbol);
                }
                if (parsed.IsHmi && parsed.HmiInput != null) hmiInputs.Add(parsed.HmiInput);
            }

            foreach (var sp in sessionParsed) ConsumeParsedIo(sp);

            foreach (var r in directResources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("资源的 deviceId 和 path 必须为非空且合法字符串。");
                if (r.Xml == null || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("单个资源内容不能超过 4 MiB。");
                if ((totalChars += r.Xml.Length) > MaxBatchTotalChars)
                    throw new ArgumentException("单次核验资源总大小不能超过 64 MiB。");

                if (r.Xml.TrimStart().StartsWith("<", StringComparison.Ordinal))
                {
                    var parsed = LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter);
                    ConsumeParsedIo(parsed);
                }
                else
                {
                    // 纳入纯文本 .scl 源文件中的符号引用，避免误报 unusedInLogic
                    var scl = LadV16ProductionAudit.AnalyzePlainScl(r);
                    foreach (string s in scl.ReferencedGlobalSymbols) AddUsedSymbol(s);
                }
            }

            var missingInPlc = new List<object>();
            var addressMismatches = new List<object>();
            var dataTypeMismatches = new List<object>();
            var unusedInLogic = new List<object>();

            foreach (var kv in sheetBySymbol)
            {
                string sym = kv.Key;
                var entry = kv.Value;
                if (plcDeclsBySymbol.TryGetValue(sym, out var plcEntries))
                {
                    foreach (var plc in plcEntries)
                    {
                        if (entry.address.Length > 0 && plc.address.Length > 0
                            && !string.Equals(StripPeripheralSuffix(entry.address), StripPeripheralSuffix(plc.address), StringComparison.OrdinalIgnoreCase))
                        {
                            addressMismatches.Add(new
                            {
                                symbol = sym,
                                sheetAddress = entry.address,
                                plcAddress = plc.address,
                                plcId = plc.plc,
                                message = $"变量 {sym} 的电气图纸地址 ({entry.address}) 与 PLC({plc.plc}) 变量表地址 ({plc.address}) 不一致。"
                            });
                        }
                        if (entry.dataType.Length > 0 && plc.dataType.Length > 0
                            && !string.Equals(entry.dataType, plc.dataType, StringComparison.OrdinalIgnoreCase))
                        {
                            dataTypeMismatches.Add(new
                            {
                                symbol = sym,
                                sheetDataType = entry.dataType,
                                plcDataType = plc.dataType,
                                plcId = plc.plc,
                                message = $"变量 {sym} 的电气图纸数据类型 ({entry.dataType}) 与 PLC({plc.plc}) 声明类型 ({plc.dataType}) 不一致。"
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

                bool used = usedExactSymbols.Contains(sym) || usedRootSymbols.Contains(sym);
                if (!used)
                {
                    unusedInLogic.Add(new { symbol = sym, sheetAddress = entry.address, comment = entry.comment });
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
            var mapDict = new Dictionary<string, string>(sessionMappings, StringComparer.OrdinalIgnoreCase);
            foreach (var m in input.Mappings ?? Array.Empty<LadV16CrossReferences.Mapping>())
            {
                if (LadV16CrossReferences.Valid(m.HmiId) && LadV16CrossReferences.Valid(m.Connection) && LadV16CrossReferences.Valid(m.PlcId))
                    mapDict[m.HmiId + "\n" + m.Connection] = m.PlcId;
            }
            var gaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDeclsList, mapDict, gaps);
            var brokenHmiAll = hmiRows
                .Where(h => h.Status == "unmapped" || h.Status == "unresolved" || h.Status == "ambiguous")
                .ToList();

            bool consistent = duplicateRows.Count == 0
                && duplicateAddresses.Count == 0
                && missingInPlc.Count == 0
                && addressMismatches.Count == 0
                && dataTypeMismatches.Count == 0
                && undeclaredPhysicalInPlc.Count == 0
                && brokenHmiAll.Count == 0;

            return ExtensionWire.Json(new
            {
                ok = true,
                consistent,
                sheetRows = sheetBySymbol.Count,
                plcDeclaredCount = seenPlcDeclKeys.Count,
                encodingWarning = hasReplacementChar ? "检测到 UTF-8 替换字符 (\\uFFFD)，原始 CSV 可能为 GBK/ANSI 编码，请先转为 UTF-8 后复核。" : null,
                counts = new
                {
                    duplicateRows = duplicateRows.Count,
                    duplicateAddresses = duplicateAddresses.Count,
                    missingInPlcDeclarations = missingInPlc.Count,
                    addressMismatches = addressMismatches.Count,
                    dataTypeMismatches = dataTypeMismatches.Count,
                    undeclaredPhysicalInPlc = undeclaredPhysicalInPlc.Count,
                    unusedInLogic = unusedInLogic.Count,
                    brokenHmiBindings = brokenHmiAll.Count
                },
                duplicateRows = duplicateRows.Take(64).ToArray(),
                duplicateAddresses = duplicateAddresses.Take(64).ToArray(),
                missingInPlcDeclarations = missingInPlc.Take(64).ToArray(),
                addressMismatches = addressMismatches.Take(64).ToArray(),
                dataTypeMismatches = dataTypeMismatches.Take(64).ToArray(),
                undeclaredPhysicalInPlc = undeclaredPhysicalInPlc.Take(64).ToArray(),
                unusedInLogic = unusedInLogic.Take(64).ToArray(),
                brokenHmiBindings = brokenHmiAll
                    .Select(h => (object)new { h.HmiId, h.Screen, h.Control, h.Tag, h.ControllerSymbol, h.Status })
                    .Take(64)
                    .ToArray(),
                readOnly = true,
                nativeCompileVerified = false
            });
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
            if (text.TrimStart().StartsWith("<", StringComparison.Ordinal))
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
                        semSha = TextListDocument.Hash(doc.ToString(SaveOptions.DisableFormatting));
                    }
                    else
                    {
                        semSha = TextListDocument.Hash(text.Replace("\r\n", "\n").Trim());
                    }
                    return new ParsedDriftResource { Resource = r, RawSha = rawSha, SemanticSha = semSha, Document = doc, IsSafety = safety };
                }
                catch { }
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
                            foreach (var tok in unit.Descendants().Where(e => e.Name.LocalName == "Token" || e.Name.LocalName == "Component" || e.Name.LocalName == "Address"))
                            {
                                string candidate = (string?)tok.Attribute("Text") ?? (string?)tok.Attribute("Name") ?? tok.Value;
                                if (!string.IsNullOrEmpty(candidate) && candidate.IndexOf('%') >= 0)
                                {
                                    foreach (Match am in LadV16ProductionAudit.AbsoluteOutputOrMemory.Matches(candidate))
                                        metrics.AbsOutputs.Add(am.Value.ToUpperInvariant());
                                }
                            }
                            string netId = (string?)unit.Attribute("ID") ?? "?";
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
                catch { }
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

        /// <summary>
        /// 对比受控基线与现场导出资源，输出面向生产安全的防篡改漂移风险报告。
        /// </summary>
        public static JsonElement RunBaselineDrift(JsonElement args)
        {
            var input = ExtensionWire.Parse<DriftInput>(args);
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
                if (r.Xml == null || r.Xml.Length > 4 * 1024 * 1024)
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
                if (r.Xml == null || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("currentResources 中单个资源不能超过 4 MiB。");
                if ((totalChars += r.Xml.Length) > MaxBatchTotalChars)
                    throw new ArgumentException("基线漂移比对总资源大小不能超过 64 MiB。");
                string key = r.DeviceId + "\n" + r.Path;
                if (currMap.ContainsKey(key))
                    throw new ArgumentException("currentResources 包含重复路径: " + r.Path);
                currMap[key] = ParseDriftResource(r);
            }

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
                    findings.Add(new
                    {
                        severity = "high",
                        code = "negated_interlock_reduced",
                        deviceId = c.Resource.DeviceId,
                        path = c.Resource.Path,
                        beforeNegatedCount = bm.TotalNegated,
                        afterNegatedCount = cm.TotalNegated,
                        removedInterlocks = removedInterlocks.Take(32).ToArray(),
                        message = $"资源 {c.Resource.Path} 中删减了原有常闭/NOT 互锁条件 ({string.Join(", ", removedInterlocks.Take(8))})，疑似存在互锁或安全条件被旁路风险。"
                    });
                }

                var newAbs = cm.AbsOutputs.Except(bm.AbsOutputs, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
                if (newAbs.Length > 0)
                {
                    high++;
                    findings.Add(new
                    {
                        severity = "high",
                        code = "new_absolute_output_or_memory",
                        deviceId = c.Resource.DeviceId,
                        path = c.Resource.Path,
                        addedAddresses = newAbs,
                        message = $"资源 {c.Resource.Path} 新增了基线中不存在的绝对地址写入/引用 ({string.Join(", ", newAbs)})。"
                    });
                }

                var removedConst = bm.Constants.Except(cm.Constants, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
                var addedConst = cm.Constants.Except(bm.Constants, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
                if (removedConst.Length > 0 || addedConst.Length > 0)
                {
                    medium++;
                    findings.Add(new
                    {
                        severity = "medium",
                        code = "timer_or_constant_changed",
                        deviceId = c.Resource.DeviceId,
                        path = c.Resource.Path,
                        removed = removedConst,
                        added = addedConst,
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

            return ExtensionWire.Json(new
            {
                ok = true,
                drifted,
                riskLevel,
                beforeResourceCount = baseMap.Count,
                afterResourceCount = currMap.Count,
                beforeManifestSha256 = beforeManifest,
                afterManifestSha256 = afterManifest,
                riskCounts = new { high, medium, low },
                findingsTruncated = findings.Count > 64,
                findings = findings.Take(64).ToArray(),
                readOnly = true,
                nativeCompileVerified = false
            });
        }
    }
}
