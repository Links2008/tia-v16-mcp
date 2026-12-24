using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Analysis;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16CaseReview
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed class Input
        {
            [JsonRequired] public JsonElement Cases { get; set; }
            [JsonRequired] public JsonElement Observations { get; set; }
            [JsonRequired] public string ExpectedPlanSha256 { get; set; } = "";
        }
        internal static object Schema()
        {
            var series = new { type = "array", maxItems = 128, items = new { type = "object" } };
            return new { type = "object", additionalProperties = false, required = new[] { "cases", "observations", "expectedPlanSha256" },
                properties = new { cases = series, observations = series, expectedPlanSha256 = new {
                    type = "string", description = "Use planSha256 from the sil_testbench result for the same ordered cases." } } };
        }

        internal static string PlanHash(JsonElement cases) =>
            TextListDocument.Hash(JsonSerializer.Serialize(cases, ExtensionWire.Options));

        internal static void Validate(JsonElement cases)
        {
            if (cases.ValueKind != JsonValueKind.Array || cases.GetArrayLength() == 0 || cases.GetArrayLength() > 128)
                throw new ArgumentException("Supply 1..128 ordered cases.");
            foreach (var item in cases.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("expect", out var expected) ||
                    expected.ValueKind != JsonValueKind.Object || !expected.EnumerateObject().Any() ||
                    expected.EnumerateObject().Count() > 128)
                    throw new ArgumentException("Each test case needs 1..128 explicit expected outputs.");
                if (item.TryGetProperty("settleCycles", out var cycles) &&
                    (cycles.ValueKind != JsonValueKind.Number || !cycles.TryGetInt32(out int count) || count < 1 || count > 32767))
                    throw new ArgumentException("settleCycles must be 1..32767.");
                foreach (var output in expected.EnumerateObject())
                    if (string.IsNullOrWhiteSpace(output.Name) || output.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object)
                        throw new ArgumentException("Expected outputs must be named scalar values.");
            }
        }

        internal static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            Validate(input.Cases);
            var hash = PlanHash(input.Cases);
            if (hash != input.ExpectedPlanSha256) throw new ArgumentException("Stale or reordered test plan.");
            if (input.Observations.ValueKind != JsonValueKind.Array || input.Observations.GetArrayLength() > 128)
                throw new ArgumentException("Supply up to 128 observations.");
            var observed = new Dictionary<int, JsonElement>();
            foreach (var item in input.Observations.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var key) ||
                    key.ValueKind != JsonValueKind.Number || !key.TryGetInt32(out int i) || i < 1 || i > input.Cases.GetArrayLength() ||
                    observed.ContainsKey(i) || !item.TryGetProperty("actual", out var actual) || actual.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Each observation needs a unique 1-based test index and an actual object.");
                observed.Add(i, actual);
            }
            var results = new List<object>();
            int failed = 0, missing = 0, checks = 0;
            foreach (var test in input.Cases.EnumerateArray())
            {
                int index = results.Count + 1;
                var differences = new List<object>();
                foreach (var expected in test.GetProperty("expect").EnumerateObject())
                {
                    checks++;
                    if (!observed.TryGetValue(index, out var actual) || !actual.TryGetProperty(expected.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                    {
                        missing++;
                        differences.Add(new { output = expected.Name, expected = expected.Value, status = "missing" });
                    }
                    else if (!JsonElement.DeepEquals(expected.Value, value))
                    {
                        failed++;
                        differences.Add(new { output = expected.Name, expected = expected.Value, actual = value, status = "mismatch" });
                    }
                }
                results.Add(new { index, passed = differences.Count == 0, differences });
            }
            return ExtensionWire.Json(new { passed = failed == 0 && missing == 0, checks, failed, missing, results,
                planSha256 = hash, readOnly = true, runtimeVerified = false, nativeCompileVerified = false,
                scope = "Exact comparison of caller-supplied observations. Simulator identity, execution and timing are not verified." });
        }
    }
}
