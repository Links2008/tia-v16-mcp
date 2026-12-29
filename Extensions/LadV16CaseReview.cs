using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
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
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 128;
            public string ExpectedSelectionSha256 { get; set; } = "";
            [JsonRequired] public string ExpectedPlanSha256 { get; set; } = "";
        }
        internal static object Schema()
        {
            var series = new { type = "array", maxItems = 128, items = new { type = "object" } };
            return new { type = "object", additionalProperties = false, required = new[] { "cases", "observations", "expectedPlanSha256" },
                properties = new { cases = series,
                    observations = new { type = "array", maxItems = 128, items = new { type = "object",
                        required = new[] { "index", "actual" }, properties = new {
                            index = new { type = "integer", minimum = 1, maximum = 128 },
                            actual = new { type = "object", maxProperties = 128, description = "Case-insensitive PLC output names, exact JSON scalar values. Null or omitted means missing." } } } },
                    offset = new { type = "integer", minimum = 0, @default = 0 },
                    maxItems = new { type = "integer", minimum = 1, maximum = 128, @default = 128 },
                    expectedSelectionSha256 = new { type = "string", pattern = "^[0-9a-fA-F]{64}$" },
                    expectedPlanSha256 = new {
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
                ReadOutputs(expected, "expect", allowMissing: false);
            }
        }

        private static Dictionary<string, JsonElement> ReadOutputs(JsonElement data, string field, bool allowMissing)
        {
            var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var output in data.EnumerateObject())
            {
                if (!LadV16CrossReferences.Valid(output.Name) || output.Name.Length > 128 || values.Count >= 128 ||
                    output.Value.ValueKind is JsonValueKind.Array or JsonValueKind.Object ||
                    (!allowMissing && output.Value.ValueKind == JsonValueKind.Null))
                    throw new ArgumentException(field + " accepts up to 128 named scalar outputs.");
                if (values.ContainsKey(output.Name))
                    throw new ArgumentException("Duplicate PLC output in " + field + ": " + output.Name + ". Names are case-insensitive.");
                values.Add(output.Name, output.Value);
            }
            return values;
        }

        internal static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            Validate(input.Cases);
            var hash = PlanHash(input.Cases);
            if (!string.Equals(hash, input.ExpectedPlanSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Stale or reordered test plan. Use cases and planSha256 from the same sil_testbench response.");
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 128)
                throw new ArgumentException("Use offset >= 0 and maxItems 1..128.");
            if (input.Observations.ValueKind != JsonValueKind.Array || input.Observations.GetArrayLength() > 128)
                throw new ArgumentException("Supply up to 128 observations.");
            string selectionSha256 = TextListDocument.Hash(hash + "\n" + JsonSerializer.Serialize(input.Observations, ExtensionWire.Options));
            if (args.TryGetProperty("expectedSelectionSha256", out _) &&
                !string.Equals(input.ExpectedSelectionSha256, selectionSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("expectedSelectionSha256 changed. Recheck observations and restart at offset=0.");
            var observed = new Dictionary<int, Dictionary<string, JsonElement>>();
            foreach (var item in input.Observations.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var key) ||
                    key.ValueKind != JsonValueKind.Number || !key.TryGetInt32(out int i) || i < 1 || i > input.Cases.GetArrayLength() ||
                    observed.ContainsKey(i) || !item.TryGetProperty("actual", out var actual) || actual.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Each observation needs a unique 1-based test index and an actual object.");
                observed.Add(i, ReadOutputs(actual, "actual for case " + i, allowMissing: true));
            }
            var results = new List<JsonElement>();
            int index = 0, bytes = 0;
            bool payloadLimited = false;
            var missingCases = new List<int>();
            var failedCases = new List<int>();
            int failed = 0, missing = 0, checks = 0;
            foreach (var test in input.Cases.EnumerateArray())
            {
                index++;
                int beforeMissing = missing, beforeFailed = failed;
                bool selected = !payloadLimited && index > input.Offset && results.Count < input.MaxItems;
                var differences = new List<object>();
                observed.TryGetValue(index, out var actual);
                foreach (var expected in test.GetProperty("expect").EnumerateObject())
                {
                    checks++;
                    if (actual == null || !actual.TryGetValue(expected.Name, out var value) || value.ValueKind == JsonValueKind.Null)
                    {
                        missing++;
                        if (selected) differences.Add(new { output = expected.Name, expected = expected.Value, status = "missing" });
                    }
                    else if (!JsonElement.DeepEquals(expected.Value, value))
                    {
                        failed++;
                        if (selected) differences.Add(new { output = expected.Name, expected = expected.Value, actual = value, status = "mismatch" });
                    }
                }
                if (missing > beforeMissing) missingCases.Add(index);
                if (failed > beforeFailed) failedCases.Add(index);
                if (!selected) continue;
                var row = ExtensionWire.Json(new { index, passed = differences.Count == 0, differences });
                bytes += Encoding.UTF8.GetByteCount(row.GetRawText()) + 1;
                if (bytes > 820 * 1024)
                {
                    if (results.Count == 0) throw new ArgumentException("A single test result is too large. Shorten output values.");
                    payloadLimited = true;
                }
                else results.Add(row);
            }
            bool more = (long)input.Offset + results.Count < index;
            return ExtensionWire.Json(new { passed = failed == 0 && missing == 0, checks, failed, missing, results,
                failedCases, missingCases, selectionSha256, caseCount = index,
                page = new { input.Offset, returned = results.Count, payloadLimited, nextOffset = more ? (int?)(input.Offset + results.Count) : null },
                planSha256 = hash, readOnly = true, runtimeVerified = false, nativeCompileVerified = false,
                scope = "All cases counted. Output names ignore case. Supplied JSON values are compared exactly. Simulator identity, execution and timing are not verified." });
        }
    }
}
