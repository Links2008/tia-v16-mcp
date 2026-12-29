using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace SiemensMCPServer.Extensions
{
    internal static partial class LadV16Cpu
    {
        private static JsonElement VerifySamples(JsonElement args, Model model, bool exact)
        {
            ValidateKeys(args, "typeIdentifier", "observedTypeIdentifier", "expectedCode", "samples");
            var source = Text(args, "typeIdentifier", 128);
            var observed = Text(args, "observedTypeIdentifier", 128);
            if (!args.TryGetProperty("expectedCode", out var code) || code.ValueKind != JsonValueKind.Number ||
                !code.TryGetInt32(out int id) || id < 1 || id > 32767)
                throw new ArgumentException("expectedCode must be an integer in 1..32767.");
            if (!args.TryGetProperty("samples", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 2)
                throw new ArgumentException("Supply two distinct SIM table samples.");
            var issues = new SortedSet<string>(StringComparer.Ordinal);
            var alt = exact ? Surrogate(model) : null;
            var route = SimulationRoute(model, exact, alt);
            if (!exact || route == "unavailable") issues.Add("outside_test_scope");
            string expectedCpu = alt?.Id(alt.Tested) ?? source;
            if (!string.Equals(observed, expectedCpu, StringComparison.OrdinalIgnoreCase)) issues.Add("wrong_observed_cpu");
            var ticks = new List<int>();
            var patterns = new List<string>();
            int index = 0, checks = 0;
            string[] tags = { "BenchCode", "BenchTick", "BenchPass", "Bench00", "Bench01", "Bench10", "Bench11" };
            foreach (var sample in list.EnumerateArray())
            {
                ValidateKeys(sample, tags);
                index++;
                string? Read(string tag, string address)
                {
                    if (!sample.TryGetProperty(tag, out var pair) || pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 ||
                        pair[0].ValueKind != JsonValueKind.String || pair[1].ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(pair[1].GetString()))
                    { issues.Add("missing_sample:" + index + ":" + tag); return null; }
                    if (pair[0].GetString() != address) { issues.Add("wrong_address:" + index + ":" + tag); return null; }
                    return pair[1].GetString()!;
                }
                string? ReadBit(string tag, string address)
                {
                    string? value = Read(tag, address);
                    if (value == null || value == "TRUE" || value == "FALSE") return value;
                    issues.Add("invalid_boolean:" + index + ":" + tag);
                    return null;
                }
                string? program = Read("BenchCode", "%MW110");
                if (program != null && program != id.ToString(CultureInfo.InvariantCulture)) issues.Add("wrong_program:" + index);
                string? counter = Read("BenchTick", "%MW112");
                if (counter != null)
                {
                    if (!int.TryParse(counter, NumberStyles.None, CultureInfo.InvariantCulture, out int tick) || tick >= 20000)
                        issues.Add("invalid_counter:" + index);
                    else ticks.Add(tick);
                }
                if (ReadBit("BenchPass", "%M114.0") == "FALSE") issues.Add("pass_bit_false:" + index);
                string bits = "";
                for (int n = 0; n < 4; n++)
                {
                    var value = ReadBit(tags[n + 3], "%M114." + (n + 1));
                    bits += value == "TRUE" ? "1" : value == "FALSE" ? "0" : "?";
                    if (value == null) continue;
                    checks++;
                    if (value != (n == 3 ? "TRUE" : "FALSE")) issues.Add("logic_mismatch:" + index);
                }
                patterns.Add(bits);
            }
            if (ticks.Count == 2 && ticks[0] == ticks[1]) issues.Add("counter_stalled");
            return ExtensionWire.Json(new {
                typeIdentifier = source, observedTypeIdentifier = observed, expectedObservedTypeIdentifier = expectedCpu, route, expectedCode = id, ticks, patterns, checks,
                passed = issues.Count == 0, issues, readOnly = true, runtimeVerified = false, safetyProgramVerified = false,
                scope = "Caller-supplied observations of the fixed seven-marker bench only. The comparison does not establish CPU identity, native execution or safety. A logic-only target never verifies the source CPU."
            });
        }
    }
}
