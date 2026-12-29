using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16WorkbookExperienceTests
{
    private static JsonElement Read(object input) => FeatureOperations.Execute("plc", "read_io_workbook_v16", ExtensionWire.Json(input));

    private static string Workbook(int n = 1, int noteLength = 0, string mode = "Internal",
        string extraLink = "", string extraSheet = "", string valueType = "str", bool address = true)
    {
        const string s = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            void Part(string name, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry("xl/" + name).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }
            Part("workbook.xml", $"<workbook xmlns='{s}' xmlns:r='{r}'><sheets><sheet name='站点' r:id='id1'/>{extraSheet}</sheets></workbook>");
            Part("_rels/workbook.xml.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'>" +
                $"<Relationship Id='id1' Type='{r}/worksheet' Target='/xl/worksheets/sheet1.xml' TargetMode='{mode}'/>{extraLink}</Relationships>");
            string comment = new string('测', noteLength);
            var cells = Enumerable.Range(2, n).Select(i => $"<row r='{i}'><c r='A{i}' t='str'><v>V{i}</v></c>" +
                (address ? $"<c r='B{i}' t='str'><v>%M{i}.0</v></c>" : "") +
                $"<c r='C{i}' t='{valueType}'><v>Bool</v></c><c r='D{i}' t='str'><v>{comment}</v></c></row>");
            Part("worksheets/sheet1.xml", $"<worksheet xmlns='{s}'><sheetData><row r='1'/>{string.Concat(cells)}</sheetData></worksheet>");
        }
        return Convert.ToBase64String(stream.ToArray());
    }

    [Fact] public void LongChineseNotesLeaveSpaceForTheEnvelopeAndReturnEverySourceRowExactlyOnce()
    {
        var xlsxBase64 = Workbook(500, 512);
        var first = Read(new { xlsxBase64, sheet = "站点", maxItems = 500, nameColumn = "a" });
        Assert.True(first.GetProperty("page").GetProperty("payloadLimited").GetBoolean());
        Assert.InRange(Encoding.UTF8.GetByteCount(first.GetRawText()), 1, 1024 * 1024);
        string hash = first.GetProperty("selectionSha256").GetString()!;
        int next = first.GetProperty("page").GetProperty("nextOffset").GetInt32();
        var sourceRows = new System.Collections.Generic.List<int>();
        var page = first;
        int consumed = 0;
        while (true)
        {
            Assert.Equal(hash, page.GetProperty("selectionSha256").GetString());
            Assert.InRange(Encoding.UTF8.GetByteCount(page.GetRawText()), 1, 1024 * 1024);
            int returned = page.GetProperty("tags").GetArrayLength();
            Assert.InRange(returned, 1, 500 - consumed);
            sourceRows.AddRange(page.GetProperty("sourceRows").EnumerateArray().Select(v => v.GetInt32()));
            consumed += returned;
            if (!page.GetProperty("page").GetProperty("hasMore").GetBoolean()) break;
            int offset = page.GetProperty("page").GetProperty("nextOffset").GetInt32();
            Assert.Equal(consumed, offset);
            page = Read(new { xlsxBase64, sheet = "站点", offset, maxItems = 500, expectedSelectionSha256 = hash });
        }
        Assert.Equal(Enumerable.Range(2, 500), sourceRows);
        Assert.Equal(500, consumed);
        Assert.Contains("expectedSelectionSha256", Assert.Throws<ArgumentException>(() =>
            Read(new { xlsxBase64, sheet = "站点", offset = next, nameColumn = "B", addressColumn = "A", expectedSelectionSha256 = hash })).Message);
        Assert.Contains("expectedSelectionSha256", Assert.Throws<ArgumentException>(() =>
            Read(new { xlsxBase64 = Workbook(500, 511), sheet = "站点", offset = next, expectedSelectionSha256 = hash })).Message);
    }

    [Fact] public void SheetNamesCellLocationsAndInvalidMappingsAreActionable()
    {
        var xlsxBase64 = Workbook();
        Assert.Equal(64, Read(new { xlsxBase64 }).GetProperty("workbookSha256").GetString()!.Length);
        Assert.Contains("站点", Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64, sheet = "Typo" })).Message);
        Assert.Contains("XFD", Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64, sheet = "站点", commentColumn = "XFE" })).Message);
        Assert.Contains("B2", Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = Workbook(address: false), sheet = "站点" })).Message);
        Assert.Contains("C2", Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = Workbook(valueType: "e"), sheet = "站点" })).Message);
        Assert.Contains("D2", Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = Workbook(noteLength: 513), sheet = "站点" })).Message);
        Assert.Contains("xlsxBase64", Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = "file.xlsx" })).Message);
    }

    [Fact] public void AmbiguousRelationshipsAndExternalTargetsAreNotRead()
    {
        Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = Workbook(mode: "External"), sheet = "站点" }));
        Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = Workbook(extraLink: "<Relationship Id='id1' Target='duplicate'/>"), sheet = "站点" }));
        Assert.Throws<ArgumentException>(() => Read(new { xlsxBase64 = Workbook(extraSheet: "<sheet name='站点' r:id='id2'/>") }));
    }
}
