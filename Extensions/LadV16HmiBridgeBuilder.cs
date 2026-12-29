using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// PLC → WinCC Comfort/Advanced HMI 变量表与离散报警自动化联动构造器（build_hmi_from_plc_v16）：
    /// 直接从 PLC 导出的 GlobalDB / PlcTagTable XML（或 xref_session_v16 会话）一键生成标准 V16 Hmi.Tag.TagTable XML
    /// 与配套离散报警映射清单，自动映射数据类型与字节长度，并严禁暴露安全（F-CPU）变量。
    /// </summary>
    internal static class LadV16HmiBridgeBuilder
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public string HmiTableName { get; set; } = "";
            [JsonRequired] public string ConnectionName { get; set; } = "";
            public string AcquisitionCycle { get; set; } = "1 s";
            public string AddressAccessMode { get; set; } = "Symbolic";
            public string Culture { get; set; } = "zh-CN";
            public string NamePrefix { get; set; } = "";
            public string SessionId { get; set; } = "";
            public string PlcId { get; set; } = "";
            public int AlarmOffset { get; set; }
            public int AlarmLimit { get; set; } = 128;
            public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public string[] FilterSymbols { get; set; } = Array.Empty<string>();
            public Dictionary<string, int[]> ArrayIndices { get; set; } = new Dictionary<string, int[]>();
            public int SkipOffset { get; set; }
            public int SkipLimit { get; set; } = 50;
            public bool IncludeAlarmsFromWordArrays { get; set; } = true;
        }

        internal sealed class HmiTagCandidate
        {
            public string HmiName { get; set; } = "";
            public string ControllerSymbol { get; set; } = "";
            public string LogicalAddress { get; set; } = "";
            public string PlcDataType { get; set; } = "Bool";
            public string HmiDataType { get; set; } = "Bool";
            public int ByteLength { get; set; } = 1;
            public string Comment { get; set; } = "";
        }

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "hmiTableName", "connectionName" },
                properties = new
                {
                    hmiTableName = new { type = "string", minLength = 1, maxLength = 128, description = "生成的 HMI 变量表名称（如 HMI_Line1_Tags）。" },
                    connectionName = new { type = "string", minLength = 1, maxLength = 128, description = "WinCC 连接名称（如 HMI_Connection_1）。" },
                    acquisitionCycle = new { type = "string", maxLength = 32, @default = "1 s", description = "采集周期（如 100 ms、500 ms、1 s、2 s）。" },
                    addressAccessMode = new { type = "string", @enum = new[] { "Symbolic", "Absolute" }, @default = "Symbolic", description = "访问模式：Symbolic（符号寻址，推荐 S7-1200/1500）或 Absolute（绝对地址）。" },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN" },
                    namePrefix = new { type = "string", maxLength = 64, description = "可选 HMI 变量名前缀（如 L1_）。" },
                    plcId = new { type = "string", minLength = 1, maxLength = 512, description = "多站会话中选择此连接对应的 PLC deviceId。省略时要求只有一台 PLC。" },
                    xmlChunkIndex = LadV16XmlChunks.IndexSchema, expectedXmlSha256 = LadV16XmlChunks.HashSchema,
                    alarmOffset = new { type = "integer", minimum = 0, @default = 0 },
                    alarmLimit = new { type = "integer", minimum = 1, maximum = 256, @default = 128, description = "离散报警建议的分页大小。使用 alarmPage.nextOffset 继续，生成的 XML 保持不变。" },
                    sessionId = new { type = "string", maxLength = 64, description = "可选：直接引用 xref_session_v16 会话 ID 提取 PLC 声明。" },
                    resources = new
                    {
                        type = "array",
                        maxItems = 128,
                        description = "PLC 导出的 GlobalDB / PlcTagTable XML 资源数组（可与 sessionId 二选一）。",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "deviceId", "path", "xml" },
                            properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } }
                        }
                    },
                    filterSymbols = new { type = "array", minItems = 1, maxItems = 512, items = new { type = "string", minLength = 1, maxLength = 256 }, description = "仅导出精确符号或其子成员（如 DB_Motor、StartBtn）。省略以选择全部，空筛选和未匹配的名称会报错。" },
                    arrayIndices = new { type = "object", description = "Explicit GlobalDB array indices by exact symbol, e.g. DB_Line.Ready. Symbolic mapping only.",
                        additionalProperties = new { type = "array", minItems = 1, maxItems = 128, items = new { type = "integer" } } },
                    skipOffset = new { type = "integer", minimum = 0, description = "Offset in each skipped list. The candidate XML stays the same." },
                    skipLimit = new { type = "integer", minimum = 1, maximum = 256, @default = 50 },
                    includeAlarmsFromWordArrays = new { type = "boolean", @default = true, description = "是否自动为 名称含 Alarm 或 Fault 的 Word 标量生成 HMI 离散量报警位映射建议清单。" }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (input.SkipOffset < 0 || input.SkipLimit < 1 || input.SkipLimit > 256)
                throw new ArgumentException("skipOffset >= 0, skipLimit = 1..256");
            if (input.AlarmOffset < 0 || input.AlarmLimit < 1 || input.AlarmLimit > 256)
                throw new ArgumentException("alarmOffset >= 0, alarmLimit = 1..256");
            if (args.TryGetProperty("plcId", out _) && (string.IsNullOrWhiteSpace(input.PlcId) || input.PlcId.Length > 512))
                throw new ArgumentException("plcId 必须为非空的 PLC deviceId。");
            if (args.TryGetProperty("filterSymbols", out _) && (input.FilterSymbols == null || input.FilterSymbols.Length == 0 ||
                input.FilterSymbols.Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 256 || k.Any(char.IsControl))))
                throw new ArgumentException("filterSymbols 包含空白、超长或无效的筛选条件。如需全部变量，请省略该字段。");
            string tableName = (input.HmiTableName ?? "").Trim();
            string connName = (input.ConnectionName ?? "").Trim();
            if (tableName.Length == 0 || tableName.Length > 128 || tableName.Any(c => char.IsControl(c) || "\\/:*?\"<>|".IndexOf(c) >= 0))
                throw new ArgumentException("hmiTableName 不合法。");
            if (connName.Length == 0 || connName.Length > 128 || connName.Any(char.IsControl))
                throw new ArgumentException("connectionName 不合法。");
            if (input.AddressAccessMode != "Symbolic" && input.AddressAccessMode != "Absolute")
                throw new ArgumentException("addressAccessMode must be Symbolic or Absolute.");
            if ((input.Resources?.Length ?? 0) > 128 || (input.FilterSymbols?.Length ?? 0) > 512 ||
                (input.NamePrefix?.Length ?? 0) > 64 || (input.AcquisitionCycle?.Length ?? 0) > 32)
                throw new ArgumentException("HMI input exceeds the advertised limits.");
            string culture = string.IsNullOrWhiteSpace(input.Culture) ? "zh-CN" : input.Culture.Trim();
            CultureInfo.GetCultureInfo(culture);

            var sessionGaps = Array.Empty<string>();
            var parsedList = new List<LadV16CrossReferences.ParsedResource>();
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out var snap, out _, out sessionGaps))
                    throw new ArgumentException("找不到指定会话或会话已过期: " + input.SessionId);
                parsedList.AddRange(snap);
            }
            int nodeCounter = 0;
            foreach (var r in input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>())
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Xml)) throw new ArgumentException("Every resource must include non-empty V16 XML.");
                parsedList.Add(LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 250_000, ref nodeCounter));
            }
            if (parsedList.Count == 0)
                throw new ArgumentException("请通过 resources 或 sessionId 提供至少 1 份 PLC GlobalDB 或 PlcTagTable XML。");

            if (input.PlcId.Length != 0)
            {
                parsedList.RemoveAll(r => !string.Equals(r.DeviceId, input.PlcId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!parsedList.Any(r => !r.IsHmi && (r.Kind == "PlcTagTable" || r.Kind == "GlobalDB")))
                    throw new ArgumentException("找不到 plcId 指定站的 PlcTagTable 或 GlobalDB，请核对 deviceId。");
            }
            if (parsedList.Where(r => !r.IsHmi && (r.Kind == "PlcTagTable" || r.Kind == "GlobalDB"))
                .Select(r => r.DeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                throw new ArgumentException("每个 HMI 连接只能映射一台 PLC，请指定 plcId 或分开提供资源。");
            var filters = input.FilterSymbols.Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var unmatched = new HashSet<string>(filters, StringComparer.OrdinalIgnoreCase);
            bool MatchesFilter(string sym)
            {
                if (filters.Length == 0) return true;
                bool match = false;
                foreach (string filter in filters)
                {
                    if (!LadV16CrossReferences.MatchesSymbol(filter, sym)) continue;
                    unmatched.Remove(filter);
                    match = true;
                }
                return match;
            }

            if (input.ArrayIndices == null || input.ArrayIndices.Count > 128 ||
                input.ArrayIndices.Any(x => x.Value == null || x.Value.Length < 1 || x.Value.Length > 128 ||
                    x.Value.Distinct().Count() != x.Value.Length) || input.ArrayIndices.Sum(x => x.Value.Length) > 2000)
                throw new ArgumentException("Invalid or duplicate array index selection.");
            var pendingArrays = new HashSet<string>(input.ArrayIndices.Keys, StringComparer.Ordinal);
            var candidates = new List<HmiTagCandidate>();
            var seenHmiNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skippedSafety = new List<string>();
            var skippedUnsupported = new List<string>();
            var hidden = new List<string>();
            var controllerSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool CanExpose(LadV16CrossReferences.ParsedResource res, string symbol)
            {
                if (string.IsNullOrWhiteSpace(symbol)) throw new ArgumentException("PLC symbol is empty: " + res.Path);
                if (!controllerSymbols.Add(symbol)) throw new ArgumentException("Duplicate PLC symbol: " + symbol);
                if (res.HmiExcluded.Contains(symbol)) { hidden.Add(symbol); return false; }
                if (symbol.Split('.').Any(k => k.Trim('"').StartsWith("F_", StringComparison.OrdinalIgnoreCase)))
                { skippedSafety.Add(symbol); return false; }
                return true;
            }

            foreach (var res in parsedList)
            {
                if (res.IsHmi) continue;
                if (res.IsSafety)
                {
                    skippedSafety.Add(res.Path);
                    continue;
                }

                if (res.Kind == "PlcTagTable")
                {
                    foreach (var td in res.TagDeclarations)
                    {
                        if (!MatchesFilter(td.name)) continue;
                        if (!CanExpose(res, td.name)) continue;
                        if (!TryMapHmiType(td.dataType, out string hmiDt, out int byteLen))
                        {
                            skippedUnsupported.Add(td.name + ":" + td.dataType);
                            continue;
                        }
                        string hmiName = MakeUniqueHmiName(input.NamePrefix + td.name, seenHmiNames);
                        candidates.Add(new HmiTagCandidate
                        {
                            HmiName = hmiName,
                            ControllerSymbol = td.name,
                            LogicalAddress = td.address,
                            PlcDataType = string.IsNullOrWhiteSpace(td.dataType) ? "Bool" : td.dataType,
                            HmiDataType = hmiDt,
                            ByteLength = byteLen
                        });
                    }
                }
                else if (res.Kind == "GlobalDB")
                {
                    foreach (var row in res.PlcRows)
                    {
                        if (!string.Equals(row.Access, "declaration", StringComparison.OrdinalIgnoreCase)) continue;
                        if (row.Symbol.IndexOf('.') < 0) continue; // 跳过 DB 根声明本身
                        if (!MatchesFilter(row.Symbol) || !CanExpose(res, row.Symbol)) continue;
                        if (input.ArrayIndices.TryGetValue(row.Symbol, out var indices))
                        {
                            if (!LadV16CrossReferences.TryArrayType(row.Detail, out int low, out int high, out string element) ||
                                indices.Any(i => i < low || i > high) ||
                                !TryMapHmiType(element, out var mapped, out int bytes) ||
                                mapped == "String" || mapped == "WString" || input.AddressAccessMode != "Symbolic")
                                throw new ArgumentException("Unsupported DB array or invalid index: " + row.Symbol);
                            pendingArrays.Remove(row.Symbol);
                            foreach (int index in indices)
                            {
                                string symbol = row.Symbol + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                                candidates.Add(new HmiTagCandidate {
                                    HmiName = MakeUniqueHmiName(input.NamePrefix + symbol.TrimEnd(']'), seenHmiNames),
                                    ControllerSymbol = FormatQuotedControllerTag(symbol), PlcDataType = element,
                                    HmiDataType = mapped, ByteLength = bytes });
                            }
                            continue;
                        }
                        if (!TryMapHmiType(row.Detail, out string hmiDt, out int byteLen))
                        {
                            skippedUnsupported.Add(row.Symbol + ":" + row.Detail);
                            continue;
                        }
                        string hmiName = MakeUniqueHmiName(input.NamePrefix + row.Symbol.Replace('.', '_').Replace('[', '_').Replace("]", ""), seenHmiNames);
                        candidates.Add(new HmiTagCandidate
                        {
                            HmiName = hmiName,
                            ControllerSymbol = FormatQuotedControllerTag(row.Symbol),
                            LogicalAddress = "",
                            PlcDataType = row.Detail,
                            HmiDataType = hmiDt,
                            ByteLength = byteLen
                        });
                    }
                }
            }

            if (unmatched.Count != 0)
                throw new ArgumentException("filterSymbols 有 " + unmatched.Count + " 项未匹配到声明，请检查符号或 plcId。" +
                    string.Join("、", unmatched.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(6)));
            if (pendingArrays.Count != 0)
                throw new ArgumentException("Selected array is absent, excluded or inaccessible: " + pendingArrays.First());
            var largest = Math.Max(skippedSafety.Count, Math.Max(skippedUnsupported.Count, hidden.Count));
            bool more = (long)input.SkipOffset + input.SkipLimit < largest;
            var skipPage = new { input.SkipOffset, input.SkipLimit, hasMore = more,
                nextOffset = more ? (int?)(input.SkipOffset + input.SkipLimit) : null };
            if (candidates.Count == 0 && largest == 0)
                throw new ArgumentException("未从提供的 PLC 资源中提取到可映射至 HMI 的非安全标量/字符串变量。");
            if (candidates.Count == 0)
                return ExtensionWire.Json(new {
                    sessionLimitationCount = sessionGaps.Length, sessionLimitations = sessionGaps.Take(32).ToArray(),
                    candidateAvailable = false, tagCount = 0, skipPage,
                    skippedSafetyCount = skippedSafety.Count,
                    skippedSafety = skippedSafety.Skip(input.SkipOffset).Take(input.SkipLimit).ToArray(),
                    skippedUnsupportedCount = skippedUnsupported.Count,
                    skippedUnsupported = skippedUnsupported.Skip(input.SkipOffset).Take(input.SkipLimit).ToArray(),
                    skippedInaccessibleCount = hidden.Count,
                    skippedInaccessible = hidden.Skip(input.SkipOffset).Take(input.SkipLimit).ToArray(),
                    nativeCompileVerified = false, nextStep = "No candidate. Review skipped declarations before import."
                });
            if (candidates.Count > 2000)
                throw new ArgumentException("Too many HMI tags. Limit the selection to 2000 symbols.");
            if (input.AddressAccessMode == "Absolute" && candidates.Any(c => string.IsNullOrWhiteSpace(c.LogicalAddress)))
                throw new ArgumentException("Absolute mapping requires a PLC address for every tag. Use Symbolic for DB fields.");

            // 构造与真实 V16 导出 Table.xml 对齐的 Hmi.Tag.TagTable SimaticML XML
            int nextId = 0;
            string NextId() => (nextId++).ToString("X", CultureInfo.InvariantCulture);

            string rootId = NextId();
            var objList = new XElement("ObjectList");
            string cycle = string.IsNullOrWhiteSpace(input.AcquisitionCycle) ? "1 s" : input.AcquisitionCycle.Trim();

            foreach (var c in candidates)
            {
                bool useAbsolute = string.Equals(input.AddressAccessMode, "Absolute", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(c.LogicalAddress);
                // WinCC V16 defaults omitted Coding to Binary, even for floating-point tags.
                bool floatingPoint = c.HmiDataType == "Real" || c.HmiDataType == "LReal";
                if (useAbsolute)
                {
                    long expectedBits = c.HmiDataType == "Bool" ? 1 : c.ByteLength * 8L;
                    if (c.ByteLength > 4 || c.HmiDataType == "WString" ||
                        !LadV16ProductionAudit.TryParseMemoryBitRange(c.LogicalAddress, out _, out long start, out long end) ||
                        end - start + 1 != expectedBits)
                        throw new ArgumentException("Unsupported or mismatched WinCC V16 absolute address for " +
                            c.ControllerSymbol + ": " + c.LogicalAddress + ". Use a verified symbolic binding.");
                }
                var attrList = new XElement("AttributeList",
                    new XElement("AddressAccessMode", useAbsolute ? "Absolute" : "Symbolic"),
                    new XElement("Coding", floatingPoint ? "IEEE754Float" : "Binary"),
                    new XElement("Length", c.ByteLength.ToString(CultureInfo.InvariantCulture)),
                    new XElement("LogicalAddress", useAbsolute ? c.LogicalAddress : ""),
                    new XElement("Name", c.HmiName));

                var linkList = new XElement("LinkList",
                    new XElement("AcquisitionCycle", new XAttribute("TargetID", "@OpenLink"), new XElement("Name", cycle)),
                    new XElement("Connection", new XAttribute("TargetID", "@OpenLink"), new XElement("Name", connName)),
                    new XElement("DataType", new XAttribute("TargetID", "@OpenLink"), new XElement("Name", c.PlcDataType.Split('[')[0].Trim())),
                    new XElement("HmiDataType", new XAttribute("TargetID", "@OpenLink"), new XElement("Name", c.HmiDataType)));
                if (!useAbsolute)
                {
                    linkList.Add(new XElement("ControllerTag", new XAttribute("TargetID", "@OpenLink"), new XElement("Name", c.ControllerSymbol)));
                }

                var tagObjList = new XElement("ObjectList",
                    BuildMl(NextId, "Comment", culture, c.Comment),
                    BuildMl(NextId, "DisplayName", culture, c.HmiName),
                    BuildMl(NextId, "TagValue", culture, ""));

                objList.Add(new XElement("Hmi.Tag.Tag",
                    new XAttribute("ID", NextId()),
                    new XAttribute("CompositionName", "Tags"),
                    attrList,
                    linkList,
                    tagObjList));
            }

            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("Document",
                    new XElement("Engineering", new XAttribute("version", "V16")),
                    new XElement("Hmi.Tag.TagTable",
                        new XAttribute("ID", rootId),
                        new XElement("AttributeList", new XElement("Name", tableName)),
                        objList)));

            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + doc.Root!.ToString(SaveOptions.None);

            // 可选生成离散报警位映射表（针对 Word 类型报警字）
            var discreteAlarms = new List<object>();
            int totalAlarms = 0;
            if (input.IncludeAlarmsFromWordArrays)
            {
                foreach (var c in candidates.Where(x => string.Equals(x.PlcDataType, "Word", StringComparison.OrdinalIgnoreCase) &&
                    (x.HmiName.IndexOf("Alarm", StringComparison.OrdinalIgnoreCase) >= 0 || x.HmiName.IndexOf("Fault", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    for (int bit = 0; bit < 16; bit++)
                    {
                        totalAlarms++;
                        if (totalAlarms <= input.AlarmOffset || discreteAlarms.Count >= input.AlarmLimit) continue;
                        discreteAlarms.Add(new
                        {
                            alarmId = totalAlarms,
                            triggerTag = c.HmiName,
                            triggerBit = bit,
                            alarmClass = "Errors",
                            text = c.HmiName + "_Bit" + bit
                        });
                    }
                }
            }

            return ExtensionWire.Json(new
            {
                format = "tia-hmi-tagtable-from-plc-v16-v1",
                engineeringVersion = "V16",
                hmiTableName = tableName,
                connectionName = connName,
                acquisitionCycle = cycle,
                sessionLimitationCount = sessionGaps.Length, sessionLimitations = sessionGaps.Take(32).ToArray(),
                candidateAvailable = true,
                tagCount = candidates.Count,
                skipPage,
                skippedSafetyCount = skippedSafety.Count,
                skippedSafety = skippedSafety.Skip(input.SkipOffset).Take(input.SkipLimit).ToArray(),
                skippedUnsupportedCount = skippedUnsupported.Count,
                skippedUnsupported = skippedUnsupported.Skip(input.SkipOffset).Take(input.SkipLimit).ToArray(),
                skippedInaccessibleCount = hidden.Count,
                skippedInaccessible = hidden.Skip(input.SkipOffset).Take(input.SkipLimit).ToArray(),
                discreteAlarmSuggestions = discreteAlarms.ToArray(),
                alarmPage = new {
                    total = totalAlarms, offset = input.AlarmOffset, limit = input.AlarmLimit,
                    hasMore = (long)input.AlarmOffset + discreteAlarms.Count < totalAlarms,
                    nextOffset = (long)input.AlarmOffset + discreteAlarms.Count < totalAlarms ? (int?)(input.AlarmOffset + discreteAlarms.Count) : null
                },
                sha256 = TextListDocument.Hash(xml),
                xml,
                nativeCompileVerified = false,
                nextStep = "请核对 WinCC 连接、采集周期和外部变量绑定，使用 hmi_preview_import 预览后在 V16 复核。"
            });
        }

        private static XElement BuildMl(Func<string> nextId, string compositionName, string culture, string text) =>
            new XElement("MultilingualText",
                new XAttribute("ID", nextId()),
                new XAttribute("CompositionName", compositionName),
                new XElement("ObjectList",
                    new XElement("MultilingualTextItem",
                        new XAttribute("ID", nextId()),
                        new XAttribute("CompositionName", "Items"),
                        new XElement("AttributeList",
                            new XElement("Culture", culture),
                            new XElement("Text", text ?? "")))));

        private static string MakeUniqueHmiName(string raw, HashSet<string> seen)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            string baseName = sb.Length > 0 ? sb.ToString() : "Tag";
            if (baseName.Length > 120) baseName = baseName.Substring(0, 120);
            if (seen.Add(baseName)) return baseName;
            for (int i = 1; i < 9999; i++)
            {
                string cand = baseName + "_" + i;
                if (seen.Add(cand)) return cand;
            }
            return baseName + "_" + Guid.NewGuid().ToString("N").Substring(0, 4);
        }

        private static string FormatQuotedControllerTag(string dotSymbol)
        {
            int dot = dotSymbol.IndexOf('.');
            if (dot <= 0) return dotSymbol;
            return "\"" + dotSymbol.Substring(0, dot) + "\"." + dotSymbol.Substring(dot + 1);
        }

        private static bool TryMapHmiType(string? plcType, out string hmiType, out int byteLength)
        {
            hmiType = "Bool";
            byteLength = 1;
            string t = (plcType ?? "").Trim();
            if (t.Length == 0) return false;
            if (t.StartsWith("Array", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "Struct", StringComparison.OrdinalIgnoreCase) || t.StartsWith("\"", StringComparison.Ordinal))
                return false;

            if (t.StartsWith("String", StringComparison.OrdinalIgnoreCase) || t.StartsWith("WString", StringComparison.OrdinalIgnoreCase))
            {
                bool wide = t.StartsWith("W", StringComparison.OrdinalIgnoreCase);
                string suffix = t.Substring(wide ? 7 : 6).Trim();
                int capacity = 254;
                if (suffix.Length > 0 && (suffix.Length < 3 || suffix[0] != '[' || suffix[suffix.Length - 1] != ']' ||
                    !int.TryParse(suffix.Substring(1, suffix.Length - 2).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out capacity) ||
                    capacity < 1 || capacity > 254)) return false;
                hmiType = "WString";
                byteLength = (capacity + 2) * (wide ? 2 : 1);
                return true;
            }

            switch (t.ToUpperInvariant())
            {
                case "BOOL": hmiType = "Bool"; byteLength = 1; return true;
                case "BYTE": case "USINT": case "CHAR": hmiType = "USInt"; byteLength = 1; return true;
                case "SINT": hmiType = "SInt"; byteLength = 1; return true;
                case "WORD": hmiType = "UInt"; byteLength = 2; return true;
                case "UINT": hmiType = "UInt"; byteLength = 2; return true;
                case "INT": hmiType = "Int"; byteLength = 2; return true;
                case "DWORD": hmiType = "UDInt"; byteLength = 4; return true;
                case "UDINT": hmiType = "UDInt"; byteLength = 4; return true;
                case "DINT": hmiType = "DInt"; byteLength = 4; return true;
                case "REAL": hmiType = "Real"; byteLength = 4; return true;
                case "LREAL": hmiType = "LReal"; byteLength = 8; return true;
                case "TIME": hmiType = "DInt"; byteLength = 4; return true;
                case "DATE": hmiType = "UInt"; byteLength = 2; return true;
                case "DTL": hmiType = "DateTime"; byteLength = 12; return true;
                case "DATE_AND_TIME": hmiType = "DateTime"; byteLength = 8; return true;
                default: return false;
            }
        }
    }
}
