using System;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Offline;
using Xunit;

public sealed class LadV16CpuTests
{
    private const string Small = "OrderNumber:6ES7 211-1AE40-0XB0/V4.4";
    private const string Mid = "OrderNumber:6ES7 214-1AG40-0XB0/V4.4";
    private const string Large = "OrderNumber:6ES7 511-1AK02-0AB0/V2.8";
    private static JsonElement Run(string op, object args) => OfflineOperations.Execute(op, ExtensionWire.Json(args));
    private static JsonElement Check(object args) => Run("check_cpu_compatibility_v16", args);
    private static string? Verdict(object args) => Check(args).GetProperty("verdict").GetString();

    [Fact] public void CatalogSeparatesTestedFirmwareFromUnverifiedVersions()
    {
        var rows = Run("cpu_catalog_v16", new { }).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(91, rows.Length);
        Assert.Equal(rows.Length, rows.Select(r => r.GetProperty("orderNumber").GetString()).Distinct().Count());
        foreach (var row in rows)
        {
            var id = row.GetProperty("selectedTypeIdentifier").GetString();
            var review = Check(new { typeIdentifier = id });
            Assert.Equal(row.GetProperty("engineering").GetString() == "passed" ? "identified" : "blocked",
                review.GetProperty("verdict").GetString());
            Assert.Equal(id, review.GetProperty("cpu").GetProperty("typeIdentifier").GetString());
            Assert.False(review.GetProperty("runtimeVerified").GetBoolean());
        }
        var older = Check(new { typeIdentifier = Small.Replace("V4.4", "V4.3") }).GetProperty("cpu");
        Assert.Equal("catalog_only", older.GetProperty("engineering").GetString());
        Assert.Equal("unverified", older.GetProperty("simulation").GetString());
        Assert.Equal("blocked", Verdict(new { typeIdentifier = Small.Replace("V4.4", "V9.9") }));
        Assert.Equal(1, Run("cpu_catalog_v16", new { query = "6ES7211-1AE40-0XB0", family = "S7-1200" }).GetProperty("count").GetInt32());
        Assert.Throws<ArgumentException>(() => Check(new { typeIdentifier = Large, markerBytes = 99999 }));
    }

    [Theory]
    [InlineData("OrderNumber:6ES7 513-2PL00-0AB0/V2.8")]
    [InlineData("OrderNumber:6ES7 516-2PN00-0AB0/V2.8")]
    public void ProModelsKeepTheirOrderNumberButUseTheObservedSimulatorSelection(string typeIdentifier)
    {
        var check = Check(new { typeIdentifier, simulationProfile = "ET 200SP" });
        Assert.Equal("identified", check.GetProperty("verdict").GetString());
        Assert.Equal("S7-1500", check.GetProperty("cpu").GetProperty("family").GetString());
        Assert.Equal("ET 200SP", check.GetProperty("cpu").GetProperty("simulationProfile").GetString());
        Assert.Equal("blocked", Verdict(new { typeIdentifier, simulationProfile = "S7-1500" }));
        Assert.Equal("blocked", Verdict(new { typeIdentifier = Small.Replace("V4.4", "V4.3"), simulationProfile = "S7-1200" }));
        Assert.Equal("blocked", Verdict(new { typeIdentifier = "OrderNumber:6ES7 211-1AE31-0XB0/V3.0", simulationProfile = "S7-1200" }));
    }

    [Fact] public void HardwareSelectionNeverGuessesBetweenCpusOrUsesTheStationName()
    {
        var item = new { classification = "CPU", typeIdentifier = Small, name = "1511" };
        var hardware = new { items = new[] { item } };
        Assert.Equal("blocked", Verdict(new { hardware, code = "n : LInt;" }));
        Assert.Throws<ArgumentException>(() => Check(new { hardware, typeIdentifier = Large }));
        Assert.Throws<ArgumentException>(() => Check(new { hardware = new { items = new[] { item, item } } }));
        Assert.Throws<ArgumentException>(() => Check(new { hardware = new { items = Array.Empty<object>() } }));
    }

    [Theory]
    [InlineData("x : LINT;")]
    [InlineData("x : ARRAY[1..2] OF ULint;")]
    [InlineData("x : LWord;")]
    [InlineData("x : LTIME;")]
    [InlineData("x : LDT;")]
    [InlineData("x : LTOD;")]
    public void ChecksActualCodeAndNeverClaimsVerified(string code)
    {
        Assert.Equal("blocked", Verdict(new { typeIdentifier = Small, code }));
        Assert.Equal("requires_native_compile", Verdict(new { typeIdentifier = Large, code }));
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireSource(Small, "SCL", code));
        LadV16Cpu.RequireSource(Large, "SCL", code);
        Assert.Equal("requires_native_compile", Verdict(new { typeIdentifier = Small, code = "x : LReal; // LINT \n (* ULINT *) \"LINT\" := 'LWORD'; #LINT := 0;" }));
        Assert.Equal("blocked", Verdict(new { typeIdentifier = Mid, language = "STL" }));
    }

    [Theory]
    [InlineData(Small, "%MW4094", true)]
    [InlineData(Small, "%MW4095", false)]
    [InlineData(Small, "%MX4095.7", true)]
    [InlineData(Small, "%mx4096.0", false)]
    [InlineData(Small, "%ML4088", true)]
    [InlineData(Small, "%ML4089", false)]
    [InlineData(Small, "%MX4095.8", false)]
    [InlineData(Small, "%MX12", false)]
    [InlineData(Small, "%M12", false)]
    [InlineData(Small, "%M4095.7", true)]
    [InlineData(Small, "%M4096.0", false)]
    [InlineData(Mid, "%MD8188", true)]
    [InlineData(Mid, "%MD8189", false)]
    [InlineData(Large, "%MD16380", true)]
    [InlineData(Large, "%MD16381", false)]
    [InlineData(Mid, "%M5.8", false)]
    [InlineData(Mid, "%MW999999999999999999999", false)]
    public void ChecksAddressWidth(string typeIdentifier, string address, bool allowed)
    {
        Assert.Equal(allowed ? "requires_native_compile" : "blocked", Verdict(new { typeIdentifier, code = "x := " + address + ";" }));
    }

    [Fact] public void BoundaryReportNamesTheFirstLastAndAllowedBytes()
    {
        var check = Check(new { typeIdentifier = Small, code = "x := %MW4095; y := %MW4095; // %ML99999" });
        var item = Assert.Single(check.GetProperty("markerOverruns").EnumerateArray());
        Assert.Equal(4095, item.GetProperty("firstByte").GetInt32());
        Assert.Equal(4096, item.GetProperty("lastByte").GetInt32());
        Assert.Equal(4095, item.GetProperty("lastAllowedByte").GetInt32());
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireTags(Small, new[] { ("LReal", "%ML4089") }));
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireSource(Small, "SCL", "x := %MX4096.0;"));
        Assert.Equal("identified", Verdict(new { typeIdentifier = Small, code = "   " }));
    }

    [Fact] public void FirmwareAndAddressChecksApplyAtNativeBoundaries()
    {
        const string legacy = "OrderNumber:6ES7 211-1AE31-0XB0/V3.0";
        const string code = "title : WString[10]; flag : WChar;";
        Assert.Equal("blocked", Verdict(new { typeIdentifier = legacy, code }));
        Assert.Equal("requires_native_compile", Verdict(new { typeIdentifier = Small, code }));
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireTags(Small, new[] { ("Word", "%MW4095") }));
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireTags(Small, new[] { ("LINT", "") }));
        LadV16Cpu.RequireTags(Mid, new[] { ("Word", "%MW4095") });
        var xml = System.Xml.Linq.XDocument.Parse("<Document><Engineering version='V16'/><SW.Blocks.FC>" +
            "<Address Area='Memory' Type='Word' BitOffset='32760'/></SW.Blocks.FC></Document>");
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireXml(Small, xml));
        LadV16Cpu.RequireXml(Mid, xml);
    }

    [Fact] public void ChecksGeneratedXmlAndRejectsMalformedOrAmbiguousDocuments()
    {
        const string header = "<Document><Engineering version=\"V16\"/>";
        const string obj = "<SW.Blocks.DB><Member Datatype=\"Array[1..8] of LInt\"/></SW.Blocks.DB>";
        Assert.Equal("blocked", Verdict(new { typeIdentifier = Mid, xml = header + obj + "</Document>" }));
        foreach (var xml in new[] { "<", "<!DOCTYPE test><Document/>", header + obj + obj + "</Document>", "<Document/>" })
            Assert.Throws<ArgumentException>(() => Check(new { typeIdentifier = Small, xml }));
        JsonElement Tags(string targetCpu) => Run("build_tag_table_v16", new {
            targetCpu, tableName = "Bench", tags = new[] { new { name = "State", address = "%M4096.0", dataType = "Bool" } }
        });
        Assert.Throws<ArgumentException>(() => Tags(Small));
        Assert.Throws<ArgumentException>(() => Tags("S7-1500"));
        Assert.Equal("requires_native_compile", Tags(Mid).GetProperty("cpuReview").GetProperty("verdict").GetString());
    }
}
