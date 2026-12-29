using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Analysis;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16TraceReplay
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed class Input
        {
            [JsonRequired] public string Xml { get; set; } = "";
            [JsonRequired] public string ExpectedSha256 { get; set; } = "";
            [JsonRequired] public LadV16Symbol Target { get; set; } = null!;
            [JsonRequired] public string Csv { get; set; } = "";
            [JsonRequired] public Dictionary<string, LadV16Symbol> Columns { get; set; } = null!;
            [JsonRequired] public string DeviceId { get; set; } = "";
            public string ExpectedSelectionSha256 { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 20;
        }

        internal static object Schema()
        {
            var symbol = LadV16AnalysisOperations.SymbolSchema(false);
            return new { type = "object", additionalProperties = false,
                required = new[] { "xml", "expectedSha256", "target", "deviceId", "csv", "columns" },
                properties = new {
                    xml = new { type = "string" }, expectedSha256 = new { type = "string", pattern = "^[0-9a-f]{64}$" },
                    target = symbol, deviceId = new { type = "string", minLength = 1, maxLength = 128 },
                    csv = new { type = "string", description = "First column timeMs, strictly increasing integer milliseconds. Signals: true/false/1/0, blank for unknown." },
                    columns = new { type = "object", description = "Map each CSV signal header to its scoped symbol.", additionalProperties = symbol },
                    expectedSelectionSha256 = new { type = "string", pattern = "^[0-9a-fA-F]{64}$", description = "Use the first page's selectionSha256 to pin the source, trace, device, target and signal mappings." },
                    offset = new { type = "integer", minimum = 0 }, maxItems = new { type = "integer", minimum = 1, maximum = 100, @default = 20 }
                }};
        }

        internal static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (string.IsNullOrWhiteSpace(input.Xml) || string.IsNullOrWhiteSpace(input.ExpectedSha256))
                throw new ArgumentException("Supply LAD xml and its expectedSha256 from inspect_lad_v16.");
            if (input.Target == null || input.Columns == null || input.Columns.Count < 1 || input.Columns.Count > 128 ||
                string.IsNullOrWhiteSpace(input.DeviceId) || input.DeviceId.Length > 128 || string.IsNullOrWhiteSpace(input.Csv) ||
                input.Csv.Length > 2000000 || input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 100)
                throw new ArgumentException("Invalid device, signal mapping, CSV or page.");
            input.Target.Validate();
            var doc = new LadV16Document(input.Xml);
            doc.RequireHash(input.ExpectedSha256);
            var graph = doc.AnalysisGraph();
            var rows = LadV16Io.ParseCsvRows(input.Csv);
            if (rows.Count < 2 || rows.Count > 16385) throw new ArgumentException("Supply 1..16384 samples.");
            string[] headers = rows[0].cols;
            if (headers[0] != "timeMs" || headers.Length != input.Columns.Count + 1 ||
                headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length ||
                headers.Skip(1).Any(h => !LadV16CrossReferences.Valid(h) || !input.Columns.ContainsKey(h)))
                throw new ArgumentException("Expected timeMs followed by exactly the mapped, unique signal headers (1..512 characters each).");
            var symbols = headers.Skip(1).Select(h => input.Columns[h] ?? throw new ArgumentException("Null mapping.")).ToArray();
            foreach (var symbol in symbols) symbol.Validate();
            if (symbols.Select(x => x.Key(graph.BlockId)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != symbols.Length)
                throw new ArgumentException("Duplicate symbol mapping.");
            string traceSha256 = TextListDocument.Hash(input.Csv);
            string selectionSha256 = TextListDocument.Hash(JsonSerializer.Serialize(new {
                graph.SourceSha256, traceSha256, input.DeviceId, input.Target, symbols
            }, ExtensionWire.Options));
            if (args.TryGetProperty("expectedSelectionSha256", out _) &&
                !string.Equals(input.ExpectedSelectionSha256, selectionSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("expectedSelectionSha256 changed. Recheck the LAD, CSV, device, target and mappings and restart at offset=0.");
            var frames = new List<JsonElement>();
            bool payloadLimited = false;
            long? previousTime = null;
            bool?[] previous = new bool?[symbols.Length];
            int bytes = 0;
            for (int i = 1; i < rows.Count; i++)
            {
                var cells = rows[i].cols;
                if (cells.Length != headers.Length || !long.TryParse(cells[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long time) ||
                    (previousTime.HasValue && time <= previousTime.Value) || time < -9007199254740991L || time > 9007199254740991L)
                    throw new ArgumentException("Check columns and strictly increasing timeMs at row " + rows[i].lineNo);
                bool selected = !payloadLimited && i > input.Offset && frames.Count < input.MaxItems;
                var samples = new List<LadV16Sample>();
                var changed = new List<string>();
                for (int k = 0; k < symbols.Length; k++)
                {
                    bool? value = cells[k + 1].Trim().ToLowerInvariant() switch {
                        "1" or "true" => true, "0" or "false" => false, "" => null,
                        _ => throw new ArgumentException("Invalid Boolean at row " + rows[i].lineNo + ", " + headers[k + 1]) };
                    if (selected && previousTime.HasValue && previous[k] != value) changed.Add(headers[k + 1]);
                    previous[k] = value;
                    if (selected && value.HasValue) samples.Add(new LadV16Sample {
                        Components = symbols[k].Components, Scope = symbols[k].Scope, Value = value.Value });
                }
                if (selected)
                {
                    var diagnostic = LadV16Diagnostics.Evaluate(
                        new LadV16DiagnosticInput { Target = input.Target, Snapshot = samples.ToArray() }, graph);
                    var frame = ExtensionWire.Json(new { timeMs = time, row = rows[i].lineNo, changed, diagnostic });
                    bytes += Encoding.UTF8.GetByteCount(frame.GetRawText()) + 1;
                    if (bytes > 820 * 1024)
                    {
                        if (frames.Count == 0)
                            throw new ArgumentException("A single diagnostic frame exceeds the page limit. Narrow the LAD target or shorten signal headers.");
                        payloadLimited = true;
                    }
                    else frames.Add(frame);
                }
                previousTime = time;
            }
            return ExtensionWire.Json(new { input.DeviceId, graph.SourceSha256, traceSha256, selectionSha256, input.Offset, payloadLimited,
                total = rows.Count - 1, frames, nextOffset = (long)input.Offset + frames.Count < rows.Count - 1 ? (int?)(input.Offset + frames.Count) : null,
                readOnly = true, runtimeVerified = false, programMatchVerified = false, nativeCompileVerified = false,
                scope = "Independent snapshots. Missing values stay unknown. No scan, latch history or causality inferred." });
        }
    }
}
