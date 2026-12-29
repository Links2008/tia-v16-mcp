using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    internal static partial class LadV16Cpu
    {
        private static Model? Surrogate(Model source) =>
            source.Simulation == "firmware_ineligible" && source.Engineering == "passed"
                ? Models.SingleOrDefault(m => m.Family == "S7-1200" && m.Name == source.Name &&
                    m.MarkerCapacity == source.MarkerCapacity && m.Tested == "V4.4" &&
                    m.Engineering == "passed" && m.Simulation == "passed" && m.SimulationProfile == "S7-1200")
                : null;

        private static string SimulationRoute(Model model, bool exact, Model? alternative) =>
            model.Engineering == "failsafe" ? "f_read_only" :
            !exact || model.Engineering != "passed" ? "unavailable" : alternative != null ? "logic_only" :
            model.Simulation == "passed" ? "direct" : "unavailable";

        private static object Capabilities(Model model, bool exact)
        {
            bool f = model.Engineering == "failsafe";
            var alt = exact ? Surrogate(model) : null;
            return new {
                ordinaryBlockCompilation = !exact ? "unverified" : f ? "native_sample_only" : model.Engineering,
                stationCompilation = !exact ? "unverified" : f ? "openness_f_station_restricted" : model.Engineering,
                simulation = !exact ? "unverified" : alt != null ? "firmware_ineligible" :
                    f ? "f_read_only" : model.Engineering == "passed" ? "sample_verified" : "out_of_scope",
                logicOnlyTarget = alt?.Id(alt.Tested), failSafeHardware = f,
                simulationProfile = exact ? model.SimulationProfile : null,
                safetyProgramVerified = false, physicalDeviceVerified = false
            };
        }

        internal static object SimulationSchema(string op)
        {
            var props = new Dictionary<string, object> { ["typeIdentifier"] = TargetSchema() };
            object Field(int size) => new { type = "string", maxLength = size };
            var required = new List<string> { "typeIdentifier" };
            if (op == "diagnose_plcsim_v16")
            {
                props.Add("stage", new { type = "string", @enum = new[] { "setup", "compile", "download", "run", "readback" } });
                props.Add("message", Field(8192));
                props.Add("simulationProfile", Field(16));
                required.Add("stage");
            }
            else if (op == "verify_plcsim_readback_v16")
            {
                props.Add("observedTypeIdentifier", TargetSchema());
                props.Add("expectedCode", new { type = "integer", minimum = 1, maximum = 32767 });
                props.Add("samples", new { type = "array", minItems = 2, maxItems = 2,
                    items = new { type = "object", description = "Two SIM table snapshots. Keys BenchCode, BenchTick, BenchPass, Bench00, Bench01, Bench10, Bench11. Each value is [address, monitored value] as two strings." } });
                required.AddRange(new[] { "observedTypeIdentifier", "expectedCode", "samples" });
            }
            else
            {
                props.Add("code", Field(1048576));
                props.Add("xml", Field(2097152));
                if (op == "plan_plcsim_v16") props.Add("logicOnlyTarget", TargetSchema());
            }
            return new { type = "object", properties = props, required, additionalProperties = false };
        }

        private static readonly Regex SafetyText = new Regex(
            @"\b(?:F_(?:LAD|FBD|DB|CALL|STL|PROG)|FOB_RTG\w*|Main_Safety\w*|S7_Failsafe\s*:=\s*'?(?:TRUE|1))\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

        internal static JsonElement Simulation(string op, JsonElement args)
        {
            var id = Text(args, "typeIdentifier", 128);
            if (!ById.TryGetValue(id, out var model)) throw new ArgumentException("Unknown V16 CPU or firmware.");
            bool exact = model.Id(model.Tested).Equals(id, StringComparison.OrdinalIgnoreCase);
            if (op == "diagnose_plcsim_v16") return Diagnose(args, model, exact);
            if (op == "verify_plcsim_readback_v16") return VerifySamples(args, model, exact);
            bool fReview = op == "review_f_standard_v16";
            if (fReview) ValidateKeys(args, "typeIdentifier", "code", "xml");
            else ValidateKeys(args, "typeIdentifier", "code", "xml", "logicOnlyTarget");
            if (fReview && model.Engineering != "failsafe") throw new ArgumentException("Expected an F-CPU.");
            string xml = Text(args, "xml", 2097152), code = Text(args, "code", 1048576);
            bool hasInput = !string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(xml);
            var alt = exact ? Surrogate(model) : null;
            string requested = Text(args, "logicOnlyTarget", 128);
            var review = new Review(id, ordinaryAnalysis: fReview);
            if (!exact) review.Issues.Add("untested_firmware");
            if (requested.Length > 0 && !string.Equals(requested, alt?.Id(alt.Tested), StringComparison.OrdinalIgnoreCase)) review.Issues.Add("wrong_logic_only_target");
            string? block = null, language = null;
            object? structure = null;
            bool safety = SafetyText.IsMatch(code) || SafetyText.IsMatch(xml) || Mcp.SafetyGuard.IsSafetySource(code, out _);
            if (xml.Length > 0)
            {
                var doc = Review.ParseXml(xml);
                var objects = doc.Root?.Elements().Where(x => x.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal)).ToArray();
                var obj = objects?.Length == 1 ? objects[0] : null;
                var attr = obj?.Element("AttributeList");
                language = attr?.Element("ProgrammingLanguage")?.Value;
                block = attr?.Element("Name")?.Value;
                safety |= Mcp.SafetyGuard.IsSafetyXml(doc, out _) || doc.Descendants().Any(e =>
                    (e.Name.LocalName == "ProgrammingLanguage" && e.Value.StartsWith("F_", StringComparison.OrdinalIgnoreCase)) ||
                    ((e.Name.LocalName == "IsFailsafe" || e.Name.LocalName == "Safety") &&
                     !string.Equals(e.Value, "false", StringComparison.OrdinalIgnoreCase)));
                if (fReview && (obj == null || !(new[] { "SW.Blocks.FC", "SW.Blocks.FB", "SW.Blocks.OB" }).Contains(obj.Name.LocalName) ||
                    string.IsNullOrWhiteSpace(block) || !(new[] { "LAD", "FBD", "SCL", "STL" }).Contains(language)))
                    review.Issues.Add("ordinary_block_not_established");
                if (!safety)
                {
                    review.XmlDocument(doc);
                    if (obj != null && obj.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal))
                    {
                        var nodes = obj.Descendants().ToList();
                        string[] Names(IEnumerable<string?> values) => values.Where(x => !string.IsNullOrEmpty(x))
                            .Select(x => x!).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).Take(128).ToArray();
                        var calls = nodes.Where(x => x.Name.LocalName == "CallInfo").ToArray();
                        var units = nodes.Count(x => x.Name.LocalName == "SW.Blocks.CompileUnit");
                        if (fReview && (units == 0 || !nodes.Any(x => x.Name.LocalName == "NetworkSource" && x.HasElements)))
                            review.Issues.Add("missing_ordinary_implementation");
                        structure = new {
                            number = attr?.Element("Number")?.Value, compileUnits = units, callCount = calls.Length,
                            calledBlocks = Names(calls.Select(x => (string?)x.Attribute("Name") ??
                                (string?)x.Elements().FirstOrDefault(y => y.Name.LocalName == "Instance")?
                                    .Descendants().FirstOrDefault(y => y.Name.LocalName == "Component")?.Attribute("Name"))),
                            components = Names(nodes.Where(x => x.Name.LocalName == "Component").Select(x => (string?)x.Attribute("Name"))),
                            parts = Names(nodes.Where(x => x.Name.LocalName == "Part").Select(x => (string?)x.Attribute("Name"))),
                            maxNamesPerList = 128
                        };
                    }
                }
            }
            if (safety) review.Issues.Add("safety_content_excluded");
            else if (code.Length > 0) review.Code(code);
            if (fReview && !hasInput) review.Issues.Add("ordinary_source_required");
            if (!fReview && alt != null && requested.Length == 0 && args.TryGetProperty("logicOnlyTarget", out _))
                review.Issues.Add("wrong_logic_only_target");
            // A plan cannot turn an observation or a surrogate into verification of the source CPU.
            string route = fReview ? "ordinary_read_only" : SimulationRoute(model, exact, alt);
            var issues = review.Issues;
            var secondary = alt == null ? null : new Review(alt.Id(alt.Tested));
            if (secondary != null && !safety)
            {
                if (xml.Length > 0) secondary.Xml(xml);
                if (code.Length > 0) secondary.Code(code);
                foreach (var issue in secondary.Issues) issues.Add("target:" + issue);
            }
            return ExtensionWire.Json(new {
                cpu = Identify(id), route, block, language, structure,
                verdict = issues.Count != 0 ? "blocked" : fReview ? "reviewed_read_only" :
                    alt != null && requested.Length == 0 ? "confirm_logic_only_target" : hasInput ? "requires_native_compile" : "plan_only",
                logicOnlyTarget = alt?.Id(alt.Tested),
                simulationProfile = exact ? (alt ?? model).SimulationProfile : null,
                sourceSimulationSupported = exact && model.Simulation == "passed",
                sourceCompileRequired = alt != null, separateProjectRequired = alt != null,
                excludedFromEquivalence = new[] { "hardware", "timing", "io", "communications", "safety", "motion" },
                candidateInspected = hasInput && !safety, markerBoundsKnown = exact && model.MarkerCapacity.HasValue,
                issues = issues.Take(64).ToArray(), issueCount = issues.Count,
                markerOverruns = review.MarkerOverruns, maxMarkerOverruns = 32,
                readOnly = true, nativeCompileVerified = false, runtimeVerified = false, safetyProgramVerified = false,
                scope = "Static review of supplied standard code and selected type/address constraints only. No permission to edit, transfer or download. Keep the original project and compare logic in a separate project."
            });
        }

        private static JsonElement Diagnose(JsonElement args, Model model, bool exact)
        {
            ValidateKeys(args, "typeIdentifier", "stage", "message", "simulationProfile");
            var stage = Text(args, "stage", 12);
            if (!new[] { "setup", "compile", "download", "run", "readback" }.Contains(stage))
                throw new ArgumentException("Unknown failure stage.");
            var profile = Text(args, "simulationProfile", 16);
            var msg = Text(args, "message", 8192);
            bool Has(params string[] terms) => terms.Any(t => msg.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0);
            var findings = new List<object>();
            void Add(string reason, string advice) => findings.Add(new { reason, advice });
            if (!exact) Add("untested_firmware", "该固件没有同版本实测，需独立核验。");
            if (model.Engineering == "failsafe") Add("f_read_only", "仅分析普通块及已获授权的独立仿真观测。保留 F 保护，由安全工程师处理整站。");
            if (model.Engineering == "redundant") Add("outside_standard_scope", "超出本版标准程序范围。");
            if (exact && model.Simulation == "firmware_ineligible") Add("firmware_ineligible", "原订货号固件低于 V4.0。保留原机编译，单独评估 V4.4 逻辑回归。");
            if (profile.Length != 0 && (!exact || model.SimulationProfile == null)) Add("no_verified_simulation_profile", "没有对应原机启动记录。");
            else if (profile.Length != 0 && profile != model.SimulationProfile) Add("simulation_profile_mismatch", "核对实测启动选项 " + model.SimulationProfile);
            if (Has("failsafe device", "F-CPU", "故障安全", "安全型")) Add("openness_f_restriction", "区分设备整站编译与普通程序块编译，禁止自动更改安全设置。");
            if (Has("OverwriteTargetLanguages","目标语言")) Add("language_confirmation", "仅在确认专用仿真目标后预览语言覆盖选项。");
            if (Has("password", "密码", "protection", "保护级别")) Add("access_restricted", "保持保护设置，核实操作权限。");
            if (Has("simulationduringblockcompilationenabled", "仿真编译")) Add("simulation_flag", "核对隔离工程的仿真编译选项并重新编译。");
            if (Has("incompatible", "不兼容", "hardware mismatch")) Add("device_mismatch", "核对订货号、固件与仿真器启动选项。");
            if (Has("interface", "接口", "连接失败", "connection failed")) Add("interface_check", "核对专用虚拟接口和当前实例，禁止回退到物理网卡。");
            if (Has("STOP", "not running", "未运行")) Add("not_running", "核对虚拟 CPU 状态及诊断缓冲区。");
            if (Has("wrong_address")) Add("wrong_address", "按项目变量表核对 SIM 表地址，不接受同名异址样本。");
            if (Has("wrong_observed_cpu")) Add("wrong_observed_cpu", "核对原目标和观察目标的订货号及固件。");
            if (Has("missing_tag", "missing_sample", "监控表", "sim table")) Add("missing_sample", "核实已打开的 SIM 表、变量名称和地址。");
            if (Has("wrong_program", "编号不符")) Add("wrong_program", "样本编号不符，检查目标与旧监控值。");
            if (Has("invalid_counter")) Add("invalid_counter", "BenchTick 应是 0 到 19999 的十进制扫描计数。核对显示格式和地址。");
            if (Has("invalid_boolean")) Add("invalid_boolean", "请在 SIM 表读取 TRUE 或 FALSE。空值和其他格式不参与逻辑判定。");
            if (Has("pass_bit_false")) Add("pass_bit_false", "BenchPass 为 FALSE。请核对程序编号和本次四组输出，不要把汇总位当作唯一依据。");
            if (Has("outside_test_scope")) Add("outside_test_scope", "当前型号或固件超出已记录的回读范围。先用 plan_plcsim_v16 核对原机与观察目标。");
            if (Has("counter_stalled", "计数不变")) Add("counter_stalled", "检查 RUN 状态、采样间隔及监控刷新。");
            if (Has("logic_mismatch")) Add("logic_mismatch", "核对输入顺序、输出地址和实际逻辑。");
            if (Has("timeout", "超时")) Add("timeout", "核实实例状态。操作状态未知时先回读，避免重复执行。");
            if (findings.Count == 0) Add("unknown", "请保留原始诊断和失败阶段，不能据此判定成功或不支持。");
            return ExtensionWire.Json(new { typeIdentifier = Text(args, "typeIdentifier", 128), stage, findings,
                readOnly = true, automaticRetry = false, runtimeVerified = false });
        }
    }
}
