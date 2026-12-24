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
            var alt = Surrogate(model);
            var route = model.Engineering == "failsafe" ? "f_read_only" : alt != null ? "logic_only" : "direct";
            if (!exact || (model.Engineering != "failsafe" && model.Simulation != "passed" && alt == null))
                issues.Add("outside_test_scope");
            if (observed != (alt ?? model).Id((alt ?? model).Tested)) issues.Add("wrong_observed_cpu");
            var ticks = new List<int>();
            var patterns = new List<string>();
            int index = 0, checks = 0;
            string[] tags = { "BenchCode", "BenchTick", "BenchPass", "Bench00", "Bench01", "Bench10", "Bench11" };
            foreach (var sample in list.EnumerateArray())
            {
                ValidateKeys(sample, tags);
                index++;
                string Read(string tag, string address)
                {
                    if (!sample.TryGetProperty(tag, out var pair) || pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() != 2 ||
                        pair[0].ValueKind != JsonValueKind.String || pair[1].ValueKind != JsonValueKind.String)
                    { issues.Add("missing_sample:" + index + ":" + tag); return ""; }
                    if (pair[0].GetString() != address) issues.Add("wrong_address:" + index + ":" + tag);
                    return pair[1].GetString()!;
                }
                if (Read("BenchCode", "%MW110") != id.ToString(CultureInfo.InvariantCulture)) issues.Add("wrong_program:" + index);
                if (!int.TryParse(Read("BenchTick", "%MW112"), NumberStyles.None, CultureInfo.InvariantCulture, out int tick) || tick >= 20000)
                    issues.Add("invalid_counter:" + index);
                else ticks.Add(tick);
                if (Read("BenchPass", "%M114.0") != "TRUE") issues.Add("pass_bit_false:" + index);
                string bits = "";
                for (int n = 0; n < 4; n++)
                {
                    var value = Read(tags[n + 3], "%M114." + (n + 1));
                    bits += value == "TRUE" ? "1" : value == "FALSE" ? "0" : "?";
                    if (value == "TRUE" || value == "FALSE") checks++;
                }
                patterns.Add(bits);
                if (bits != "0001") issues.Add("logic_mismatch:" + index);
            }
            if (ticks.Count == 2 && ticks[0] == ticks[1]) issues.Add("counter_stalled");
            return ExtensionWire.Json(new {
                typeIdentifier = source, observedTypeIdentifier = observed, route, expectedCode = id, ticks, patterns, checks,
                passed = issues.Count == 0, issues, readOnly = true, runtimeVerified = false, safetyProgramVerified = false,
                scope = "Caller-supplied observations of the fixed seven-marker bench only. The comparison does not establish CPU identity, native execution or safety. A logic-only target never verifies the source CPU."
            });
        }
    }
}
