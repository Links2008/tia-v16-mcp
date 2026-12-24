using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16AnalysisOperations
    {
        internal static bool Supports(string operation) => operation == "trace_lad_v16" || operation == "diagnose_lad_v16" || operation == "change_impact_lad_v16";
        internal static object SymbolSchema(bool sample)
        {
            var properties = new Dictionary<string, object> {
                ["scope"] = new { type = "string", @enum = new[] { "GlobalVariable", "LocalVariable" }, @default = "GlobalVariable" },
                ["components"] = new { type = "array", minItems = 1, maxItems = 32, items = new { type = "string", minLength = 1, maxLength = 128 }, description = "保留原生名称分段；含点号的单个名称不能自行拆开。" }
            };
            if (sample) properties["value"] = new { type = "boolean" };
            return new { type = "object", additionalProperties = false, required = sample ? new[] { "components", "value" } : new[] { "components" }, properties };
        }
        internal static object Schema(string operation)
        {
            object xml = new { type = "string", minLength = 1, maxLength = 4194304 };
            object count = new { type = "integer", minimum = 1, maximum = 200, @default = 100 };
            if (operation == "change_impact_lad_v16")
            {
                object blocks = new { type = "array", maxItems = 64, items = new { type = "object", additionalProperties = false, required = new[] { "id", "xml" },
                    properties = new { id = new { type = "string", minLength = 1, maxLength = 256 }, xml } } };
                return new { type = "object", additionalProperties = false, required = new[] { "controllerId", "before", "after" }, properties = new {
                    controllerId = new { type = "string", minLength = 1, maxLength = 256 }, before = blocks, after = blocks,
                    hmi = HmiAnalysisOperations.AnalysisSchema, offset = new { type = "integer", minimum = 0, maximum = 1000000 }, maxItems = count } };
            }
            var properties = new Dictionary<string, object> { ["xml"] = xml,
                ["expectedSha256"] = new { type = "string", pattern = "^[0-9a-f]{64}$" }, ["target"] = SymbolSchema(false) };
            if (operation == "diagnose_lad_v16") properties["snapshot"] = new { type = "array", maxItems = 256, items = SymbolSchema(true) };
            else if (operation == "trace_lad_v16") { properties["maxDepth"] = new { type = "integer", minimum = 1, maximum = 16, @default = 4 }; properties["maxItems"] = count; }
            else throw new ArgumentException("未知 LAD 分析操作。");
            return new { type = "object", additionalProperties = false, required = new[] { "xml", "expectedSha256", "target" }, properties };
        }
        internal static JsonElement Run(string operation, JsonElement input)
        {
            if (Encoding.UTF8.GetByteCount(input.GetRawText()) > 4 * 1024 * 1024) throw new ArgumentException("分析请求超过 4 MiB，请缩小范围。");
            object result = operation == "diagnose_lad_v16" ? LadV16Diagnostics.Diagnose(ExtensionWire.Parse<LadV16DiagnosticInput>(input))
                : operation == "trace_lad_v16" ? LadV16Diagnostics.Trace(ExtensionWire.Parse<LadV16TraceInput>(input))
                : operation == "change_impact_lad_v16" ? LadV16Impact.Compare(ExtensionWire.Parse<LadV16ImpactInput>(input))
                : throw new ArgumentException("未知 LAD 分析操作。");
            var response = ExtensionWire.Json(result);
            if (Encoding.UTF8.GetByteCount(response.GetRawText()) > 1024 * 1024) throw new ArgumentException("分析结果超过 1 MiB，请缩小输入或明细数量。");
            return response;
        }
    }
}
