using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16AnalysisBoundaryTests
{
    private static readonly XNamespace F = LadV16Document.Flg;
    private static object Target(string name = "Motor", string scope = "GlobalVariable") => new { scope, components = new[] { name } };
    private static object Sample(string name, bool value) => new { components = new[] { name }, value };
    private static JsonElement Run(string op, object value) => FeatureOperations.Execute("plc", op, ExtensionWire.Json(value));
    private static JsonElement Diagnose(string xml, params object[] values) => Run("diagnose_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), target = Target(), snapshot = values });
    internal static string Circuit(bool parallel)
    {
        var doc = XDocument.Parse(LadV16Tests.Sample()); var parts = doc.Descendants(F + "Parts").Single(); var wires = doc.Descendants(F + "Wires").Single();
        parts.Add(new XElement(F + "Access", new XAttribute("Scope", "GlobalVariable"), new XAttribute("UId", "31"), new XElement(F + "Symbol", new XElement(F + "Component", new XAttribute("Name", "Permit")))));
        parts.Add(new XElement(F + "Part", new XAttribute("Name", "Contact"), new XAttribute("UId", "32")));
        XElement Pin(string uid, string name) => new XElement(F + "NameCon", new XAttribute("UId", uid), new XAttribute("Name", name));
        XElement Wire(string uid, params XElement[] pins) => new XElement(F + "Wire", new XAttribute("UId", uid), pins);
        wires.Elements().Single(w => (string?)w.Attribute("UId") == "27").Remove();
        wires.Add(Wire("34", new XElement(F + "IdentCon", new XAttribute("UId", "31")), Pin("32", "operand")));
        if (parallel)
        {
            parts.Add(new XElement(F + "Part", new XAttribute("Name", "O"), new XAttribute("UId", "33"), new XElement(F + "TemplateValue", new XAttribute("Name", "Card"), new XAttribute("Type", "Cardinality"), "2")));
            wires.Elements().Single(w => (string?)w.Attribute("UId") == "25").Add(Pin("32", "in"));
            wires.Add(Wire("35", Pin("23", "out"), Pin("33", "in1")), Wire("36", Pin("32", "out"), Pin("33", "in2")), Wire("37", Pin("33", "out"), Pin("24", "in")));
        }
        else wires.Add(Wire("35", Pin("23", "out"), Pin("32", "in")), Wire("36", Pin("32", "out"), Pin("24", "in")));
        return doc.ToString();
    }
    [Theory]
    [InlineData(false, false, false)] [InlineData(false, false, true)] [InlineData(false, true, false)] [InlineData(false, true, true)]
    [InlineData(true, false, false)] [InlineData(true, false, true)] [InlineData(true, true, false)] [InlineData(true, true, true)]
    public void SeriesAndParallelFollowTheirTruthTables(bool parallel, bool start, bool permit)
    {
        bool expected = parallel ? start || permit : start && permit;
        var result = Diagnose(Circuit(parallel), Sample("Start", start), Sample("Permit", permit), Sample("Motor", expected));
        Assert.Equal(expected, result.GetProperty("writers")[0].GetProperty("writtenValue").GetBoolean());
        Assert.Equal(expected ? "active" : "blocked", result.GetProperty("status").GetString());
    }
    [Fact] public void MissingOrBranchKeepsKnownValueButDoesNotClaimCompleteSampling()
    {
        var result = Diagnose(Circuit(true), Sample("Start", true), Sample("Motor", true));
        Assert.True(result.GetProperty("writers")[0].GetProperty("writtenValue").GetBoolean());
        Assert.Equal("unknown", result.GetProperty("status").GetString());
        Assert.Contains("Permit", result.GetProperty("missingSymbols").GetRawText());
    }
    [Fact] public void ParallelUnmetConditionsKeepTheAnyRelationship()
    {
        var result = Diagnose(Circuit(true), Sample("Start", false), Sample("Permit", false), Sample("Motor", false));
        string unmet = result.GetProperty("writers")[0].GetProperty("unmet").GetRawText();
        Assert.Contains("any", unmet); Assert.Contains("Start", unmet); Assert.Contains("Permit", unmet);
    }
    [Fact] public void NegatedCoilIsVisibleAndUsesInversePowerFlow()
    {
        string xml = LadV16Tests.Sample().Replace("<Part Name='Coil' UId='24'/>", "<Part Name='Coil' UId='24'><Negated Name='operand'/></Part>");
        var result = Diagnose(xml, Sample("Start", true), Sample("Motor", false));
        Assert.True(result.GetProperty("writers")[0].GetProperty("negated").GetBoolean());
        Assert.False(result.GetProperty("writers")[0].GetProperty("writtenValue").GetBoolean());
    }
    [Fact] public void MultipleWritersAreNotReducedToOneConvenientNetwork()
    {
        var doc = XDocument.Parse(LadV16Tests.Sample()); var first = doc.Descendants("SW.Blocks.CompileUnit").Single(); var next = new XElement(first);
        foreach (var id in next.DescendantsAndSelf().Attributes("ID")) id.Value = id.Value == "A" ? "D" : id.Value == "B" ? "E" : "F";
        first.AddAfterSelf(next);
        Assert.Equal("multiple_writers", Diagnose(doc.ToString(), Sample("Start", false), Sample("Motor", false)).GetProperty("status").GetString());
    }
    internal static string Cycle()
    {
        var doc = XDocument.Parse(LadV16Tests.Sample()); var wires = doc.Descendants(F + "Wires").Single();
        wires.Elements().Single(w => (string?)w.Attribute("UId") == "27").Remove();
        wires.Elements().Single(w => (string?)w.Attribute("UId") == "25").ReplaceNodes(
            new XElement(F + "NameCon", new XAttribute("UId", "23"), new XAttribute("Name", "out")),
            new XElement(F + "NameCon", new XAttribute("UId", "23"), new XAttribute("Name", "in")),
            new XElement(F + "NameCon", new XAttribute("UId", "24"), new XAttribute("Name", "in")));
        return doc.ToString();
    }
    [Fact] public void CyclicPowerFlowIsIncompleteInDiagnosisTraceAndImpact()
    {
        string xml = Cycle();
        Assert.False(Diagnose(xml, Sample("Start", true), Sample("Motor", false)).GetProperty("analysisComplete").GetBoolean());
        Assert.False(Run("trace_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), target = Target() }).GetProperty("analysisComplete").GetBoolean());
        Assert.False(Run("change_impact_lad_v16", new { controllerId = "PLC_1", before = new[] { new { id = "a", xml } }, after = new[] { new { id = "a", xml = xml.Replace("Start", "Enable") } } }).GetProperty("analysisComplete").GetBoolean());
    }
    [Fact] public void MetadataOnlyChangeDoesNotInventChangedLogic()
    {
        string xml = LadV16Tests.Sample();
        var result = Run("change_impact_lad_v16", new { controllerId = "PLC_1", before = new[] { new { id = "a", xml } }, after = new[] { new { id = "a", xml = xml.Replace("保留", "说明更新") } } });
        Assert.False(result.GetProperty("codeChanged").GetBoolean()); Assert.True(result.GetProperty("metadataOnly").GetBoolean());
        Assert.Equal(0, result.GetProperty("totalAffectedSymbols").GetInt32());
    }
    [Fact] public void LocalSymbolsDoNotLeakIntoOtherBlocks()
    {
        string first = LadV16Tests.Sample().Replace("GlobalVariable", "LocalVariable");
        var doc = XDocument.Parse(LadV16Tests.Sample()); var accesses = doc.Descendants(F + "Access").ToArray();
        accesses[0].SetAttributeValue("Scope", "LocalVariable"); accesses[0].Descendants(F + "Component").Single().SetAttributeValue("Name", "Motor");
        accesses[1].Descendants(F + "Component").Single().SetAttributeValue("Name", "Lamp"); string second = doc.ToString();
        var result = Run("change_impact_lad_v16", new { controllerId = "PLC_1", before = new[] { new { id = "a", xml = first }, new { id = "b", xml = second } },
            after = new[] { new { id = "a", xml = first.Replace("Start", "Enable") }, new { id = "b", xml = second } } });
        Assert.DoesNotContain("Lamp", result.GetProperty("affectedSymbols").GetRawText());
    }
    [Fact] public void HmiControlsAreMatchedOnlyThroughExplicitControllerMapping()
    {
        string xml = LadV16Tests.Sample(); var hmi = HmiReferenceFixture.Input(HmiReferenceFixture.Table("Motor", "Bool", "PLC_Connection", "HMIMotor"), HmiReferenceFixture.Screen("HMIMotor"));
        hmi.ControllerDocuments = Array.Empty<ControllerDocumentInput>();
        hmi.ConnectionMappings = new[] { new HmiConnectionMapping { HmiId = "hmi", Connection = "PLC_Connection", ControllerId = "PLC_1" } };
        JsonElement Compare() => Run("change_impact_lad_v16", new { controllerId = "PLC_1", before = new[] { new { id = "a", xml } }, after = new[] { new { id = "a", xml = xml.Replace("Start", "Enable") } }, hmi });
        var linked = Compare();
        Assert.Contains(linked.GetProperty("affectedHmi").EnumerateArray(), r => r.GetProperty("controlName").GetString() == "Start");
        Assert.All(linked.GetProperty("affectedHmi").EnumerateArray(), r => Assert.False(r.GetProperty("nativeBindingVerified").GetBoolean()));
        hmi.ConnectionMappings = Array.Empty<HmiConnectionMapping>(); var unlinked = Compare();
        Assert.Equal(0, unlinked.GetProperty("totalAffectedHmi").GetInt32()); Assert.True(unlinked.GetProperty("hmiBlindSpots").GetArrayLength() > 0);
    }
    [Fact] public void DuplicateSamplesUnknownFieldsAndOversizedBlockListsAreRejected()
    {
        string xml = LadV16Tests.Sample();
        Assert.Throws<ArgumentException>(() => Diagnose(xml, Sample("Start", true), Sample("START", false)));
        Assert.Throws<JsonException>(() => Run("diagnose_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), target = Target(), readOnline = true }));
        Assert.Throws<ArgumentException>(() => Run("change_impact_lad_v16", new { controllerId = "PLC_1", before = Enumerable.Range(0, 65).Select(i => new { id = "b" + i, xml }).ToArray(), after = Array.Empty<object>() }));
    }
    [Theory] [InlineData("A.B", "A", "B")] [InlineData("\"A.B\".\"C\"", "A.B", "C")]
    public void HmiSymbolComponentsRetainQuotedNameBoundaries(string address, string first, string second)
        => Assert.Equal(new[] { first, second }, LadV16Impact.AddressParts(address));
    [Fact] public void BooleanConstantBlockerExplainsItsValue()
    {
        var doc = XDocument.Parse(LadV16Tests.Sample()); var access = doc.Descendants(F + "Access").First();
        access.SetAttributeValue("Scope", "LiteralConstant"); access.ReplaceNodes(new XElement(F + "Constant", new XElement(F + "ConstantType", "Bool"), new XElement(F + "ConstantValue", "false")));
        var result = Diagnose(doc.ToString(), Sample("Motor", false));
        Assert.Equal("blocked", result.GetProperty("status").GetString());
        Assert.Contains("\"required\":true", result.GetProperty("writers")[0].GetProperty("unmet").GetRawText().Replace(" ", ""));
        Assert.Contains("\"value\":false", result.GetProperty("writers")[0].GetProperty("unmet").GetRawText().Replace(" ", ""));
    }
    [Fact] public void HmiPaginationCanAdvanceBeyondThePlcSymbolCount()
    {
        string xml = LadV16Tests.Sample(); var hmi = HmiReferenceFixture.Input(HmiReferenceFixture.Table("Motor", "Bool", "PLC_Connection", "HMIMotor"), HmiReferenceFixture.Screen("HMIMotor"));
        hmi.ControllerDocuments = Array.Empty<ControllerDocumentInput>();
        hmi.ConnectionMappings = new[] { new HmiConnectionMapping { HmiId = "hmi", Connection = "PLC_Connection", ControllerId = "PLC_1" } };
        hmi.Resources = hmi.Resources.Concat(new[] { new HmiResourceInput { HmiId = "hmi", Path = "screens/second", Xml = HmiReferenceFixture.Screen("HMIMotor") } }).ToArray();
        var result = Run("change_impact_lad_v16", new { controllerId = "PLC_1", before = new[] { new { id = "a", xml } }, after = new[] { new { id = "a", xml = xml.Replace("Start", "Enable") } }, hmi, offset = 1, maxItems = 1 });
        Assert.True(result.GetProperty("totalAffectedHmi").GetInt32() >= 2);
        Assert.Equal(2, result.GetProperty("nextOffset").GetInt32());
        Assert.Single(result.GetProperty("affectedHmi").EnumerateArray());
    }
    [Fact] public void UnknownConstantTypeDoesNotGiveCompleteReferenceAnalysis()
    {
        var doc = XDocument.Parse(LadV16Tests.Sample()); var access = doc.Descendants(F + "Access").First();
        access.SetAttributeValue("Scope", "LiteralConstant"); access.ReplaceNodes(new XElement(F + "Constant", new XElement(F + "ConstantType", "DInt"), new XElement(F + "ConstantValue", "7")));
        string xml = doc.ToString();
        Assert.False(Run("trace_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), target = Target() }).GetProperty("analysisComplete").GetBoolean());
    }
}
