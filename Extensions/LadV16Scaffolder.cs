using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 工业 PLC 数据驱动脚手架与模板展开引擎（expand_plc_template_v16）：
    /// 内置 6 套工业模式（state_machine、device_array、io_mapping、alarm_matrix、sil_testbench、permissive_monitor）
    /// 与通用占位符展开（custom_template），一键产出可直接交由 plc_batch_generate_sources / plc_preview_xml_import 预览的成套源码与 XML。
    /// </summary>
    internal static class LadV16Scaffolder
    {
        private static readonly Regex PlaceholderPattern = new Regex(@"\{\{\s*([A-Za-z0-9_\-\.]+)\s*\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 128 };
            var text = new { type = "string" };
            var address = new { type = "string", maxLength = 64 };
            var flag = new { type = "boolean" };
            var delay = new { type = "integer", minimum = 0, maximum = int.MaxValue };
            var step = new { type = "integer", minimum = 0, maximum = 32767 };
            var scale = new { type = "number" };
            var ports = new { type = "object", maxProperties = 128, description = "端口名对应布尔值、数值或 SCL 字面量。所有用例需明确设置全部输入。" };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "pattern" },
                properties = new
                {
                    pattern = new
                    {
                        type = "string",
                        @enum = new[] { "state_machine", "device_array", "io_mapping", "alarm_matrix", "sil_testbench", "permissive_monitor", "custom_template" },
                        description = "工业模式：state_machine(PackML/顺控状态机)、device_array(多设备UDT+多重背景FB+DB+变量表+监控表)、io_mapping(DI/DO/AI/AO标准映射)、alarm_matrix(报警矩阵+字位映射)、sil_testbench(PLCSIM自动化测试台)、permissive_monitor(条件缺失诊断及仿真用例)、custom_template(通用{{key}}批量展开)。"
                    },
                    conditions = new { type = "array", minItems = 1, maxItems = 24, items = new { type = "string", description = "Diagnostic condition name, e.g. DownstreamReady" } },
                    blockName = new { type = "string", maxLength = 128 },
                    dbName = new { type = "string", maxLength = 128 },
                    groupName = new { type = "string", maxLength = 128 },
                    namingMode = new { type = "string", @enum = new[] { "group", "legacy" }, @default = "group",
                        description = "device_array 默认在单设备 FB 和 I/O 变量中加入组名。仅需复现旧版单组命名时选 legacy，并检查跨组同名冲突。" },
                    deviceType = new { type = "string", @enum = new[] { "motor", "valve", "cylinder", "analog_ai" }, @default = "motor" },
                    tagTableName = new { type = "string", maxLength = 128 },
                    watchTableName = new { type = "string", maxLength = 128 },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN" },
                    includeEmergencyStop = new { type = "boolean", @default = true },
                    includePauseResume = new { type = "boolean", @default = true },
                    steps = new { type = "array", minItems = 2, maxItems = 128, description = "最小 id 为待机步。省略 nextStepId 时按 id 顺序循环。",
                        items = new { type = "object", additionalProperties = false, required = new[] { "id" },
                            properties = new { id = step, name, description = text, timeoutMs = delay, nextStepId = step } } },
                    devices = new { type = "array", minItems = 1, maxItems = 256,
                        description = "analog_ai 使用 aiRaw、scaleMin、scaleMax。其他设备使用 diRun、diFault、doCmd。",
                        items = new { type = "object", additionalProperties = false, required = new[] { "name" },
                            properties = new { name, description = text, diRun = address, diFault = address, doCmd = address,
                                aiRaw = address, scaleMin = scale, scaleMax = scale } } },
                    outputPart = new { type = "string", @enum = new[] { "all", "sources", "tagTableXml", "watchTableXml", "watchEntries" }, @default = "all",
                        description = "大批量 device_array 或 io_mapping 可分次取源码和变量表。监控表仅适用于 device_array。选择 XML 后可附加 xmlChunkIndex，响应为 xml 或 xmlChunk。" },
                    xmlChunkIndex = LadV16XmlChunks.IndexSchema, expectedXmlSha256 = LadV16XmlChunks.HashSchema,
                    watchPageIndex = new { type = "integer", minimum = 0, @default = 0, description = "device_array 监控表分页，按 watchPage.nextIndex 继续。" },
                    ioCsv = new { type = "string", maxLength = 1024 * 1024, description = "与 points 二选一。支持变量表 CSV 及 kind、debounceMs、invert、scaleMin、scaleMax 列。" },
                    points = new { type = "array", minItems = 1, maxItems = 512,
                        items = new { type = "object", additionalProperties = false, required = new[] { "name", "address" },
                            properties = new { name, address, dataType = new { type = "string", @enum = new[] { "Bool", "Int", "Word" } },
                                kind = new { type = "string", @enum = new[] { "DI", "DO", "AI", "AO" } },
                                description = text, comment = text, debounceMs = delay, invert = flag, scaleMin = scale, scaleMax = scale,
                                externalAccessible = flag, externalVisible = flag, externalWritable = flag } } },
                    alarms = new { type = "array", minItems = 1, maxItems = 256,
                        items = new { type = "object", additionalProperties = false, required = new[] { "triggerSymbol" },
                            properties = new { name, triggerSymbol = new { type = "string", minLength = 1, maxLength = 1024 },
                                severity = new { type = "string", @enum = new[] { "Fault", "Warning" } }, latch = flag, delayMs = delay, message = text } } },
                    targetBlockName = new { type = "string", maxLength = 128 },
                    targetBlockType = new { type = "string", @enum = new[] { "FB", "FC" }, @default = "FB" },
                    testBenchName = new { type = "string", maxLength = 128 },
                    resultDbName = new { type = "string", maxLength = 128 },
                    cases = new { type = "array", minItems = 1, maxItems = 128,
                        items = new { type = "object", additionalProperties = false, required = new[] { "expect" },
                            properties = new { name = text, inputs = ports, expect = ports, settleCycles = new { type = "integer", minimum = 1, maximum = 32767 } } } },
                    template = new { type = "string", minLength = 1, maxLength = 512 * 1024, description = "如 {{index1}} {{name}}。index 和 index1 保留，行中需提供其他占位符。" },
                    rows = new { type = "array", minItems = 1, maxItems = 512, items = new { type = "object" } },
                    separator = new { type = "string", maxLength = 32, @default = "\n\n" }
                }
            };
        }

        // Validate the entire pattern, including its CPU and tag addresses, before selecting a smaller reply.
        internal static JsonElement Deliver(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object) return Run(args);
            string part = GetString(args, "outputPart", "all");
            bool xml = part == "tagTableXml" || part == "watchTableXml";
            if (!xml && (args.TryGetProperty("xmlChunkIndex", out _) || args.TryGetProperty("expectedXmlSha256", out _)))
                throw new ArgumentException("模板分段需要选择 outputPart=tagTableXml 或 watchTableXml。");
            if (!xml && part != "all" && part != "sources" && part != "watchEntries")
                throw new ArgumentException("outputPart 应为 all、sources、tagTableXml、watchTableXml 或 watchEntries。");

            JsonElement Build(JsonElement request)
            {
                var result = LadV16Cpu.Generate("expand_plc_template_v16", request, Run);
                if (part == "all") return result;
                if (!result.TryGetProperty(part, out var chosen) || chosen.ValueKind == JsonValueKind.Null)
                    throw new ArgumentException("当前模板没有 " + part + "。请检查 pattern 和设备地址配置。");
                var output = result.EnumerateObject()
                    .Where(p => p.Name != "sources" && p.Name != "tagTableXml" && p.Name != "watchTableXml" && p.Name != "watchEntries")
                    .ToDictionary(p => p.Name, p => p.Value);
                output["outputPart"] = ExtensionWire.Json(part);
                output[xml ? "xml" : part] = chosen;
                if (xml) output["sha256"] = ExtensionWire.Json(TextListDocument.Hash(chosen.GetString()!));
                output["nextStep"] = ExtensionWire.Json(part == "sources"
                    ? "如有物理变量，先取得并检查完整变量表。再按 sources 顺序预览源码。"
                    : part == "tagTableXml" ? "先用 plc_preview_xml_import 预览完整变量表，再取 outputPart=sources 的源码。"
                    : "按 watchPage.nextIndex 选择下一张监控表。原生预览请用 outputPart=watchEntries，将每张表对应的完整数组作为 plc_create_watch_table 的 entriesJson，并设置 dryRun=true。");
                return ExtensionWire.Json(output);
            }
            return LadV16XmlChunks.Generate(args, Build);
        }

        public static JsonElement Run(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("expand_plc_template_v16 需要一个 JSON 对象参数。");
            string pattern = GetString(args, "pattern", "").Trim().ToLowerInvariant();
            string fields = pattern switch {
                "state_machine" => "blockName dbName includeEmergencyStop includePauseResume steps",
                "device_array" => "groupName namingMode deviceType tagTableName watchTableName culture devices watchPageIndex outputPart",
                "io_mapping" => "blockName dbName tagTableName culture points ioCsv outputPart",
                "alarm_matrix" => "blockName dbName alarms",
                "sil_testbench" => "targetBlockName targetBlockType testBenchName resultDbName culture cases",
                "permissive_monitor" => "blockName conditions",
                "custom_template" => "template rows separator",
                _ => throw new ArgumentException("不支持的脚手架模式 pattern: " + pattern)
            };
            CheckFields(args, pattern, "pattern " + fields);
            switch (pattern)
            {
                case "state_machine": return BuildStateMachine(args);
                case "device_array": return BuildDeviceArray(args);
                case "io_mapping": return BuildIoMapping(args);
                case "alarm_matrix": return BuildAlarmMatrix(args);
                case "sil_testbench": return BuildSilTestBench(args);
                case "permissive_monitor": return BuildMonitor(args);
                case "custom_template": return BuildCustomTemplate(args);
                default:
                    throw new ArgumentException("不支持的脚手架模式 pattern: " + pattern);
            }
        }

        // Diagnostic signals only. No equipment outputs or safety actions.
        private static JsonElement BuildMonitor(JsonElement args)
        {
            string name = GetString(args, "blockName", "FB_ConditionReport");
            if (!Regex.IsMatch(name, @"\AFB_[A-Za-z][A-Za-z0-9_]{0,49}\z") ||
                !args.TryGetProperty("conditions", out var list) || list.ValueKind != JsonValueKind.Array ||
                list.GetArrayLength() < 1 || list.GetArrayLength() > 24)
                throw new ArgumentException("Use FB_Name and 1..24 diagnostic conditions.");
            var keys = list.EnumerateArray().Select(k => k.ValueKind == JsonValueKind.String ? k.GetString() ?? "" : "").ToArray();
            if (keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != keys.Length ||
                keys.Any(k => !Regex.IsMatch(k, @"\A[A-Za-z][A-Za-z0-9_]{0,39}\z")))
                throw new ArgumentException("Use distinct ASCII identifiers for condition names.");
            var code = new StringBuilder();
            code.AppendLine("FUNCTION_BLOCK \"" + name + "\"");
            code.AppendLine("VERSION : 0.1");
            code.AppendLine("   VAR_INPUT");
            foreach (string key in keys) code.AppendLine($"      i_{key} : Bool;");
            code.AppendLine("   END_VAR");
            code.AppendLine("   VAR_OUTPUT");
            code.AppendLine("      AllPresent : Bool;");
            code.AppendLine("      FirstMissing : Int;");
            code.AppendLine("   END_VAR");
            code.AppendLine("BEGIN");
            code.AppendLine("   #FirstMissing := 0;");
            for (int i = 0; i < keys.Length; i++)
                code.AppendLine($"   {(i == 0 ? "IF" : "ELSIF")} NOT #i_{keys[i]} THEN\n      #FirstMissing := {i + 1};");
            code.AppendLine("   END_IF;");
            code.AppendLine("   #AllPresent := (#FirstMissing = 0);");
            code.AppendLine("END_FUNCTION_BLOCK");
            var cases = Enumerable.Range(0, keys.Length + 1).Select(i => new {
                name = i == 0 ? "All present" : "Missing " + keys[i - 1],
                inputs = keys.ToDictionary(k => "i_" + k, k => i == 0 || k != keys[i - 1]),
                settleCycles = 1, expect = new Dictionary<string, object> { ["AllPresent"] = i == 0, ["FirstMissing"] = i }
            }).ToArray();
            var bench = BuildSilTestBench(ExtensionWire.Json(new { targetBlockName = name, cases }));
            return ExtensionWire.Json(new { pattern = "permissive_monitor", conditions = keys,
                sources = new[] { new { name = name + ".scl", language = "SCL", code = code.ToString() } },
                bench, nativeCompileVerified = false, runtimeVerified = false,
                scope = "Diagnostic candidate. FirstMissing follows list priority, not incident chronology. Review cases independently." });
        }

        private static void CheckFields(JsonElement obj, string label, string fields)
        {
            if (obj.ValueKind != JsonValueKind.Object) throw new ArgumentException(label + " 必须是 JSON 对象。");
            var names = fields.Split(' ');
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in obj.EnumerateObject())
            {
                if (!names.Contains(item.Name, StringComparer.Ordinal))
                    throw new ArgumentException(label + " 不支持字段 " + item.Name + "。" + ExtensionArguments.Suggest(item.Name, names));
                if (!seen.Add(item.Name)) throw new ArgumentException(label + " 的字段重复 " + item.Name);
            }
        }

        private static int Nonnegative(JsonElement obj, string prop)
        {
            int value = GetInt(obj, prop, 0);
            if (value < 0) throw new ArgumentException(prop + " 必须为非负整数。");
            return value;
        }

        private static string SanitizeIdent(string raw, string fallback)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) s = fallback;
            if (s.Length == 0) return "";
            if (s.Length > 128 || s.Any(char.IsControl)) throw new ArgumentException("名称长度应为 1..128，不能包含控制字符。");
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
                else sb.Append('_');
            }
            if (char.IsDigit(sb[0])) sb.Insert(0, '_');
            string cleaned = sb.ToString();
            if (cleaned.StartsWith("F_", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("安全护栏拦截：脚手架禁止生成 F_ 前缀安全块或安全变量名: " + cleaned);
            return cleaned;
        }

        private static string EscapeComment(string? raw) => (raw ?? "").Replace("\r", " ").Replace("\n", " ").Trim();

        // ==================== 1. PackML / 顺控状态机 ====================
        private static JsonElement BuildStateMachine(JsonElement args)
        {
            string fbName = SanitizeIdent(GetString(args, "blockName", "FB_Sequence"), "FB_Sequence");
            string dbName = SanitizeIdent(GetString(args, "dbName", "DB_" + fbName), "DB_" + fbName);
            bool hasEstop = GetBool(args, "includeEmergencyStop", true);
            bool hasPause = GetBool(args, "includePauseResume", true);

            if (!args.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array || stepsEl.GetArrayLength() < 2)
                throw new ArgumentException("state_machine 模式的 steps 需要待机及工作步，至少 2 步（每项含 id、name，可选 description、timeoutMs、nextStepId）。");

            var steps = new List<(int Id, string Name, string Desc, int TimeoutMs, int NextId)>();
            var seenIds = new HashSet<int>();
            foreach (var st in stepsEl.EnumerateArray())
            {
                if (steps.Count >= 128) throw new ArgumentException("steps 不能超过 128 步。");
                CheckFields(st, $"steps[{steps.Count}]", "id name description timeoutMs nextStepId");
                int id = GetInt(st, "id", -1);
                if (id < 0 || id > 32767 || !seenIds.Add(id))
                    throw new ArgumentException("steps 中每步必须具有唯一的 Int 范围 id（0..32767）。");
                string nm = SanitizeIdent(GetString(st, "name", "Step_" + id), "Step_" + id);
                string desc = EscapeComment(GetString(st, "description", nm));
                int timeoutMs = Nonnegative(st, "timeoutMs");
                int nextId = st.TryGetProperty("nextStepId", out _) ? Nonnegative(st, "nextStepId") : -1;
                steps.Add((id, nm, desc, timeoutMs, nextId));
            }
            foreach (var step in steps)
                if (step.NextId >= 0 && !seenIds.Contains(step.NextId))
                    throw new ArgumentException($"步骤 {step.Id} 的 nextStepId={step.NextId} 不存在。请补充目标步骤或省略 nextStepId。");
            steps.Sort((a, b) => a.Id.CompareTo(b.Id));

            var fb = new StringBuilder();
            fb.AppendLine("FUNCTION_BLOCK \"" + fbName + "\"");
            fb.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            fb.AppendLine("VERSION : 0.1");
            fb.AppendLine("   VAR_INPUT");
            fb.AppendLine("      iStart : Bool;");
            fb.AppendLine("      iStop : Bool;");
            if (hasPause) fb.AppendLine("      iPause : Bool;");
            if (hasEstop) fb.AppendLine("      iEmergencyStopOk : Bool := TRUE;");
            fb.AppendLine("      iReset : Bool;");
            fb.AppendLine("      iStepPermissive : Bool := TRUE;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR_OUTPUT");
            fb.AppendLine("      qCurrentStep : Int;");
            fb.AppendLine("      qRunning : Bool;");
            if (hasPause) fb.AppendLine("      qPaused : Bool;");
            fb.AppendLine("      qTimeoutFault : Bool;");
            fb.AppendLine("      qFaultCode : Int;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR");
            fb.AppendLine("      sStep : Int := " + steps[0].Id + ";");
            fb.AppendLine("      sPrevStep : Int := -1;");
            fb.AppendLine("      sStepTimer {InstructionName := 'TON_TIME'; LibVersion := '1.0'} : TON_TIME;");
            fb.AppendLine("      sStepTimeoutPt : Time := T#0ms;");
            fb.AppendLine("      sTimeoutFault : Bool := FALSE;");
            fb.AppendLine("      sFaultCode : Int := 0;");
            fb.AppendLine("      sStartHeld : Bool;");
            fb.AppendLine("      sStartEdge : Bool;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR_TEMP");
            fb.AppendLine("      tStopRequested : Bool;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("BEGIN");
            // Ordinary sequencing example only. Stop/reset win over a simultaneous start.
            // Consume the start edge even while inhibited, so holding Start cannot restart a stopped sequence.
            fb.AppendLine("   REGION Sequence_Control");
            fb.AppendLine("      #qRunning := (#sStep <> " + steps[0].Id + ");");
            fb.AppendLine("      #sStartEdge := #iStart AND NOT #sStartHeld;");
            fb.AppendLine("      #sStartHeld := #iStart;");
            if (hasEstop)
            {
                fb.AppendLine("      IF NOT #iEmergencyStopOk THEN");
                fb.AppendLine("         #sFaultCode := 9001;");
                fb.AppendLine("      ELSIF #iReset THEN");
            }
            else fb.AppendLine("      IF #iReset THEN");
            fb.AppendLine("         #sTimeoutFault := FALSE;");
            fb.AppendLine("         #sFaultCode := 0;");
            fb.AppendLine("      END_IF;");
            fb.AppendLine("      #qTimeoutFault := #sTimeoutFault;");
            fb.AppendLine("      #qFaultCode := #sFaultCode;");
            fb.AppendLine("      #tStopRequested := #iStop OR #iReset OR #qTimeoutFault OR (#qFaultCode <> 0);");
            fb.AppendLine("   END_REGION");
            fb.AppendLine();
            // Exactly one timer invocation on every path, including pause and reset scans.
            fb.AppendLine("   REGION Step_Timeout_Monitor");
            fb.AppendLine("      CASE #sStep OF");
            foreach (var step in steps.Skip(1))
                fb.AppendLine("         " + step.Id + ": #sStepTimeoutPt := T#" + step.TimeoutMs + "ms;");
            fb.AppendLine("         ELSE #sStepTimeoutPt := T#0ms;");
            fb.AppendLine("      END_CASE;");
            fb.AppendLine("      #sStepTimer(IN := NOT #tStopRequested AND " + (hasPause ? "NOT #iPause AND " : "") +
                "(#sStep = #sPrevStep) AND (#sStepTimeoutPt > T#0ms), PT := #sStepTimeoutPt);");
            fb.AppendLine("      IF #tStopRequested THEN");
            fb.AppendLine("         #sStep := " + steps[0].Id + ";");
            fb.AppendLine("         #sPrevStep := -1;");
            fb.AppendLine("         #qRunning := FALSE;");
            if (hasPause) fb.AppendLine("         #qPaused := FALSE;");
            fb.AppendLine("         #qCurrentStep := #sStep;");
            fb.AppendLine("         RETURN;");
            fb.AppendLine("      END_IF;");
            if (hasPause)
            {
                fb.AppendLine("      #qPaused := #iPause AND #qRunning;");
                fb.AppendLine("      IF #iPause THEN");
                fb.AppendLine("         #qCurrentStep := #sStep;");
                fb.AppendLine("         RETURN;");
                fb.AppendLine("      END_IF;");
            }
            fb.AppendLine("      #sPrevStep := #sStep;");
            fb.AppendLine("      IF #sStepTimer.Q THEN");
            fb.AppendLine("         #sTimeoutFault := TRUE;");
            fb.AppendLine("         #sFaultCode := #sStep;");
            fb.AppendLine("         #qTimeoutFault := #sTimeoutFault;");
            fb.AppendLine("         #qFaultCode := #sFaultCode;");
            fb.AppendLine("         #qRunning := FALSE;");
            fb.AppendLine("         #sStep := " + steps[0].Id + ";");
            fb.AppendLine("         #qCurrentStep := #sStep;");
            fb.AppendLine("         RETURN;");
            fb.AppendLine("      END_IF;");
            fb.AppendLine("   END_REGION");
            fb.AppendLine();
            fb.AppendLine("   REGION State_Transition");
            fb.AppendLine("      CASE #sStep OF");
            for (int i = 0; i < steps.Count; i++)
            {
                var st = steps[i];
                int autoNext = st.NextId >= 0 ? st.NextId : (i + 1 < steps.Count ? steps[i + 1].Id : steps[0].Id);
                fb.AppendLine("         " + st.Id + ": // " + st.Name + " - " + st.Desc);
                if (i == 0)
                {
                    fb.AppendLine("            IF #sStartEdge THEN");
                    fb.AppendLine("               #sStep := " + autoNext + ";");
                    fb.AppendLine("            END_IF;");
                }
                else
                {
                    fb.AppendLine("            // TODO: 在此编写当前步输出动作");
                    fb.AppendLine("            IF #iStepPermissive THEN");
                    fb.AppendLine("               #sStep := " + autoNext + ";");
                    fb.AppendLine("            END_IF;");
                }
            }
            fb.AppendLine("         ELSE");
            fb.AppendLine("            #sStep := " + steps[0].Id + ";");
            fb.AppendLine("            #qRunning := FALSE;");
            fb.AppendLine("            #sFaultCode := 9999;");
            fb.AppendLine("            #qFaultCode := #sFaultCode;");
            fb.AppendLine("      END_CASE;");
            fb.AppendLine("      #qRunning := (#sStep <> " + steps[0].Id + ");");
            fb.AppendLine("      #qCurrentStep := #sStep;");
            fb.AppendLine("   END_REGION");
            fb.AppendLine("END_FUNCTION_BLOCK");

            var db = new StringBuilder();
            db.AppendLine("DATA_BLOCK \"" + dbName + "\"");
            db.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            db.AppendLine("VERSION : 0.1");
            db.AppendLine("\"" + fbName + "\"");
            db.AppendLine("BEGIN");
            db.AppendLine("END_DATA_BLOCK");

            var sources = new[]
            {
                new { name = fbName + ".scl", language = "SCL", code = fb.ToString() },
                new { name = dbName + ".db", language = "DB", code = db.ToString() }
            };

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "state_machine",
                stepCount = steps.Count, idleStep = steps[0].Id,
                controlNotes = "普通顺控示例。停止、复位和故障优先，需重新触发启动上升沿。暂停会重置当前步计时，工作步超时先记录原步号再回待机。示例不实现安全功能。",
                sources,
                hmiTextListEntries = steps.Select(s => new { value = s.Id, name = s.Name, text = s.Desc }).ToArray(),
                nativeCompileVerified = false,
                nextStep = "将 sources 传入 lint_scl_v16 的 files 预检。原生模式使用 plc_batch_generate_sources（dryRun=true）预览，核对差异并获授权后才应用。"
            });
        }

        // ==================== 2. 多设备 UDT + 多重背景 FB + DB + 变量表 + 监控表 ====================
        private static JsonElement BuildDeviceArray(JsonElement args)
        {
            string group = SanitizeIdent(GetString(args, "groupName", "Line1"), "Line1");
            string devType = GetString(args, "deviceType", "motor").Trim().ToLowerInvariant();
            if (devType != "motor" && devType != "valve" && devType != "cylinder" && devType != "analog_ai")
                throw new ArgumentException("deviceType 仅支持 motor、valve、cylinder、analog_ai。");
            string namingMode = GetString(args, "namingMode", "group");
            if (namingMode != "group" && namingMode != "legacy")
                throw new ArgumentException("device_array 的 namingMode 应为 group 或 legacy。");
            string prefix = namingMode == "group" ? group + "_" : "";
            bool isAnalog = devType == "analog_ai";
            int watchPageIndex = Nonnegative(args, "watchPageIndex");
            string culture = GetString(args, "culture", "zh-CN");
            string tagTableName = GetString(args, "tagTableName", "Tags_" + group);
            string watchTableName = GetString(args, "watchTableName", "Watch_" + group);

            if (!args.TryGetProperty("devices", out var devsEl) || devsEl.ValueKind != JsonValueKind.Array || devsEl.GetArrayLength() == 0)
                throw new ArgumentException("device_array 模式需要非空 devices 数组。");

            var devices = new List<(string Name, string Desc, string DiRun, string DiFault, string DoCmd, string AiRaw, double Min, double Max)>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devsEl.EnumerateArray())
            {
                if (devices.Count >= 256) throw new ArgumentException("devices 不能超过 256 台。");
                string label = $"devices[{devices.Count}]";
                CheckFields(d, label, isAnalog ? "name description aiRaw scaleMin scaleMax" : "name description diRun diFault doCmd");
                string nm = SanitizeIdent(GetString(d, "name", ""), "");
                if (nm.Length == 0 || !seenNames.Add(nm))
                    throw new ArgumentException("devices 中每台设备必须具有唯一的 name。");
                if (nm.Length + "inst_".Length > 128)
                    throw new ArgumentException(label + ".name 加上实例前缀 inst_ 后超过 128 个字符。");
                string Address(string field, string kind)
                {
                    string addr = GetString(d, field, "").Trim();
                    if (addr.Length != 0) ValidateIoKind(addr, kind, label + "." + field + " " + addr);
                    return addr;
                }
                double min = GetDouble(d, "scaleMin", 0), max = GetDouble(d, "scaleMax", 100);
                if (isAnalog) CheckScale(min, max, label);
                devices.Add((nm, EscapeComment(GetString(d, "description", nm)), Address("diRun", "DI"),
                    Address("diFault", "DI"), Address("doCmd", "DO"), Address("aiRaw", "AI"), min, max));
            }

            string udtName = "UDT_" + char.ToUpperInvariant(devType[0]) + devType.Substring(1) + "_" + group;
            string unitFbName = "FB_" + prefix + char.ToUpperInvariant(devType[0]) + devType.Substring(1) + "_Ctrl";
            string mgrFbName = "FB_" + group + "_Manager";
            string dbName = "DB_" + group + "_Data";
            if (new[] { udtName + ".udt", unitFbName + ".scl", mgrFbName + ".scl", dbName + ".db" }.Any(n => n.Length > 128))
                throw new ArgumentException("groupName 太长，生成的组内源码名称将超过 128 个字符。请缩短组名。");

            var udt = new StringBuilder();
            var unitFb = new StringBuilder();
            var mgrFb = new StringBuilder();
            var db = new StringBuilder();
            var tags = new List<LadV16TagTableBuilder.TagEntry>();
            var watchEntries = new List<LadV16WatchTable.WatchEntry>();

            // 生成 UDT
            udt.AppendLine("TYPE \"" + udtName + "\"");
            udt.AppendLine("VERSION : 0.1");
            udt.AppendLine("   STRUCT");
            if (isAnalog)
            {
                udt.AppendLine("      RawValue : Int;");
                udt.AppendLine("      ScaleMin : Real := 0.0;");
                udt.AppendLine("      ScaleMax : Real := 100.0;");
                udt.AppendLine("      EngValue : Real;");
                udt.AppendLine("      WireBreak : Bool;");
                udt.AppendLine("      OverRange : Bool;");
            }
            else
            {
                udt.AppendLine("      AutoCmd : Bool;");
                udt.AppendLine("      ManualMode : Bool;");
                udt.AppendLine("      ManualCmd : Bool;");
                udt.AppendLine("      InterlockOk : Bool := TRUE;");
                udt.AppendLine("      Reset : Bool;");
                udt.AppendLine("      FeedbackRun : Bool;");
                udt.AppendLine("      FeedbackFault : Bool;");
                udt.AppendLine("      CmdOut : Bool;");
                udt.AppendLine("      Running : Bool;");
                udt.AppendLine("      Fault : Bool;");
            }
            udt.AppendLine("   END_STRUCT;");
            udt.AppendLine("END_TYPE");

            // 生成单设备标准 FB
            unitFb.AppendLine("FUNCTION_BLOCK \"" + unitFbName + "\"");
            unitFb.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            unitFb.AppendLine("VERSION : 0.1");
            if (isAnalog)
            {
                unitFb.AppendLine("   VAR_INPUT");
                unitFb.AppendLine("      iRaw : Int;");
                unitFb.AppendLine("      iScaleMin : Real := 0.0;");
                unitFb.AppendLine("      iScaleMax : Real := 100.0;");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("   VAR_IN_OUT");
                unitFb.AppendLine("      ioData : \"" + udtName + "\";");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("   VAR_TEMP");
                unitFb.AppendLine("      tNorm : Real;");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("BEGIN");
                unitFb.AppendLine("   #ioData.RawValue := #iRaw;");
                unitFb.AppendLine("   #ioData.ScaleMin := #iScaleMin;");
                unitFb.AppendLine("   #ioData.ScaleMax := #iScaleMax;");
                unitFb.AppendLine("   #ioData.WireBreak := (#iRaw < -6912);");
                unitFb.AppendLine("   #ioData.OverRange := (#iRaw > 32511);");
                unitFb.AppendLine("   #tNorm := NORM_X(MIN := 0, VALUE := #iRaw, MAX := 27648);");
                unitFb.AppendLine("   #ioData.EngValue := SCALE_X(MIN := #iScaleMin, VALUE := #tNorm, MAX := #iScaleMax);");
                unitFb.AppendLine("END_FUNCTION_BLOCK");
            }
            else
            {
                unitFb.AppendLine("   VAR_INPUT");
                unitFb.AppendLine("      iFbRun : Bool;");
                unitFb.AppendLine("      iFbFault : Bool;");
                unitFb.AppendLine("      iFbTimeout : Time := T#3s;");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("   VAR_OUTPUT");
                unitFb.AppendLine("      qCmdOut : Bool;");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("   VAR_IN_OUT");
                unitFb.AppendLine("      ioData : \"" + udtName + "\";");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("   VAR");
                unitFb.AppendLine("      sFbTimer {InstructionName := 'TON_TIME'; LibVersion := '1.0'} : TON_TIME;");
                unitFb.AppendLine("      sReqRun : Bool;");
                unitFb.AppendLine("   END_VAR");
                unitFb.AppendLine("BEGIN");
                unitFb.AppendLine("   #ioData.FeedbackRun := #iFbRun;");
                unitFb.AppendLine("   #ioData.FeedbackFault := #iFbFault;");
                unitFb.AppendLine("   IF #ioData.Reset THEN");
                unitFb.AppendLine("      #ioData.Fault := FALSE;");
                unitFb.AppendLine("   END_IF;");
                unitFb.AppendLine("   IF #iFbFault THEN");
                unitFb.AppendLine("      #ioData.Fault := TRUE;");
                unitFb.AppendLine("   END_IF;");
                unitFb.AppendLine("   #sReqRun := ((#ioData.ManualMode AND #ioData.ManualCmd) OR (NOT #ioData.ManualMode AND #ioData.AutoCmd))");
                unitFb.AppendLine("               AND #ioData.InterlockOk AND NOT #ioData.Fault;");
                unitFb.AppendLine("   #sFbTimer(IN := (#sReqRun AND NOT #iFbRun), PT := #iFbTimeout);");
                unitFb.AppendLine("   IF #sFbTimer.Q THEN");
                unitFb.AppendLine("      #ioData.Fault := TRUE;");
                unitFb.AppendLine("      #sReqRun := FALSE;");
                unitFb.AppendLine("   END_IF;");
                unitFb.AppendLine("   #ioData.CmdOut := #sReqRun;");
                unitFb.AppendLine("   #ioData.Running := #iFbRun;");
                unitFb.AppendLine("   #qCmdOut := #sReqRun;");
                unitFb.AppendLine("END_FUNCTION_BLOCK");
            }

            // 生成全局数据 DB
            db.AppendLine("DATA_BLOCK \"" + dbName + "\"");
            db.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            db.AppendLine("VERSION : 0.1");
            db.AppendLine("NON_RETAIN");
            db.AppendLine("   VAR");
            foreach (var d in devices)
            {
                db.AppendLine("      " + d.Name + " : \"" + udtName + "\"; // " + d.Desc);
            }
            db.AppendLine("   END_VAR");
            db.AppendLine("BEGIN");
            db.AppendLine("END_DATA_BLOCK");

            // 生成多重背景管理 FB（同时组装 TagTable 与 WatchTable 条目）
            mgrFb.AppendLine("FUNCTION_BLOCK \"" + mgrFbName + "\"");
            mgrFb.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            mgrFb.AppendLine("VERSION : 0.1");
            mgrFb.AppendLine("   VAR");
            foreach (var d in devices)
            {
                mgrFb.AppendLine("      inst_" + d.Name + " : \"" + unitFbName + "\";");
            }
            mgrFb.AppendLine("   END_VAR");
            mgrFb.AppendLine("BEGIN");

            foreach (var d in devices)
            {
                watchEntries.Add(new LadV16WatchTable.WatchEntry { Kind = "comment", Comment = "=== " + d.Name + " (" + d.Desc + ") ===" });
                if (isAnalog)
                {
                    string rawSym = "AI_" + prefix + d.Name + "_Raw";
                    if (d.AiRaw.Length > 0)
                    {
                        tags.Add(new LadV16TagTableBuilder.TagEntry { Name = rawSym, Address = d.AiRaw, DataType = "Int", Comment = d.Desc + " 模拟量原始值" });
                    }
                    string rawArg = d.AiRaw.Length > 0 ? "\"" + rawSym + "\"" : "0";
                    mgrFb.AppendLine("   #inst_" + d.Name + "(iRaw := " + rawArg + ", iScaleMin := " + FormatReal(d.Min) + ", iScaleMax := " + FormatReal(d.Max) + ", ioData := \"" + dbName + "\"." + d.Name + ");");
                    watchEntries.Add(new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + dbName + "\"." + d.Name + ".EngValue", DisplayFormat = "Float", Comment = d.Desc + " 工程值" });
                    watchEntries.Add(new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + dbName + "\"." + d.Name + ".WireBreak", DisplayFormat = "Bool", Comment = d.Desc + " 断线" });
                }
                else
                {
                    string runSym = "DI_" + prefix + d.Name + "_Run";
                    string fltSym = "DI_" + prefix + d.Name + "_Fault";
                    string cmdSym = "DO_" + prefix + d.Name + "_Cmd";
                    if (d.DiRun.Length > 0) tags.Add(new LadV16TagTableBuilder.TagEntry { Name = runSym, Address = d.DiRun, DataType = "Bool", Comment = d.Desc + " 运行反馈" });
                    if (d.DiFault.Length > 0) tags.Add(new LadV16TagTableBuilder.TagEntry { Name = fltSym, Address = d.DiFault, DataType = "Bool", Comment = d.Desc + " 故障反馈" });
                    if (d.DoCmd.Length > 0) tags.Add(new LadV16TagTableBuilder.TagEntry { Name = cmdSym, Address = d.DoCmd, DataType = "Bool", Comment = d.Desc + " 启动命令" });

                    string runArg = d.DiRun.Length > 0 ? "\"" + runSym + "\"" : "FALSE";
                    string fltArg = d.DiFault.Length > 0 ? "\"" + fltSym + "\"" : "FALSE";
                    string cmdBind = d.DoCmd.Length > 0 ? ", qCmdOut => \"" + cmdSym + "\"" : "";
                    mgrFb.AppendLine("   #inst_" + d.Name + "(iFbRun := " + runArg + ", iFbFault := " + fltArg + ", ioData := \"" + dbName + "\"." + d.Name + cmdBind + ");");
                    watchEntries.Add(new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + dbName + "\"." + d.Name + ".CmdOut", DisplayFormat = "Bool", Comment = d.Desc + " 控制输出" });
                    watchEntries.Add(new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + dbName + "\"." + d.Name + ".Running", DisplayFormat = "Bool", Comment = d.Desc + " 运行状态" });
                    watchEntries.Add(new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + dbName + "\"." + d.Name + ".Fault", DisplayFormat = "Bool", Comment = d.Desc + " 故障状态" });
                }
            }
            mgrFb.AppendLine("END_FUNCTION_BLOCK");

            string? tagTableXml = null;
            if (tags.Count > 0)
            {
                tagTableXml = LadV16TagTableBuilder.BuildXml(tagTableName, tags, null, culture, true).xml;
            }
            // Never truncate the tail of a device group, or split its watch rows across tables.
            int entriesPerDevice = isAnalog ? 3 : 4;
            int devicesPerPage = 512 / entriesPerDevice;
            int watchPageCount = (devices.Count + devicesPerPage - 1) / devicesPerPage;
            if (watchPageIndex >= watchPageCount) throw new ArgumentException("watchPageIndex 有效范围为 0.." + (watchPageCount - 1) + "。");
            int firstDevice = watchPageIndex * devicesPerPage;
            var watchRows = watchEntries.Skip(firstDevice * entriesPerDevice).Take(devicesPerPage * entriesPerDevice).ToArray();
            if (watchPageCount > 1) watchTableName += "_" + (watchPageIndex + 1);
            string watchTableXml = LadV16WatchTable.BuildXml(watchTableName, watchRows, culture).xml;

            // 管理 FB 同时引用单设备 FB 和全局 DB。
            var sources = new[]
            {
                new { name = udtName + ".udt", language = "UDT", code = udt.ToString() },
                new { name = unitFbName + ".scl", language = "SCL", code = unitFb.ToString() },
                new { name = dbName + ".db", language = "DB", code = db.ToString() },
                new { name = mgrFbName + ".scl", language = "SCL", code = mgrFb.ToString() }
            };

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "device_array",
                deviceType = devType,
                groupName = group,
                namingMode,
                unitFbName,
                deviceCount = devices.Count,
                sources,
                tagTableName = tags.Count > 0 ? tagTableName : null,
                tagCount = tags.Count,
                tagTableXml,
                watchTableName,
                watchTableXml,
                watchEntries = GetString(args, "outputPart", "all") == "watchEntries" ? watchRows : null,
                watchPage = new {
                    index = watchPageIndex, count = watchPageCount, firstDeviceIndex = firstDevice,
                    deviceCount = watchRows.Length / entriesPerDevice, entryCount = watchRows.Length,
                    hasMore = watchPageIndex + 1 < watchPageCount,
                    nextIndex = watchPageIndex + 1 < watchPageCount ? (int?)(watchPageIndex + 1) : null
                },
                nativeCompileVerified = false,
                nextStep = (namingMode == "legacy" ? "旧命名在多组间可能重复，导入前请核对同名块与变量。" : "") +
                    (watchPageCount > 1 ? "按 watchPage.nextIndex 传入 watchPageIndex，收齐全部监控表。每页源码和变量表相同，只需处理一次。" : "") +
                    "变量表先用 plc_preview_xml_import 预览。源码已按 UDT→单设备 FB→全局 DB→管理 FB 排序，请用 plc_batch_generate_sources（dryRun=true）预览源码。监控表请用 outputPart=watchEntries 取得条目，交给 plc_create_watch_table（dryRun=true）预览。核对差异并获授权后才应用。"
            });
        }

        // ==================== 3. 电气 I/O 映射块 ====================
        private static JsonElement BuildIoMapping(JsonElement args)
        {
            string fbName = SanitizeIdent(GetString(args, "blockName", "FB_IO_Mapping"), "FB_IO_Mapping");
            string dbName = SanitizeIdent(GetString(args, "dbName", "DB_IO"), "DB_IO");
            string culture = GetString(args, "culture", "zh-CN");
            string tagTableName = GetString(args, "tagTableName", "Tags_IO");

            var points = new List<(string Name, string Kind, string Desc, int DebounceMs, bool Invert, double Min, double Max, bool Word)>();
            var tagEntries = new List<LadV16TagTableBuilder.TagEntry>();
            var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddPoint(LadV16TagTableBuilder.TagEntry tag, string location, string kind, int debounce, bool invert, double min, double max)
            {
                if (points.Count >= 512) throw new ArgumentException("io_mapping 最多支持 512 个点。");
                string name = tag.Name.Trim();
                if (name.Length == 0 || SanitizeIdent(name, "") != name)
                    throw new ArgumentException(location + " 需要有效的 SCL 变量名 name。");
                string address = LadV16Io.NormalizeAddress(tag.Address);
                string label = location + " " + name + " " + address;
                kind = ValidateIoKind(address, kind, label);
                bool analog = kind == "AI" || kind == "AO";
                string type = tag.DataType.Trim();
                if (type.Length == 0) type = analog ? "Int" : "Bool";
                bool word = string.Equals(type, "Word", StringComparison.OrdinalIgnoreCase);
                if (analog ? !word && !string.Equals(type, "Int", StringComparison.OrdinalIgnoreCase)
                           : !string.Equals(type, "Bool", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(label + " 的 dataType 不匹配。数字量使用 Bool，模拟量原始值使用 Int 或 Word。");
                if (kind != "DI" && (debounce > 0 || invert))
                    throw new ArgumentException(label + " 只有 DI 支持 debounceMs 和 invert。");
                if (analog) CheckScale(min, max, label);
                else if (min != 0 || max != 100) throw new ArgumentException(label + " 只有 AI/AO 支持量程。");
                string[] suffixes = kind switch {
                    "AI" => new[] { "_Eng", "_WireBreak" }, "AO" => new[] { "_Sp" },
                    "DO" => new[] { "_Cmd", "_ForceManual" }, _ => new[] { "" }
                };
                foreach (string suffix in suffixes)
                    if ((name + suffix).Length > 128 || !members.Add(name + suffix))
                        throw new ArgumentException(label + " 生成的 DB 成员重复或过长 " + name + suffix);
                tag.Address = address;
                tag.Name = name;
                tag.DataType = analog ? word ? "Word" : "Int" : "Bool";
                points.Add((name, kind, EscapeComment(tag.Comment), debounce, invert, min, max, word));
                tagEntries.Add(tag);
            }

            string csv = GetString(args, "ioCsv", "");
            if (args.TryGetProperty("points", out var ptsEl))
            {
                if (!string.IsNullOrWhiteSpace(csv)) throw new ArgumentException("请在 points 和 ioCsv 中只选择一种点表来源。");
                if (ptsEl.ValueKind != JsonValueKind.Array) throw new ArgumentException("points 必须为数组。");
                foreach (var p in ptsEl.EnumerateArray())
                {
                    string label = $"points[{points.Count}]";
                    CheckFields(p, label, "name address dataType kind description comment debounceMs invert scaleMin scaleMax externalAccessible externalVisible externalWritable");
                    string name = GetString(p, "name", "");
                    if (p.TryGetProperty("description", out _) && p.TryGetProperty("comment", out _))
                        throw new ArgumentException(label + " 请只保留 description 或 comment。");
                    var tag = new LadV16TagTableBuilder.TagEntry {
                        Name = name, Address = GetString(p, "address", ""), DataType = GetString(p, "dataType", ""),
                        Comment = GetString(p, "description", GetString(p, "comment", name)),
                        ExternalAccessible = GetBool(p, "externalAccessible", true), ExternalVisible = GetBool(p, "externalVisible", true),
                        ExternalWritable = GetBool(p, "externalWritable", true)
                    };
                    AddPoint(tag, label, GetString(p, "kind", ""), Nonnegative(p, "debounceMs"), GetBool(p, "invert", false),
                        GetDouble(p, "scaleMin", 0), GetDouble(p, "scaleMax", 100));
                }
            }
            else if (!string.IsNullOrWhiteSpace(csv))
            {
                if (csv.Length > 1024 * 1024) throw new ArgumentException("ioCsv 最多支持 1048576 个字符。");
                LadV16TagTableBuilder.ParseTagsFromCsv(csv, (tag, line, field) => {
                    string label = $"CSV 第 {line} 行";
                    double Scale(string key, double fallback)
                    {
                        if (field(key) == "") return fallback;
                        if (!double.TryParse(field(key), NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                            throw new ArgumentException(label + " " + key + " 必须为数字。");
                        return number;
                    }
                    int debounce = 0;
                    if (field("debounceMs") != "" && !int.TryParse(field("debounceMs"), NumberStyles.None, CultureInfo.InvariantCulture, out debounce))
                        throw new ArgumentException(label + " debounceMs 必须为非负整数。");
                    bool invert = field("invert").ToLowerInvariant() switch {
                        "true" or "1" or "是" or "yes" => true, "false" or "0" or "否" or "no" or "" => false,
                        _ => throw new ArgumentException(label + " invert 需要 true/false、1/0 或 是/否。")
                    };
                    AddPoint(tag, label, field("kind"), debounce, invert, Scale("scaleMin", 0), Scale("scaleMax", 100));
                });
            }

            if (points.Count == 0)
                throw new ArgumentException("io_mapping 模式需要提供非空 points 数组或 ioCsv 点表。");

            var db = new StringBuilder();
            db.AppendLine("DATA_BLOCK \"" + dbName + "\"");
            db.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            db.AppendLine("VERSION : 0.1");
            db.AppendLine("NON_RETAIN");
            db.AppendLine("   VAR");
            foreach (var p in points)
            {
                if (p.Kind == "AI")
                {
                    db.AppendLine("      " + p.Name + "_Eng : Real; // " + p.Desc);
                    db.AppendLine("      " + p.Name + "_WireBreak : Bool;");
                }
                else if (p.Kind == "AO")
                {
                    db.AppendLine("      " + p.Name + "_Sp : Real; // " + p.Desc);
                }
                else if (p.Kind == "DO")
                {
                    db.AppendLine("      " + p.Name + "_Cmd : Bool; // " + p.Desc);
                    db.AppendLine("      " + p.Name + "_ForceManual : Bool;");
                }
                else
                {
                    db.AppendLine("      " + p.Name + " : Bool; // " + p.Desc);
                }
            }
            db.AppendLine("   END_VAR");
            db.AppendLine("BEGIN");
            db.AppendLine("END_DATA_BLOCK");

            var fb = new StringBuilder();
            fb.AppendLine("FUNCTION_BLOCK \"" + fbName + "\"");
            fb.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            fb.AppendLine("VERSION : 0.1");
            fb.AppendLine("   VAR_INPUT");
            fb.AppendLine("      iEmergencyStopOk : Bool := TRUE;");
            fb.AppendLine("      iManualEnable : Bool := FALSE;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR");
            foreach (var p in points.Where(x => x.Kind == "DI" && x.DebounceMs > 0))
            {
                fb.AppendLine("      ton_" + p.Name + " {InstructionName := 'TON_TIME'; LibVersion := '1.0'} : TON_TIME;");
            }
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR_TEMP");
            fb.AppendLine("      tNorm : Real;");
            fb.AppendLine("      tClamped : Real;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("BEGIN");

            fb.AppendLine("   REGION DI_Mapping");
            foreach (var p in points.Where(x => x.Kind == "DI"))
            {
                string expr = p.Invert ? "(NOT \"" + p.Name + "\")" : "\"" + p.Name + "\"";
                if (p.DebounceMs > 0)
                {
                    fb.AppendLine("      #ton_" + p.Name + "(IN := " + expr + ", PT := T#" + p.DebounceMs + "ms);");
                    fb.AppendLine("      \"" + dbName + "\"." + p.Name + " := #ton_" + p.Name + ".Q;");
                }
                else
                {
                    fb.AppendLine("      \"" + dbName + "\"." + p.Name + " := " + expr + ";");
                }
            }
            fb.AppendLine("   END_REGION");

            fb.AppendLine("   REGION AI_Mapping");
            foreach (var p in points.Where(x => x.Kind == "AI"))
            {
                string raw = p.Word ? "WORD_TO_INT(\"" + p.Name + "\")" : "\"" + p.Name + "\"";
                fb.AppendLine("      \"" + dbName + "\"." + p.Name + "_WireBreak := (" + raw + " < -6912) OR (" + raw + " > 32511);");
                fb.AppendLine("      #tNorm := NORM_X(MIN := 0, VALUE := " + raw + ", MAX := 27648);");
                fb.AppendLine("      \"" + dbName + "\"." + p.Name + "_Eng := SCALE_X(MIN := " + FormatReal(p.Min) + ", VALUE := #tNorm, MAX := " + FormatReal(p.Max) + ");");
            }
            fb.AppendLine("   END_REGION");

            fb.AppendLine("   REGION DO_Mapping");
            foreach (var p in points.Where(x => x.Kind == "DO"))
            {
                fb.AppendLine("      \"" + p.Name + "\" := #iEmergencyStopOk AND (\"" + dbName + "\"." + p.Name + "_Cmd OR (#iManualEnable AND \"" + dbName + "\"." + p.Name + "_ForceManual));");
            }
            fb.AppendLine("   END_REGION");

            fb.AppendLine("   REGION AO_Mapping");
            foreach (var p in points.Where(x => x.Kind == "AO"))
            {
                fb.AppendLine("      #tClamped := LIMIT(MN := " + FormatReal(p.Min) + ", IN := \"" + dbName + "\"." + p.Name + "_Sp, MX := " + FormatReal(p.Max) + ");");
                fb.AppendLine("      #tNorm := NORM_X(MIN := " + FormatReal(p.Min) + ", VALUE := #tClamped, MAX := " + FormatReal(p.Max) + ");");
                string raw = "REAL_TO_INT(SCALE_X(MIN := REAL#0.0, VALUE := #tNorm, MAX := REAL#27648.0))";
                fb.AppendLine("      \"" + p.Name + "\" := " + (p.Word ? "INT_TO_WORD(" + raw + ")" : raw) + ";");
            }
            fb.AppendLine("   END_REGION");
            fb.AppendLine("END_FUNCTION_BLOCK");

            string tagTableXml = LadV16TagTableBuilder.BuildXml(tagTableName, tagEntries, null, culture, true).xml;

            var sources = new[]
            {
                new { name = dbName + ".db", language = "DB", code = db.ToString() },
                new { name = fbName + ".scl", language = "SCL", code = fb.ToString() }
            };

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "io_mapping",
                pointCount = points.Count,
                sources,
                tagTableName,
                tagTableXml,
                nativeCompileVerified = false
            });
        }

        private static string ValidateIoKind(string address, string kind, string label)
        {
            kind = kind.Trim().ToUpperInvariant();
            if (!LadV16ProductionAudit.TryParseMemoryBitRange(address, out char area, out long start, out long end) ||
                (end - start != 0 && end - start != 15))
                throw new ArgumentException(label + " 需要位地址或 16 位模拟量原始地址，如 %I0.0、%QW2。");
            if (kind == "" && area == 'M') throw new ArgumentException(label + " M 区没有硬件方向，请显式指定 kind。");
            bool output = area == 'Q' || area == 'M' && (kind == "DO" || kind == "AO");
            string inferred = (end == start ? "D" : "A") + (output ? "O" : "I");
            if (kind != "" && kind != inferred)
                throw new ArgumentException(label + " 与 kind=" + kind + " 不匹配，按地址应为 " + inferred + "。");
            return inferred;
        }

        private static void CheckScale(double min, double max, string label)
        {
            if (double.IsNaN(min) || double.IsNaN(max) || Math.Abs(min) > float.MaxValue || Math.Abs(max) > float.MaxValue ||
                (float)min >= (float)max || (min != 0 && (float)min == 0) || (max != 0 && (float)max == 0))
                throw new ArgumentException(label + " 量程必须可以表示为 REAL，且 scaleMin < scaleMax。");
        }

        // ==================== 4. 报警矩阵生成器 ====================
        private static JsonElement BuildAlarmMatrix(JsonElement args)
        {
            string fbName = SanitizeIdent(GetString(args, "blockName", "FB_AlarmManager"), "FB_AlarmManager");
            string dbName = SanitizeIdent(GetString(args, "dbName", "DB_Alarms"), "DB_Alarms");

            if (!args.TryGetProperty("alarms", out var alarmsEl) || alarmsEl.ValueKind != JsonValueKind.Array || alarmsEl.GetArrayLength() == 0)
                throw new ArgumentException("alarm_matrix 模式需要非空 alarms 数组。");

            var alarms = new List<(int Index, string Name, string Trigger, string Severity, bool Latch, int DelayMs, string Message)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int idx = 0;
            foreach (var a in alarmsEl.EnumerateArray())
            {
                if (idx >= 256) throw new ArgumentException("alarms 不能超过 256 条。");
                CheckFields(a, $"alarms[{idx}]", "name triggerSymbol severity latch delayMs message");
                string nm = SanitizeIdent(GetString(a, "name", "Alarm_" + (idx + 1)), "Alarm_" + (idx + 1));
                if (new[] { "AnyFault", "AnyWarning", "AlarmWords" }.Contains(nm, StringComparer.OrdinalIgnoreCase))
                    throw new ArgumentException("报警名称与生成的 DB 字段冲突 " + nm);
                if (!seen.Add(nm)) throw new ArgumentException("alarms 存在重复报警名: " + nm);
                string trig = GetString(a, "triggerSymbol", "").Trim();
                if (trig.Length == 0 || trig.Length > 1024 || trig.Any(char.IsControl) || trig.Contains(";") ||
                    trig.Contains("//") || trig.Contains("(*") || trig.Contains("*)") || trig.Contains(":="))
                    throw new ArgumentException($"alarms[{idx}].triggerSymbol 必须提供单行布尔表达式，不包含赋值、分号或注释。");
                string sev = GetString(a, "severity", "Fault").Trim().ToLowerInvariant() switch {
                    "fault" => "Fault", "warning" => "Warning",
                    _ => throw new ArgumentException($"alarms[{idx}].severity 仅支持 Fault 或 Warning。")
                };
                bool latch = GetBool(a, "latch", true);
                int delayMs = Nonnegative(a, "delayMs");
                string msg = EscapeComment(GetString(a, "message", nm));
                alarms.Add((idx, nm, trig, sev, latch, delayMs, msg));
                idx++;
            }

            int wordCount = Math.Max(1, (alarms.Count + 15) / 16);

            var db = new StringBuilder();
            db.AppendLine("DATA_BLOCK \"" + dbName + "\"");
            db.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            db.AppendLine("VERSION : 0.1");
            db.AppendLine("NON_RETAIN");
            db.AppendLine("   VAR");
            db.AppendLine("      AnyFault : Bool;");
            db.AppendLine("      AnyWarning : Bool;");
            db.AppendLine("      AlarmWords : Array[0.." + (wordCount - 1) + "] of Word;");
            foreach (var a in alarms)
            {
                db.AppendLine("      " + a.Name + " : Bool; // [" + a.Severity + "] " + a.Message);
            }
            db.AppendLine("   END_VAR");
            db.AppendLine("BEGIN");
            db.AppendLine("END_DATA_BLOCK");

            var fb = new StringBuilder();
            fb.AppendLine("FUNCTION_BLOCK \"" + fbName + "\"");
            fb.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            fb.AppendLine("VERSION : 0.1");
            fb.AppendLine("   VAR_INPUT");
            fb.AppendLine("      iAckAll : Bool;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR");
            foreach (var a in alarms.Where(x => x.DelayMs > 0))
            {
                fb.AppendLine("      ton_" + a.Name + " {InstructionName := 'TON_TIME'; LibVersion := '1.0'} : TON_TIME;");
            }
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR_TEMP");
            fb.AppendLine("      tAnyFault : Bool;");
            fb.AppendLine("      tAnyWarning : Bool;");
            fb.AppendLine("      tTrig : Bool;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("BEGIN");
            fb.AppendLine("   #tAnyFault := FALSE;");
            fb.AppendLine("   #tAnyWarning := FALSE;");
            for (int w = 0; w < wordCount; w++)
                fb.AppendLine("   \"" + dbName + "\".AlarmWords[" + w + "] := W#16#0000;");

            foreach (var a in alarms)
            {
                int wIdx = a.Index / 16;
                int bIdx = a.Index % 16;
                if (a.DelayMs > 0)
                {
                    fb.AppendLine("   #ton_" + a.Name + "(IN := " + a.Trigger + ", PT := T#" + a.DelayMs + "ms);");
                    fb.AppendLine("   #tTrig := #ton_" + a.Name + ".Q;");
                }
                else
                {
                    fb.AppendLine("   #tTrig := " + a.Trigger + ";");
                }

                if (a.Latch)
                {
                    fb.AppendLine("   IF #tTrig THEN");
                    fb.AppendLine("      \"" + dbName + "\"." + a.Name + " := TRUE;");
                    fb.AppendLine("   ELSIF #iAckAll THEN");
                    fb.AppendLine("      \"" + dbName + "\"." + a.Name + " := FALSE;");
                    fb.AppendLine("   END_IF;");
                }
                else
                {
                    fb.AppendLine("   \"" + dbName + "\"." + a.Name + " := #tTrig;");
                }

                fb.AppendLine("   \"" + dbName + "\".AlarmWords[" + wIdx + "].%X" + bIdx + " := \"" + dbName + "\"." + a.Name + ";");
                if (string.Equals(a.Severity, "Fault", StringComparison.OrdinalIgnoreCase))
                    fb.AppendLine("   IF \"" + dbName + "\"." + a.Name + " THEN #tAnyFault := TRUE; END_IF;");
                else if (string.Equals(a.Severity, "Warning", StringComparison.OrdinalIgnoreCase))
                    fb.AppendLine("   IF \"" + dbName + "\"." + a.Name + " THEN #tAnyWarning := TRUE; END_IF;");
            }

            fb.AppendLine("   \"" + dbName + "\".AnyFault := #tAnyFault;");
            fb.AppendLine("   \"" + dbName + "\".AnyWarning := #tAnyWarning;");
            fb.AppendLine("END_FUNCTION_BLOCK");

            var sources = new[]
            {
                new { name = dbName + ".db", language = "DB", code = db.ToString() },
                new { name = fbName + ".scl", language = "SCL", code = fb.ToString() }
            };

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "alarm_matrix",
                alarmCount = alarms.Count,
                alarmWordCount = wordCount,
                sources,
                hmiDiscreteAlarms = alarms.Select(a => new
                {
                    alarmId = a.Index + 1,
                    name = a.Name,
                    severity = a.Severity,
                    triggerTag = "\"" + dbName + "\".AlarmWords[" + (a.Index / 16) + "]",
                    triggerBit = a.Index % 16,
                    message = a.Message
                }).ToArray(),
                nativeCompileVerified = false
            });
        }

        // ==================== 5. PLCSIM 自动化 SIL 测试台 ====================
        private static void RegisterPorts(Dictionary<string, string> values, Dictionary<string, string> ports)
        {
            if (values.Count > 128 || values.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count)
                throw new ArgumentException("Duplicate or excessive test ports.");
            foreach (var pair in values)
            {
                string literal = pair.Value.Trim();
                if (literal.Length > 256 || !Regex.IsMatch(literal,
                    @"\A(?:true|false|[+-]?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|(?:T|TIME)#[+-]?(?:\d+(?:ms|d|h|m|s))+|'[^'\r\n]*')\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)))
                    throw new ArgumentException("Use a scalar SCL test literal for " + pair.Key);
                string type = InferSclType(literal);
                if (type == "Int" && !short.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)) type = "DInt";
                if (type == "DInt" && !int.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    throw new ArgumentException("Integer outside DInt range: " + pair.Key);
                if (type == "Real" && (!float.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out float number)
                    || float.IsInfinity(number) || float.IsNaN(number)))
                    throw new ArgumentException("REAL literal is out of range: " + pair.Key);
                if (ports.TryGetValue(pair.Key, out string? integerType) && (type == "Int" || type == "DInt") &&
                    (integerType == "Int" || integerType == "DInt"))
                {
                    if (type == "DInt") ports[pair.Key] = type;
                    continue;
                }
                if (ports.TryGetValue(pair.Key, out string? previous) && previous != type)
                    throw new ArgumentException("Use the same literal type across cases: " + pair.Key);
                ports[pair.Key] = type;
            }
        }

        private static JsonElement BuildSilTestBench(JsonElement args)
        {
            string targetBlock = GetString(args, "targetBlockName", "").Trim();
            if (SanitizeIdent(targetBlock, "") != targetBlock)
                throw new ArgumentException("targetBlockName 必须是原始可用的 SCL 标识符，不能自动改名。");
            if (targetBlock.Length == 0)
                throw new ArgumentException("sil_testbench 模式必须提供 targetBlockName。");
            string targetType = GetString(args, "targetBlockType", "FB").ToUpperInvariant();
            if (targetType != "FB" && targetType != "FC")
                throw new ArgumentException("targetBlockType 仅支持 FB 或 FC。");
            string tbName = SanitizeIdent(GetString(args, "testBenchName", "FB_TestBench_" + targetBlock), "FB_TestBench_" + targetBlock);
            string resDbName = SanitizeIdent(GetString(args, "resultDbName", "DB_TestResult_" + targetBlock), "DB_TestResult_" + targetBlock);
            string culture = GetString(args, "culture", "zh-CN");

            if (!args.TryGetProperty("cases", out var casesEl) || casesEl.ValueKind != JsonValueKind.Array || casesEl.GetArrayLength() == 0)
                throw new ArgumentException("sil_testbench 模式需要非空 cases 测试用例数组。");

            LadV16CaseReview.Validate(casesEl);
            var cases = new List<(string Name, Dictionary<string, string> Inputs, int SettleCycles, Dictionary<string, string> Expect)>();
            var allInputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var allOutputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int cIdx = 0;
            foreach (var c in casesEl.EnumerateArray())
            {
                CheckFields(c, $"cases[{cIdx}]", "name inputs settleCycles expect");
                cIdx++;
                string cname = EscapeComment(GetString(c, "name", "Case_" + cIdx));
                int settle = Math.Max(1, GetInt(c, "settleCycles", 1));
                var ins = ReadValueMap(c, "inputs");
                var exps = ReadValueMap(c, "expect");
                RegisterPorts(ins, allInputs);
                RegisterPorts(exps, allOutputs);
                cases.Add((cname, ins, settle, exps));
            }

            if (allInputs.Count > 128 || allOutputs.Count > 128)
                throw new ArgumentException("Use up to 128 unique input and output ports across all cases.");
            if (allInputs.Keys.Intersect(allOutputs.Keys, StringComparer.OrdinalIgnoreCase).Any() ||
                allInputs.Keys.Concat(allOutputs.Keys).Any(k => k.Length > 100 || SanitizeIdent(k, "") != k))
                throw new ArgumentException("Use distinct SCL input/output identifiers up to 100 characters.");
            foreach (var tc in cases)
                if (tc.Inputs.Count != allInputs.Count || !tc.Inputs.Keys.All(allInputs.ContainsKey))
                    throw new ArgumentException("Every case must explicitly set every input. Do not inherit stale stimulus.");

            var db = new StringBuilder();
            db.AppendLine("DATA_BLOCK \"" + resDbName + "\"");
            db.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            db.AppendLine("VERSION : 0.1");
            db.AppendLine("NON_RETAIN");
            db.AppendLine("   VAR");
            db.AppendLine("      StartTest : Bool;");
            db.AppendLine("      Done : Bool;");
            db.AppendLine("      AllPassed : Bool;");
            db.AppendLine("      PassCount : Int;");
            db.AppendLine("      FailCount : Int;");
            db.AppendLine("      FailedCaseIndex : Int;");
            db.AppendLine("      CurrentCaseIndex : Int;");
            foreach (var output in allOutputs)
                db.AppendLine($"      Actual_{SanitizeIdent(output.Key, "out")} : Array[1..{cases.Count}] of {output.Value};");
            db.AppendLine("   END_VAR");
            db.AppendLine("BEGIN");
            db.AppendLine("END_DATA_BLOCK");

            var fb = new StringBuilder();
            fb.AppendLine("FUNCTION_BLOCK \"" + tbName + "\"");
            fb.AppendLine("{ S7_Optimized_Access := 'TRUE' }");
            fb.AppendLine("VERSION : 0.1");
            fb.AppendLine("   VAR");
            if (targetType == "FB")
                fb.AppendLine("      dut : \"" + targetBlock + "\";");
            foreach (var kv in allInputs)
                fb.AppendLine("      in_" + SanitizeIdent(kv.Key, "in") + " : " + kv.Value + ";");
            foreach (var kv in allOutputs)
                fb.AppendLine("      out_" + SanitizeIdent(kv.Key, "out") + " : " + kv.Value + ";");
            fb.AppendLine("      sCase : Int := 0;");
            fb.AppendLine("      sCycle : Int := 0;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("   VAR_TEMP");
            fb.AppendLine("      tCaseOk : Bool;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("BEGIN");
            fb.AppendLine("   IF NOT \"" + resDbName + "\".StartTest THEN");
            fb.AppendLine("      #sCase := 0;");
            fb.AppendLine("      #sCycle := 0;");
            fb.AppendLine("      \"" + resDbName + "\".Done := FALSE;");
            fb.AppendLine("      \"" + resDbName + "\".AllPassed := FALSE;");
            fb.AppendLine("      \"" + resDbName + "\".PassCount := 0;");
            fb.AppendLine("      \"" + resDbName + "\".FailCount := 0;");
            fb.AppendLine("      \"" + resDbName + "\".FailedCaseIndex := 0;");
            fb.AppendLine("      \"" + resDbName + "\".CurrentCaseIndex := 0;");
            fb.AppendLine("      RETURN;");
            fb.AppendLine("   END_IF;");
            fb.AppendLine("   IF \"" + resDbName + "\".Done THEN RETURN; END_IF;");
            fb.AppendLine("   IF #sCase = 0 THEN #sCase := 1; #sCycle := 0; END_IF;");
            fb.AppendLine("   \"" + resDbName + "\".CurrentCaseIndex := #sCase;");
            fb.AppendLine();
            fb.AppendLine("   // 1. 施加当前测试用例激励");
            fb.AppendLine("   CASE #sCase OF");
            for (int i = 0; i < cases.Count; i++)
            {
                fb.AppendLine("      " + (i + 1) + ": // " + cases[i].Name);
                foreach (var kv in cases[i].Inputs)
                    fb.AppendLine("         #in_" + SanitizeIdent(kv.Key, "in") + " := " + kv.Value + ";");
            }
            fb.AppendLine("      ELSE");
            fb.AppendLine("         \"" + resDbName + "\".Done := TRUE;");
            fb.AppendLine("         \"" + resDbName + "\".AllPassed := (\"" + resDbName + "\".FailCount = 0);");
            fb.AppendLine("         RETURN;");
            fb.AppendLine("   END_CASE;");
            fb.AppendLine();
            fb.AppendLine("   // 2. 调用被测对象 (DUT)");
            var callArgs = new List<string>();
            foreach (var kv in allInputs) callArgs.Add(kv.Key + " := #in_" + SanitizeIdent(kv.Key, "in"));
            foreach (var kv in allOutputs) callArgs.Add(kv.Key + " => #out_" + SanitizeIdent(kv.Key, "out"));
            string callTarget = targetType == "FB" ? "#dut" : "\"" + targetBlock + "\"";
            fb.AppendLine("   " + callTarget + "(" + string.Join(", ", callArgs) + ");");
            fb.AppendLine("   #sCycle := #sCycle + 1;");
            fb.AppendLine();
            fb.AppendLine("   // 3. 等待稳定扫描周期并断言期望输出");
            fb.AppendLine("   CASE #sCase OF");
            for (int i = 0; i < cases.Count; i++)
            {
                var tc = cases[i];
                fb.AppendLine("      " + (i + 1) + ": // " + tc.Name);
                fb.AppendLine("         IF #sCycle >= " + tc.SettleCycles + " THEN");
                foreach (var output in allOutputs)
                {
                    string id = SanitizeIdent(output.Key, "out");
                    fb.AppendLine($"            \"{resDbName}\".Actual_{id}[{i + 1}] := #out_{id};");
                }
                string cond = string.Join(" AND ", tc.Expect.Select(kv => "(#out_" + SanitizeIdent(kv.Key, "out") + " = " + kv.Value + ")"));
                fb.AppendLine("            #tCaseOk := " + cond + ";");
                fb.AppendLine("            IF #tCaseOk THEN");
                fb.AppendLine("               \"" + resDbName + "\".PassCount := \"" + resDbName + "\".PassCount + 1;");
                fb.AppendLine("            ELSE");
                fb.AppendLine("               \"" + resDbName + "\".FailCount := \"" + resDbName + "\".FailCount + 1;");
                fb.AppendLine("               IF \"" + resDbName + "\".FailedCaseIndex = 0 THEN \"" + resDbName + "\".FailedCaseIndex := " + (i + 1) + "; END_IF;");
                fb.AppendLine("            END_IF;");
                fb.AppendLine("            #sCase := #sCase + 1;");
                fb.AppendLine("            #sCycle := 0;");
                fb.AppendLine("         END_IF;");
            }
            fb.AppendLine("      ELSE");
            fb.AppendLine("         \"" + resDbName + "\".Done := TRUE;");
            fb.AppendLine("         \"" + resDbName + "\".AllPassed := (\"" + resDbName + "\".FailCount = 0);");
            fb.AppendLine("   END_CASE;");
            fb.AppendLine("END_FUNCTION_BLOCK");

            var watchEntries = new[]
            {
                new LadV16WatchTable.WatchEntry { Kind = "comment", Comment = "=== SIL TestBench: " + targetBlock + " ===" },
                new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + resDbName + "\".StartTest", DisplayFormat = "Bool", Comment = "置 TRUE 启动测试" },
                new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + resDbName + "\".Done", DisplayFormat = "Bool", Comment = "测试完成标志" },
                new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + resDbName + "\".AllPassed", DisplayFormat = "Bool", Comment = "全部用例通过" },
                new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + resDbName + "\".PassCount", DisplayFormat = "DEC_signed", Comment = "通过数量" },
                new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + resDbName + "\".FailCount", DisplayFormat = "DEC_signed", Comment = "失败数量" },
                new LadV16WatchTable.WatchEntry { Kind = "tag", Name = "\"" + resDbName + "\".FailedCaseIndex", DisplayFormat = "DEC_signed", Comment = "首个失败用例序号" }
            };
            string watchXml = LadV16WatchTable.BuildXml("Watch_SIL_" + targetBlock, watchEntries, culture).xml;

            var sources = new[]
            {
                new { name = resDbName + ".db", language = "DB", code = db.ToString() },
                new { name = tbName + ".scl", language = "SCL", code = fb.ToString() }
            };

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "sil_testbench",
                targetBlockName = targetBlock,
                caseCount = cases.Count,
                resultDbName = resDbName,
                planSha256 = LadV16CaseReview.PlanHash(casesEl),
                cases = casesEl,
                sources,
                watchTableXml = watchXml,
                nativeCompileVerified = false,
                nextStep = "先在隔离副本中核对测试台 FB、调用和实际输出，编译后仅在明确授权的独立 PLCSIM 实例验证。先复位 StartTest，再保持 TRUE 至 Done，使用独立观测核对结果，勿将期望值当作实测。"
            });
        }

        // ==================== 6. 通用占位符批量展开 ====================
        private static JsonElement BuildCustomTemplate(JsonElement args)
        {
            string template = GetString(args, "template", "");
            if (string.IsNullOrEmpty(template))
                throw new ArgumentException("custom_template 模式需要提供非空 template 模板字符串。");
            if (!args.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array || rowsEl.GetArrayLength() == 0)
                throw new ArgumentException("custom_template 模式需要提供非空 rows 数组。");
            string separator = GetString(args, "separator", "\n\n");

            if (template.Length > 512 * 1024 || rowsEl.GetArrayLength() > 512 || separator.Length > 32)
                throw new ArgumentException("template 最多 512 Ki 字符，rows 最多 512 行，separator 最多 32 字符。");
            const int maxChars = 2 * 1024 * 1024;
            long estimated = (long)(rowsEl.GetArrayLength() - 1) * separator.Length;
            var expanded = new List<string>();
            int idx = 0;
            foreach (var row in rowsEl.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("custom_template.rows 中的每一项必须是 JSON 对象。");
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["index"] = idx.ToString(CultureInfo.InvariantCulture),
                    ["index1"] = (idx + 1).ToString(CultureInfo.InvariantCulture)
                };
                foreach (var prop in row.EnumerateObject())
                {
                    if (dict.ContainsKey(prop.Name))
                        throw new ArgumentException($"rows[{idx}] 包含重复或保留字段 {prop.Name}，index 和 index1 由工具生成。");
                    dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? (prop.Value.GetString() ?? "")
                        : prop.Value.GetRawText();
                }
                estimated += template.Length;
                string rendered = PlaceholderPattern.Replace(template, m =>
                {
                    string key = m.Groups[1].Value;
                    if (!dict.TryGetValue(key, out string? value))
                        throw new ArgumentException($"rows[{idx}] 缺少占位符字段 {key}。");
                    estimated += value.Length - m.Length;
                    if (estimated > maxChars) throw new ArgumentException("模板展开超过 2 Mi 字符，请分批提交 rows。");
                    return value;
                });
                if (estimated > maxChars) throw new ArgumentException("模板展开超过 2 Mi 字符，请分批提交 rows。");
                expanded.Add(rendered);
                idx++;
            }

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "custom_template",
                rowCount = expanded.Count,
                items = expanded.ToArray(),
                merged = string.Join(separator, expanded),
                nativeCompileVerified = false
            });
        }

        private static Dictionary<string, string> ReadValueMap(JsonElement obj, string propName)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!obj.TryGetProperty(propName, out var el)) return map;
            if (el.ValueKind != JsonValueKind.Object) throw new ArgumentException(propName + " 必须是对象。");
            foreach (var p in el.EnumerateObject())
            {
                if (map.ContainsKey(p.Name) || string.IsNullOrWhiteSpace(p.Name) ||
                    p.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object)
                    throw new ArgumentException("Invalid or duplicate scalar " + propName + "." + p.Name);
                if (p.Value.ValueKind == JsonValueKind.True) map[p.Name] = "TRUE";
                else if (p.Value.ValueKind == JsonValueKind.False) map[p.Name] = "FALSE";
                else if (p.Value.ValueKind == JsonValueKind.String) map[p.Name] = p.Value.GetString() ?? "";
                else map[p.Name] = p.Value.GetRawText();
            }
            return map;
        }

        private static string InferSclType(string value)
        {
            string v = (value ?? "").Trim();
            if (string.Equals(v, "TRUE", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "FALSE", StringComparison.OrdinalIgnoreCase))
                return "Bool";
            if (v.StartsWith("T#", StringComparison.OrdinalIgnoreCase) || v.StartsWith("TIME#", StringComparison.OrdinalIgnoreCase))
                return "Time";
            if (v.StartsWith("'", StringComparison.Ordinal))
                return "String";
            if ((v.IndexOf('.') >= 0 || v.IndexOf('E') >= 0 || v.IndexOf('e') >= 0) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return "Real";
            if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return "Int";
            return "DInt";
        }

        private static string FormatReal(double value)
        {
            string s = ((float)value).ToString("G9", CultureInfo.InvariantCulture);
            if (s.IndexOf('.') >= 0) return "REAL#" + s;
            int exponent = s.IndexOf('E');
            return "REAL#" + (exponent < 0 ? s + ".0" : s.Insert(exponent, ".0"));
        }

        private static string GetString(JsonElement obj, string prop, string fallback)
        {
            if (!obj.TryGetProperty(prop, out var el)) return fallback;
            if (el.ValueKind != JsonValueKind.String) throw new ArgumentException(prop + " 必须是字符串。");
            return el.GetString()!;
        }

        private static int GetInt(JsonElement obj, string prop, int fallback)
        {
            if (!obj.TryGetProperty(prop, out var el)) return fallback;
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int v))
                throw new ArgumentException(prop + " 必须是整数。");
            return v;
        }

        private static double GetDouble(JsonElement obj, string prop, double fallback)
        {
            if (!obj.TryGetProperty(prop, out var el)) return fallback;
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out double v) ||
                double.IsNaN(v) || Math.Abs(v) > float.MaxValue || (v != 0 && (float)v == 0))
                throw new ArgumentException(prop + " 必须是 REAL 范围内的有限数值。");
            return v;
        }

        private static bool GetBool(JsonElement obj, string prop, bool fallback)
        {
            if (!obj.TryGetProperty(prop, out var el)) return fallback;
            if (el.ValueKind != JsonValueKind.True && el.ValueKind != JsonValueKind.False)
                throw new ArgumentException(prop + " 必须是布尔值 true 或 false，请勿添加引号。");
            return el.GetBoolean();
        }
    }
}
