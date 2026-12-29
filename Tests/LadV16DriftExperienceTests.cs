using System;
using System.Linq;
using System.Text.Json;
using System.Collections.Generic;
using SiemensMCPServer.Extensions;
using Xunit;

namespace SiemensMCPServer.Tests;

public sealed class LadV16DriftExperienceTests
{
    private static object Item(string path, string xml) => new { deviceId = "PLC", path, xml };
    private static JsonElement Compare(object args) => FeatureOperations.Execute("plc", "baseline_drift_audit_v16", ExtensionWire.Json(args));
    private static JsonElement Pair(string oldText, string newText, string path = "Main.xml") => Compare(new
    {
        baselineResources = new[] { Item(path, oldText) },
        currentResources = new[] { Item(path, newText) }
    });

    [Fact]
    public void EveryAddedAndRemovedPathCanBeRetrievedWithAPinIndependentOfInputOrder()
    {
        var before = Enumerable.Range(0, 256).Select(i => Item($"A/{i}.scl", "x:=1;")).ToArray();
        var after = Enumerable.Range(0, 256).Select(i => Item($"B/{i}.scl", "y:=1;")).ToArray();
        var first = Compare(new { baselineResources = before, currentResources = after });
        Assert.Equal(64, first.GetProperty("findings").GetArrayLength());
        Assert.True(first.GetProperty("findingsTruncated").GetBoolean());
        string pin = first.GetProperty("selectionSha256").GetString()!;
        Array.Reverse(before);
        var seen = new HashSet<string>();
        var result = first;
        while (true)
        {
            Assert.Equal(512, result.GetProperty("findingCount").GetInt32());
            Assert.Equal(512, result.GetProperty("riskCounts").GetProperty("medium").GetInt32());
            foreach (var row in result.GetProperty("findings").EnumerateArray())
                Assert.True(seen.Add(row.GetProperty("path").GetString()!));
            var page = result.GetProperty("page");
            if (!page.GetProperty("hasMore").GetBoolean()) break;
            int offset = page.GetProperty("nextOffset").GetInt32();
            Assert.Equal(seen.Count, offset);
            result = Compare(new { baselineResources = before, currentResources = after, offset, maxItems = 127, expectedSelectionSha256 = pin });
        }
        Assert.Equal(512, seen.Count);
        after[3] = Item("B/3.scl", "y:=2;");
        Assert.Contains("expectedSelectionSha256", Assert.Throws<ArgumentException>(() =>
            Compare(new { baselineResources = before, currentResources = after, offset = 64, expectedSelectionSha256 = pin })).Message);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(0, 257)]
    public void InvalidCursorsAreRejected(int offset, int maxItems)
    {
        var source = new[] { Item("Main.scl", "x:=1;") };
        Assert.Throws<ArgumentException>(() => Compare(new { baselineResources = source, currentResources = source, offset, maxItems }));
    }

    [Fact]
    public void IgnoreExportIndentationButKeepWhitespaceValuesAndPreservedContent()
    {
        const string a = "<Document><DocumentInfo/><SW.Blocks.FC><Text> </Text></SW.Blocks.FC></Document>";
        const string b = "<Document>\n   <SW.Blocks.FC>\n   <Text> </Text>\n    </SW.Blocks.FC>\n</Document>";
        var clean = Pair(a, b);
        Assert.False(clean.GetProperty("drifted").GetBoolean());
        Assert.Equal(clean.GetProperty("beforeManifestSha256").GetString(), clean.GetProperty("afterManifestSha256").GetString());
        Assert.True(Pair(a, a.Replace("> <", "><")).GetProperty("drifted").GetBoolean());
        string Preserve(string text) => text.Replace("<Document>", "<Document xml:space='preserve'>");
        Assert.True(Pair(Preserve(a), Preserve(b)).GetProperty("drifted").GetBoolean());
        Assert.True(Pair("<Document>start <X/> end</Document>", "<Document>start<X/> end</Document>").GetProperty("drifted").GetBoolean());
    }

    [Theory]
    [InlineData("<Document>")]
    [InlineData("truncated export")]
    public void InvalidXmlIsNotClassifiedAsAnUnchangedProgram(string content)
    {
        var error = Assert.Throws<ArgumentException>(() => Pair(content, content));
        Assert.Contains("PLC/Main.xml", error.Message);
    }

    [Fact]
    public void LongNegatedListsAreCompleteAcrossRowsAndCountedAsOneFinding()
    {
        var before = new[] { Item("Main.scl", string.Join("\n", Enumerable.Range(0, 2400)
            .Select(i => $"x:=NOT \"Line_Permit_{i}\";"))) };
        var after = new[] { Item("Main.scl", "x:=FALSE;") };
        var seen = new HashSet<string>();
        int offset = 0;
        while (true)
        {
            var page = Compare(new { baselineResources = before, currentResources = after, offset, maxItems = 1 });
            Assert.Equal(1, page.GetProperty("findingCount").GetInt32());
            Assert.Equal(1, page.GetProperty("riskCounts").GetProperty("high").GetInt32());
            Assert.True(page.GetProperty("findingRowCount").GetInt32() > 1);
            var finding = page.GetProperty("findings")[0];
            Assert.Equal(seen.Count, finding.GetProperty("detailOffset").GetInt32());
            Assert.Equal(2400, finding.GetProperty("detailTotal").GetInt32());
            foreach (var entry in finding.GetProperty("removedInterlocks").EnumerateArray()) Assert.True(seen.Add(entry.GetString()!));
            if (!page.GetProperty("page").GetProperty("hasMore").GetBoolean()) break;
            offset = page.GetProperty("page").GetProperty("nextOffset").GetInt32();
        }
        Assert.Equal(2400, seen.Count);
    }

    [Fact]
    public void CompactSclDoesNotConsumeAssignmentColonsAndMatchesGermanAndBitAliases()
    {
        var change = Pair("%M0.1:=TRUE;", "%MX00.1:=TRUE; %ML16:=0; %A02.4:=TRUE; %QW10:P:=1;", "Main.scl");
        var addresses = change.GetProperty("findings")[0].GetProperty("addedAddresses");
        Assert.Equal(new[] { "%ML16", "%Q2.4", "%QW10:P" }, addresses.EnumerateArray().Select(a => a.GetString()));
        var input = new LadV16CrossReferences.Resource { DeviceId = "A", Path = "Main.scl", Xml = "%Q0.3:=TRUE;" };
        var scan = LadV16ProductionAudit.AnalyzePlainScl(input);
        Assert.Equal("%Q0.3", Assert.Single(scan.WriteRows).Symbol);
    }

    [Fact]
    public void StructuredTextChecksNegatedOperandsAndIgnoresTheAddressesAttachedToSymbols()
    {
        const string before = @"<Document><SW.Blocks.CompileUnit ID='3'><AttributeList><NetworkSource>
<StructuredText xmlns='http://www.siemens.com/automation/Openness/SW/NetworkSource/StructuredText/v3'>
<Access Scope='GlobalVariable'><Symbol><Component Name='Ready'/></Symbol></Access><Token Text=':='/>
<Token Text='NOT'/><Blank/><Access Scope='GlobalVariable'><Symbol><Component Name='Busy'/></Symbol></Access><Token Text=';'/>
</StructuredText></NetworkSource></AttributeList></SW.Blocks.CompileUnit></Document>";
        string after = before.Replace("<Token Text='NOT'/>", "").Replace("</StructuredText>",
            "<Access Scope='GlobalVariable'><Address Area='Memory' Type='LReal' BitOffset='128'/></Access>" +
            "<Access Scope='GlobalVariable'><Address Area='Output' Type='Bool' BitOffset='26'/></Access>" +
            "<Access Scope='GlobalVariable'><Address Area='Output' Type='Bool' BitOffset='45' Informative='true'/></Access>" +
            "<Access Scope='GlobalVariable'><Symbol><Component Name='Label'/><Address>%Q2.3</Address></Symbol></Access></StructuredText>");
        var rows = Pair(before, after).GetProperty("findings");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Contains("Busy", rows[0].GetProperty("removedInterlocks")[0].GetString());
        Assert.Equal(new[] { "%ML16", "%Q3.2" }, rows[1].GetProperty("addedAddresses").EnumerateArray().Select(a => a.GetString()));
    }
}
