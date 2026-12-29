using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Offline;

// Closed, serialized-content-only surface. Never accept a worker/module recipe,
// filesystem snapshot, native target, host configuration or alternate executable.
internal static class OfflineOperations
{
    public const int MaxInputBytes = 4 * 1024 * 1024;
    public const int MaxOutputBytes = 1024 * 1024;
    private static object InputContract => new {
        argument = "input", wireType = "string", maxDecodedUtf8Bytes = MaxInputBytes,
        encoding = "Serialize the described operation object as JSON once. The operation inputSchema describes that decoded object, not the outer MCP arguments."
    };
    private static readonly string[] Comfort = {
        "inspect_template_v16", "build_screen_package_v16",
        "analyze_script_triggers",
        "import_controller_declarations", "analyze_hmi_references", "validate_hmi_bindings", "reference_impact",
        "inspect_behaviors", "inspect_references", "inspect_screen_items", "inspect_screen_texts", "inspect_screen_layout", "inspect_screen_drawing",
        "validate_package_bindings", "validate_native_text_list", "validate_text_list_delta",
        "validate_text_list_bindings", "validate_text_list_workflow", "inspect_xml"
    };
    private static readonly string[] Plc = { "inspect_lad_v16", "build_lad_v16", "edit_lad_v16", "inspect_source", "trace_lad_v16", "diagnose_lad_v16", "change_impact_lad_v16", "static_cross_references_v16", "xref_session_v16", "production_safety_audit_v16", "plan_plcsim_v16", "diagnose_plcsim_v16", "review_f_standard_v16", "verify_plcsim_readback_v16", "cpu_catalog_v16", "check_cpu_compatibility_v16", "read_io_workbook_v16", "compare_lad_networks_v16", "replay_lad_trace_v16", "verify_plcsim_cases_v16", "io_table_audit_v16", "baseline_drift_audit_v16", "build_watch_table_v16", "hardware_network_audit_v16", "lint_scl_v16", "compile_lad_dsl_v16", "build_tag_table_v16", "expand_plc_template_v16", "decompile_lad_to_scl_v16", "build_hmi_from_plc_v16", "generate_plc_docs_v16", "plan_symbol_refactor_v16" };
    private static readonly Lazy<ExtensionOperation[]> Allowed = new(() => FeatureOperations.Describe("comfort")
        .Where(op => Comfort.Contains(op.Name, StringComparer.Ordinal))
        .Concat(FeatureOperations.Describe("plc").Where(op => Plc.Contains(op.Name, StringComparer.Ordinal))).ToArray());

    public static void ValidateArguments(string[] args)
    {
        if (args.Length != 0) throw new ArgumentException("The direct offline profile accepts no options. Native targets, writes, workers and service configuration are unavailable.");
    }

    public static object Catalog() => new {
        profile = "direct-offline", version = AppRelease.DisplayVersion,
        targetVersion = "V16", v16Adaptation = AppRelease.V16Adaptation, candidateGenerationAvailable = true,
        operations = Allowed.Value
            .Select(op => new { name = op.Name, op.Description }).Concat(new[] {
                new { name = "inspect_text_list", Description = "Inspect supplied classic XML or a Unified paired-YAML text-list bundle; bounded translation rows, no file access." }
            }).ToArray(),
        maxInputBytes = MaxInputBytes, maxOutputBytes = MaxOutputBytes,
        inputContract = InputContract,
        management = new { status = "Not reporting", restartAvailable = false },
        nativeEngineeringAvailable = false, runtimeMonitoringAvailable = false, filesystemAccessAvailable = false,
        scope = "Caller-supplied exports, declarations and V16 candidate generation only. No file reads/writes, native import, compile, save, attachment, controller, service or worker launch. Candidates and caller-supplied evidence do not establish native acceptance."
    };

    public static object Describe(string operation)
    {
        if (operation == "inspect_text_list") return new { name = operation, inputContract = InputContract, inputSchema = new {
            type = "object", additionalProperties = false, required = new[] { "snapshot" }, properties = new {
                snapshot = new { type = "string", maxLength = MaxInputBytes }, offset = new { type = "integer", minimum = 0, maximum = 1000000 },
                maxItems = new { type = "integer", minimum = 1, maximum = 200 }
            }
        }};
        RequireAllowed(operation);
        var op = Allowed.Value.Single(op => op.Name == operation);
        return new { name = operation, op.Description, op.InputSchema, inputContract = InputContract };
    }

    private static void RequireAllowed(string operation)
    {
        if (!Comfort.Contains(operation, StringComparer.Ordinal) && !Plc.Contains(operation, StringComparer.Ordinal))
            throw new ArgumentException("Operation unavailable in the direct offline profile." +
                ExtensionArguments.Suggest(operation, Allowed.Value.Select(op => op.Name).Concat(new[] { "inspect_text_list" })) +
                " 请用 siemens_offline_catalog 查看可用操作。");
    }

    public static JsonElement Execute(string operation, string input)
    {
        if (input == null) throw new ArgumentException("input must be a JSON string containing one object matching the described operation schema.");
        // Bound the decoded string before parsing, including surrounding whitespace.
        // Never recursively decode strings or accept an alternate argument envelope.
        if (Encoding.UTF8.GetByteCount(input) > MaxInputBytes)
            throw new ArgumentException("Decoded input exceeds the 4 MiB offline UTF-8 limit.");
        JsonDocument document;
        try { document = JsonDocument.Parse(input); }
        catch (JsonException ex)
        {
            throw new ArgumentException("input must contain one valid JSON object. 请检查第 " +
                (ex.LineNumber.GetValueOrDefault() + 1) + " 行、第 " + (ex.BytePositionInLine.GetValueOrDefault() + 1) +
                " 个 UTF-8 字节附近的 JSON 语法。");
        }
        using (document) return Execute(operation, document.RootElement);
    }

    public static JsonElement Execute(string operation, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("input must contain a JSON object matching the described operation schema." +
                (input.ValueKind == JsonValueKind.String ? " 检测到嵌套字符串，请只序列化一次。" : ""));
        if (Encoding.UTF8.GetByteCount(input.GetRawText()) > MaxInputBytes)
            throw new ArgumentException("Decoded input exceeds the 4 MiB offline UTF-8 limit.");
        // Reject ambiguous JSON at every depth, before any operation sees it.
        CheckKeys(input);
        JsonElement result;
        if (operation == "inspect_text_list") {
            foreach (var property in input.EnumerateObject())
                if (property.Name != "snapshot" && property.Name != "offset" && property.Name != "maxItems")
                    throw new ArgumentException("Unknown text-list inspection argument.");
            if (!input.TryGetProperty("snapshot", out var data) || data.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(data.GetString()))
                throw new ArgumentException("Supply a non-empty text-list string in snapshot.");
            string snapshot = data.GetString()!;
            int offset = 0, count = 100;
            if (input.TryGetProperty("offset", out var start) && (start.ValueKind != JsonValueKind.Number ||
                !start.TryGetInt32(out offset) || offset < 0 || offset > 1000000))
                throw new ArgumentException("offset must be an integer in 0..1000000.");
            if (input.TryGetProperty("maxItems", out var size) && (size.ValueKind != JsonValueKind.Number ||
                !size.TryGetInt32(out count) || count < 1 || count > 200))
                throw new ArgumentException("maxItems must be an integer in 1..200.");
            var document = TextListDocuments.Parse(snapshot);
            result = ExtensionWire.Json(new { document.Name, document.Fingerprint, page = HmiAnalysisOperations.Page(document.Read().Cast<object>(), offset, count), nativeBindingVerified = false });
        } else {
            RequireAllowed(operation);
            // Do not allow the extension protocol's alternate "arguments" envelope.
            if (input.TryGetProperty("arguments", out _) || input.TryGetProperty("snapshot", out var snapshot)
                && (operation != "diagnose_lad_v16" || snapshot.ValueKind != JsonValueKind.Array))
                throw new ArgumentException("Supply the described operation arguments directly.");
            result = FeatureOperations.Execute(Plc.Contains(operation, StringComparer.Ordinal) ? "plc" : "comfort", operation, input);
        }
        if (Encoding.UTF8.GetByteCount(result.GetRawText()) > MaxOutputBytes)
        {
            if (operation == "expand_plc_template_v16" && input.TryGetProperty("pattern", out var pattern) &&
                (pattern.GetString() == "device_array" || pattern.GetString() == "io_mapping"))
                throw new ArgumentException("Offline result exceeds 1 MiB. 保留完整输入，分次设置 outputPart=sources、tagTableXml（有地址时）、watchTableXml（设备模板）。" +
                    "取 XML 时附加 xmlChunkIndex=0，按 xmlChunk.nextIndex 继续并携带 expectedXmlSha256。监控表用 watchPageIndex 逐张读取。");
            if (operation == "build_tag_table_v16" || operation == "build_hmi_from_plc_v16" || operation == "build_watch_table_v16")
                throw new ArgumentException("Offline result exceeds 1 MiB. 请保留完整输入并添加 xmlChunkIndex=0，按 xmlChunk.nextIndex 继续，后续携带 expectedXmlSha256。" +
                    (operation == "build_hmi_from_plc_v16" ? "若跳过项或报警过多，请同时减小 skipLimit 和 alarmLimit。" : ""));
            string hint = operation == "edit_lad_v16" || operation == "build_lad_v16"
                ? " For large LAD blocks, pass includeInspection=false to omit the repeated inspection payload."
                : "";
            throw new ArgumentException("Offline result exceeds 1 MiB; reduce the selection or page size." + hint);
        }
        return result;
    }

    private static void CheckKeys(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object) {
            var keys = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject()) {
                if (!keys.Add(property.Name)) throw new ArgumentException("Duplicate JSON property: " + property.Name);
                CheckKeys(property.Value);
            }
        } else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) CheckKeys(item);
    }
}
