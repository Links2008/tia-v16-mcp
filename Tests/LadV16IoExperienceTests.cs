using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Offline;
using Xunit;

public sealed class LadV16IoExperienceTests
{
    private static JsonElement Run(string op, object input) => OfflineOperations.Execute(op, ExtensionWire.Json(input));
    private static JsonElement Build(string csv) => Run("build_tag_table_v16", new { tableName = "Bench", csv });
    private static string Table(string csv) => Build(csv).GetProperty("xml").GetString()!;
    private static object Resource(string deviceId = "P1", string name = "Start", string address = "I0.0") =>
        new { deviceId, path = "Tags.xml", xml = "\uFEFF" + Table(name + "," + address + ",Bool") };
    private static JsonElement Audit(string ioCsv, params object[] resources) =>
        Run("io_table_audit_v16", new { ioCsv, resources });

    [Fact] public void ExcelDialectPreservesMultilineCommentsPermissionsAndPhysicalRows()
    {
        const string csv = "\uFEFF\nsep=;\r\n变量名;变量类型;变量地址;备注;External writable;外部可见;外部可访问\r\n" +
            "MotorTag;Bool;%AX001.0;\"阀 2\"\"，\r\n启动;现场\";false;否;1\r\nRun;Bool;I0.0;Valve 2\";0;1;true";
        var xml = Table(csv);
        var tags = XDocument.Parse(xml).Descendants("SW.Tags.PlcTag").ToArray();
        Assert.Equal(2, tags.Length);
        Assert.Equal("阀 2\"，\n启动;现场", tags[0].Descendants("Text").Single().Value.Replace("\r\n", "\n"));
        Assert.Equal("Valve 2\"", tags[1].Descendants("Text").Single().Value);
        Assert.Equal("%Q1.0", tags[0].Descendants("LogicalAddress").Single().Value);
        Assert.Equal("false", tags[0].Descendants("ExternalVisible").Single().Value);
        Assert.All(tags, t => Assert.Equal("false", t.Descendants("ExternalWritable").Single().Value));
        var result = Audit(csv, new { deviceId = "P1", path = "tags.xml", xml = xml.Replace("%I0.0", "%I0.1") });
        Assert.Equal(6, Assert.Single(result.GetProperty("addressMismatches").EnumerateArray()).GetProperty("row").GetInt32());
    }

    [Theory]
    [InlineData("MotorTag,%MW10", "Int", "%MW10")]
    [InlineData("Name,EW0002", "Int", "%IW2")]
    [InlineData("Start,A0.1", "Bool", "%Q0.1")]
    [InlineData("输入变量,IX0.0", "Bool", "%I0.0")]
    public void HeaderlessFirstSymbolIsNeverDropped(string csv, string type, string address)
    {
        var doc = XDocument.Parse(Table(csv));
        Assert.Equal(type, doc.Descendants("DataTypeName").Single().Value);
        Assert.Equal(address, doc.Descendants("LogicalAddress").Single().Value);
    }

    [Theory]
    [InlineData("Name,Address,Type\nA,M0.0,Bool\n,,Real", "3")]
    [InlineData("Name,Address,Comment\nA,M0.0,\"unclosed", "2")]
    [InlineData("Name,Address,Comment\nA,M0.0,\"text\"oops", "2")]
    [InlineData("Name,Address,Comment\nA,M0.0,Motor,On", "2")]
    [InlineData("Name,Address,地址\nA,M0.0,M1.0", "address")]
    [InlineData("Name,Address,ExternalWritable\nA,M0.0,?", "externalWritable")]
    [InlineData("Name,Address\nA,M5.8", "2")]
    [InlineData("Name,Address\nA,MW1.1", "2")]
    [InlineData("Name,Address\nA,M0", "2")]
    public void MalformedDataIsActionable(string csv, string context)
    {
        Assert.Contains(context, Assert.Throws<ArgumentException>(() => Build(csv)).Message);
    }

    [Fact] public void AddressOnlyDoesNotMatchBySymbolAndIsExplicitlyIncomplete()
    {
        const string csv = "\n\nLogical Address;Data Type\n%EX000.0;Bool";
        var one = Audit(csv, Resource());
        Assert.True(one.GetProperty("consistent").GetBoolean());
        Assert.Equal("incomplete", one.GetProperty("verdict").GetString());
        Assert.Equal("Start", one.GetProperty("unusedInLogic")[0].GetProperty("symbol").GetString());
        Assert.Empty(one.GetProperty("missingInPlcDeclarations").EnumerateArray());
        var many = Audit(csv, Resource(), Resource("P2", "Door"));
        Assert.Equal("differences", many.GetProperty("verdict").GetString());
        Assert.Equal(2, many.GetProperty("ambiguousSymbols")[0].GetProperty("candidates").GetArrayLength());
        Assert.False(Audit("Name,Address\nOther,I0.0", Resource()).GetProperty("consistent").GetBoolean());
    }

    [Fact] public void AuditDoesNotIgnoreTypeOrDuplicateHeaderAndPreservesWorksheetRows()
    {
        const string csv = "Tag Name,Address,Data type,Comment\nStart,%E0.0,Int,\"line\n2\"\nMissing,M1.0,Bool,\n";
        var resources = new[] { Resource() };
        var result = Run("io_table_audit_v16", new { ioCsv = csv, resources, sourceRows = new[] { 4, 11 } });
        Assert.False(result.GetProperty("consistent").GetBoolean());
        Assert.Equal(4, result.GetProperty("dataTypeMismatches")[0].GetProperty("row").GetInt32());
        Assert.Equal(11, result.GetProperty("missingInPlcDeclarations")[0].GetProperty("row").GetInt32());
        Assert.Empty(result.GetProperty("addressMismatches").EnumerateArray());
        Assert.Throws<ArgumentException>(() => Audit("Name,Address,Address\nStart,I0.0,Q0.0", resources));
        foreach (int[] sourceRows in new[] { new[] { 4 }, new[] { 4, 4 }, new[] { 0, 1 }, new[] { 1, 1048577 } })
            Assert.Throws<ArgumentException>(() => Run("io_table_audit_v16", new { ioCsv = csv, resources, sourceRows }));
    }

    [Fact] public void AliasConflictsAreBoundedEvenWhenStrictModeIsOff()
    {
        var tags = Enumerable.Range(0, 100).Select(i => new { name = "N" + i, address = i % 2 == 0 ? "E0.1" : "%IX0.1" });
        var result = Run("build_tag_table_v16", new { tableName = "Test", tags, strictOverlapCheck = false });
        Assert.Equal(4950, result.GetProperty("conflictCount").GetInt32());
        Assert.Equal(64, result.GetProperty("conflicts").GetArrayLength());
        Assert.True(result.GetProperty("conflictsTruncated").GetBoolean());
        Assert.DoesNotContain("plc_apply_engineering", result.GetProperty("nextStep").GetString());
        Assert.Contains("plc_preview_xml_import", Build("Input,I0.1").GetProperty("nextStep").GetString());
        Assert.Throws<ArgumentException>(() => Run("build_tag_table_v16", new { tableName = "Test", tags }));
    }

    [Fact] public void MissingDeclarationEvidenceAndCommentOnlySclAreNotCoverage()
    {
        string xml = Table("Start,I0.0,Bool").Replace("<DataTypeName>Bool</DataTypeName>", "");
        var result = Audit("Tag,Address,Type\nStart,I0.0,Bool",
            new { deviceId = "P1", path = "Tags.xml", xml },
            new { deviceId = "P1", path = "Notes.scl", xml = "// no program here" });
        var coverage = result.GetProperty("coverage");
        Assert.Equal("not_provided", coverage.GetProperty("program").GetString());
        Assert.Contains("missing_plc_type", coverage.GetProperty("limitations").ToString());
    }
}
