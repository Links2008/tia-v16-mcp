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
            public string ExpectedSelectionSha256 { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 200;
        }

        internal static object Schema()
        {
            var column = new { type = "string", pattern = "^[A-Za-z]{1,3}$", description = "Excel column A..XFD. Defaults: A name, B address, C type, D comment." };
            return new { type = "object", additionalProperties = false, required = new[] { "xlsxBase64" }, properties = new {
                xlsxBase64 = new { type = "string", maxLength = 4000000 },
                sheet = new { type = "string", description = "Omit for sheet names. Supply the exact sheet name for data." },
                headerRow = new { type = "integer", minimum = 1, maximum = 1048576, @default = 1 },
                nameColumn = column, addressColumn = column, typeColumn = column, commentColumn = column,
                expectedSelectionSha256 = new { type = "string", pattern = "^[0-9a-fA-F]{64}$",
                    description = "继续取页时携带首个数据页的 selectionSha256，防止混入不同文件、工作表或列映射。" },
                offset = new { type = "integer", minimum = 0 }, maxItems = new { type = "integer", minimum = 1, maximum = 500, @default = 200 }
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

        private static bool IsColumn(string? column) =>
            column != null && Regex.IsMatch(column, @"\A[A-Za-z]{1,3}\z") &&
            (column.Length < 3 || string.Compare(column, "XFD", StringComparison.OrdinalIgnoreCase) <= 0);

        private static readonly int[] ColumnLimits = { 128, 64, 128, 512 };
        private static readonly string[] ColumnRoles = { "name", "address", "dataType", "comment" };

        internal static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (string.IsNullOrWhiteSpace(input.XlsxBase64) || input.XlsxBase64.Length > 4000000 ||
                input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 500 || input.HeaderRow < 1 || input.HeaderRow > 1048576)
                throw new ArgumentException("Invalid workbook size, header row or page.");
            var columns = new[] { input.NameColumn, input.AddressColumn, input.TypeColumn, input.CommentColumn };
            if (columns.Any(c => !IsColumn(c)) || columns.Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length)
                throw new ArgumentException("Select four different Excel columns (A..XFD). 请分别指定变量名、地址、数据类型和注释列。");
            columns = columns.Select(c => c.ToUpperInvariant()).ToArray();
            byte[] bytes;
            try { bytes = Convert.FromBase64String(input.XlsxBase64); }
            catch (FormatException) { throw new ArgumentException("xlsxBase64 无效。请将 .xlsx 原始文件字节编码一次，不要传文件路径或 data: 前缀。"); }
            string workbookSha256 = TextListDocument.Hash(bytes);
            using var stream = new MemoryStream(bytes, false);
            ZipArchive archive;
            try { archive = new ZipArchive(stream, ZipArchiveMode.Read); }
            catch (InvalidDataException) { throw new ArgumentException("无法读取 .xlsx 文件，请检查文件是否损坏、加密或仍为旧版 .xls 格式。"); }
            using var zip = archive;
            if (zip.Entries.Count > 512 || zip.Entries.Any(e => e.Length > 16000000) ||
                zip.Entries.Sum(e => e.Length) > 32000000 ||
                zip.Entries.Select(e => e.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != zip.Entries.Count)
                throw new ArgumentException("Oversized or ambiguous workbook.");
            var sheets = Read(zip, "xl/workbook.xml").Element(S + "sheets")?.Elements(S + "sheet").ToList();
            if (sheets == null || sheets.Count == 0) throw new ArgumentException("No worksheet found.");
            var names = sheets.Select(s => (string?)s.Attribute("name") ?? "").ToArray();
            if (names.Length > 512 || names.Any(string.IsNullOrWhiteSpace) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new ArgumentException("工作表名为空、重复或工作表超过 512 张，无法唯一定位。");
            if (string.IsNullOrEmpty(input.Sheet))
            {
                if (args.TryGetProperty("expectedSelectionSha256", out _)) throw new ArgumentException("expectedSelectionSha256 需要同时传入 sheet。");
                return ExtensionWire.Json(new { sheets = names, workbookSha256, readOnly = true });
            }
            var sheet = sheets.SingleOrDefault(x => (string?)x.Attribute("name") == input.Sheet)
                ?? throw new ArgumentException("Unknown sheet. 请使用准确工作表名，可选 " + string.Join("、", names.Take(10)) + (names.Length > 10 ? " …" : ""));
            string selectionSha256 = TextListDocument.Hash(JsonSerializer.Serialize(new {
                workbookSha256, input.Sheet, input.HeaderRow, columns
            }, ExtensionWire.Options));
            if (args.TryGetProperty("expectedSelectionSha256", out _) && !string.Equals(input.ExpectedSelectionSha256, selectionSha256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("expectedSelectionSha256 不匹配。文件、工作表或列映射已变化，请丢弃旧页并从 offset=0 重新读取。");
            string id = (string?)sheet.Attribute(R + "id") ?? throw new ArgumentException("Missing sheet id.");
            var links = Read(zip, "xl/_rels/workbook.xml.rels").Elements(P + "Relationship")
                .Where(x => (string?)x.Attribute("Id") == id).Take(2).ToArray();
            if (links.Length != 1 || ((string?)links[0].Attribute("TargetMode") ?? "Internal") != "Internal" ||
                (links[0].Attribute("Type") != null && (string?)links[0].Attribute("Type") != R.NamespaceName + "/worksheet"))
                throw new ArgumentException("工作表关系缺失、重复或不是内部工作表。不会打开外部链接。");
            var rel = links[0];
            string path = (string?)rel?.Attribute("Target") ?? "";
            path = path.StartsWith("/xl/", StringComparison.Ordinal) ? path.Substring(1) : "xl/" + path;
            if (!Regex.IsMatch(path, @"\Axl/worksheets/[A-Za-z0-9_-]+\.xml\z")) throw new ArgumentException("Unsupported worksheet target.");
            var shared = zip.GetEntry("xl/sharedStrings.xml") == null ? Array.Empty<string>() :
                Read(zip, "xl/sharedStrings.xml").Elements(S + "si").Select(TextRuns).ToArray();
            var data = Read(zip, path).Element(S + "sheetData") ?? throw new ArgumentException("Missing sheet data.");
            var rows = new List<int>();
            var tags = new List<object>();
            int total = 0, previous = 0, pageBytes = 0;
            bool payloadLimited = false;
            bool header = false;
            foreach (var row in data.Elements(S + "row"))
            {
                if (!int.TryParse((string?)row.Attribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    number <= previous || number > 1048576) throw new ArgumentException("Invalid row number after row " + previous + ".");
                previous = number;
                if (number == input.HeaderRow) header = true;
                if (number <= input.HeaderRow) continue;
                var values = new string?[4];
                foreach (var cell in row.Elements(S + "c"))
                {
                    string cellRef = (string?)cell.Attribute("r") ?? "";
                    var match = Regex.Match(cellRef, @"\A([A-Z]{1,3})([0-9]+)\z");
                    if (!match.Success || !IsColumn(match.Groups[1].Value) || match.Groups[2].Value != number.ToString(CultureInfo.InvariantCulture))
                        throw new ArgumentException("Invalid cell reference at row " + number);
                    int index = Array.FindIndex(columns, c => string.Equals(c, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                    if (index < 0) continue;
                    if (values[index] != null || cell.Element(S + "f") != null)
                        throw new ArgumentException("Duplicate or formula cell " + cellRef + ". Export values first.");
                    string value = cell.Element(S + "v")?.Value ?? "";
                    switch ((string?)cell.Attribute("t") ?? "n")
                    {
                        case "s":
                            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int k) || k < 0 || k >= shared.Length) throw new ArgumentException("Invalid string at " + cellRef);
                            value = shared[k]; break;
                        case "inlineStr": value = TextRuns(cell.Element(S + "is")); break;
                        case "n": case "str": break;
                        case "e": throw new ArgumentException("Excel 单元格 " + cellRef + " 含错误值，请先修正后再导出点表。");
                        default: throw new ArgumentException("Unsupported value at " + cellRef);
                    }
                    value = index == 3 ? value : value.Trim();
                    if (value.Length > ColumnLimits[index] || index != 3 && value.Any(char.IsControl))
                        throw new ArgumentException($"单元格 {cellRef} 的 {ColumnRoles[index]} 超过 {ColumnLimits[index]} 字符或含控制字符。");
                    values[index] = value;
                }
                if (values.All(string.IsNullOrWhiteSpace)) continue;
                if (values.Take(3).Any(string.IsNullOrWhiteSpace))
                {
                    int missing = Array.FindIndex(values, string.IsNullOrWhiteSpace);
                    throw new ArgumentException($"Missing name, address or type at row {number}. 缺少 {ColumnRoles[missing]}，请检查 {columns[missing]}{number} 及列映射。");
                }
                if (++total > 16384) throw new ArgumentException("Max 16384 I/O rows.");
                if (total <= input.Offset || tags.Count == input.MaxItems || payloadLimited) continue;
                var tag = new { name = values[0], address = values[1], dataType = values[2], comment = values[3] ?? "", externalWritable = false };
                // A fixed row count can exceed the 1 MiB reply budget for escaped CJK comments.
                pageBytes += Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(tag, ExtensionWire.Options)) + 1;
                if (pageBytes > 768 * 1024) { payloadLimited = true; continue; }
                tags.Add(tag);
                rows.Add(number);
            }
            if (!header || total == 0) throw new ArgumentException("Missing header or I/O data.");
            bool more = total > input.Offset + (long)tags.Count;
            return ExtensionWire.Json(new { input.Sheet, workbookSha256, selectionSha256, input.HeaderRow, total, tags, sourceRows = rows,
                page = new { input.Offset, input.MaxItems, returned = tags.Count, payloadLimited, hasMore = more, nextOffset = more ? (int?)(input.Offset + tags.Count) : null },
                readOnly = true, nativeCompileVerified = false,
                nextStep = "Collect ALL pages with expectedSelectionSha256 and page.nextOffset. Keep sourceRows with the corresponding CSV rows for io_table_audit_v16. Check duplicates and overlaps across the combined selection." });
        }
    }
}
