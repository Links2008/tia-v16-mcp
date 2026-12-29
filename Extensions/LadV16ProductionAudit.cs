using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 生产级 TIA Portal V16 静态安全门禁与可打印交付验收报告（纯内存只读，支持离线和原生模式）。
    /// </summary>
    internal static class LadV16ProductionAudit
    {
        private const long MaxBatchTotalChars = 64L * 1024 * 1024;

        internal static readonly Regex AbsoluteOutputOrMemory = new Regex(
            @"(?<![A-Za-z0-9_])%[QMA](?:X[0-9]+\.[0-7]|[BWDL][0-9]+|[0-9]+(?:\.[0-7])?)(?::P)?(?![A-Za-z0-9_])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex MemoryAddressPattern = new Regex(
            @"^%?(?:(?<area>[IQM])|(?<de>[EA]))(?<size>[XBWDL])?(?<byte>[0-9]+)(?:\.(?<bit>[0-7]))?(?::P)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            public string SessionId { get; set; } = "";
            public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public LadV16CrossReferences.Mapping[] Mappings { get; set; } = Array.Empty<LadV16CrossReferences.Mapping>();
            public string ProjectName { get; set; } = "TIA-V16-Project";
            public string ExpectedSelectionSha256 { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 64;
            public bool IncludeHtmlReport { get; set; }
            public string ReportCulture { get; set; } = "zh-CN";
            public bool IncludeRuntimeRules { get; set; } = true;
        }

        internal sealed class PlainSclAnalysis
        {
            public bool HasProgramBody { get; set; }
            public string CoverageIssue { get; set; } = "no_scl_content";
            public List<LadV16CrossReferences.XrefRow> WriteRows { get; } = new List<LadV16CrossReferences.XrefRow>();
            public HashSet<string> ReferencedGlobalSymbols { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> AbsoluteAddresses { get; } = new List<string>();
            public List<string> NegatedExpressions { get; } = new List<string>();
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
                    expectedSelectionSha256 = LadV16AuditPage.HashSchema,
                    offset = new { type = "integer", minimum = 0, description = "保持输入不变，按 page.nextOffset 分页查看阻断、警告及覆盖缺口。总数与判定始终基于全部输入。" },
                    maxItems = new { type = "integer", minimum = 1, maximum = 64, @default = 64 },
                    sessionId = new { type = "string", maxLength = 64, description = "可选：引用已建立的 xref_session_v16 会话 ID，零重复解析地对整仓千块级工程执行一次性全量安全与运行期审计（可与 resources 二选一或合并）。" },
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
                    reportCulture = new { type = "string", maxLength = 32, @default = "zh-CN", description = "报告显示语言（zh-CN 或 en）。" },
                    includeRuntimeRules = new { type = "boolean", @default = true, description = "是否启用 12 项 S7-1200/1500 运行期扫描周期性能与防停机审计规则（默认 true）。" }
                }
            };
        }

        internal static bool IsWriteAccess(string? access)
        {
            return string.Equals(access, "write", StringComparison.OrdinalIgnoreCase)
                || string.Equals(access, "readWrite", StringComparison.OrdinalIgnoreCase)
                || string.Equals(access, "read_write", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 零回溯解析位片后缀（.%X0/.%B0/.%W0/.%D0），避免长符号上的正则回溯。
        /// </summary>
        internal static bool TryParseSliceRange(string symbol, out string baseSymbol, out int startBit, out int endBit)
        {
            baseSymbol = symbol;
            startBit = 0;
            endBit = int.MaxValue;
            if (string.IsNullOrEmpty(symbol)) return false;
            int marker = symbol.LastIndexOf(".%", StringComparison.Ordinal);
            if (marker <= 0 || marker + 3 >= symbol.Length) return false;
            char kind = char.ToUpperInvariant(symbol[marker + 2]);
            int width = kind == 'X' ? 1 : kind == 'B' ? 8 : kind == 'W' ? 16 : kind == 'D' ? 32 : 0;
            if (width == 0) return false;
            string idxText = symbol.Substring(marker + 3);
            if (idxText.Length == 0 || idxText.Length > 9) return false;
            for (int i = 0; i < idxText.Length; i++)
                if (idxText[i] < '0' || idxText[i] > '9') return false;
            if (!int.TryParse(idxText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int idx) || idx < 0)
                return false;
            baseSymbol = symbol.Substring(0, marker);
            long lo = (long)idx * width;
            long hi = lo + width - 1;
            if (lo > int.MaxValue) lo = int.MaxValue;
            if (hi > int.MaxValue) hi = int.MaxValue;
            startBit = (int)lo;
            endBit = (int)hi;
            return true;
        }

        /// <summary>
        /// 将西门子绝对地址（%I/%Q/%M 及其 X/B/W/D 位宽与德标 E/A 前缀）解析为精确的连续位区间 [startBit, endBit]，
        /// 用于检出 %MW10 覆盖 %M10.0..%M11.7、%MD8 覆盖 %MW10 等跨位宽内存踩踏。
        /// </summary>
        internal static bool TryParseMemoryBitRange(string? rawAddress, out char area, out long startBit, out long endBit)
        {
            area = '\0';
            startBit = 0;
            endBit = -1;
            if (string.IsNullOrWhiteSpace(rawAddress)) return false;
            var m = MemoryAddressPattern.Match(rawAddress!.Trim());
            if (!m.Success) return false;
            if (m.Groups["area"].Success) area = char.ToUpperInvariant(m.Groups["area"].Value[0]);
            else
            {
                char de = char.ToUpperInvariant(m.Groups["de"].Value[0]);
                area = de == 'E' ? 'I' : 'Q';
            }
            if (!long.TryParse(m.Groups["byte"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long byteIndex) || byteIndex < 0 || byteIndex > (long.MaxValue - 63) / 8)
                return false;
            char size = m.Groups["size"].Success ? char.ToUpperInvariant(m.Groups["size"].Value[0]) : '\0';
            bool hasBit = m.Groups["bit"].Success;
            if (hasBit)
            {
                if (size != '\0' && size != 'X') return false;
                int bitOffset = m.Groups["bit"].Value[0] - '0';
                startBit = byteIndex * 8L + bitOffset;
                endBit = startBit;
                return true;
            }
            long width = size == 'B' ? 8L : size == 'W' ? 16L : size == 'D' ? 32L : size == 'L' ? 64L : 0L;
            if (width == 0L) return false;
            startBit = byteIndex * 8L;
            endBit = startBit + width - 1L;
            return true;
        }

        /// <summary>
        /// 零回溯 O(N) 手写 SCL 词法扫描器，替代在 4 MiB SCL 上可能触发 500ms RegexMatchTimeoutException 的全量正则匹配。
        /// </summary>
        private static List<string> TokenizeScl(string code)
        {
            var tokens = new List<string>(Math.Min(code.Length / 4 + 16, 262144));
            int n = code.Length;
            int i = 0;
            while (i < n)
            {
                char c = code[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '"')
                {
                    int start = i++;
                    while (i < n && code[i] != '"' && code[i] != '\r' && code[i] != '\n') i++;
                    if (i < n && code[i] == '"') { i++; tokens.Add(code.Substring(start, i - start)); }
                    continue;
                }
                if (c == ':' && i + 1 < n && code[i + 1] == '=') { tokens.Add(":="); i += 2; continue; }
                if (c == '=' && i + 1 < n && code[i + 1] == '>') { tokens.Add("=>"); i += 2; continue; }
                if (c == '(' || c == ')' || c == '[' || c == ']' || c == '.' || c == ',' || c == ';' || c == ':')
                {
                    tokens.Add(c.ToString());
                    i++;
                    continue;
                }
                if (c == '#')
                {
                    int start = i++;
                    if (i < n && (char.IsLetter(code[i]) || code[i] == '_'))
                    {
                        while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '_')) i++;
                        tokens.Add(code.Substring(start, i - start));
                    }
                    continue;
                }
                if (c == '%')
                {
                    int start = i++;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '.')) i++;
                    // The colon in "%M0.1:=TRUE" belongs to the assignment. Only :P is a peripheral suffix.
                    if (i + 1 < n && code[i] == ':' && (code[i + 1] == 'P' || code[i + 1] == 'p')) i += 2;
                    if (i > start + 1) tokens.Add(code.Substring(start, i - start));
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int start = i++;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '_')) i++;
                    tokens.Add(code.Substring(start, i - start));
                    continue;
                }
                i++;
            }
            return tokens;
        }

        // Validated device IDs cannot contain a newline. Identically named blocks on different PLCs
        // may have different interfaces and instance DB bindings.
        private static string SignatureKey(string deviceId, string name) => deviceId + "\n" + name;

        private static Dictionary<string, HashSet<string>> CollectBlockInOutSignatures(
            List<LadV16CrossReferences.Resource> sources,
            List<LadV16CrossReferences.ParsedResource> parsed,
            out Dictionary<string, string> instanceDbToFb)
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            instanceDbToFb = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void AddInOut(string deviceId, string block, string parameter)
            {
                if (string.IsNullOrWhiteSpace(block) || string.IsNullOrWhiteSpace(parameter)) return;
                string key = SignatureKey(deviceId, block);
                if (!map.TryGetValue(key, out var set))
                    map[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(parameter);
            }

            foreach (var block in parsed)
            {
                if (string.IsNullOrEmpty(block.BlockName)) continue;
                if (block.Kind == "InstanceDB" && !string.IsNullOrEmpty(block.InstanceOfName))
                    instanceDbToFb[SignatureKey(block.DeviceId, block.BlockName)] = SignatureKey(block.DeviceId, block.InstanceOfName);
                foreach (var member in block.InterfaceMembers)
                    if (string.Equals(member.Section, "InOut", StringComparison.OrdinalIgnoreCase))
                        AddInOut(block.DeviceId, block.BlockName, member.Name);
            }

            foreach (var r in sources)
            {
                if (r.Xml.IndexOf("VAR_IN_OUT", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    string stripped = SafetyGuard.StripSourceCommentsAndStrings(r.Xml);
                    var toks = TokenizeScl(stripped);
                    string curBlock = "";
                    bool inInOut = false;
                    for (int idx = 0; idx < toks.Count; idx++)
                    {
                        string t = toks[idx];
                        if ((string.Equals(t, "FUNCTION_BLOCK", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(t, "FUNCTION", StringComparison.OrdinalIgnoreCase)) && idx + 1 < toks.Count)
                        {
                            curBlock = toks[idx + 1].Trim('"');
                            inInOut = false;
                        }
                        else if (string.Equals(t, "VAR_IN_OUT", StringComparison.OrdinalIgnoreCase)) inInOut = true;
                        else if (string.Equals(t, "END_VAR", StringComparison.OrdinalIgnoreCase)) inInOut = false;
                        else if (inInOut && t == ":" && idx > 0 && curBlock.Length > 0)
                        {
                            string pName = toks[idx - 1].Trim('"');
                            if (pName.Length > 0 && IsIdentifier(pName) && !SclKeywords.Contains(pName))
                                AddInOut(r.DeviceId, curBlock, pName);
                        }
                    }
                }
            }
            return map;
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 64)
                throw new ArgumentException("offset 必须为非负整数，maxItems 范围为 1..64。");
            var sessionGaps = Array.Empty<string>();
            var sessionParsed = new List<LadV16CrossReferences.ParsedResource>();
            var sessionMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool hasSession = !string.IsNullOrWhiteSpace(input.SessionId);
            if (hasSession)
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out sessionParsed, out sessionMappings, out sessionGaps))
                    throw new ArgumentException("找不到指定的 xref_session_v16 会话或会话已过期: " + input.SessionId);
            }

            var directResources = input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>();
            if (directResources.Length > 256)
                throw new ArgumentException("单次直接传入的 resources 不能超过 256 份（更大工程请先通过 xref_session_v16 分批入库后传 sessionId）。");
            if (sessionParsed.Count == 0 && directResources.Length == 0)
                throw new ArgumentException("production_safety_audit_v16 需要提供有效 sessionId 或 1..256 份 resources。");
            sessionParsed = sessionParsed.OrderBy(r => r.DeviceId, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
            directResources = directResources.OrderBy(r => r?.DeviceId, StringComparer.Ordinal)
                .ThenBy(r => r?.Path, StringComparer.Ordinal).ThenBy(r => r?.Xml, StringComparer.Ordinal).ToArray();

            var blockers = new List<object>();
            var warnings = new List<object>();
            var allPlcRows = new List<LadV16CrossReferences.XrefRow>();
            var allDecls = new List<(string plc, string name, string address, string dataType)>();
            var hmiInputs = new List<HmiResourceInput>();
            var allParsedXml = new List<LadV16CrossReferences.ParsedResource>();
            var plainSclResources = new List<LadV16CrossReferences.Resource>();
            var safetyResources = new List<string>();
            var absoluteAddressHits = new List<object>();
            var untitledNetworks = new List<object>();
            var graphDeadSteps = new List<object>();

            void ConsumeParsedXml(LadV16CrossReferences.ParsedResource parsed)
            {
                allParsedXml.Add(parsed);
                allPlcRows.AddRange(parsed.PlcRows);
                allDecls.AddRange(parsed.Declarations);
                if (parsed.IsHmi && parsed.HmiInput != null) hmiInputs.Add(parsed.HmiInput);

                if (parsed.IsSafety)
                {
                    safetyResources.Add(parsed.Path);
                    warnings.Add(new
                    {
                        code = "safety_block_present",
                        severity = "warning",
                        deviceId = parsed.DeviceId,
                        path = parsed.Path,
                        message = $"资源 {parsed.Path} 包含 F-CPU 安全程序或 S7_Failsafe 标记；SafetyGuard 已强制锁定为只读，严禁通过 MCP 自动修改。"
                    });
                }

                foreach (string addr in parsed.AbsoluteAddresses)
                {
                    var hit = new
                    {
                        code = "direct_absolute_address",
                        severity = "warning",
                        deviceId = parsed.DeviceId,
                        path = parsed.Path,
                        address = addr,
                        message = $"资源 {parsed.Path} 逻辑代码直接使用了未符号化的绝对地址 {addr}，生产交付建议改为 PLC 变量表符号引用。"
                    };
                    absoluteAddressHits.Add(hit);
                    warnings.Add(hit);
                }

                foreach (string netId in parsed.UntitledNetworkIds)
                {
                    var item = new
                    {
                        code = "untitled_network",
                        severity = "warning",
                        deviceId = parsed.DeviceId,
                        path = parsed.Path,
                        networkId = netId,
                        message = $"资源 {parsed.Path} 中的非空网络 ID={netId} 缺少标题说明，建议生产交付前补充。"
                    };
                    untitledNetworks.Add(item);
                    warnings.Add(item);
                }

                foreach (string deadStep in parsed.GraphDeadSteps)
                {
                    var item = new
                    {
                        code = "graph_dead_step",
                        severity = "warning",
                        deviceId = parsed.DeviceId,
                        path = parsed.Path,
                        step = deadStep,
                        message = $"S7-GRAPH 顺控块 {parsed.Path} 中的步 {deadStep} 缺少后续出边转换，疑似死步或流程卡滞隐患。"
                    };
                    graphDeadSteps.Add(item);
                    warnings.Add(item);
                }
            }

            var resourceIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sp in sessionParsed)
            {
                resourceIds.Add(sp.DeviceId + "\n" + sp.Path);
                ConsumeParsedXml(sp);
            }

            long totalChars = 0;
            int nodeCounter = 0;
            foreach (var r in directResources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path))
                    throw new ArgumentException("资源的 deviceId 和 path 必须为非空且合法字符串。");
                if (!resourceIds.Add(r.DeviceId + "\n" + r.Path))
                    throw new ArgumentException("重复的资源路径 " + r.DeviceId + "/" + r.Path + "。请更新会话中的资源或仅传入一次。");
                if (r.Xml == null || r.Xml.Length > 4 * 1024 * 1024)
                    throw new ArgumentException("单个资源内容不能超过 4 MiB。");
                if ((totalChars += r.Xml.Length) > MaxBatchTotalChars)
                    throw new ArgumentException("单次审查资源总大小不能超过 64 MiB。");

                bool isXml = r.Xml.TrimStart('\uFEFF').TrimStart().StartsWith("<", StringComparison.Ordinal);
                if (isXml)
                {
                    // 单次 DOM 解析同时完成交叉引用、安全标记、无标题网络和逻辑区绝对地址提取
                    var parsed = LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter);
                    ConsumeParsedXml(parsed);
                }
                else
                {
                    plainSclResources.Add(r);
                    if (SafetyGuard.IsSafetySource(r.Xml, out _))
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
                }
            }

            // Parse each XML only once, then resolve calls after all direct and session inputs are known.
            var sourceGaps = new List<string>();
            var stations = new HashSet<string>(allParsedXml.Where(p => !p.IsHmi).Select(p => p.DeviceId), StringComparer.OrdinalIgnoreCase);
            var programDevices = new HashSet<string>(allParsedXml.Where(p => p.HasProgramBody).Select(p => p.DeviceId), StringComparer.OrdinalIgnoreCase);
            var blockInOutParams = CollectBlockInOutSignatures(plainSclResources, allParsedXml, out var instanceDbToFb);
            foreach (var r in plainSclResources)
            {
                var scl = AnalyzePlainScl(r, blockInOutParams, instanceDbToFb);
                stations.Add(r.DeviceId);
                if (scl.HasProgramBody && scl.CoverageIssue.Length == 0) programDevices.Add(r.DeviceId);
                if (scl.CoverageIssue.Length > 0) sourceGaps.Add(r.DeviceId + "/" + r.Path + ":" + scl.CoverageIssue);
                allPlcRows.AddRange(scl.WriteRows);
                foreach (string addr in scl.AbsoluteAddresses)
                {
                    var hit = new
                    {
                        code = "direct_absolute_address",
                        severity = "warning",
                        deviceId = r.DeviceId,
                        path = r.Path,
                        address = addr,
                        message = $"资源 {r.Path} 逻辑代码直接使用了未符号化的绝对地址 {addr}，生产交付建议改为 PLC 变量表符号引用。"
                    };
                    absoluteAddressHits.Add(hit);
                    warnings.Add(hit);
                }
            }

            // 1. 多写冲突（含跨块/跨网络多写、同 LAD/FBD 网络双线圈多写、以及裸绝对地址多写；合法 SCoil/RCoil 配对除外）
            var writeRows = allPlcRows
                .Where(row => !string.IsNullOrEmpty(row.Symbol)
                    && !string.Equals(row.Scope, "LocalVariable", StringComparison.OrdinalIgnoreCase)
                    && IsWriteAccess(row.Access))
                .ToList();

            int multiWriterCount = 0;
            int orphanSetCoilCount = 0;
            foreach (var group in writeRows.GroupBy(r => r.PlcId + "\n" + r.Symbol, StringComparer.OrdinalIgnoreCase))
            {
                var rows = group.ToList();
                var sites = rows
                    .Select(r => $"{r.Block}#{r.Network}({r.Path})")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                bool hasSetCoil = rows.Any(r => r.Detail.StartsWith("SCoil.", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Detail, "GraphAction.S", StringComparison.OrdinalIgnoreCase));
                bool hasResetCoil = rows.Any(r => r.Detail.StartsWith("RCoil.", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Detail, "GraphAction.R", StringComparison.OrdinalIgnoreCase));
                bool allLatchCoils = rows.All(r =>
                    r.Detail.StartsWith("SCoil.", StringComparison.OrdinalIgnoreCase)
                    || r.Detail.StartsWith("RCoil.", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Detail, "GraphAction.S", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Detail, "GraphAction.R", StringComparison.OrdinalIgnoreCase));

                if (hasSetCoil && !hasResetCoil && allLatchCoils)
                {
                    orphanSetCoilCount++;
                    var first = rows[0];
                    warnings.Add(new
                    {
                        code = "orphan_set_coil",
                        severity = "warning",
                        plcId = first.PlcId,
                        symbol = first.Symbol,
                        sites,
                        message = $"符号 {first.Symbol} 仅存在 SCoil 置位而未检出对应 RCoil 复位，请确认复位逻辑是否完备。"
                    });
                }

                // 检出同一 LAD/FBD 网络内的双线圈覆盖（例如同网络两条并联支路同时驱动同一输出线圈）
                bool hasSameNetworkDoubleCoil = rows
                    .Where(r => string.Equals(r.Language, "LAD", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(r.Language, "FBD", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(r => $"{r.Block}#{r.Network}({r.Path})", StringComparer.OrdinalIgnoreCase)
                    .Any(g => g.Count() > 1);

                // 纯 SCoil/RCoil 成对置位复位为标准工业锁存模式，不误报多写红线阻断
                if ((sites.Length > 1 || hasSameNetworkDoubleCoil) && !(allLatchCoils && hasSetCoil && hasResetCoil))
                {
                    multiWriterCount++;
                    var first = rows[0];
                    string[] detailSites = hasSameNetworkDoubleCoil && sites.Length == 1
                        ? new[] { $"{sites[0]} [同网络双线圈 ×{rows.Count}]" }
                        : sites;
                    blockers.Add(new
                    {
                        code = "multi_writer_conflict",
                        severity = "blocker",
                        plcId = first.PlcId,
                        symbol = first.Symbol,
                        sites = detailSites,
                        message = hasSameNetworkDoubleCoil && sites.Length == 1
                            ? $"符号 {first.Symbol} 在同一网络 {sites[0]} 内被 {rows.Count} 个写指令/双线圈重复驱动，存在即时覆盖风险。"
                            : $"符号 {first.Symbol} 在 {sites.Length} 处不同块/网络被并发写入，存在多写覆盖与抢占风险。"
                    });
                }
            }

            // 1.5 跨位宽绝对内存地址重叠（%MW10 与 %M10.0、%MD8 与 %MW10 等）检测（涵盖变量表声明与逻辑直接绝对地址写）
            int memoryOverlapCount = 0;
            var memEntries = new List<(string PlcId, char Area, long StartBit, long EndBit, string Label, string Address, string Source)>();
            var seenMemEntry = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in allDecls)
            {
                if (TryParseMemoryBitRange(d.address, out char area, out long sBit, out long eBit))
                {
                    string key = d.plc + "\n" + d.name + "\n" + area + ":" + sBit + "-" + eBit;
                    if (seenMemEntry.Add(key))
                        memEntries.Add((d.plc, area, sBit, eBit, d.name, d.address.ToUpperInvariant(), "TagTable"));
                }
            }
            foreach (var w in writeRows)
            {
                if (w.Symbol.StartsWith("%", StringComparison.Ordinal) &&
                    TryParseMemoryBitRange(w.Symbol, out char area, out long sBit, out long eBit))
                {
                    string label = w.Symbol.ToUpperInvariant();
                    string key = w.PlcId + "\n" + label + "\n" + area + ":" + sBit + "-" + eBit;
                    if (seenMemEntry.Add(key))
                        memEntries.Add((w.PlcId, area, sBit, eBit, label, label, $"{w.Block}#{w.Network}"));
                }
            }
            var seenMemOverlapPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var areaGrp in memEntries.GroupBy(m => m.PlcId + "\n" + m.Area, StringComparer.OrdinalIgnoreCase))
            {
                var ordered = areaGrp.OrderBy(m => m.StartBit).ThenBy(m => m.EndBit).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var a = ordered[i];
                    for (int j = i + 1; j < ordered.Count; j++)
                    {
                        var b = ordered[j];
                        if (b.StartBit > a.EndBit) break;
                        if (string.Equals(a.Label, b.Label, StringComparison.OrdinalIgnoreCase)) continue;
                        string pairKey = a.PlcId + "\n" + (string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase) <= 0
                            ? a.Label + "|" + b.Label : b.Label + "|" + a.Label);
                        if (seenMemOverlapPairs.Add(pairKey))
                        {
                            memoryOverlapCount++;
                            blockers.Add(new
                            {
                                code = "memory_address_overlap",
                                severity = "blocker",
                                plcId = a.PlcId,
                                area = a.Area.ToString(),
                                symbol = a.Label,
                                address = a.Address,
                                conflictSymbol = b.Label,
                                conflictAddress = b.Address,
                                message = $"绝对内存地址位区间重叠：{a.Label}({a.Address}, {a.Source}) 与 {b.Label}({b.Address}, {b.Source}) 共享同一物理内存区域，存在跨位宽相互踩踏风险。"
                            });
                        }
                    }
                }
            }

            // 2. 位片跨粒度重叠覆盖（整字 vs 位片、.%X0 vs .%B0 vs .%W0 vs .%D0）与父子结构体写重叠
            int sliceOverlapCount = 0;
            var seenOverlaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var distinctWrites = writeRows
                .GroupBy(r => r.PlcId + "\n" + r.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            var byPlcBase = new Dictionary<string, List<(LadV16CrossReferences.XrefRow row, bool isSlice, int startBit, int endBit)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in distinctWrites)
            {
                bool isSlice = TryParseSliceRange(row.Symbol, out string baseSym, out int lo, out int hi);
                string key = row.PlcId + "\n" + baseSym;
                if (!byPlcBase.TryGetValue(key, out var list))
                {
                    list = new List<(LadV16CrossReferences.XrefRow, bool, int, int)>();
                    byPlcBase[key] = list;
                }
                list.Add((row, isSlice, lo, hi));
            }

            foreach (var kv in byPlcBase)
            {
                var list = kv.Value;
                if (list.Count < 2) continue;
                for (int i = 0; i < list.Count; i++)
                {
                    for (int j = i + 1; j < list.Count; j++)
                    {
                        var a = list[i];
                        var b = list[j];
                        if (!a.isSlice && !b.isSlice) continue;
                        if (a.startBit <= b.endBit && b.startBit <= a.endBit)
                        {
                            string pairKey = a.row.PlcId + "\n" + (string.Compare(a.row.Symbol, b.row.Symbol, StringComparison.OrdinalIgnoreCase) <= 0
                                ? a.row.Symbol + "|" + b.row.Symbol
                                : b.row.Symbol + "|" + a.row.Symbol);
                            if (seenOverlaps.Add(pairKey))
                            {
                                sliceOverlapCount++;
                                var sliceRow = a.isSlice ? a.row : b.row;
                                var otherRow = a.isSlice ? b.row : a.row;
                                blockers.Add(new
                                {
                                    code = "slice_word_write_overlap",
                                    severity = "blocker",
                                    plcId = sliceRow.PlcId,
                                    symbol = sliceRow.Symbol,
                                    baseSymbol = otherRow.Symbol,
                                    path = sliceRow.Path,
                                    message = $"位片写入 {sliceRow.Symbol} 与 {otherRow.Symbol} 存在位区间重叠，存在高低字节或状态位相互覆盖风险。"
                                });
                            }
                        }
                    }
                }
            }

            // 父子结构体写重叠（如 DB1.Motor 与 DB1.Motor.Run）
            var byPlcPlainWrites = distinctWrites
                .Where(r => !TryParseSliceRange(r.Symbol, out _, out _, out _))
                .GroupBy(r => r.PlcId, StringComparer.OrdinalIgnoreCase);
            foreach (var plcGroup in byPlcPlainWrites)
            {
                var syms = plcGroup.ToList();
                var symSet = new HashSet<string>(syms.Select(s => s.Symbol), StringComparer.OrdinalIgnoreCase);
                foreach (var child in syms)
                {
                    int dot = child.Symbol.LastIndexOf('.');
                    while (dot > 0)
                    {
                        string ancestor = child.Symbol.Substring(0, dot);
                        if (symSet.Contains(ancestor))
                        {
                            string pairKey = child.PlcId + "\nstruct:" + ancestor + "|" + child.Symbol;
                            if (seenOverlaps.Add(pairKey))
                            {
                                sliceOverlapCount++;
                                blockers.Add(new
                                {
                                    code = "struct_member_write_overlap",
                                    severity = "blocker",
                                    plcId = child.PlcId,
                                    symbol = child.Symbol,
                                    baseSymbol = ancestor,
                                    path = child.Path,
                                    message = $"结构体整体写入 {ancestor} 与成员写入 {child.Symbol} 共存，存在覆盖风险。"
                                });
                            }
                            break;
                        }
                        dot = ancestor.LastIndexOf('.');
                    }
                }
            }

            // 3. HMI 绑定一致性与断链检查（合并会话映射与显式 mappings）
            var mapDict = LadV16CrossReferences.MergeMappings(input.Mappings, sessionMappings);
            var gaps = new HashSet<string>(sessionGaps, StringComparer.OrdinalIgnoreCase);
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
                    message = hmi.Screen.Length == 0 ? $"HMI 变量表 {hmi.Path} 的 {hmi.Tag} 绑定状态异常（{hmi.Status}），请核对 PLC 符号与连接映射。"
                        : $"HMI 画面 {hmi.Screen} 控件 {hmi.Control} 绑定变量 {hmi.Tag} 状态异常（{hmi.Status}），请核对 PLC 符号与连接映射。"
                });
            }

            // 4. 12 项 S7-1200/1500 运行期扫描周期性能与防停机审计规则
            var runtimeSummary = input.IncludeRuntimeRules
                ? LadV16RuntimeAuditRules.Evaluate(allParsedXml, plainSclResources, allPlcRows, blockers, warnings)
                : new LadV16RuntimeAuditRules.RuntimeSummary();

            int totalResourceCount = sessionParsed.Count + directResources.Length;
            foreach (var parsed in allParsedXml) gaps.UnionWith(parsed.Limitations);
            gaps.UnionWith(sourceGaps);
            var uncheckedDevices = stations.Where(p => !programDevices.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToArray();
            if (programDevices.Count == 0) gaps.Add("program:not_provided");
            foreach (string device in uncheckedDevices) gaps.Add(device + ":program_not_provided");
            if (gaps.Count > 0)
                warnings.Add(new { code = "incomplete_evidence", severity = "warning",
                    message = $"有 {gaps.Count} 项资源未覆盖或引用未解析。请核对 limitations，再判断检查范围。" });
            bool passed = blockers.Count == 0 && gaps.Count == 0;
            string riskLevel = blockers.Count > 0 ? "high" : warnings.Count > 0 ? "medium" : "low";
            var limitations = gaps.OrderBy(g => g, StringComparer.Ordinal).ToArray();
            string selectionSha256 = LadV16AuditPage.Pin(args, new {
                input.ProjectName, input.IncludeRuntimeRules, input.ReportCulture
            }, sessionParsed, directResources, mapDict, limitations);
            int largest = Math.Max(Math.Max(blockers.Count, warnings.Count), Math.Max(limitations.Length, uncheckedDevices.Length));
            return LadV16AuditPage.Render(input.Offset, input.MaxItems, largest, (take, page) => ExtensionWire.Json(new
            {
                ok = true,
                page, selectionSha256,
                projectName = input.ProjectName,
                sessionId = hasSession ? input.SessionId : null,
                passed,
                verdict = blockers.Count > 0 ? "differences" : gaps.Count > 0 ? "incomplete" : "no_blocker_in_supplied_evidence",
                coverage = new { program = programDevices.Count == 0 ? "not_provided" : uncheckedDevices.Length != 0 ? "partial" : "supplied",
                    uncheckedDeviceCount = uncheckedDevices.Length, uncheckedDevices = uncheckedDevices.Skip(input.Offset).Take(take).ToArray() },
                limitationCount = gaps.Count,
                limitations = limitations.Skip(input.Offset).Take(take).ToArray(),
                riskLevel,
                resourceCount = totalResourceCount,
                blockerCount = blockers.Count,
                warningCount = warnings.Count,
                blockersTruncated = blockers.Count > take || input.Offset > 0 && blockers.Count > 0,
                warningsTruncated = warnings.Count > take || input.Offset > 0 && warnings.Count > 0,
                checks = new
                {
                    multiWriterConflicts = multiWriterCount,
                    memoryAddressOverlaps = memoryOverlapCount,
                    sliceWriteOverlaps = sliceOverlapCount,
                    brokenHmiBindings = brokenHmiCount,
                    safetyBlocksDetected = safetyResources.Count,
                    directAbsoluteAddresses = absoluteAddressHits.Count,
                    untitledNetworks = untitledNetworks.Count,
                    orphanSetCoils = orphanSetCoilCount,
                    graphDeadSteps = graphDeadSteps.Count,
                    runtimeFindingsTotal = runtimeSummary.TotalFindings,
                    runtime = new
                    {
                        tempReadBeforeWrite = runtimeSummary.TempReadBeforeWrite,
                        edgeBitInTemp = runtimeSummary.EdgeBitInTemp,
                        conditionalTimerOrEdge = runtimeSummary.ConditionalTimerOrEdge,
                        timerQMultipleReads = runtimeSummary.TimerQMultipleReads,
                        unboundedLoops = runtimeSummary.UnboundedLoops,
                        caseMissingElse = runtimeSummary.CaseMissingElse,
                        missingErrorHandlingObs = runtimeSummary.MissingErrorHandlingObs,
                        nonOptimizedBlocks = runtimeSummary.NonOptimizedBlocks,
                        largeValueParams = runtimeSummary.LargeValueParams,
                        hotPathExpensiveOps = runtimeSummary.HotPathExpensiveOps,
                        retainOrReserveRisks = runtimeSummary.RetainOrReserveRisks,
                        crossBlockIdbWrites = runtimeSummary.CrossBlockIdbWrites,
                        realExactEqualities = runtimeSummary.RealExactEqualities,
                        excessiveSingleTimerDbs = runtimeSummary.ExcessiveSingleTimerDbs,
                        unreachableBlocks = runtimeSummary.UnreachableBlocks
                    }
                },
                blockers = blockers.Skip(input.Offset).Take(take).ToArray(),
                warnings = warnings.Skip(input.Offset).Take(take).ToArray(),
                htmlReport = input.IncludeHtmlReport
                    ? RenderHtmlReport(input.ProjectName, input.ReportCulture, totalResourceCount, riskLevel, blockers, warnings, limitations, input.Offset, take)
                    : null,
                readOnly = true,
                nativeCompileVerified = false,
                note = "静态安全门禁仅核对导出 XML/SCL 的冲突、安全边界、HMI 绑定与交付规范，不能替代博途编译与现场安全验收。"
            }));
        }

        private static readonly HashSet<string> SclKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FUNCTION", "FUNCTION_BLOCK", "ORGANIZATION_BLOCK", "DATA_BLOCK", "TYPE",
            "END_FUNCTION", "END_FUNCTION_BLOCK", "END_ORGANIZATION_BLOCK", "END_DATA_BLOCK", "END_TYPE",
            "VAR", "VAR_INPUT", "VAR_OUTPUT", "VAR_IN_OUT", "VAR_TEMP", "VAR_CONSTANT", "VAR_STATIC", "END_VAR",
            "BEGIN", "STRUCT", "END_STRUCT", "IF", "THEN", "ELSE", "ELSIF", "END_IF",
            "CASE", "OF", "END_CASE", "FOR", "TO", "BY", "DO", "END_FOR", "WHILE", "END_WHILE",
            "REPEAT", "UNTIL", "END_REPEAT", "RETURN", "EXIT", "CONTINUE", "GOTO", "REGION", "END_REGION",
            "AND", "OR", "XOR", "NOT", "MOD", "DIV", "TRUE", "FALSE", "NULL", "ARRAY", "STRING", "WSTRING",
            "BOOL", "BYTE", "WORD", "DWORD", "LWORD", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT",
            "REAL", "LREAL", "TIME", "LTIME", "DATE", "TOD", "DT", "DTL", "CHAR", "WCHAR", "VOID", "VARIANT", "ANY",
            "VERSION", "TITLE", "AUTHOR", "FAMILY", "NAME", "RETAIN", "NON_RETAIN", "AT"
        };

        /// <summary>
        /// 词法级分析纯文本 .scl 源文件：安全跳过注释/字符串与 VAR* 声明区、排除函数调用命名形参，
        /// 准确识别块归属、顶层赋值左值（含数组/位片）、输出引脚（=>）、绝对地址与 NOT 互锁条件。
        /// </summary>
        internal static PlainSclAnalysis AnalyzePlainScl(
            LadV16CrossReferences.Resource r,
            Dictionary<string, HashSet<string>>? blockInOutParams = null,
            Dictionary<string, string>? instanceDbToFb = null)
        {
            var result = new PlainSclAnalysis();
            if (string.IsNullOrEmpty(r.Xml)) return result;

            string stripped = SafetyGuard.StripSourceCommentsAndStrings(r.Xml);
            var tokens = TokenizeScl(stripped).ToArray();
            bool inDataDefinition = false, sawDataDefinition = false, bodyStatement = false;
            bool insideRoutine = false, missingBody = false;
            bool statementCandidate = false;
            void EndBody(bool unterminated)
            {
                if (statementCandidate || (insideRoutine && (unterminated || !bodyStatement))) missingBody = true;
                insideRoutine = bodyStatement = statementCandidate = false;
            }

            string currentBlock = r.Path;
            bool inVarSection = false;
            bool inCodeBody = false;
            bool sawAnyBlockHeader = false;
            int parenDepth = 0;
            var callStack = new Stack<string>();
            var recordedWrites = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 从 idx 向前收集完整赋值目标表达式（支持 "DB1".Arr[0].Field.%X0）
            string CollectLhs(int assignIndex)
            {
                int i = assignIndex - 1;
                if (i < 0) return "";
                int bracketDepth = 0;
                int start = i;
                while (i >= 0)
                {
                    string t = tokens[i];
                    if (t == "]") { bracketDepth++; i--; continue; }
                    if (t == "[") { if (bracketDepth == 0) break; bracketDepth--; start = i; i--; continue; }
                    if (bracketDepth > 0) { i--; continue; }
                    if (t == "." || t.StartsWith("\"", StringComparison.Ordinal) || t.StartsWith("#", StringComparison.Ordinal)
                        || t.StartsWith("%", StringComparison.Ordinal) || IsIdentifier(t))
                    {
                        if (IsIdentifier(t) && SclKeywords.Contains(t)) break;
                        start = i;
                        i--;
                        continue;
                    }
                    break;
                }
                if (start > assignIndex - 1) return "";
                // 若前面紧跟 ':' 说明是类型声明（如 x : Bool := FALSE），排除
                if (start > 0 && tokens[start - 1] == ":") return "";

                var sb = new StringBuilder();
                for (int k = start; k < assignIndex; k++)
                {
                    string t = tokens[k];
                    if (t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"') sb.Append(t.Substring(1, t.Length - 2));
                    else sb.Append(t);
                }
                return sb.ToString().Trim();
            }

            // 从 idx 向后收集完整目标符号（用于 => 输出参数绑定、InOut 实参或 NOT 后的操作数）
            string CollectForwardSymbol(int startIndex, out int nextIndex)
            {
                var sb = new StringBuilder();
                int i = startIndex;
                int bracketDepth = 0;
                while (i < tokens.Length)
                {
                    string t = tokens[i];
                    if (t == "[") { bracketDepth++; sb.Append(t); i++; continue; }
                    if (t == "]") { if (bracketDepth == 0) break; bracketDepth--; sb.Append(t); i++; continue; }
                    if (bracketDepth > 0) { sb.Append(t); i++; continue; }
                    if (t == "." || t.StartsWith("\"", StringComparison.Ordinal) || t.StartsWith("#", StringComparison.Ordinal)
                        || t.StartsWith("%", StringComparison.Ordinal) || (IsIdentifier(t) && !SclKeywords.Contains(t)))
                    {
                        if (t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"') sb.Append(t.Substring(1, t.Length - 2));
                        else sb.Append(t);
                        i++;
                        continue;
                    }
                    break;
                }
                nextIndex = i;
                return sb.ToString().Trim();
            }

            void RecordWrite(string target)
            {
                if (string.IsNullOrEmpty(target) || target.StartsWith("#", StringComparison.Ordinal)) return;
                bool isAbsOutputOrMem = AbsoluteOutputOrMemory.IsMatch(target);
                if (target.StartsWith("%", StringComparison.Ordinal) && !isAbsOutputOrMem) return;
                string normalized = isAbsOutputOrMem ? LadV16Io.NormalizeAddress(target) : target;
                string dedupKey = currentBlock + "\n" + normalized;
                if (recordedWrites.Add(dedupKey))
                {
                    result.WriteRows.Add(new LadV16CrossReferences.XrefRow
                    {
                        PlcId = r.DeviceId,
                        Path = r.Path,
                        Block = currentBlock,
                        Network = "SCL",
                        Language = "SCL",
                        Scope = "GlobalVariable",
                        Symbol = normalized,
                        Access = "write"
                    });
                }
                if (!isAbsOutputOrMem) result.ReferencedGlobalSymbols.Add(normalized);
            }

            bool IsKnownInOutParam(string callee, string formalParam)
            {
                if (string.IsNullOrEmpty(callee) || string.IsNullOrEmpty(formalParam) || blockInOutParams == null) return false;
                string key = SignatureKey(r.DeviceId, callee);
                if (blockInOutParams.TryGetValue(key, out var set) && set.Contains(formalParam)) return true;
                if (instanceDbToFb != null && instanceDbToFb.TryGetValue(key, out string? fbName)
                    && blockInOutParams.TryGetValue(fbName, out var fbSet) && fbSet.Contains(formalParam))
                    return true;
                return false;
            }

            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i];

                // Initial values in data definitions are not program writes or an executable body.
                if (!insideRoutine && (string.Equals(t, "DATA_BLOCK", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t, "TYPE", StringComparison.OrdinalIgnoreCase)))
                {
                    inDataDefinition = true;
                    continue;
                }
                if (inDataDefinition)
                {
                    if (string.Equals(t, "END_DATA_BLOCK", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(t, "END_TYPE", StringComparison.OrdinalIgnoreCase))
                    {
                        inDataDefinition = false;
                        sawDataDefinition = true;
                    }
                    continue;
                }

                if (string.Equals(t, "FUNCTION", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "FUNCTION_BLOCK", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "ORGANIZATION_BLOCK", StringComparison.OrdinalIgnoreCase))
                {
                    EndBody(true);
                    insideRoutine = true;
                    sawAnyBlockHeader = true;
                    inVarSection = false;
                    inCodeBody = false;
                    parenDepth = 0;
                    callStack.Clear();
                    if (i + 1 < tokens.Length)
                    {
                        string bName = tokens[i + 1].Trim('"');
                        if (bName.Length > 0) currentBlock = bName;
                    }
                    continue;
                }
                if (string.Equals(t, "END_FUNCTION", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "END_FUNCTION_BLOCK", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t, "END_ORGANIZATION_BLOCK", StringComparison.OrdinalIgnoreCase))
                {
                    EndBody(false);
                    inVarSection = false;
                    inCodeBody = false;
                    parenDepth = 0;
                    callStack.Clear();
                    continue;
                }
                if (t.StartsWith("VAR", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(t, "VAR", StringComparison.OrdinalIgnoreCase)
                        || t.StartsWith("VAR_", StringComparison.OrdinalIgnoreCase)))
                {
                    inVarSection = true;
                    continue;
                }
                if (string.Equals(t, "END_VAR", StringComparison.OrdinalIgnoreCase))
                {
                    inVarSection = false;
                    continue;
                }
                if (string.Equals(t, "BEGIN", StringComparison.OrdinalIgnoreCase))
                {
                    inVarSection = false;
                    inCodeBody = true;
                    parenDepth = 0;
                    callStack.Clear();
                    continue;
                }

                bool activeCode = inCodeBody || (!sawAnyBlockHeader && !inVarSection);
                if (!activeCode || inVarSection) continue;
                if (t == ";" && parenDepth == 0)
                {
                    if (statementCandidate) result.HasProgramBody = bodyStatement = true;
                    statementCandidate = false;
                    continue;
                }
                if (string.Equals(t, "RETURN", StringComparison.OrdinalIgnoreCase)) statementCandidate = true;

                if (t == "(")
                {
                    string callee = "";
                    if (i > 0)
                    {
                        string prev = tokens[i - 1].Trim('"').TrimStart('#');
                        if (prev.Length > 0 && !SclKeywords.Contains(prev) && prev != "(" && prev != "," && prev != ":=" && prev != "=>")
                            callee = prev;
                    }
                    if (IsIdentifier(callee) && !SclKeywords.Contains(callee)) statementCandidate = true;
                    callStack.Push(callee);
                    parenDepth++;
                    continue;
                }
                if (t == ")")
                {
                    if (parenDepth > 0) parenDepth--;
                    if (callStack.Count > 0) callStack.Pop();
                    continue;
                }

                if (t.StartsWith("%", StringComparison.Ordinal) && AbsoluteOutputOrMemory.IsMatch(t))
                {
                    result.AbsoluteAddresses.Add(LadV16Io.NormalizeAddress(t));
                    continue;
                }

                if (t == ":=")
                {
                    if (parenDepth == 0)
                    {
                        string lhs = CollectLhs(i);
                        if (lhs.Length != 0) statementCandidate = true;
                        RecordWrite(lhs);
                    }
                    else if (i > 0 && callStack.Count > 0)
                    {
                        string callee = callStack.Peek();
                        string formalParam = tokens[i - 1].Trim('"');
                        if (IsKnownInOutParam(callee, formalParam))
                        {
                            string actualSym = CollectForwardSymbol(i + 1, out _);
                            RecordWrite(actualSym);
                        }
                    }
                    continue;
                }

                if (t == "=>")
                {
                    string outSym = CollectForwardSymbol(i + 1, out _);
                    RecordWrite(outSym);
                    continue;
                }

                if (string.Equals(t, "NOT", StringComparison.OrdinalIgnoreCase))
                {
                    int probe = i + 1;
                    while (probe < tokens.Length && tokens[probe] == "(") probe++;
                    string negSym = CollectForwardSymbol(probe, out _);
                    if (!string.IsNullOrEmpty(negSym))
                        result.NegatedExpressions.Add(currentBlock + ":NOT:" + negSym);
                    continue;
                }

                // 收集被引用的全局符号（引号标识符或顶级符号名），供 io_table_audit_v16 核验 SCL 使用点
                if (t.Length >= 3 && t[0] == '"' && t[t.Length - 1] == '"')
                {
                    string sym = CollectForwardSymbol(i, out int next);
                    if (!string.IsNullOrEmpty(sym)) result.ReferencedGlobalSymbols.Add(sym);
                    if (next > i + 1) i = next - 1;
                }
            }

            EndBody(true);
            if (tokens.Length != 0)
                result.CoverageIssue = inDataDefinition || missingBody ? "incomplete_scl_body" :
                    result.HasProgramBody || sawDataDefinition ? "" : "no_recognized_scl_logic";
            return result;
        }

        private static bool IsIdentifier(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;
            char first = token[0];
            return char.IsLetter(first) || first == '_';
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
            List<object> warnings, string[] limitations, int offset, int limit)
        {
            int gapCount = limitations.Length;
            bool zh = string.IsNullOrWhiteSpace(culture) || culture.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var rows = new StringBuilder();
            void AppendRows(IEnumerable<object> items, int totalCount, string level, string css)
            {
                foreach (var obj in items.Skip(offset).Take(limit))
                {
                    var el = ExtensionWire.Json(obj);
                    string code = el.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    string msg = el.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    string location = string.Join(" / ", new[] { "deviceId", "plcId", "hmiId", "path" }
                        .Where(k => el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                        .Select(k => el.GetProperty(k).GetString()).Where(v => !string.IsNullOrEmpty(v)).Distinct());
                    rows.Append("<tr><td><span class=\"tag ").Append(css).Append("\">").Append(EscapeHtml(level))
                        .Append("</span></td><td><code>").Append(EscapeHtml(code))
                        .Append("</code></td><td>");
                    if (location.Length != 0) rows.Append("<b>").Append(EscapeHtml(location)).Append("</b><br/>");
                    rows.Append(EscapeHtml(msg)).Append("</td></tr>");
                }
                if (totalCount > 0 && (totalCount > limit || offset > 0))
                {
                    int shown = Math.Min(limit, Math.Max(0, totalCount - offset));
                    string note = zh
                        ? $"本页展示 {shown} 条{level}，共 {totalCount} 条。分页起点 offset={offset}，请核对所有分页。"
                        : $"Showing {shown} of {totalCount} {level} items at offset {offset}. Review all pages.";
                    rows.Append("<tr><td><span class=\"tag ").Append(css).Append("\">").Append(EscapeHtml(level))
                        .Append("</span></td><td><code>truncated</code></td><td>").Append(EscapeHtml(note)).Append("</td></tr>");
                }
            }
            AppendRows(blockers, blockers.Count, zh ? "阻断" : "Blocker", "err");
            AppendRows(warnings, warnings.Count, zh ? "警告" : "Warning", "warn");
            AppendRows(limitations.Select(message => (object)new { code = "coverage_gap", message }),
                gapCount, zh ? "未覆盖" : "Coverage gap", "warn");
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
            return "<!DOCTYPE html><html lang=\"" + (zh ? "zh-CN" : "en") + "\"><head><meta charset=\"utf-8\"/>"
                + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline';\"/>"
                + "<title>" + title + " - " + safeProject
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
                + (gapCount == 0 ? "" : "<p class=\"tag warn\">" + (zh ? $"资料不完整，存在 {gapCount} 项覆盖缺口。请核对 limitations。"
                    : $"Incomplete evidence. Review {gapCount} limitations.") + "</p>")
                + "<p>" + (zh ? "仅检查已提供的静态资料。结果不代表原生编译、运行测试或现场验收通过。"
                    : "Static review of supplied evidence only. Compilation, runtime and site acceptance remain separate.") + "</p>"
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
