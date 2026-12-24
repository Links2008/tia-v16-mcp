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
    /// 与通用占位符展开（custom_template），一键产出可直接交由 plc_batch_generate_sources / plc_apply_engineering 导入的成套源码与 XML。
    /// </summary>
    internal static class LadV16Scaffolder
    {
        private static readonly Regex PlaceholderPattern = new Regex(@"\{\{\s*([A-Za-z0-9_\-\.]+)\s*\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static object Schema()
        {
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
                    deviceType = new { type = "string", @enum = new[] { "motor", "valve", "cylinder", "analog_ai" }, @default = "motor" },
                    tagTableName = new { type = "string", maxLength = 128 },
                    watchTableName = new { type = "string", maxLength = 128 },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN" },
                    includeEmergencyStop = new { type = "boolean", @default = true },
                    includePauseResume = new { type = "boolean", @default = true },
                    steps = new { type = "array", maxItems = 128, items = new { type = "object" } },
                    devices = new { type = "array", maxItems = 256, items = new { type = "object" } },
                    ioCsv = new { type = "string", maxLength = 1024 * 1024 },
                    points = new { type = "array", maxItems = 512, items = new { type = "object" } },
                    alarms = new { type = "array", maxItems = 256, items = new { type = "object" } },
                    targetBlockName = new { type = "string", maxLength = 128 },
                    targetBlockType = new { type = "string", @enum = new[] { "FB", "FC" }, @default = "FB" },
                    testBenchName = new { type = "string", maxLength = 128 },
                    resultDbName = new { type = "string", maxLength = 128 },
                    cases = new { type = "array", maxItems = 128, items = new { type = "object" } },
                    template = new { type = "string", maxLength = 512 * 1024 },
                    rows = new { type = "array", maxItems = 512, items = new { type = "object" } },
                    separator = new { type = "string", maxLength = 32, @default = "\n\n" }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("expand_plc_template_v16 需要一个 JSON 对象参数。");
            string pattern = GetString(args, "pattern", "").ToLowerInvariant();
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

        private static string SanitizeIdent(string raw, string fallback)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) s = fallback;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
                else sb.Append('_');
            }
            if (sb.Length == 0 || char.IsDigit(sb[0])) sb.Insert(0, '_');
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

            if (!args.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != JsonValueKind.Array || stepsEl.GetArrayLength() == 0)
                throw new ArgumentException("state_machine 模式需要非空 steps 数组（每项含 id、name，可选 description、timeoutMs、nextStepId）。");

            var steps = new List<(int Id, string Name, string Desc, int TimeoutMs, int NextId)>();
            var seenIds = new HashSet<int>();
            foreach (var st in stepsEl.EnumerateArray())
            {
                int id = GetInt(st, "id", -1);
                if (id < 0 || !seenIds.Add(id))
                    throw new ArgumentException("steps 中每步必须具有唯一的非负整数 id。");
                string nm = SanitizeIdent(GetString(st, "name", "Step_" + id), "Step_" + id);
                string desc = EscapeComment(GetString(st, "description", nm));
                int timeoutMs = Math.Max(0, GetInt(st, "timeoutMs", 0));
                int nextId = GetInt(st, "nextStepId", -1);
                steps.Add((id, nm, desc, timeoutMs, nextId));
            }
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
            fb.AppendLine("      sStepChanged : Bool;");
            fb.AppendLine("   END_VAR");
            fb.AppendLine("BEGIN");
            fb.AppendLine("   REGION Safety_And_Control");
            if (hasEstop)
            {
                fb.AppendLine("      IF NOT #iEmergencyStopOk THEN");
                fb.AppendLine("         #sStep := " + steps[0].Id + ";");
                fb.AppendLine("         #qRunning := FALSE;");
                fb.AppendLine("         #qFaultCode := 9001;");
                fb.AppendLine("         #qCurrentStep := #sStep;");
                fb.AppendLine("         RETURN;");
                fb.AppendLine("      END_IF;");
            }
            fb.AppendLine("      IF #iReset THEN");
            fb.AppendLine("         #qTimeoutFault := FALSE;");
            fb.AppendLine("         #qFaultCode := 0;");
            fb.AppendLine("      END_IF;");
            fb.AppendLine("      IF #iStop THEN");
            fb.AppendLine("         #sStep := " + steps[0].Id + ";");
            fb.AppendLine("         #qRunning := FALSE;");
            fb.AppendLine("      END_IF;");
            if (hasPause)
            {
                fb.AppendLine("      #qPaused := #iPause AND #qRunning;");
                fb.AppendLine("      IF #qPaused THEN");
                fb.AppendLine("         #qCurrentStep := #sStep;");
                fb.AppendLine("         RETURN;");
                fb.AppendLine("      END_IF;");
            }
            fb.AppendLine("      #sStepChanged := (#sStep <> #sPrevStep);");
            fb.AppendLine("      #sPrevStep := #sStep;");
            fb.AppendLine("   END_REGION");
            fb.AppendLine();
            fb.AppendLine("   REGION State_Transition");
            fb.AppendLine("      CASE #sStep OF");
            for (int i = 0; i < steps.Count; i++)
            {
                var st = steps[i];
                int autoNext = st.NextId >= 0 ? st.NextId : (i + 1 < steps.Count ? steps[i + 1].Id : steps[0].Id);
                fb.AppendLine("         " + st.Id + ": // " + st.Name + " - " + st.Desc);
                fb.AppendLine("            #sStepTimeoutPt := T#" + st.TimeoutMs + "ms;");
                if (i == 0)
                {
                    fb.AppendLine("            #qRunning := FALSE;");
                    fb.AppendLine("            IF #iStart AND NOT #qTimeoutFault THEN");
                    fb.AppendLine("               #qRunning := TRUE;");
                    fb.AppendLine("               #sStep := " + autoNext + ";");
                    fb.AppendLine("            END_IF;");
                }
                else
                {
                    fb.AppendLine("            #qRunning := TRUE;");
                    fb.AppendLine("            // TODO: 在此编写当前步输出动作");
                    fb.AppendLine("            IF #iStepPermissive THEN");
                    fb.AppendLine("               #sStep := " + autoNext + ";");
                    fb.AppendLine("            END_IF;");
                }
            }
            fb.AppendLine("         ELSE");
            fb.AppendLine("            #sStep := " + steps[0].Id + ";");
            fb.AppendLine("            #qRunning := FALSE;");
            fb.AppendLine("            #qFaultCode := 9999;");
            fb.AppendLine("      END_CASE;");
            fb.AppendLine("   END_REGION");
            fb.AppendLine();
            fb.AppendLine("   REGION Step_Timeout_Monitor");
            fb.AppendLine("      #sStepTimer(IN := (#qRunning AND (#sStepTimeoutPt > T#0ms) AND NOT #sStepChanged),");
            fb.AppendLine("                  PT := #sStepTimeoutPt);");
            fb.AppendLine("      IF #sStepTimer.Q THEN");
            fb.AppendLine("         #qTimeoutFault := TRUE;");
            fb.AppendLine("         #qFaultCode := #sStep;");
            fb.AppendLine("      END_IF;");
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
                stepCount = steps.Count,
                sources,
                hmiTextListEntries = steps.Select(s => new { value = s.Id, name = s.Name, text = s.Desc }).ToArray(),
                nativeCompileVerified = false,
                nextStep = "可直接将 sources 传入 lint_scl_v16 预检或 plc_batch_generate_sources 一键导入生成。"
            });
        }

        // ==================== 2. 多设备 UDT + 多重背景 FB + DB + 变量表 + 监控表 ====================
        private static JsonElement BuildDeviceArray(JsonElement args)
        {
            string group = SanitizeIdent(GetString(args, "groupName", "Line1"), "Line1");
            string devType = GetString(args, "deviceType", "motor").ToLowerInvariant();
            string culture = GetString(args, "culture", "zh-CN");
            string tagTableName = GetString(args, "tagTableName", "Tags_" + group);
            string watchTableName = GetString(args, "watchTableName", "Watch_" + group);

            if (!args.TryGetProperty("devices", out var devsEl) || devsEl.ValueKind != JsonValueKind.Array || devsEl.GetArrayLength() == 0)
                throw new ArgumentException("device_array 模式需要非空 devices 数组。");

            var devices = new List<(string Name, string Desc, string DiRun, string DiFault, string DoCmd, string AiRaw, double Min, double Max)>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in devsEl.EnumerateArray())
            {
                string nm = SanitizeIdent(GetString(d, "name", ""), "");
                if (nm.Length == 0 || !seenNames.Add(nm))
                    throw new ArgumentException("devices 中每台设备必须具有唯一的 name。");
                devices.Add((
                    nm,
                    EscapeComment(GetString(d, "description", nm)),
                    GetString(d, "diRun", "").Trim(),
                    GetString(d, "diFault", "").Trim(),
                    GetString(d, "doCmd", "").Trim(),
                    GetString(d, "aiRaw", "").Trim(),
                    GetDouble(d, "scaleMin", 0.0),
                    GetDouble(d, "scaleMax", 100.0)));
            }

            string udtName = "UDT_" + char.ToUpperInvariant(devType[0]) + devType.Substring(1) + "_" + group;
            string unitFbName = "FB_" + char.ToUpperInvariant(devType[0]) + devType.Substring(1) + "_Ctrl";
            string mgrFbName = "FB_" + group + "_Manager";
            string dbName = "DB_" + group + "_Data";

            var udt = new StringBuilder();
            var unitFb = new StringBuilder();
            var mgrFb = new StringBuilder();
            var db = new StringBuilder();
            var tags = new List<LadV16TagTableBuilder.TagEntry>();
            var watchEntries = new List<LadV16WatchTable.WatchEntry>();

            bool isAnalog = devType == "analog_ai";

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
                    string rawSym = "AI_" + d.Name + "_Raw";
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
                    string runSym = "DI_" + d.Name + "_Run";
                    string fltSym = "DI_" + d.Name + "_Fault";
                    string cmdSym = "DO_" + d.Name + "_Cmd";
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
            string watchTableXml = LadV16WatchTable.BuildXml(watchTableName, watchEntries.Take(512).ToArray(), culture).xml;

            // 按依赖顺序返回（UDT -> 单设备 FB -> 管理 FB -> DB）
            var sources = new[]
            {
                new { name = udtName + ".udt", language = "UDT", code = udt.ToString() },
                new { name = unitFbName + ".scl", language = "SCL", code = unitFb.ToString() },
                new { name = mgrFbName + ".scl", language = "SCL", code = mgrFb.ToString() },
                new { name = dbName + ".db", language = "DB", code = db.ToString() }
            };

            return ExtensionWire.Json(new
            {
                format = "tia-plc-scaffold-v16-v1",
                pattern = "device_array",
                deviceType = devType,
                deviceCount = devices.Count,
                sources,
                tagTableName = tags.Count > 0 ? tagTableName : null,
                tagCount = tags.Count,
                tagTableXml,
                watchTableName,
                watchTableXml,
                nativeCompileVerified = false,
                nextStep = "源码已按 UDT→FB→DB 拓扑排序，可直接传入 plc_batch_generate_sources；变量表与监控表 XML 可直接通过 plc_apply_engineering 导入。"
            });
        }

        // ==================== 3. 电气 I/O 映射块 ====================
        private static JsonElement BuildIoMapping(JsonElement args)
        {
            string fbName = SanitizeIdent(GetString(args, "blockName", "FB_IO_Mapping"), "FB_IO_Mapping");
            string dbName = SanitizeIdent(GetString(args, "dbName", "DB_IO"), "DB_IO");
            string culture = GetString(args, "culture", "zh-CN");
            string tagTableName = GetString(args, "tagTableName", "Tags_IO");

            var points = new List<(string Name, string Address, string DataType, string Kind, string Desc, int DebounceMs, bool Invert, double Min, double Max)>();
            if (args.TryGetProperty("points", out var ptsEl) && ptsEl.ValueKind == JsonValueKind.Array && ptsEl.GetArrayLength() > 0)
            {
                foreach (var p in ptsEl.EnumerateArray())
                {
                    string nm = SanitizeIdent(GetString(p, "name", ""), "");
                    string addr = GetString(p, "address", "").Trim();
                    if (nm.Length == 0 || addr.Length == 0)
                        throw new ArgumentException("points 每项必须包含 name 和 address。");
                    string dt = GetString(p, "dataType", "");
                    string kind = GetString(p, "kind", "").ToUpperInvariant();
                    if (kind.Length == 0) kind = InferIoKind(addr, dt);
                    if (dt.Length == 0) dt = (kind == "AI" || kind == "AO") ? "Int" : "Bool";
                    points.Add((nm, addr, dt, kind, EscapeComment(GetString(p, "description", nm)),
                        Math.Max(0, GetInt(p, "debounceMs", 0)),
                        GetBool(p, "invert", false),
                        GetDouble(p, "scaleMin", 0.0),
                        GetDouble(p, "scaleMax", 100.0)));
                }
            }
            else if (!string.IsNullOrWhiteSpace(GetString(args, "ioCsv", "")))
            {
                string csv = GetString(args, "ioCsv", "");
                string[] lines = csv.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                foreach (string line in lines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    string[] cols = line.Split(',', ';', '\t');
                    if (cols.Length < 2) continue;
                    string nm = SanitizeIdent(cols[0], "");
                    string addr = cols[1].Trim();
                    if (nm.Length == 0 || addr.Length == 0) continue;
                    string dt = cols.Length > 2 && !string.IsNullOrWhiteSpace(cols[2]) ? cols[2].Trim() : "";
                    string desc = cols.Length > 3 ? EscapeComment(cols[3]) : nm;
                    string kind = InferIoKind(addr, dt);
                    if (dt.Length == 0) dt = (kind == "AI" || kind == "AO") ? "Int" : "Bool";
                    points.Add((nm, addr, dt, kind, desc, 0, false, 0.0, 100.0));
                }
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
                fb.AppendLine("      \"" + dbName + "\"." + p.Name + "_WireBreak := (\"" + p.Name + "\" < -6912) OR (\"" + p.Name + "\" > 32511);");
                fb.AppendLine("      #tNorm := NORM_X(MIN := 0, VALUE := \"" + p.Name + "\", MAX := 27648);");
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
                fb.AppendLine("      \"" + p.Name + "\" := REAL_TO_INT(SCALE_X(MIN := 0.0, VALUE := #tNorm, MAX := 27648.0));");
            }
            fb.AppendLine("   END_REGION");
            fb.AppendLine("END_FUNCTION_BLOCK");

            var tagEntries = points.Select(p => new LadV16TagTableBuilder.TagEntry
            {
                Name = p.Name,
                Address = p.Address,
                DataType = p.DataType,
                Comment = p.Desc
            }).ToList();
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

        private static string InferIoKind(string address, string dataType)
        {
            string a = (address ?? "").Trim().ToUpperInvariant();
            if (a.StartsWith("%", StringComparison.Ordinal)) a = a.Substring(1);
            bool isWord = a.Length >= 2 && (a[1] == 'W' || a[1] == 'D') || string.Equals(dataType, "Int", StringComparison.OrdinalIgnoreCase) || string.Equals(dataType, "Word", StringComparison.OrdinalIgnoreCase);
            if (a.StartsWith("Q", StringComparison.Ordinal)) return isWord ? "AO" : "DO";
            return isWord ? "AI" : "DI";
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
                string nm = SanitizeIdent(GetString(a, "name", "Alarm_" + (idx + 1)), "Alarm_" + (idx + 1));
                if (!seen.Add(nm)) throw new ArgumentException("alarms 存在重复报警名: " + nm);
                string trig = GetString(a, "triggerSymbol", "FALSE").Trim();
                if (trig.Length == 0) trig = "FALSE";
                string sev = GetString(a, "severity", "Fault");
                bool latch = GetBool(a, "latch", true);
                int delayMs = Math.Max(0, GetInt(a, "delayMs", 0));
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
                if (ports.TryGetValue(pair.Key, out string? previous) && previous != type)
                    throw new ArgumentException("Use the same literal type across cases: " + pair.Key);
                ports[pair.Key] = type;
            }
        }

        private static JsonElement BuildSilTestBench(JsonElement args)
        {
            string targetBlock = SanitizeIdent(GetString(args, "targetBlockName", ""), "");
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
                cIdx++;
                string cname = EscapeComment(GetString(c, "name", "Case_" + cIdx));
                int settle = Math.Max(1, GetInt(c, "settleCycles", 1));
                var ins = ReadValueMap(c, "inputs");
                var exps = ReadValueMap(c, "expect");
                RegisterPorts(ins, allInputs);
                RegisterPorts(exps, allOutputs);
                cases.Add((cname, ins, settle, exps));
            }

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
                nextStep = "请导入并调用该测试台 FB，下载至 PLCSIM 后置位 StartTest := TRUE 即可自动跑完所有用例。"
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
                    dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                        ? (prop.Value.GetString() ?? "")
                        : prop.Value.GetRawText();
                }
                string rendered = PlaceholderPattern.Replace(template, m =>
                {
                    string key = m.Groups[1].Value;
                    return dict.TryGetValue(key, out string? val) ? val : m.Value;
                });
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
            if (!obj.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in el.EnumerateObject())
            {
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
            string s = value.ToString("0.0###", CultureInfo.InvariantCulture);
            return s.IndexOf('.') >= 0 ? s : (s + ".0");
        }

        private static string GetString(JsonElement obj, string prop, string fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? fallback;
            return fallback;
        }

        private static int GetInt(JsonElement obj, string prop, int fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
                return v;
            return fallback;
        }

        private static double GetDouble(JsonElement obj, string prop, double fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v))
                return v;
            return fallback;
        }

        private static bool GetBool(JsonElement obj, string prop, bool fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
                return el.GetBoolean();
            return fallback;
        }
    }
}
