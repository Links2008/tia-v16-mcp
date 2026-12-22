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
        private static readonly Regex PhysicalIoAddr = new Regex(
            @"^%[IQ][XBWD]?[0-9]+(?:\.[0-7])?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex AbsoluteOutputWrite = new Regex(
            @"(?<![A-Za-z0-9_])%[QM][BWD]?[0-9]+(?:\.[0-7])?(?![A-Za-z0-9_])",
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
            [JsonRequired] public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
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
                required = new[] { "ioCsv", "resources" },
                properties = new
                {
                    ioCsv = new { type = "string", minLength = 1, maxLength = 2097152, description = "电气图纸导出的标准 CSV 点表（支持中英文表头：符号/变量名、地址、数据类型、注释）。" },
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

        /// <summary>
        /// 解析简单 RFC 4180 CSV 行，兼容引号字段与 UTF-8 BOM。
        /// </summary>
        private static List<string[]> ParseCsvRows(string text)
        {
            var rows = new List<string[]>();
            var clean = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            var row = new List<string>();
            var cell = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < clean.Length; i++)
            {
                char ch = clean[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < clean.Length && clean[i + 1] == '"') { cell.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else cell.Append(ch);
                }
                else
                {
                    if (ch == '"') inQuotes = true;
                    else if (ch == ',') { row.Add(cell.ToString().Trim()); cell.Clear(); }
                    else if (ch == '\n')
                    {
                        row.Add(cell.ToString().Trim()); cell.Clear();
                        if (row.Any(c => c.Length > 0)) rows.Add(row.ToArray());
                        row.Clear();
                    }
                    else cell.Append(ch);
                }
            }
            row.Add(cell.ToString().Trim());
            if (row.Any(c => c.Length > 0)) rows.Add(row.ToArray());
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

        private static string NormalizeAddress(string raw)
        {
            string s = (raw ?? "").Trim().ToUpperInvariant();
            if (s.Length > 0 && !s.StartsWith("%", StringComparison.Ordinal) && Regex.IsMatch(s, @"^[IQM][XBWD]?[0-9]"))
                return "%" + s;
            return s;
        }

        /// <summary>
        /// 执行电气点表 CSV ↔ PLC 变量表/程序 ↔ HMI 绑定三方一致性核验。
        /// </summary>
        public static JsonElement RunIoAudit(JsonElement args)
        {
            var input = ExtensionWire.Parse<IoAuditInput>(args);
            if (string.IsNullOrWhiteSpace(input.IoCsv) || input.IoCsv.Length > 2 * 1024 * 1024)
                throw new ArgumentException("ioCsv 不能为空且不能超过 2 MiB。");
            if (input.Resources == null || input.Resources.Length == 0 || input.Resources.Length > 256)
                throw new ArgumentException("resources 须包含 1..256 份导出资源。");

            var rows = ParseCsvRows(input.IoCsv);
            if (rows.Count < 2) throw new ArgumentException("ioCsv 至少需要表头和 1 行数据。");
            if (rows.Count > 4097) throw new ArgumentException("ioCsv 最多支持 4096 行点表数据。");

            int symCol = -1, addrCol = -1, typeCol = -1, cmtCol = -1;
            for (int i = 0; i < rows[0].Length; i++)
            {
                switch (ColumnRole(rows[0][i]))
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

            for (int r = 1; r < rows.Count; r++)
            {
                var cols = rows[r];
                string sym = symCol >= 0 && symCol < cols.Length ? cols[symCol].Trim().Trim('"') : "";
                string addr = addrCol >= 0 && addrCol < cols.Length ? NormalizeAddress(cols[addrCol]) : "";
                string dtype = typeCol >= 0 && typeCol < cols.Length ? cols[typeCol].Trim() : "";
                string cmt = cmtCol >= 0 && cmtCol < cols.Length ? cols[cmtCol].Trim() : "";
                if (sym.Length == 0 && addr.Length == 0) continue;
                string key = sym.Length > 0 ? sym : addr;
                if (sheetBySymbol.ContainsKey(key))
                {
                    duplicateRows.Add(new { row = r + 1, symbol = key, address = addr, reason = "点表重复定义" });
                    continue;
                }
                sheetBySymbol[key] = (r + 1, addr, dtype, cmt);
                if (addr.Length > 0 && !sheetByAddress.ContainsKey(addr)) sheetByAddress[addr] = key;
            }

            var plcDecls = new Dictionary<string, (string plc, string address)>(StringComparer.OrdinalIgnoreCase);
            var allDeclsList = new List<(string plc, string name, string address)>();
            var usedSymbols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiInputs = new List<HmiResourceInput>();
            int nodeCounter = 0;

            foreach (var r in input.Resources)
            {
                if (!r.Xml.TrimStart().StartsWith("<", StringComparison.Ordinal)) continue;
                var parsed = LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter);
                allDeclsList.AddRange(parsed.Declarations);
                foreach (var d in parsed.Declarations)
                {
                    if (!string.IsNullOrWhiteSpace(d.name) && !plcDecls.ContainsKey(d.name))
                        plcDecls[d.name] = (d.plc, NormalizeAddress(d.address));
                }
                foreach (var row in parsed.PlcRows)
                {
                    if (!string.IsNullOrWhiteSpace(row.Symbol)) usedSymbols.Add(row.Symbol);
                }
                if (parsed.IsHmi && parsed.HmiInput != null) hmiInputs.Add(parsed.HmiInput);
            }

            var missingInPlc = new List<object>();
            var addressMismatches = new List<object>();
            var unusedInLogic = new List<object>();

            foreach (var kv in sheetBySymbol)
            {
                string sym = kv.Key;
                var entry = kv.Value;
                if (plcDecls.TryGetValue(sym, out var plc))
                {
                    if (entry.address.Length > 0 && plc.address.Length > 0 && !string.Equals(entry.address, plc.address, StringComparison.OrdinalIgnoreCase))
                    {
                        addressMismatches.Add(new
                        {
                            symbol = sym,
                            sheetAddress = entry.address,
                            plcAddress = plc.address,
                            plcId = plc.plc,
                            message = $"变量 {sym} 的电气图纸地址 ({entry.address}) 与 PLC 变量表地址 ({plc.address}) 不一致。"
                        });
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

                bool used = usedSymbols.Any(u => string.Equals(u, sym, StringComparison.OrdinalIgnoreCase)
                    || u.StartsWith(sym + ".", StringComparison.OrdinalIgnoreCase));
                if (!used)
                {
                    unusedInLogic.Add(new { symbol = sym, sheetAddress = entry.address, comment = entry.comment });
                }
            }

            // 找出 PLC 变量表声明了物理 %I/%Q 地址但点表里漏登的条目
            var undeclaredPhysicalInPlc = new List<object>();
            foreach (var kv in plcDecls)
            {
                string sym = kv.Key;
                string addr = kv.Value.address;
                if (addr.Length > 0 && PhysicalIoAddr.IsMatch(addr)
                    && !sheetBySymbol.ContainsKey(sym)
                    && !sheetByAddress.ContainsKey(addr))
                {
                    undeclaredPhysicalInPlc.Add(new
                    {
                        plcId = kv.Value.plc,
                        symbol = sym,
                        plcAddress = addr,
                        message = $"PLC 变量表包含物理 I/O {sym} ({addr})，但电气点表未登记。"
                    });
                }
            }

            // 核对 HMI 画面绑定状态
            var mapDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in input.Mappings ?? Array.Empty<LadV16CrossReferences.Mapping>())
            {
                if (LadV16CrossReferences.Valid(m.HmiId) && LadV16CrossReferences.Valid(m.Connection) && LadV16CrossReferences.Valid(m.PlcId))
                    mapDict[m.HmiId + "\n" + m.Connection] = m.PlcId;
            }
            var gaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDeclsList, mapDict, gaps);
            var brokenHmi = hmiRows
                .Where(h => h.Status == "unmapped" || h.Status == "unresolved" || h.Status == "ambiguous")
                .Select(h => (object)new { h.HmiId, h.Screen, h.Control, h.Tag, h.ControllerSymbol, h.Status })
                .Take(64)
                .ToArray();

            bool consistent = duplicateRows.Count == 0
                && missingInPlc.Count == 0
                && addressMismatches.Count == 0
                && undeclaredPhysicalInPlc.Count == 0
                && brokenHmi.Length == 0;

            return ExtensionWire.Json(new
            {
                ok = true,
                consistent,
                sheetRows = sheetBySymbol.Count,
                plcDeclaredCount = plcDecls.Count,
                counts = new
                {
                    duplicateRows = duplicateRows.Count,
                    missingInPlcDeclarations = missingInPlc.Count,
                    addressMismatches = addressMismatches.Count,
                    undeclaredPhysicalInPlc = undeclaredPhysicalInPlc.Count,
                    unusedInLogic = unusedInLogic.Count,
                    brokenHmiBindings = brokenHmi.Length
                },
                duplicateRows = duplicateRows.Take(64).ToArray(),
                missingInPlcDeclarations = missingInPlc.Take(64).ToArray(),
                addressMismatches = addressMismatches.Take(64).ToArray(),
                undeclaredPhysicalInPlc = undeclaredPhysicalInPlc.Take(64).ToArray(),
                unusedInLogic = unusedInLogic.Take(64).ToArray(),
                brokenHmiBindings = brokenHmi,
                readOnly = true,
                nativeCompileVerified = false
            });
        }

        private static bool IsSafetyContent(string text)
        {
            return text.IndexOf("S7_Failsafe", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("<ProgrammingLanguage>F_", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("F_LAD", StringComparison.Ordinal) >= 0
                || text.IndexOf("F_FBD", StringComparison.Ordinal) >= 0
                || text.IndexOf("F_DB", StringComparison.Ordinal) >= 0
                || text.IndexOf("F_STL", StringComparison.Ordinal) >= 0;
        }

        private static (int negatedContacts, HashSet<string> constants, HashSet<string> absOutputs) ExtractSemanticMetrics(string text)
        {
            int negated = 0;
            var constants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var absOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in AbsoluteOutputWrite.Matches(text).Cast<Match>().Take(64))
                absOutputs.Add(m.Value.ToUpperInvariant());
            foreach (Match m in TimeLiteral.Matches(text).Cast<Match>().Take(128))
                constants.Add(m.Value.ToUpperInvariant());

            if (text.TrimStart().StartsWith("<", StringComparison.Ordinal))
            {
                try
                {
                    var doc = TransferFiles.Xml(text);
                    negated = doc.Descendants().Count(e => e.Name.LocalName == "Negated"
                        && string.Equals((string?)e.Attribute("Name"), "operand", StringComparison.OrdinalIgnoreCase));
                    foreach (var c in doc.Descendants().Where(e => e.Name.LocalName == "ConstantValue").Take(256))
                    {
                        string v = c.Value.Trim();
                        if (v.Length > 0 && v.Length <= 64) constants.Add(v);
                    }
                }
                catch { }
            }
            return (negated, constants, absOutputs);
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

            var baseMap = new Dictionary<string, (LadV16CrossReferences.Resource res, string sha)>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in input.BaselineResources)
            {
                if (!LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("baselineResources 包含非法 deviceId 或 path。");
                string key = r.DeviceId + "\n" + r.Path;
                if (baseMap.ContainsKey(key))
                    throw new ArgumentException("baselineResources 包含重复路径: " + r.Path);
                baseMap[key] = (r, TextListDocument.Hash(r.Xml ?? ""));
            }

            var currMap = new Dictionary<string, (LadV16CrossReferences.Resource res, string sha)>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in input.CurrentResources)
            {
                if (!LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("currentResources 包含非法 deviceId 或 path。");
                string key = r.DeviceId + "\n" + r.Path;
                if (currMap.ContainsKey(key))
                    throw new ArgumentException("currentResources 包含重复路径: " + r.Path);
                currMap[key] = (r, TextListDocument.Hash(r.Xml ?? ""));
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
                    bool safety = IsSafetyContent(b.res.Xml);
                    if (safety) high++; else medium++;
                    findings.Add(new
                    {
                        severity = safety ? "high" : "medium",
                        code = safety ? "safety_resource_removed" : "resource_removed",
                        deviceId = b.res.DeviceId,
                        path = b.res.Path,
                        message = safety
                            ? $"现场工程删除了基线中的安全程序块 {b.res.Path}！"
                            : $"现场工程删除了基线资源 {b.res.Path}。"
                    });
                    continue;
                }
                if (!inBase && inCurr)
                {
                    bool safety = IsSafetyContent(c.res.Xml);
                    if (safety) high++; else medium++;
                    findings.Add(new
                    {
                        severity = safety ? "high" : "medium",
                        code = safety ? "safety_resource_added" : "resource_added",
                        deviceId = c.res.DeviceId,
                        path = c.res.Path,
                        message = safety
                            ? $"现场工程新增了基线外的安全程序块 {c.res.Path}，须经过安全认证复核。"
                            : $"现场工程新增了基线外的资源 {c.res.Path}。"
                    });
                    continue;
                }

                if (string.Equals(b.sha, c.sha, StringComparison.Ordinal)) continue;

                bool beforeSafety = IsSafetyContent(b.res.Xml);
                bool afterSafety = IsSafetyContent(c.res.Xml);
                int beforeFindings = findings.Count;

                if (beforeSafety || afterSafety)
                {
                    high++;
                    findings.Add(new
                    {
                        severity = "high",
                        code = "safety_resource_modified",
                        deviceId = c.res.DeviceId,
                        path = c.res.Path,
                        message = $"安全程序资源 {c.res.Path} 内容与受控基线不一致，严禁未经安全评审继续运行！"
                    });
                }

                var bm = ExtractSemanticMetrics(b.res.Xml);
                var cm = ExtractSemanticMetrics(c.res.Xml);

                if (cm.negatedContacts < bm.negatedContacts)
                {
                    high++;
                    findings.Add(new
                    {
                        severity = "high",
                        code = "negated_interlock_reduced",
                        deviceId = c.res.DeviceId,
                        path = c.res.Path,
                        beforeNegatedCount = bm.negatedContacts,
                        afterNegatedCount = cm.negatedContacts,
                        message = $"资源 {c.res.Path} 中常闭取反触点数量由 {bm.negatedContacts} 减少至 {cm.negatedContacts}，疑似存在互锁或安全条件被旁路风险。"
                    });
                }

                var newAbs = cm.absOutputs.Except(bm.absOutputs, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
                if (newAbs.Length > 0)
                {
                    high++;
                    findings.Add(new
                    {
                        severity = "high",
                        code = "new_absolute_output_or_memory",
                        deviceId = c.res.DeviceId,
                        path = c.res.Path,
                        addedAddresses = newAbs,
                        message = $"资源 {c.res.Path} 新增了基线中不存在的绝对地址写入/引用 ({string.Join(", ", newAbs)})。"
                    });
                }

                var removedConst = bm.constants.Except(cm.constants, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
                var addedConst = cm.constants.Except(bm.constants, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
                if (removedConst.Length > 0 || addedConst.Length > 0)
                {
                    medium++;
                    findings.Add(new
                    {
                        severity = "medium",
                        code = "timer_or_constant_changed",
                        deviceId = c.res.DeviceId,
                        path = c.res.Path,
                        removed = removedConst,
                        added = addedConst,
                        message = $"资源 {c.res.Path} 的时间设定值或常量字面量发生变化，请核对节拍与保护阈值。"
                    });
                }

                if (findings.Count == beforeFindings)
                {
                    low++;
                    findings.Add(new
                    {
                        severity = "low",
                        code = "non_critical_resource_modified",
                        deviceId = c.res.DeviceId,
                        path = c.res.Path,
                        message = $"资源 {c.res.Path} 存在文本或非关键逻辑变更，未触发高/中风险篡改规则。"
                    });
                }
            }

            bool drifted = findings.Count > 0;
            string riskLevel = high > 0 ? "high" : medium > 0 ? "medium" : low > 0 ? "low" : "none";
            string beforeManifest = TextListDocument.Hash(string.Join("\n", baseMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Key + "=" + k.Value.sha)));
            string afterManifest = TextListDocument.Hash(string.Join("\n", currMap.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Select(k => k.Key + "=" + k.Value.sha)));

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
                findings = findings.Take(64).ToArray(),
                readOnly = true,
                nativeCompileVerified = false
            });
        }
    }
}
