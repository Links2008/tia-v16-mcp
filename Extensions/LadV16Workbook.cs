using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    // Content only. No Office automation, relationship fetching, macro or formula evaluation.
    internal static class LadV16Workbook
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed class Input
        {
            [JsonRequired] public string XlsxBase64 { get; set; } = "";
            public string Sheet { get; set; } = "";
            public int HeaderRow { get; set; } = 1;
            public string NameColumn { get; set; } = "A";
            public string AddressColumn { get; set; } = "B";
            public string TypeColumn { get; set; } = "C";
            public string CommentColumn { get; set; } = "D";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 200;
        }

        internal static object Schema()
        {
            var column = new { type = "string", pattern = "^[A-Za-z]{1,3}$", description = "Excel column letter. Defaults: A name, B address, C type, D comment." };
            return new { type = "object", additionalProperties = false, required = new[] { "xlsxBase64" }, properties = new {
                xlsxBase64 = new { type = "string", maxLength = 4000000 },
                sheet = new { type = "string", description = "Omit for sheet names. Supply the exact sheet name for data." },
                headerRow = new { type = "integer", minimum = 1, maximum = 1048576, @default = 1 },
                nameColumn = column, addressColumn = column, typeColumn = column, commentColumn = column,
                offset = new { type = "integer", minimum = 0 }, maxItems = new { type = "integer", minimum = 1, maximum = 500 }
            }};
        }

        private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace P = "http://schemas.openxmlformats.org/package/2006/relationships";
        private static XElement Read(ZipArchive zip, string name)
        {
            var entry = zip.GetEntry(name) ?? throw new ArgumentException("Missing workbook part: " + name);
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8000000 });
            return XElement.Load(reader);
        }

        private static string TextRuns(XElement? e) => e == null ? "" :
            string.Concat(e.Elements().Select(n => n.Name == S + "t" ? n.Value : n.Name == S + "r" ? n.Element(S + "t")?.Value : ""));

        internal static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (string.IsNullOrWhiteSpace(input.XlsxBase64) || input.XlsxBase64.Length > 4000000 ||
                input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 500 || input.HeaderRow < 1 || input.HeaderRow > 1048576)
                throw new ArgumentException("Invalid workbook size, header row or page.");
            var columns = new[] { input.NameColumn, input.AddressColumn, input.TypeColumn, input.CommentColumn };
            if (columns.Any(c => c == null || !Regex.IsMatch(c, @"\A[A-Za-z]{1,3}\z")) ||
                columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
                throw new ArgumentException("Select four different Excel columns.");
            using var stream = new MemoryStream(Convert.FromBase64String(input.XlsxBase64), false);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            if (zip.Entries.Count > 512 || zip.Entries.Any(e => e.Length > 16000000) ||
                zip.Entries.Sum(e => e.Length) > 32000000 ||
                zip.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zip.Entries.Count)
                throw new ArgumentException("Oversized or ambiguous workbook.");
            var sheets = Read(zip, "xl/workbook.xml").Element(S + "sheets")?.Elements(S + "sheet").ToList();
            if (sheets == null || sheets.Count == 0) throw new ArgumentException("No worksheet found.");
            var names = sheets.Select(s => (string?)s.Attribute("name") ?? "").ToArray();
            if (string.IsNullOrEmpty(input.Sheet)) return ExtensionWire.Json(new { sheets = names, readOnly = true });
            var sheet = sheets.SingleOrDefault(x => (string?)x.Attribute("name") == input.Sheet)
                ?? throw new ArgumentException("Unknown sheet.");
            string id = (string?)sheet.Attribute(R + "id") ?? throw new ArgumentException("Missing sheet id.");
            var rel = Read(zip, "xl/_rels/workbook.xml.rels").Elements(P + "Relationship")
                .SingleOrDefault(x => (string?)x.Attribute("Id") == id && x.Attribute("TargetMode") == null);
            string path = (string?)rel?.Attribute("Target") ?? "";
            path = path.StartsWith("/xl/", StringComparison.Ordinal) ? path.Substring(1) : "xl/" + path;
            if (!Regex.IsMatch(path, @"\Axl/worksheets/[A-Za-z0-9_-]+\.xml\z")) throw new ArgumentException("Unsupported worksheet target.");
            var shared = zip.GetEntry("xl/sharedStrings.xml") == null ? Array.Empty<string>() :
                Read(zip, "xl/sharedStrings.xml").Elements(S + "si").Select(TextRuns).ToArray();
            var data = Read(zip, path).Element(S + "sheetData") ?? throw new ArgumentException("Missing sheet data.");
            var rows = new List<int>();
            var tags = new List<object>();
            int total = 0, previous = 0;
            bool header = false;
            foreach (var row in data.Elements(S + "row"))
            {
                int number = (int?)row.Attribute("r") ?? 0;
                if (number <= previous || number > 1048576) throw new ArgumentException("Invalid row number.");
                previous = number;
                if (number == input.HeaderRow) header = true;
                if (number <= input.HeaderRow) continue;
                var values = new string?[4];
                foreach (var cell in row.Elements(S + "c"))
                {
                    string cellRef = (string?)cell.Attribute("r") ?? "";
                    var match = Regex.Match(cellRef, @"\A([A-Z]{1,3})([0-9]+)\z");
                    if (!match.Success || match.Groups[2].Value != number.ToString(CultureInfo.InvariantCulture))
                        throw new ArgumentException("Invalid cell reference at row " + number);
                    int index = Array.FindIndex(columns, c => string.Equals(c, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                    if (index < 0) continue;
                    if (values[index] != null || cell.Element(S + "f") != null)
                        throw new ArgumentException("Duplicate or formula cell " + cellRef + ". Export values first.");
                    string value = cell.Element(S + "v")?.Value ?? "";
                    switch ((string?)cell.Attribute("t") ?? "n")
                    {
                        case "s":
                            if (!int.TryParse(value, out int k) || k < 0 || k >= shared.Length) throw new ArgumentException("Invalid string at " + cellRef);
                            value = shared[k]; break;
                        case "inlineStr": value = TextRuns(cell.Element(S + "is")); break;
                        case "n": case "str": break;
                        default: throw new ArgumentException("Unsupported value at " + cellRef);
                    }
                    if (value.Length > 1024) throw new ArgumentException("Cell too long: " + cellRef);
                    values[index] = value.Trim();
                }
                if (values.All(string.IsNullOrWhiteSpace)) continue;
                if (values.Take(3).Any(string.IsNullOrWhiteSpace))
                    throw new ArgumentException("Missing name, address or type at row " + number);
                if (++total > 16384) throw new ArgumentException("Max 16384 I/O rows.");
                if (total <= input.Offset || tags.Count == input.MaxItems) continue;
                var tag = new { name = values[0], address = values[1], dataType = values[2], comment = values[3] ?? "", externalWritable = false };
                tags.Add(tag);
                rows.Add(number);
            }
            if (!header || total == 0) throw new ArgumentException("Missing header or I/O data.");
            bool more = total > input.Offset + (long)tags.Count;
            return ExtensionWire.Json(new { input.Sheet, total, tags, sourceRows = rows,
                page = new { hasMore = more, nextOffset = more ? (int?)(input.Offset + tags.Count) : null },
                readOnly = true, nativeCompileVerified = false,
                nextStep = "Collect ALL pages and check duplicate names and overlaps together before building a table." });
        }
    }
}
