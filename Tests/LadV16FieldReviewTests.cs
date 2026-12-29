using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Offline;
using Xunit;

public sealed class LadV16FieldReviewTests
{
    private static JsonElement Run(string op, object input) => OfflineOperations.Execute(op, ExtensionWire.Json(input));
    private static object Resource(string deviceId, string path, string xml) => new { deviceId, path, xml };
    private static object Tags(string address = "%I0.0", string plc = "P1") =>
        Resource(plc, address + ".xml", Run("build_tag_table_v16", new {
            tableName = "Bench", tags = new[] { new { name = "Start", address, dataType = "Bool" } }
        }).GetProperty("xml").GetString()!);
    private const string Csv = "Name,Address,DataType\nStart,%I0.0,Bool";

    [Fact] public void BothOrdersReportAllDeclarationVariants()
    {
        var resources = new[] { Tags(), Tags("%I1.0") };
        JsonElement Audit(object[] files) => Run("io_table_audit_v16", new { ioCsv = Csv, resources = files });
        var a = Audit(resources); var b = Audit(resources.Reverse().ToArray());
        Assert.False(a.GetProperty("consistent").GetBoolean());
        Assert.Equal(2, a.GetProperty("conflictingDeclarations").GetArrayLength());
        Assert.Equal(a.GetRawText(), b.GetRawText());
    }

    [Fact] public void ProgramAndScreenCoverageAreIndependentAndStationScoped()
    {
        var same = Tags();
        var bare = Run("io_table_audit_v16", new { ioCsv = Csv, resources = new[] { same } });
        Assert.Equal("incomplete", bare.GetProperty("verdict").GetString());
        Assert.Equal("not_provided", bare.GetProperty("coverage").GetProperty("hmi").GetString());
        Assert.Equal("not_provided", bare.GetProperty("coverage").GetProperty("program").GetString());
        var other = Run("io_table_audit_v16", new { ioCsv = Csv, resources = new[] { same,
            Resource("P2", "read.xml", LadV16Tests.Sample()), Tags(plc: "P2") } });
        Assert.False(other.GetProperty("consistent").GetBoolean());
        Assert.Single(other.GetProperty("ambiguousSymbols").EnumerateArray());
        Assert.Equal("P1", Assert.Single(other.GetProperty("unusedInLogic").EnumerateArray()).GetProperty("plcId").GetString());
    }

    [Fact] public void LatePagesRetainGlobalCountsAndLineNumbers()
    {
        var data = Csv + string.Concat(Enumerable.Range(1, 4100).Select(i => $"\nTag{i},%I{i}.0,Bool"));
        var result = Run("io_table_audit_v16", new { ioCsv = data, resources = new[] { Tags() }, offset = 4096 });
        Assert.Equal(4100, result.GetProperty("counts").GetProperty("missingInPlcDeclarations").GetInt32());
        var rows = result.GetProperty("missingInPlcDeclarations");
        Assert.Equal(4, rows.GetArrayLength());
        Assert.Equal(4102, rows[3].GetProperty("row").GetInt32());
        Assert.False(result.GetProperty("page").GetProperty("hasMore").GetBoolean());
    }

    [Fact] public void ArrayIndexSelectionIsExplicitAndBounded()
    {
        string members = string.Concat(Enumerable.Range(1, 60).Select(i => $"<Member Name='A{i}' Datatype='Array[1..8] of Bool'/>"));
        string xml = "<Document><Engineering version='V16'/><SW.Blocks.GlobalDB ID='0'><AttributeList><Name>Line</Name><Interface>" +
            "<Sections xmlns='http://www.siemens.com/automation/Openness/SW/Interface/v4'><Section Name='Static'>" +
            "<Member Name='Ready' Datatype='Bool'/>" + members + "</Section></Sections></Interface></AttributeList></SW.Blocks.GlobalDB></Document>";
        JsonElement Build(int index) => Run("build_hmi_from_plc_v16", new { resources = new[] { Resource("P1", "db", xml) },
            hmiTableName = "Tags", connectionName = "Line1", skipOffset = 50,
            arrayIndices = new System.Collections.Generic.Dictionary<string, int[]> { ["Line.A1"] = new[] { index } } });
        var value = Build(3);
        Assert.Equal(2, value.GetProperty("tagCount").GetInt32());
        Assert.Contains(".A1[3]", value.GetProperty("xml").GetString());
        Assert.Equal(9, value.GetProperty("skippedUnsupported").GetArrayLength());
        Assert.Throws<ArgumentException>(() => Build(0));
        var skipped = Run("build_hmi_from_plc_v16", new {
            resources = new[] { Resource("P1", "db", xml.Replace("<Member Name='Ready' Datatype='Bool'/>", "")) },
            hmiTableName = "Tags", connectionName = "Line1", skipOffset = 50 });
        Assert.False(skipped.GetProperty("candidateAvailable").GetBoolean());
        Assert.False(skipped.TryGetProperty("xml", out _));
        Assert.Equal(10, skipped.GetProperty("skippedUnsupported").GetArrayLength());
    }

    [Theory]
    [InlineData("Line.Station[0]", "P1", 0)]
    [InlineData("\"Line\".Station[3]", "P1", 0)]
    [InlineData("Line.Station[4]", "P1", 1)]
    [InlineData("Line.Station[-1]", "P1", 1)]
    [InlineData("Line.Station[0]", "P2", 1)]
    [InlineData("Line.Scalar[0]", "P1", 1)]
    public void PanelArrayBindingRequiresMappedDeviceAndInRangeIndex(string symbol, string device, int broken)
    {
        const string db = "<Document><Engineering version='V16'/><SW.Blocks.GlobalDB ID='0'><AttributeList><Name>Line</Name><Interface>" +
            "<Sections xmlns='http://www.siemens.com/automation/Openness/SW/Interface/v4'><Section Name='Static'>" +
            "<Member Name='Station' Datatype='Array[0..3] of Int'/><Member Name='Scalar' Datatype='Int'/>" +
            "</Section></Sections></Interface></AttributeList></SW.Blocks.GlobalDB></Document>";
        string table = "<Document><Engineering version='V16'/><Hmi.Tag.TagTable ID='0'><AttributeList><Name>Tags</Name></AttributeList>" +
            "<ObjectList><Hmi.Tag.Tag ID='1' CompositionName='Tags'><AttributeList><Name>Value</Name><AddressAccessMode>Symbolic</AddressAccessMode></AttributeList>" +
            "<LinkList><Connection TargetID='@OpenLink'><Name>Link</Name></Connection><ControllerTag TargetID='@OpenLink'><Name>" + symbol +
            "</Name></ControllerTag><DataType TargetID='@OpenLink'><Name>Int</Name></DataType><HmiDataType TargetID='@OpenLink'><Name>Int</Name></HmiDataType></LinkList>" +
            "</Hmi.Tag.Tag></ObjectList></Hmi.Tag.TagTable></Document>";
        var result = Run("io_table_audit_v16", new
        {
            ioCsv = Csv, mappings = new[] { new { hmiId = "Panel", connection = "Link", plcId = device } },
            resources = new[] { Tags(), Resource("P1", "db.xml", db), Resource("Panel", "tags.xml", table),
                Resource("Panel", "screen.xml", HmiReferenceFixture.Screen("Value").Replace("<Document>", "<Document><Engineering version='V16'/>")) }
        });
        Assert.Equal("supplied", result.GetProperty("coverage").GetProperty("hmi").GetString());
        Assert.Equal(broken, result.GetProperty("counts").GetProperty("brokenHmiBindings").GetInt32());
    }

    [Fact] public void NetworkComparisonAndHandoverIncludeSourceEvidence()
    {
        var beforeXml = LadV16Tests.Sample();
        var afterXml = beforeXml.Replace("Name='Start'", "Name='NewStart'");
        var diff = Run("compare_lad_networks_v16", new { beforeXml, afterXml });
        Assert.Equal("changed", diff.GetProperty("rows")[0].GetProperty("state").GetString());
        Assert.Contains("[ ] NewStart", diff.GetProperty("html").GetString());
        var docs = Run("generate_plc_docs_v16", new { resources = new[] { Resource("P1", "a.xml", beforeXml) } });
        Assert.Contains("Start", docs.GetProperty("markdown").GetString());
        Assert.Contains("a.xml", docs.GetProperty("markdown").GetString());
        Assert.Contains("SHA-256", docs.GetProperty("markdown").GetString());
    }

    private static JsonElement Replay(string csv, int offset = 0)
    {
        string xml = LadV16Tests.Sample();
        var target = new { components = new[] { "Motor" } };
        return Run("replay_lad_trace_v16", new { deviceId = "P1", xml, expectedSha256 = TextListDocument.Hash(xml),
            target, csv, offset, columns = new { command = new { components = new[] { "Start" } }, motor = target } });
    }

    [Fact] public void MissingSamplesStayUnknownAndPagingKeepsLastTransition()
    {
        var frames = Replay("timeMs,command,motor\n0,0,0\n10,1,0\n20,,0\n30,1,1", 1).GetProperty("frames");
        Assert.Equal("command", frames[0].GetProperty("changed")[0].GetString());
        Assert.Equal("condition_disagrees", frames[0].GetProperty("diagnostic").GetProperty("status").GetString());
        Assert.Equal("unknown", frames[1].GetProperty("diagnostic").GetProperty("status").GetString());
        Assert.Equal("active", frames[2].GetProperty("diagnostic").GetProperty("status").GetString());
        Assert.Throws<ArgumentException>(() => Replay("timeMs,command,motor\n1,1,0\n1,0,0"));
        Assert.Throws<ArgumentException>(() => Replay("timeMs,command,motor\n1,2,0"));
    }

    [Fact] public void LargeTraceUsesBoundedPagesWithoutLosingTransitionsOrAcceptingStaleMappings()
    {
        string xml = LadV16Tests.Sample();
        var target = new { components = new[] { "Motor" } };
        var columns = Enumerable.Range(0, 32).ToDictionary(i => "列" + i + new string('量', 180),
            i => new { components = new[] { i == 0 ? "Start" : "Extra" + i } });
        string csv = "timeMs," + string.Join(",", columns.Keys) + "\n" +
            string.Join("\n", Enumerable.Range(0, 80).Select(i => i + "," + string.Join(",", Enumerable.Repeat(i % 2, columns.Count))));
        JsonElement Page(int offset, string data, string? hash = null)
        {
            var input = new System.Collections.Generic.Dictionary<string, object> {
                ["xml"] = xml, ["target"] = target, ["expectedSha256"] = TextListDocument.Hash(xml), ["deviceId"] = "P",
                ["columns"] = columns, ["csv"] = data, ["offset"] = offset, ["maxItems"] = 100 };
            if (hash != null) input.Add("expectedSelectionSha256", hash);
            return Run("replay_lad_trace_v16", input);
        }
        var page = Page(0, csv);
        Assert.True(page.GetProperty("payloadLimited").GetBoolean());
        string hash = page.GetProperty("selectionSha256").GetString()!;
        int count = 0;
        while (true)
        {
            Assert.True(Encoding.UTF8.GetByteCount(page.GetRawText()) < 900 * 1024);
            foreach (var frame in page.GetProperty("frames").EnumerateArray())
            {
                Assert.Equal(count, frame.GetProperty("timeMs").GetInt32());
                Assert.Equal(count == 0 ? 0 : columns.Count, frame.GetProperty("changed").GetArrayLength());
                count++;
            }
            if (page.GetProperty("nextOffset").ValueKind == JsonValueKind.Null) break;
            Assert.Equal(count, page.GetProperty("nextOffset").GetInt32());
            page = Page(count, csv, hash);
        }
        Assert.Equal(80, count);
        Assert.Throws<ArgumentException>(() => Page(1, csv + "\n80,0", hash));
        Assert.Contains("row", Assert.Throws<ArgumentException>(() => Page(0, csv + "\n80,0")).Message);
        columns[columns.Keys.First()] = new { components = new[] { "Another" } };
        Assert.Contains("expectedSelectionSha256", Assert.Throws<ArgumentException>(() => Page(1, csv, hash)).Message);
    }

    [Fact] public void CaseReviewMatchesPortNamesButRequiresExactValuesAndAccountsForLaterPages()
    {
        var cases = Enumerable.Range(1, 3).Select(i => new { name = "C" + i, expect = new { Ready = true, Speed = i } }).ToArray();
        var plan = Run("expand_plc_template_v16", new { pattern = "sil_testbench", targetBlockName = "FB_Demo", cases });
        var expectedPlanSha256 = plan.GetProperty("planSha256").GetString()!.ToUpperInvariant();
        object[] observations = { new { index = 3, actual = new { SPEED = "3" } }, new { index = 1, actual = new { ready = true, speed = 1 } } };
        var first = Run("verify_plcsim_cases_v16", new { cases, observations, expectedPlanSha256, maxItems = 1 });
        Assert.True(first.GetProperty("results")[0].GetProperty("passed").GetBoolean());
        Assert.False(first.GetProperty("passed").GetBoolean());
        Assert.Equal(1, first.GetProperty("failed").GetInt32());
        Assert.Equal(3, first.GetProperty("missing").GetInt32());
        Assert.Equal("[2,3]", first.GetProperty("missingCases").GetRawText());
        Assert.Equal("[3]", first.GetProperty("failedCases").GetRawText());
        Assert.Equal(1, first.GetProperty("page").GetProperty("nextOffset").GetInt32());
        string expectedSelectionSha256 = first.GetProperty("selectionSha256").GetString()!;
        var last = Run("verify_plcsim_cases_v16", new { cases, observations, expectedPlanSha256, expectedSelectionSha256, offset = 1 });
        Assert.Equal(2, last.GetProperty("results").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, last.GetProperty("page").GetProperty("nextOffset").ValueKind);
        Assert.Throws<ArgumentException>(() => Run("verify_plcsim_cases_v16", new { cases, observations = Array.Empty<object>(), expectedPlanSha256, expectedSelectionSha256, offset = 1 }));
        var clash = new System.Collections.Generic.Dictionary<string, bool> { ["Ready"] = true, ["READY"] = false };
        Assert.Throws<ArgumentException>(() => Run("verify_plcsim_cases_v16", new { cases, observations = new[] { new { index = 1, actual = clash } }, expectedPlanSha256 }));
        Assert.Throws<ArgumentException>(() => Run("expand_plc_template_v16", new { pattern = "sil_testbench", targetBlockName = "FB_Demo", cases = new[] { new { expect = clash } } }));
    }

    [Fact] public void V16WatchTableUsesNativeMultilingualCommentRows()
    {
        var monitor = Run("expand_plc_template_v16", new { pattern = "permissive_monitor", blockName = "FB_ConditionReport", conditions = new[] { "Ready", "Available" } });
        var xml = XDocument.Parse(monitor.GetProperty("bench").GetProperty("watchTableXml").GetString()!);
        var heading = Assert.Single(xml.Descendants("SW.WatchAndForceTables.PlcTableCommentEntry"));
        Assert.Equal("Entries", (string?)heading.Attribute("CompositionName"));
        Assert.Null(heading.Element("AttributeList"));
        Assert.Equal(6, xml.Descendants("SW.WatchAndForceTables.PlcWatchTableEntry").Count());
        foreach (var row in xml.Descendants().Where(e => (string?)e.Attribute("CompositionName") == "Entries"))
        {
            var comment = row.Element("ObjectList")!.Element("MultilingualText")!;
            Assert.Equal("Comment", (string?)comment.Attribute("CompositionName"));
            var text = comment.Element("ObjectList")!.Element("MultilingualTextItem")!.Element("AttributeList")!;
            Assert.Equal("zh-CN", text.Element("Culture")!.Value);
            Assert.False(string.IsNullOrEmpty(text.Element("Text")!.Value));
        }
        var ids = xml.Descendants().Attributes("ID").Select(x => x.Value).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact] public void MonitorEmitsCasesAndVerificationRequiresEveryObservation()
    {
        var monitor = Run("expand_plc_template_v16", new { pattern = "permissive_monitor", conditions = new[] { "Ready", "Available" } });
        var bench = monitor.GetProperty("bench");
        var cases = bench.GetProperty("cases");
        Assert.Equal(3, cases.GetArrayLength());
        foreach (var src in monitor.GetProperty("sources").EnumerateArray().Concat(bench.GetProperty("sources").EnumerateArray()))
        {
            var lint = Run("lint_scl_v16", new { files = new[] { src } });
            Assert.Equal(0, lint.GetProperty("errorCount").GetInt32());
        }
        Assert.Contains("Actual_FirstMissing", bench.GetProperty("sources")[1].GetProperty("code").GetString());
        var hash = bench.GetProperty("planSha256").GetString();
        JsonElement Check(object observations, string? fingerprint) =>
            Run("verify_plcsim_cases_v16", new { cases, observations, expectedPlanSha256 = fingerprint });
        var ok = cases.EnumerateArray().Select((c,i) => new { index = i + 1, actual = c.GetProperty("expect") }).ToArray();
        Assert.True(Check(ok, hash).GetProperty("passed").GetBoolean());
        var bad = Check(new[] { new { index = 1, actual = new System.Collections.Generic.Dictionary<string, int> { ["FirstMissing"] = 2 } } }, hash);
        Assert.Equal(1, bad.GetProperty("failed").GetInt32());
        Assert.Equal(5, bad.GetProperty("missing").GetInt32());
        Assert.Throws<ArgumentException>(() => Check(ok, "stale"));
        Assert.Throws<ArgumentException>(() => Check(new[] { ok[0], ok[0] }, hash));
        Assert.Throws<ArgumentException>(() => Run("expand_plc_template_v16", new { pattern = "sil_testbench", targetBlockName = "FB_Test", cases = new[] { new { name = "empty" } } }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExcelColumnMappingPreservesRowsAndRejectsFormulas(bool formula)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            void Write(string name, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry("xl/" + name).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Write("workbook.xml", $"<workbook xmlns='{ns}' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='点表' r:id='r1'/></sheets></workbook>");
            Write("_rels/workbook.xml.rels", "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='r1' Target='worksheets/sheet1.xml'/></Relationships>");
            Write("sharedStrings.xml", $"<sst xmlns='{ns}'><si><t>Start</t></si></sst>");
            Write("worksheets/sheet1.xml", $"<worksheet xmlns='{ns}'><sheetData><row r='2'/><row r='7'><c r='E7' t='s'><v>0</v></c>" +
                "<c r='B7' t='inlineStr'><is><t>%I0.0</t></is></c><c r='C7' t='str'>" + (formula ? "<f>1+1</f>" : "") + "<v>Bool</v></c></row></sheetData></worksheet>");
        }
        var xlsxBase64 = Convert.ToBase64String(stream.ToArray());
        var operation = "read_io_workbook_v16";
        Assert.Equal("点表", Run(operation, new { xlsxBase64 }).GetProperty("sheets")[0].GetString());
        JsonElement Extract() => Run(operation, new { xlsxBase64, sheet = "点表", headerRow = 2, nameColumn = "E" });
        if (formula) { Assert.Throws<ArgumentException>(() => Extract()); return; }
        var rows = Extract();
        Assert.Equal(7, rows.GetProperty("sourceRows")[0].GetInt32());
        var plc = Run("build_tag_table_v16", new { tableName = "Bench", tags = rows.GetProperty("tags") });
        Assert.Contains("Start", plc.GetProperty("xml").GetString());
    }
}
