using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// S7-1200 / S7-1500 运行期扫描周期性能与防停机静态审计规则引擎（12 项规则）：
    /// 覆盖 Temp 未初始化先读、边沿位误放 Temp、条件分支内调用定时器/边沿、单扫描多次读 TON.Q、
    /// 无界 WHILE/REPEAT、CASE 缺 ELSE、缺容错中断 OB82/86/121/122、非优化块访问、大参数按值传参、
    /// 热路径 OB1/OB3x 昂贵操作、大数组 RETAIN/缺 MemoryReserve、跨块直写 IDB、浮点数精确相等、
    /// 单实例定时器 DB 泛滥与不可达死块检测。
    /// </summary>
    internal static class LadV16RuntimeAuditRules
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        private static readonly Regex ArrayBoundsPattern = new Regex(
            @"Array\s*\[\s*(-?\d+)\s*\.\.\s*(-?\d+)\s*\]",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex TimerOrEdgeTypePattern = new Regex(
            @"(?:^|""|\b)(?:TON|TOF|TP|TONR|IEC_TIMER|TON_TIME|TOF_TIME|TP_TIME|TONR_TIME|R_TRIG|F_TRIG)(?:""|\b|$)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex SingleTimerDbTypePattern = new Regex(
            @"^(?:TON|TOF|TP|TONR|IEC_TIMER|TON_TIME|TOF_TIME|TP_TIME|TONR_TIME)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex PeripheralSuffixPattern = new Regex(
            @":P(?![A-Za-z0-9_])",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex StringOpPattern = new Regex(
            @"\b(?:CONCAT|INSERT|DELETE|REPLACE|CONCAT_WSTRING)\s*\(",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex NonOptimizedAttrPattern = new Regex(
            @"S7_Optimized_Access\s*:=\s*'FALSE'",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex PlainDeclBlockPattern = new Regex(
            @"(?:^|\n)\s*(?<kind>FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK)\s+(?:""(?<q>[^""\r\n]+)""|(?<u>[\p{L}_][\p{L}\p{Nd}_]*))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        internal sealed class RuntimeSummary
        {
            public int TempReadBeforeWrite { get; set; }
            public int EdgeBitInTemp { get; set; }
            public int ConditionalTimerOrEdge { get; set; }
            public int TimerQMultipleReads { get; set; }
            public int UnboundedLoops { get; set; }
            public int CaseMissingElse { get; set; }
            public int MissingErrorHandlingObs { get; set; }
            public int NonOptimizedBlocks { get; set; }
            public int LargeValueParams { get; set; }
            public int HotPathExpensiveOps { get; set; }
            public int RetainOrReserveRisks { get; set; }
            public int CrossBlockIdbWrites { get; set; }
            public int RealExactEqualities { get; set; }
            public int ExcessiveSingleTimerDbs { get; set; }
            public int UnreachableBlocks { get; set; }

            public int TotalFindings =>
                TempReadBeforeWrite + EdgeBitInTemp + ConditionalTimerOrEdge + TimerQMultipleReads
                + UnboundedLoops + CaseMissingElse + MissingErrorHandlingObs + NonOptimizedBlocks
                + LargeValueParams + HotPathExpensiveOps + RetainOrReserveRisks + CrossBlockIdbWrites
                + RealExactEqualities + ExcessiveSingleTimerDbs + UnreachableBlocks;
        }

        internal static RuntimeSummary Evaluate(
            IReadOnlyList<LadV16CrossReferences.ParsedResource> parsedResources,
            IReadOnlyList<LadV16CrossReferences.Resource> plainSclResources,
            IReadOnlyList<LadV16CrossReferences.XrefRow> allPlcRows,
            List<object> blockers,
            List<object> warnings)
        {
            var summary = new RuntimeSummary();

            // 收集工程级上下文：OB 列表、InstanceDB 映射、单实例定时器 DB、已调用块集合
            var obsByPlc = new Dictionary<string, HashSet<string>>(Names);
            var hasMainObByPlc = new Dictionary<string, bool>(Names);
            var instanceDbNamesByPlc = new Dictionary<string, Dictionary<string, string>>(Names);
            var singleTimerDbsByPlc = new Dictionary<string, List<string>>(Names);
            var declaredCallableBlocks = new List<(string PlcId, string BlockName, string Path, string Kind)>();
            var calledBlocksByPlc = new Dictionary<string, HashSet<string>>(Names);

            foreach (var row in allPlcRows)
            {
                if (string.Equals(row.Access, "call", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(row.Symbol))
                {
                    if (!calledBlocksByPlc.TryGetValue(row.PlcId, out var cset))
                        calledBlocksByPlc[row.PlcId] = cset = new HashSet<string>(Names);
                    cset.Add(row.Symbol);
                }
            }

            // 1. 逐 XML 资源执行块级规则（1..12）
            foreach (var res in parsedResources)
            {
                if (res.IsHmi) continue;

                bool isCodeBlock = res.Kind == "FC" || res.Kind == "FB" || res.Kind == "OB";
                bool isDb = res.Kind == "GlobalDB" || res.Kind == "InstanceDB";

                if (res.Kind == "OB")
                {
                    if (!obsByPlc.TryGetValue(res.DeviceId, out var obSet))
                        obsByPlc[res.DeviceId] = obSet = new HashSet<string>(Names);
                    if (!string.IsNullOrEmpty(res.BlockNumber)) obSet.Add("OB" + res.BlockNumber);
                    if (!string.IsNullOrEmpty(res.BlockName)) obSet.Add(res.BlockName);
                    if (!string.IsNullOrEmpty(res.SecondaryType)) obSet.Add(res.SecondaryType);
                    if (res.BlockNumber == "1" ||
                        string.Equals(res.SecondaryType, "ProgramCycle", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(res.BlockName, "Main", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(res.BlockName, "OB1", StringComparison.OrdinalIgnoreCase))
                    {
                        hasMainObByPlc[res.DeviceId] = true;
                    }
                }
                else if (res.Kind == "FC" || res.Kind == "FB")
                {
                    if (!string.IsNullOrEmpty(res.BlockName) && !res.IsSafety)
                        declaredCallableBlocks.Add((res.DeviceId, res.BlockName, res.Path, res.Kind));
                }
                else if (res.Kind == "InstanceDB")
                {
                    if (!instanceDbNamesByPlc.TryGetValue(res.DeviceId, out var idbMap))
                        instanceDbNamesByPlc[res.DeviceId] = idbMap = new Dictionary<string, string>(Names);
                    if (!string.IsNullOrEmpty(res.BlockName))
                        idbMap[res.BlockName] = res.InstanceOfName;
                    if (!string.IsNullOrEmpty(res.InstanceOfName) && SingleTimerDbTypePattern.IsMatch(res.InstanceOfName))
                    {
                        if (!singleTimerDbsByPlc.TryGetValue(res.DeviceId, out var tlist))
                            singleTimerDbsByPlc[res.DeviceId] = tlist = new List<string>();
                        tlist.Add(res.BlockName);
                    }
                }

                // [规则 8] 非优化访问（Standard）
                if ((isCodeBlock || isDb) && string.Equals(res.MemoryLayout, "Standard", StringComparison.OrdinalIgnoreCase))
                {
                    summary.NonOptimizedBlocks++;
                    warnings.Add(new
                    {
                        code = "non_optimized_block_access",
                        severity = "warning",
                        deviceId = res.DeviceId,
                        path = res.Path,
                        block = res.BlockName,
                        message = $"块/数据块 {res.BlockName} 使用非优化访问（MemoryLayout=Standard），S7-1200/1500 推荐切换为 Optimized 优化访问以提升扫描速度并避免字节对齐问题。"
                    });
                }

                // 收集接口成员集合（用于 Temp 先读、边沿位放 Temp、大值参、Retain、Real、定时器实例）
                var tempMembers = new HashSet<string>(Names);
                var realMembers = new HashSet<string>(Names);
                var timerEdgeMembers = new HashSet<string>(Names);
                bool hasAnyRetain = false;

                foreach (var mem in res.InterfaceMembers)
                {
                    if (string.Equals(mem.Section, "Temp", StringComparison.OrdinalIgnoreCase))
                        tempMembers.Add(mem.Name);
                    if (string.Equals(mem.DataType, "Real", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(mem.DataType, "LReal", StringComparison.OrdinalIgnoreCase))
                        realMembers.Add(mem.Name);
                    if (TimerOrEdgeTypePattern.IsMatch(mem.DataType))
                        timerEdgeMembers.Add(mem.Name);

                    // [规则 9] 大结构体/数组/字符串按值传参（Input/Output 建议改 InOut）
                    if ((res.Kind == "FC" || res.Kind == "FB") &&
                        (string.Equals(mem.Section, "Input", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(mem.Section, "Output", StringComparison.OrdinalIgnoreCase)) &&
                        IsLargeValueType(mem.DataType))
                    {
                        summary.LargeValueParams++;
                        warnings.Add(new
                        {
                            code = "large_value_parameter_copy",
                            severity = "warning",
                            deviceId = res.DeviceId,
                            path = res.Path,
                            block = res.BlockName,
                            parameter = mem.Name,
                            section = mem.Section,
                            dataType = mem.DataType,
                            message = $"块 {res.BlockName} 的 {mem.Section} 参数 {mem.Name} ({mem.DataType}) 按值传递开销大，建议改用 InOut 引用传递以减少扫描周期拷贝。"
                        });
                    }

                    // [规则 11a] 大数组/结构体 Retain 预警
                    if (string.Equals(mem.Remanence, "Retain", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAnyRetain = true;
                        if (IsLargeRetainType(mem.DataType))
                        {
                            summary.RetainOrReserveRisks++;
                            warnings.Add(new
                            {
                                code = "retain_memory_or_reserve_risk",
                                severity = "warning",
                                deviceId = res.DeviceId,
                                path = res.Path,
                                block = res.BlockName,
                                member = mem.Name,
                                dataType = mem.DataType,
                                message = $"块/DB {res.BlockName} 将大尺寸成员 {mem.Name} ({mem.DataType}) 设为 Retain，会大量消耗 CPU 有限的掉电保持内存。"
                            });
                        }
                    }
                }

                // [规则 11b] 含 Retain 成员但未配置 MemoryReserve（在线修改接口将重初始化数据块）
                if ((res.Kind == "GlobalDB" || res.Kind == "FB") && hasAnyRetain && res.MemoryReserve == 0)
                {
                    summary.RetainOrReserveRisks++;
                    warnings.Add(new
                    {
                        code = "retain_memory_or_reserve_risk",
                        severity = "warning",
                        deviceId = res.DeviceId,
                        path = res.Path,
                        block = res.BlockName,
                        message = $"块/DB {res.BlockName} 含 Retain 保持性数据但 MemoryReserve=0，在线增改接口将触发 DB 重初始化导致保持数据丢失，建议预留 MemoryReserve。"
                    });
                }

                // [规则 2] P0 Blocker：边沿位误放 Temp
                if (tempMembers.Count > 0 && res.EdgeBitLocalSymbols.Count > 0)
                {
                    var reportedEdge = new HashSet<string>(Names);
                    foreach (string entry in res.EdgeBitLocalSymbols)
                    {
                        int at = entry.IndexOf('@');
                        string sym = at > 0 ? entry.Substring(0, at) : entry;
                        string netId = at > 0 ? entry.Substring(at + 1) : "";
                        string root = RootOf(sym);
                        if (tempMembers.Contains(root) && reportedEdge.Add(root))
                        {
                            summary.EdgeBitInTemp++;
                            blockers.Add(new
                            {
                                code = "edge_bit_in_temp",
                                severity = "blocker",
                                deviceId = res.DeviceId,
                                path = res.Path,
                                block = res.BlockName,
                                network = netId,
                                symbol = sym,
                                message = $"块 {res.BlockName} 网络 {netId} 的边沿检测存储位 {sym} 声明在 Temp 临时区，每扫描周期失效/乱触发，必须移至 FB Static 或 GlobalDB！"
                            });
                        }
                    }
                }

                // [规则 1] Temp 未初始化先读（按块内行顺序追踪每个 Temp 局部变量首次读写）
                if (tempMembers.Count > 0 && isCodeBlock)
                {
                    var tempInitialized = new HashSet<string>(Names);
                    var reportedTempRead = new HashSet<string>(Names);
                    foreach (var row in res.PlcRows)
                    {
                        if (!string.Equals(row.Scope, "LocalVariable", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(row.Access, "declaration", StringComparison.OrdinalIgnoreCase)) continue;
                        string root = RootOf(row.Symbol);
                        if (!tempMembers.Contains(root)) continue;

                        if (string.Equals(row.Access, "write", StringComparison.OrdinalIgnoreCase))
                        {
                            tempInitialized.Add(root);
                        }
                        else if (string.Equals(row.Access, "read", StringComparison.OrdinalIgnoreCase) && !tempInitialized.Contains(root))
                        {
                            if (reportedTempRead.Add(root))
                            {
                                summary.TempReadBeforeWrite++;
                                warnings.Add(new
                                {
                                    code = "temp_read_before_write",
                                    severity = "warning",
                                    deviceId = res.DeviceId,
                                    path = res.Path,
                                    block = res.BlockName,
                                    network = row.Network,
                                    symbol = row.Symbol,
                                    message = $"块 {res.BlockName} 在网络 {row.Network} 首次读取 Temp 临时变量 {row.Symbol} 前未先赋值初始化，存在读取残留脏值风险。"
                                });
                            }
                        }
                    }
                }

                // [规则 12b - LAD] Real/LReal 精确相等比较 Eq
                foreach (string loc in res.RealEqLocations)
                {
                    summary.RealExactEqualities++;
                    warnings.Add(new
                    {
                        code = "real_exact_equality",
                        severity = "warning",
                        deviceId = res.DeviceId,
                        path = res.Path,
                        block = res.BlockName,
                        location = loc,
                        message = $"块 {res.BlockName} ({loc}) 对浮点数执行精确相等比较（Eq），建议改用容差带 ABS(a - b) < eps。"
                    });
                }

                // [规则 3/4/5/6/10/12b - XML StructuredText] 对还原出的 SCL 代码体执行运行期语句审计
                bool isHotOb = IsHotPathOb(res.Kind, res.BlockName, res.BlockNumber, res.SecondaryType);
                foreach (string sclBody in res.SclBodies)
                {
                    AuditSclBody(res.DeviceId, res.Path, res.BlockName, sclBody, isHotOb, timerEdgeMembers, realMembers, blockers, warnings, summary);
                }
            }

            // 2. 纯文本 .scl / .db 源的运行期审计（非优化访问、热路径、WHILE/REPEAT、CASE、条件定时器、TON.Q 多次读、Real 精确相等）
            foreach (var r in plainSclResources)
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Xml)) continue;
                string raw = r.Xml;
                string blockName = r.Path;
                string blockKind = "";
                var bm = PlainDeclBlockPattern.Match(raw);
                if (bm.Success)
                {
                    blockKind = bm.Groups["kind"].Value.ToUpperInvariant();
                    blockName = bm.Groups["q"].Success ? bm.Groups["q"].Value : bm.Groups["u"].Value;
                }

                if (NonOptimizedAttrPattern.IsMatch(raw))
                {
                    summary.NonOptimizedBlocks++;
                    warnings.Add(new
                    {
                        code = "non_optimized_block_access",
                        severity = "warning",
                        deviceId = r.DeviceId,
                        path = r.Path,
                        block = blockName,
                        message = $"源码 {r.Path} 声明了非优化访问（S7_Optimized_Access := 'FALSE'），S7-1200/1500 建议使用优化块访问。"
                    });
                }

                string stripped = SafetyGuard.StripSourceCommentsAndStrings(raw);
                ExtractPlainSclDeclSets(stripped, out var plainTimers, out var plainReals, out var largeParams);
                foreach (var lp in largeParams)
                {
                    summary.LargeValueParams++;
                    warnings.Add(new
                    {
                        code = "large_value_parameter_copy",
                        severity = "warning",
                        deviceId = r.DeviceId,
                        path = r.Path,
                        block = blockName,
                        parameter = lp.Name,
                        section = lp.Section,
                        dataType = lp.DataType,
                        message = $"源码 {r.Path} 的 {lp.Section} 参数 {lp.Name} ({lp.DataType}) 按值传递开销大，建议改用 VAR_IN_OUT。"
                    });
                }

                bool isHotOb = blockKind == "ORGANIZATION_BLOCK" && IsHotPathOb("OB", blockName, "", "");
                int beginIdx = stripped.IndexOf("BEGIN", StringComparison.OrdinalIgnoreCase);
                string body = beginIdx >= 0 ? stripped.Substring(beginIdx + 5) : stripped;
                AuditSclBody(r.DeviceId, r.Path, blockName, body, isHotOb, plainTimers, plainReals, blockers, warnings, summary);
            }

            // 3. 工程级/站级规则（规则 7、12a、12c、12d）
            // [规则 7] 含主循环 OB 时检查缺失容错中断 OB82 / OB86 / OB121 / OB122
            foreach (var kv in hasMainObByPlc)
            {
                if (!kv.Value) continue;
                string plc = kv.Key;
                obsByPlc.TryGetValue(plc, out var present);
                present ??= new HashSet<string>(Names);
                var missing = new List<string>();
                if (!present.Contains("OB82") && !present.Contains("DiagnosticErrorInterrupt")) missing.Add("OB82(诊断中断)");
                if (!present.Contains("OB86") && !present.Contains("RackOrStationFailure")) missing.Add("OB86(机架/从站故障)");
                if (!present.Contains("OB121") && !present.Contains("ProgrammingError")) missing.Add("OB121(编程错误)");
                if (!present.Contains("OB122") && !present.Contains("IOAccessError")) missing.Add("OB122(I/O访问错误)");
                if (missing.Count > 0)
                {
                    summary.MissingErrorHandlingObs += missing.Count;
                    warnings.Add(new
                    {
                        code = "missing_error_handling_ob",
                        severity = "warning",
                        deviceId = plc,
                        missingObs = missing.ToArray(),
                        message = $"PLC {plc} 包含主循环 OB 但缺失关键故障容错中断组织块：{string.Join("、", missing)}，现场模块掉站或寻址异常时可能导致 CPU 直接停机（STOP）。"
                    });
                }
            }

            // [规则 12a] 跨块直接写入其他 InstanceDB 内部成员（破坏 FB 封装）
            var reportedIdbWrites = new HashSet<string>(Names);
            foreach (var row in allPlcRows)
            {
                if (!LadV16ProductionAudit.IsWriteAccess(row.Access)) continue;
                if (string.Equals(row.Scope, "LocalVariable", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(row.Symbol) || row.Symbol.IndexOf('.') < 0) continue;
                if (!instanceDbNamesByPlc.TryGetValue(row.PlcId, out var idbMap)) continue;
                string root = RootOf(row.Symbol);
                if (idbMap.TryGetValue(root, out string? ownerFb) &&
                    !Names.Equals(row.Block, root) &&
                    (string.IsNullOrEmpty(ownerFb) || !Names.Equals(row.Block, ownerFb)))
                {
                    string key = row.PlcId + "|" + row.Block + "|" + row.Symbol;
                    if (reportedIdbWrites.Add(key))
                    {
                        summary.CrossBlockIdbWrites++;
                        warnings.Add(new
                        {
                            code = "cross_block_idb_write",
                            severity = "warning",
                            deviceId = row.PlcId,
                            path = row.Path,
                            block = row.Block,
                            instanceDb = root,
                            symbol = row.Symbol,
                            message = $"块 {row.Block} 直接向背景数据块 {root}（属于 {ownerFb}）的内部成员 {row.Symbol} 写入，破坏 FB 封装且易引发状态异常。"
                        });
                    }
                }
            }

            // [规则 12c] 独立单实例定时器 DB 泛滥（>= 5 个）
            foreach (var kv in singleTimerDbsByPlc)
            {
                if (kv.Value.Count >= 5)
                {
                    summary.ExcessiveSingleTimerDbs++;
                    warnings.Add(new
                    {
                        code = "excessive_single_timer_dbs",
                        severity = "warning",
                        deviceId = kv.Key,
                        count = kv.Value.Count,
                        sampleDbs = kv.Value.Take(10).ToArray(),
                        message = $"PLC {kv.Key} 存在 {kv.Value.Count} 个独立单实例 IEC 定时器 DB（如 {string.Join(", ", kv.Value.Take(5))}），建议合并为 FB 多重背景（Multi-Instance）以节省工作内存与 DB 编号。"
                    });
                }
            }

            // [规则 12d] 存在 OB 入口时检测不可达死块（从未被任何块调用的 FC/FB）
            foreach (var b in declaredCallableBlocks)
            {
                if (!obsByPlc.TryGetValue(b.PlcId, out var obSet) || obSet.Count == 0) continue;
                bool isCalled = calledBlocksByPlc.TryGetValue(b.PlcId, out var called) && called.Contains(b.BlockName);
                if (!isCalled)
                {
                    summary.UnreachableBlocks++;
                    warnings.Add(new
                    {
                        code = "unreachable_block",
                        severity = "warning",
                        deviceId = b.PlcId,
                        path = b.Path,
                        block = b.BlockName,
                        kind = b.Kind,
                        message = $"{b.Kind} {b.BlockName} 在当前已审查工程中未被任何 OB/FB/FC 调用，疑似死块或忘记接入主扫描链路。"
                    });
                }
            }

            return summary;
        }

        private static void AuditSclBody(
            string deviceId,
            string path,
            string blockName,
            string body,
            bool isHotOb,
            HashSet<string> timerEdgeMembers,
            HashSet<string> realMembers,
            List<object> blockers,
            List<object> warnings,
            RuntimeSummary summary)
        {
            if (string.IsNullOrWhiteSpace(body)) return;

            var tokens = TokenizeSclWithOps(body);
            if (tokens.Count == 0) return;

            // 1. 扫描控制流：使用统一控制流栈精确区分 IF 与 CASE 的 ELSE 归属，杜绝嵌套 IF 内 CASE...ELSE 误报
            var branchStack = new Stack<(string Kind, bool HasElse)>();
            int forDepth = 0;
            bool reportedNestedFor = false;
            var loopStack = new Stack<(string Kind, int StartIdx, HashSet<string> CondVars, bool SawExit, bool SawCondVarWrite)>();
            var reportedCondTimers = new HashSet<string>(Names);
            var timerQReadCounts = new Dictionary<string, int>(Names);
            var reportedRealEq = new HashSet<string>(Names);

            for (int i = 0; i < tokens.Count; i++)
            {
                string t = tokens[i];
                string up = t.ToUpperInvariant();

                // 统计 .Q 读取（规则 4：同一块内多次读同一 IEC 定时器 .Q）
                if (t == "." && i > 0 && i + 1 < tokens.Count &&
                    string.Equals(tokens[i + 1], "Q", StringComparison.OrdinalIgnoreCase))
                {
                    string instName = tokens[i - 1].TrimStart('#').Trim('"');
                    if (instName.Length > 0 && (timerEdgeMembers.Contains(instName) || LooksLikeTimerName(instName)))
                    {
                        timerQReadCounts.TryGetValue(instName, out int c);
                        timerQReadCounts[instName] = c + 1;
                    }
                }

                // 记录循环体内是否有对条件变量的赋值
                if (t == ":=" && i > 0 && loopStack.Count > 0)
                {
                    string lhs = tokens[i - 1].TrimStart('#').Trim('"');
                    if (lhs.Length > 0)
                    {
                        var updated = new Stack<(string Kind, int StartIdx, HashSet<string> CondVars, bool SawExit, bool SawCondVarWrite)>();
                        while (loopStack.Count > 0)
                        {
                            var f = loopStack.Pop();
                            if (f.CondVars.Contains(lhs)) f.SawCondVarWrite = true;
                            updated.Push(f);
                        }
                        while (updated.Count > 0) loopStack.Push(updated.Pop());
                    }
                }

                // 规则 12b (SCL)：Real/LReal 变量参与精确相等比较 '='
                if (t == "=" && i > 0 && i + 1 < tokens.Count && realMembers.Count > 0)
                {
                    string left = tokens[i - 1].TrimStart('#').Trim('"');
                    string right = tokens[i + 1].TrimStart('#').Trim('"');
                    string? hitReal = realMembers.Contains(left) ? left : (realMembers.Contains(right) ? right : null);
                    if (hitReal != null && reportedRealEq.Add(hitReal))
                    {
                        summary.RealExactEqualities++;
                        warnings.Add(new
                        {
                            code = "real_exact_equality",
                            severity = "warning",
                            deviceId,
                            path,
                            block = blockName,
                            symbol = hitReal,
                            message = $"块 {blockName} 在 SCL 中对浮点变量 {hitReal} 执行精确相等比较 '='，建议改用 ABS(a - b) < 1.0e-5。"
                        });
                    }
                }

                if (up == "IF") { branchStack.Push(("IF", false)); continue; }
                if (up == "END_IF")
                {
                    if (branchStack.Count > 0 && branchStack.Peek().Kind == "IF") branchStack.Pop();
                    continue;
                }

                if (up == "CASE")
                {
                    branchStack.Push(("CASE", false));
                    continue;
                }
                if (up == "ELSE" && branchStack.Count > 0)
                {
                    var top = branchStack.Pop();
                    top.HasElse = true;
                    branchStack.Push(top);
                    continue;
                }
                if (up == "END_CASE")
                {
                    if (branchStack.Count > 0 && branchStack.Peek().Kind == "CASE")
                    {
                        var top = branchStack.Pop();
                        if (!top.HasElse)
                        {
                            summary.CaseMissingElse++;
                            warnings.Add(new
                            {
                                code = "case_missing_else",
                                severity = "warning",
                                deviceId,
                                path,
                                block = blockName,
                                message = $"块 {blockName} 中的 CASE 语句缺少 ELSE 兜底分支，异常状态值可能导致状态机永久卡死。"
                            });
                        }
                    }
                    continue;
                }

                if (up == "FOR")
                {
                    forDepth++;
                    if (isHotOb && forDepth >= 2 && !reportedNestedFor)
                    {
                        reportedNestedFor = true;
                        summary.HotPathExpensiveOps++;
                        warnings.Add(new
                        {
                            code = "hot_path_expensive_op",
                            severity = "warning",
                            deviceId,
                            path,
                            block = blockName,
                            detail = "nested_for_loop",
                            message = $"热路径组织块 {blockName} 存在嵌套 FOR 循环，高循环次数将显著拉长扫描周期甚至触发看门狗超时。"
                        });
                    }
                    continue;
                }
                if (up == "END_FOR") { if (forDepth > 0) forDepth--; continue; }

                if (up == "WHILE")
                {
                    var condVars = new HashSet<string>(Names);
                    for (int k = i + 1; k < tokens.Count && !string.Equals(tokens[k], "DO", StringComparison.OrdinalIgnoreCase); k++)
                    {
                        string cv = tokens[k].TrimStart('#').Trim('"');
                        if (cv.Length > 0 && char.IsLetter(cv[0]) && !IsLogicWord(cv)) condVars.Add(cv);
                    }
                    loopStack.Push(("WHILE", i, condVars, false, false));
                    continue;
                }
                if (up == "REPEAT")
                {
                    loopStack.Push(("REPEAT", i, new HashSet<string>(Names), false, false));
                    continue;
                }
                if (up == "UNTIL" && loopStack.Count > 0 && loopStack.Peek().Kind == "REPEAT")
                {
                    var top = loopStack.Pop();
                    for (int k = i + 1; k < tokens.Count && !string.Equals(tokens[k], "END_REPEAT", StringComparison.OrdinalIgnoreCase); k++)
                    {
                        string cv = tokens[k].TrimStart('#').Trim('"');
                        if (cv.Length > 0 && char.IsLetter(cv[0]) && !IsLogicWord(cv))
                        {
                            top.CondVars.Add(cv);
                            // 回扫循环体确认该条件变量是否曾被写过
                            for (int b = top.StartIdx; b < i; b++)
                            {
                                if (tokens[b] == ":=" && b > 0 && Names.Equals(tokens[b - 1].TrimStart('#').Trim('"'), cv))
                                    top.SawCondVarWrite = true;
                            }
                        }
                    }
                    loopStack.Push(top);
                    continue;
                }
                if (up == "EXIT" && loopStack.Count > 0)
                {
                    var top = loopStack.Pop();
                    top.SawExit = true;
                    loopStack.Push(top);
                    continue;
                }
                if ((up == "END_WHILE" || up == "END_REPEAT") && loopStack.Count > 0)
                {
                    var top = loopStack.Pop();
                    if (!top.SawExit && (top.CondVars.Count == 0 || !top.SawCondVarWrite))
                    {
                        summary.UnboundedLoops++;
                        blockers.Add(new
                        {
                            code = "unbounded_loop",
                            severity = "blocker",
                            deviceId,
                            path,
                            block = blockName,
                            loopKind = top.Kind,
                            message = $"块 {blockName} 中存在无明显退出保护的 {top.Kind} 循环（循环体内未见 EXIT 或对循环条件变量的更新），存在触发看门狗超时致 CPU STOP 的高危风险！"
                        });
                    }
                    continue;
                }

                // [规则 3] 条件分支（IF/CASE）内调用已知 IEC 定时器/边沿实例
                if (branchStack.Count > 0 && i + 1 < tokens.Count && tokens[i + 1] == "(")
                {
                    string callee = t.TrimStart('#').Trim('"');
                    if (callee.Length > 0 && (timerEdgeMembers.Contains(callee) || LooksLikeTimerName(callee)) && reportedCondTimers.Add(callee))
                    {
                        summary.ConditionalTimerOrEdge++;
                        warnings.Add(new
                        {
                            code = "conditional_timer_or_edge",
                            severity = "warning",
                            deviceId,
                            path,
                            block = blockName,
                            instance = callee,
                            message = $"块 {blockName} 在 IF/CASE 条件分支内调用定时器/边沿实例 {callee}，条件断开时实例得不到复位扫描，极易造成下次进入瞬间误触发！"
                        });
                    }
                }
            }

            // 规则 4：汇总单扫描内多次读取同一 IEC 定时器 .Q
            foreach (var kv in timerQReadCounts)
            {
                if (kv.Value >= 2)
                {
                    summary.TimerQMultipleReads++;
                    warnings.Add(new
                    {
                        code = "timer_q_multiple_reads",
                        severity = "warning",
                        deviceId,
                        path,
                        block = blockName,
                        instance = kv.Key,
                        readCount = kv.Value,
                        message = $"块 {blockName} 在同一扫描中读取定时器 {kv.Key}.Q 共 {kv.Value} 次；S7-1200/1500 每次访问 .Q 都会刷新定时器状态，建议先缓存至临时布尔变量避免竞态。"
                    });
                }
            }

            // 规则 10：热路径 OB1 / OB3x 中的 :P 外设直访或字符串拼接
            if (isHotOb)
            {
                if (PeripheralSuffixPattern.IsMatch(body))
                {
                    summary.HotPathExpensiveOps++;
                    warnings.Add(new
                    {
                        code = "hot_path_expensive_op",
                        severity = "warning",
                        deviceId,
                        path,
                        block = blockName,
                        detail = "peripheral_direct_access",
                        message = $"热路径组织块 {blockName} 中存在同步外设直访（:P），会阻断流水线并增加总线等待延迟，除非确实需要立即刷新 I/O，否则应使用过程映像。"
                    });
                }
                if (StringOpPattern.IsMatch(body))
                {
                    summary.HotPathExpensiveOps++;
                    warnings.Add(new
                    {
                        code = "hot_path_expensive_op",
                        severity = "warning",
                        deviceId,
                        path,
                        block = blockName,
                        detail = "string_concat_in_hot_ob",
                        message = $"热路径组织块 {blockName} 中执行字符串拼接/修改（CONCAT/INSERT/DELETE），建议移至低频事件触发块以避免拉长循环周期。"
                    });
                }
            }
        }

        private static bool IsLargeValueType(string? dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType)) return false;
            string dt = dataType!.Trim();
            if (dt.StartsWith("Array", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dt, "Struct", StringComparison.OrdinalIgnoreCase) ||
                dt.StartsWith("String", StringComparison.OrdinalIgnoreCase) ||
                dt.StartsWith("WString", StringComparison.OrdinalIgnoreCase))
                return true;
            // 引号 UDT（排除标准 IEC 定时器/计数器/系统轻类型）
            if (dt.Length >= 3 && dt[0] == '"' && dt[dt.Length - 1] == '"' && !TimerOrEdgeTypePattern.IsMatch(dt))
                return true;
            return false;
        }

        private static bool IsLargeRetainType(string? dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType)) return false;
            string dt = dataType!.Trim();
            var m = ArrayBoundsPattern.Match(dt);
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int lo) &&
                int.TryParse(m.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int hi) &&
                (long)hi - lo + 1 >= 32)
                return true;
            if (string.Equals(dt, "Struct", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsHotPathOb(string kind, string blockName, string blockNumber, string secondaryType)
        {
            if (kind != "OB") return false;
            if (string.Equals(secondaryType, "ProgramCycle", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(secondaryType, "CyclicInterrupt", StringComparison.OrdinalIgnoreCase))
                return true;
            if (blockNumber == "1") return true;
            if (int.TryParse(blockNumber, out int n) && n >= 30 && n <= 38) return true;
            if (string.Equals(blockName, "Main", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(blockName, "OB1", StringComparison.OrdinalIgnoreCase) ||
                blockName.StartsWith("OB3", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static bool LooksLikeTimerName(string name)
        {
            return name.StartsWith("TON_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("TOF_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("TP_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("TONR_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("R_TRIG_", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("F_TRIG_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsLogicWord(string word)
        {
            string u = word.ToUpperInvariant();
            return u == "TRUE" || u == "FALSE" || u == "AND" || u == "OR" || u == "XOR" || u == "NOT" || u == "MOD" || u == "DIV";
        }

        private static string RootOf(string symbol)
        {
            if (string.IsNullOrEmpty(symbol)) return "";
            int cut = symbol.IndexOfAny(new[] { '.', '[' });
            return cut > 0 ? symbol.Substring(0, cut) : symbol;
        }

        private static void ExtractPlainSclDeclSets(
            string stripped,
            out HashSet<string> timers,
            out HashSet<string> reals,
            out List<(string Section, string Name, string DataType)> largeParams)
        {
            timers = new HashSet<string>(Names);
            reals = new HashSet<string>(Names);
            largeParams = new List<(string, string, string)>();

            string curSec = "";
            string[] lines = stripped.Replace("\r\n", "\n").Split('\n');
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                string up = line.ToUpperInvariant();
                if (up.StartsWith("VAR_INPUT", StringComparison.Ordinal)) { curSec = "Input"; continue; }
                if (up.StartsWith("VAR_OUTPUT", StringComparison.Ordinal)) { curSec = "Output"; continue; }
                if (up.StartsWith("VAR_IN_OUT", StringComparison.Ordinal)) { curSec = "InOut"; continue; }
                if (up.StartsWith("VAR_TEMP", StringComparison.Ordinal)) { curSec = "Temp"; continue; }
                if (up.StartsWith("VAR", StringComparison.Ordinal)) { curSec = "Static"; continue; }
                if (up.StartsWith("END_VAR", StringComparison.Ordinal)) { curSec = ""; continue; }
                if (up == "BEGIN") break;
                if (curSec.Length == 0) continue;

                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string namePart = line.Substring(0, colon).Trim();
                int brace = namePart.IndexOf('{');
                if (brace > 0) namePart = namePart.Substring(0, brace).Trim();
                namePart = namePart.Trim('"');
                if (namePart.Length == 0) continue;

                string rest = line.Substring(colon + 1).Trim();
                int initIdx = rest.IndexOf(":=", StringComparison.Ordinal);
                if (initIdx >= 0) rest = rest.Substring(0, initIdx).Trim();
                rest = rest.TrimEnd(';').Trim();
                if (rest.Length == 0) continue;

                if (TimerOrEdgeTypePattern.IsMatch(rest)) timers.Add(namePart);
                if (string.Equals(rest, "Real", StringComparison.OrdinalIgnoreCase) || string.Equals(rest, "LReal", StringComparison.OrdinalIgnoreCase))
                    reals.Add(namePart);
                if ((curSec == "Input" || curSec == "Output") && IsLargeValueType(rest))
                    largeParams.Add((curSec, namePart, rest));
            }
        }

        private static List<string> TokenizeSclWithOps(string code)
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
                if (i + 1 < n)
                {
                    string two = code.Substring(i, 2);
                    if (two == ":=" || two == "=>" || two == "<>" || two == "<=" || two == ">=")
                    {
                        tokens.Add(two);
                        i += 2;
                        continue;
                    }
                }
                if (c == '=' || c == '(' || c == ')' || c == '[' || c == ']' || c == '.' || c == ',' || c == ';')
                {
                    tokens.Add(c.ToString());
                    i++;
                    continue;
                }
                if (c == '#')
                {
                    int start = i++;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '_')) i++;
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
                if (char.IsDigit(c))
                {
                    int start = i++;
                    while (i < n && (char.IsLetterOrDigit(code[i]) || code[i] == '.' || code[i] == '_')) i++;
                    tokens.Add(code.Substring(start, i - start));
                    continue;
                }
                i++;
            }
            return tokens;
        }
    }
}
