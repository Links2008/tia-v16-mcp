using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    // A project CPU is identified by its complete TIA TypeIdentifier, never by the station name.
    internal static partial class LadV16Cpu
    {
        private sealed class Model
        {
            internal readonly string Order, Name, Family, Engineering, Simulation, Warnings;
            internal readonly string[] Versions;
            internal readonly int? MarkerCapacity;
            internal readonly string? SimulationProfile;
            internal Model(string row)
            {
                var f = row.Split('|');
                Order = f[0]; Name = f[1]; Versions = f[2].Split(',');
                Engineering = f[3]; Simulation = f[4]; Warnings = f[5];
                MarkerCapacity = int.TryParse(f[6], out int size) ? (int?)size : null;
                SimulationProfile = f[7] == "-" ? null : f[7];
                Family = Order.StartsWith("6ES7 2", StringComparison.Ordinal) ? "S7-1200" : "S7-1500";
            }
            internal string Tested => Versions[Versions.Length - 1];
            internal string Id(string version) => "OrderNumber:" + Order + "/" + version;
        }

        private static readonly Model[] Models = LadV16CpuCatalog.Rows.Select(row => new Model(row)).ToArray();
        private static readonly Dictionary<string, Model> ById = Models
            .SelectMany(m => m.Versions.Select(v => new { id = m.Id(v), model = m }))
            .ToDictionary(x => x.id, x => x.model, StringComparer.OrdinalIgnoreCase);

        private const string Scope = "Local V16 catalog snapshot. Bench results only cover the selected test program and exact firmware. No physical PLC, safety or technology validation.";
        private static readonly string[] Generators = { "build_lad_v16", "edit_lad_v16", "compile_lad_dsl_v16", "expand_plc_template_v16", "build_tag_table_v16", "lint_scl_v16" };
        internal static bool IsFailsafe(string id) => ById.TryGetValue(id, out var model) && model.Engineering == "failsafe";
        internal static bool IsGenerator(string operation) => Generators.Contains(operation, StringComparer.Ordinal);

        internal static object CatalogSchema() => new
        {
            type = "object", additionalProperties = false,
            properties = new
            {
                family = new { type = "string", @enum = new[] { "S7-1200", "S7-1500" } },
                query = new { type = "string", maxLength = 80, description = "Model or order number substring, e.g. 1214C." }
            }
        };

        internal static object CheckSchema() => new
        {
            type = "object", additionalProperties = false,
            oneOf = new object[] { new { required = new[] { "typeIdentifier" } }, new { required = new[] { "hardware" } } },
            properties = new
            {
                typeIdentifier = TargetSchema(),
                simulationProfile = new { type = "string", @enum = new[] { "S7-1200", "S7-1500", "ET 200SP" },
                    description = "Optional S7-PLCSIM V16 startup selection. When set, require a matching bench observation for this firmware." },
                hardware = new { type = "object", description = "One tia_read_device_hardware result. Multiple CPU items require explicit selection instead." },
                code = new { type = "string", maxLength = 1048576, description = "SCL/DB/UDT candidate text." },
                xml = new { type = "string", maxLength = 2097152, description = "V16 block or PLC tag table XML." },
                language = new { type = "string", @enum = new[] { "SCL", "DB", "UDT", "STL", "AWL", "LAD", "FBD", "GRAPH" } }
            }
        };

        private static object TargetSchema() => new { type = "string", maxLength = 128, minLength = 1,
            description = "Exact V16 CPU TypeIdentifier including firmware, from plc_list_targets or tia_read_device_hardware. E.g. OrderNumber:6ES7 214-1AG40-0XB0/V4.4." };

        internal static JsonElement WithTarget(JsonElement schema)
        {
            var root = schema.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
            var props = schema.GetProperty("properties").EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
            props.Add("targetCpu", TargetSchema());
            root["properties"] = props;
            return ExtensionWire.Json(root);
        }

        private static string Text(JsonElement obj, string key, int max)
        {
            if (!obj.TryGetProperty(key, out var val)) return "";
            if (val.ValueKind != JsonValueKind.String || val.GetString()!.Length > max)
                throw new ArgumentException("Invalid " + key);
            return val.GetString()!;
        }
        private static void ValidateKeys(JsonElement obj, params string[] keys)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (obj.ValueKind != JsonValueKind.Object || obj.EnumerateObject().Any(p => !keys.Contains(p.Name) || !seen.Add(p.Name)))
                throw new ArgumentException("Unexpected or duplicate CPU argument.");
        }

        internal static JsonElement Catalog(JsonElement args)
        {
            ValidateKeys(args, "family", "query");
            string family = Text(args, "family", 7), query = Text(args, "query", 80).Replace(" ", "");
            if (family != "" && family != "S7-1200" && family != "S7-1500") throw new ArgumentException("Unknown CPU family.");
            var items = Models.Where(m => (family == "" || family == m.Family) &&
                    (m.Name.Replace(" ", "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    m.Order.Replace(" ", "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0))
                .Select(m => new { family = m.Family, model = m.Name, orderNumber = m.Order, firmwareOptions = m.Versions,
                    selectedTypeIdentifier = m.Id(m.Tested), markerBytes = m.MarkerCapacity, capabilities = Capabilities(m, true),
                    engineering = m.Engineering, simulation = m.Simulation, simulationProfile = m.SimulationProfile }).ToArray();
            return ExtensionWire.Json(new { count = items.Length, items, scope = Scope });
        }

        // Boundaries were probed on the specific firmware using one inside and one outside bit address.
        private static int? MarkerBytes(Model m, string version) => m.Tested == version ? m.MarkerCapacity : null;
        private static bool Legacy1200(Model m, string version) => m.Family == "S7-1200" &&
            (version.StartsWith("V2.", StringComparison.Ordinal) || version.StartsWith("V3.", StringComparison.Ordinal));

        internal static object Identify(string id, string configuredName = "")
        {
            string version = id.LastIndexOf('/') >= 0 ? id.Substring(id.LastIndexOf('/') + 1).ToUpperInvariant() : "";
            if (!ById.TryGetValue(id, out var m))
                return new { recognized = false, typeIdentifier = id, configuredName, firmware = version,
                    engineering = "unknown", simulation = "unknown", scope = Scope };
            bool exact = m.Tested == version;
            bool is1200 = m.Family == "S7-1200";
            return new { recognized = true, typeIdentifier = m.Id(version), configuredName, model = m.Name,
                orderNumber = m.Order, family = m.Family, firmware = version, firmwareOptions = m.Versions,
                markerBytes = MarkerBytes(m, version), capabilities = Capabilities(m, exact),
                excludedLanguages = is1200 ? new[] { "STL", "AWL", "GRAPH" } : Array.Empty<string>(),
                excludedTypes = is1200 ? WideTypes.Concat(Legacy1200(m, version) ? new[] { "WChar", "WString" } : Array.Empty<string>())
                    .OrderBy(t => t, StringComparer.Ordinal).ToArray() : Array.Empty<string>(),
                standardProgramInScope = m.Engineering == "passed",
                selectedTypeIdentifier = m.Id(m.Tested),
                engineering = exact ? m.Engineering : "catalog_only", simulation = exact ? m.Simulation : "unverified",
                simulationProfile = exact ? m.SimulationProfile : null,
                stationWarnings = exact && int.TryParse(m.Warnings, out int n) ? (int?)n : null,
                scope = Scope };
        }

        private static string FromHardware(JsonElement hardware)
        {
            if (hardware.ValueKind != JsonValueKind.Object || !hardware.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array || items.GetArrayLength() > 2000)
                throw new ArgumentException("Expected hardware.items from tia_read_device_hardware.");
            var cpus = items.EnumerateArray().Where(it => it.ValueKind == JsonValueKind.Object &&
                string.Equals(Text(it, "classification", 64), "CPU", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (cpus.Length != 1) throw new ArgumentException("Expected one CPU. Use the selected PLC's exact typeIdentifier.");
            return Text(cpus[0], "typeIdentifier", 128);
        }

        private static readonly HashSet<string> WideTypes = new HashSet<string>(
            new[] { "LInt", "ULInt", "LWord", "LTime", "LDT", "LTOD", "LTime_Of_Day", "LDate_And_Time" },
            StringComparer.OrdinalIgnoreCase);
        private static readonly Regex Marker = new Regex(@"\A%?M([XBWDL]?)([0-9]+)(?:\.([0-9]+))?\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(150));

        private sealed class Review
        {
            internal readonly SortedSet<string> Issues = new SortedSet<string>(StringComparer.Ordinal);
            internal readonly List<object> MarkerOverruns = new List<object>();
            private readonly bool basic, legacy;
            private readonly int? markerBytes;
            internal readonly string Id;
            internal Review(string id, bool ordinaryAnalysis = false)
            {
                Id = id;
                if (!ById.TryGetValue(id, out var model)) { Issues.Add("unknown_cpu_or_firmware"); return; }
                if (model.Engineering != "passed" && !(ordinaryAnalysis && model.Engineering == "failsafe")) Issues.Add("outside_standard_scope:" + model.Engineering);
                basic = model.Family == "S7-1200";
                var version = id.Substring(id.LastIndexOf('/') + 1).ToUpperInvariant();
                markerBytes = MarkerBytes(model, version);
                legacy = Legacy1200(model, version);
            }

            internal void Language(string value)
            {
                switch (value.ToUpperInvariant())
                {
                    case "": case "SCL": case "UDT": case "DB": case "LAD": case "FBD": return;
                    case "STL": case "AWL": case "GRAPH":
                        if (basic) Issues.Add("unsupported_language:" + value.ToUpperInvariant());
                        return;
                    default: Issues.Add("unreviewed_language:" + value); return;
                }
            }

            internal void Type(string value)
            {
                if (!basic) return;
                string type = value.Trim();
                if (LadV16CrossReferences.TryArrayType(type, out _, out _, out var element)) type = element;
                if (legacy && type.StartsWith("WString[", StringComparison.OrdinalIgnoreCase)) type = "WString";
                if (WideTypes.Contains(type) || legacy && (type.Equals("WChar", StringComparison.OrdinalIgnoreCase) ||
                    type.Equals("WString", StringComparison.OrdinalIgnoreCase))) Issues.Add("unsupported_data_type:" + type.ToUpperInvariant());
            }
            internal void Address(string value)
            {
                if (value.Length > 128) { Issues.Add("invalid_address_length"); return; }
                var match = Marker.Match(value.Trim());
                if (!match.Success) return;
                string size = match.Groups[1].Value.ToUpperInvariant();
                bool bitAddress = size == "" || size == "X";
                if (match.Groups[3].Success && (!bitAddress || match.Groups[3].Length != 1 ||
                    !int.TryParse(match.Groups[3].Value, out int bit) || bit > 7))
                    Issues.Add("invalid_bit:" + value);
                if (bitAddress && !match.Groups[3].Success) Issues.Add("missing_bit:" + value);
                int bytes = size switch { "L" => 8, "D" => 4, "W" => 2, _ => 1 };
                if (!int.TryParse(match.Groups[2].Value, out int offset))
                    Issues.Add("marker_out_of_range:" + value);
                else if (markerBytes.HasValue && offset > markerBytes.Value - bytes &&
                         Issues.Add("marker_out_of_range:" + value) && MarkerOverruns.Count < 32)
                    MarkerOverruns.Add(new { address = value, firstByte = offset, lastByte = (long)offset + bytes - 1,
                        widthBytes = bytes, lastAllowedByte = markerBytes.Value - 1 });
            }
            internal void Code(string code)
            {
                foreach (var token in LadV16SclLinter.CpuTokens(code))
                    if (token.StartsWith("%", StringComparison.Ordinal)) Address(token); else Type(token);
            }
            internal void Xml(string text) => XmlDocument(ParseXml(text));
            internal static XDocument ParseXml(string text)
            {
                using var reader = XmlReader.Create(new StringReader(text.TrimStart('\uFEFF')), new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
                });
                XDocument document;
                try { document = XDocument.Load(reader); }
                catch (XmlException ex) { throw new ArgumentException("Invalid PLC XML.", ex); }
                return document;
            }
            internal void XmlDocument(XDocument document)
            {
                var root = document.Root;
                var objects = root?.Elements().Where(x => x.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal)).ToArray();
                var obj = objects?.Length == 1 ? objects[0] : null;
                if (root?.Name.LocalName != "Document" || root.Element("Engineering")?.Attribute("version")?.Value != "V16" ||
                    obj == null || !(obj.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal) ||
                    obj.Name.LocalName == "SW.Tags.PlcTagTable" || obj.Name.LocalName == "SW.Types.PlcStruct"))
                    throw new ArgumentException("Expected one V16 PLC block, data type or tag table.");
                foreach (var e in obj.Descendants())
                {
                    if (e.Name.LocalName == "Member") Type((string?)e.Attribute("Datatype") ?? "");
                    if (e.Name.LocalName == "DataTypeName" || e.Name.LocalName == "ConstantType" ||
                        e.Name.LocalName == "TemplateValue" && (string?)e.Attribute("Type") == "Type") Type(e.Value);
                    if (e.Name.LocalName == "LogicalAddress") Address(e.Value);
                    if (e.Name.LocalName == "Address" && (string?)e.Attribute("Area") == "Memory" &&
                        !string.Equals((string?)e.Attribute("Informative"), "true", StringComparison.OrdinalIgnoreCase))
                    {
                        string type = (string?)e.Attribute("Type") ?? "";
                        Type(type);
                        if (!int.TryParse((string?)e.Attribute("BitOffset"), out int start) || start < 0)
                            Issues.Add("invalid_bit_offset");
                        else if (markerBytes.HasValue)
                        {
                            int bits = Math.Max(1, LadV16Io.ScalarBits(type));
                            if (start > markerBytes.Value * 8 - bits) Issues.Add("marker_out_of_range:bit_offset_" + start);
                        }
                    }
                    if (e.Name.LocalName == "ProgrammingLanguage" && e.Parent?.Parent == obj)
                    {
                        var language = e.Value;
                        if (language != "DB" && language != "DB_GLOBAL" && language != "DB_INSTANCE") Language(language);
                    }
                }
            }
            internal void Require()
            {
                if (Issues.Count != 0) throw new ArgumentException("CPU " + Id + " rejected candidate: " + string.Join(", ", Issues.Take(12)));
            }
        }


        internal static JsonElement Check(JsonElement args)
        {
            ValidateKeys(args, "typeIdentifier", "hardware", "language", "code", "xml", "simulationProfile");
            bool hasSnapshot = args.TryGetProperty("hardware", out var snapshot);
            if (hasSnapshot == args.TryGetProperty("typeIdentifier", out _))
                throw new ArgumentException("Supply exactly one typeIdentifier or one hardware snapshot.");
            var review = new Review(hasSnapshot ? FromHardware(snapshot) : Text(args, "typeIdentifier", 128));
            string xml = Text(args, "xml", 2097152), code = Text(args, "code", 1048576);
            if (args.TryGetProperty("simulationProfile", out _))
            {
                var requested = Text(args, "simulationProfile", 16);
                if (requested != "S7-1200" && requested != "S7-1500" && requested != "ET 200SP")
                    throw new ArgumentException("Invalid S7-PLCSIM V16 startup selection.");
                if (!ById.TryGetValue(review.Id, out var target) ||
                    !string.Equals(target.Id(target.Tested), review.Id, StringComparison.OrdinalIgnoreCase) || target.SimulationProfile == null)
                    review.Issues.Add("no_verified_simulation_profile");
                else if (requested != target.SimulationProfile)
                    review.Issues.Add("simulation_profile_mismatch:expected_" + target.SimulationProfile);
            }
            review.Language(Text(args, "language", 16));
            if (xml.Length > 0) review.Xml(xml);
            if (!string.IsNullOrWhiteSpace(code)) review.Code(code);
            return Report(review, !string.IsNullOrWhiteSpace(code) || xml.Length > 0);
        }

        private static JsonElement Report(Review review, bool inspected) => ExtensionWire.Json(new
        {
            cpu = Identify(review.Id), candidateInspected = inspected,
            verdict = review.Issues.Count > 0 ? "blocked" : inspected ? "requires_native_compile" : "identified",
            issues = review.Issues.Take(64).ToArray(), issueCount = review.Issues.Count,
            markerOverruns = review.MarkerOverruns, maxMarkerOverruns = 32,
            nativeCompileVerified = false, runtimeVerified = false,
            scope = "Checks catalog identity, language, selected scalar types and known marker bounds. Compile the exact candidate in an isolated target project. No proof of memory fit, IO allocation, library, motion, safety or runtime behavior."
        });

        internal static void RequireXml(string id, XDocument document)
        {
            if (!ById.ContainsKey(id)) return;
            var review = new Review(id);
            review.XmlDocument(document);
            review.Require();
        }

        internal static void RequireTags(string id, IEnumerable<(string Type, string Address)> declarations)
        {
            if (!ById.ContainsKey(id)) return;
            var review = new Review(id);
            foreach (var item in declarations)
            {
                review.Type(item.Type);
                review.Address(item.Address);
            }
            review.Require();
        }

        internal static void RequireSource(string id, string language, string code)
        {
            if (!ById.ContainsKey(id)) return; // Preserve the existing native path for unprofiled hardware.
            var review = new Review(id);
            review.Language(language);
            review.Code(code);
            review.Require();
        }

        internal static JsonElement Generate(string operation, JsonElement args, Func<JsonElement, JsonElement> generate)
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("targetCpu", out _)) return generate(args);
            var review = new Review(Text(args, "targetCpu", 128));
            review.Require();
            var clean = args.EnumerateObject().Where(p => p.Name != "targetCpu").ToDictionary(p => p.Name, p => p.Value);
            if (clean.Count + 1 != args.EnumerateObject().Count()) throw new ArgumentException("Duplicate targetCpu.");
            var result = generate(ExtensionWire.Json(clean));
            bool inspected = false;
            void ReadSources(JsonElement obj, string key)
            {
                if (!obj.TryGetProperty(key, out var sources) || sources.ValueKind != JsonValueKind.Array) return;
                foreach (var file in sources.EnumerateArray())
                {
                    if (!file.TryGetProperty("code", out var text) || text.ValueKind != JsonValueKind.String) continue;
                    review.Language(Text(file, "language", 24));
                    review.Code(text.GetString()!);
                    inspected = true;
                }
            }
            if (operation == "lint_scl_v16")
            {
                ReadSources(args, "files");
                if (args.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    review.Language(Text(args, "language", 24));
                    review.Code(code.GetString()!);
                    inspected = true;
                }
            }
            ReadSources(result, "sources");
            if (result.TryGetProperty("bench", out var bench) && bench.ValueKind == JsonValueKind.Object) ReadSources(bench, "sources");
            foreach (string key in new[] { "xml", "tagTableXml" })
                if (result.TryGetProperty(key, out var xml) && xml.ValueKind == JsonValueKind.String && xml.GetString()!.Length != 0)
                {
                    review.Xml(xml.GetString()!);
                    inspected = true;
                }
            review.Require();
            if (!inspected) throw new ArgumentException("No reviewable PLC candidate returned for the specified CPU.");
            var output = result.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            output.Add("cpuReview", Report(review, true));
            return ExtensionWire.Json(output);
        }
    }
}
