using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using Xunit;

namespace SiemensMCPServer.Tests;

public sealed class LadV16ProductionAuditTests
{
    private const string SampleLadWithWrites = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document>
  <Engineering version=""V16"" />
  <SW.Blocks.FC ID=""0"">
    <AttributeList>
      <Name>FC_Drive</Name>
      <ProgrammingLanguage>LAD</ProgrammingLanguage>
    </AttributeList>
    <ObjectList>
      <SW.Blocks.CompileUnit ID=""1"" CompositionName=""CompileUnits"">
        <AttributeList>
          <NetworkSource>
            <FlgNet xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"">
              <Parts>
                <Access Scope=""GlobalVariable"" UId=""21""><Symbol><Component Name=""MotorCmd"" /></Symbol></Access>
                <Access Scope=""GlobalVariable"" UId=""22""><Symbol><Component Name=""StatusWord"" /></Symbol></Access>
                <Part Name=""Contact"" UId=""23"" />
                <Part Name=""Coil"" UId=""24"" />
              </Parts>
              <Wires>
                <Wire UId=""25""><Powerrail /><NameCon UId=""23"" Name=""in"" /></Wire>
                <Wire UId=""26""><IdentCon UId=""21"" /><NameCon UId=""23"" Name=""operand"" /></Wire>
                <Wire UId=""27""><NameCon UId=""23"" Name=""out"" /><NameCon UId=""24"" Name=""in"" /></Wire>
                <Wire UId=""28""><IdentCon UId=""22"" /><NameCon UId=""24"" Name=""operand"" /></Wire>
              </Wires>
            </FlgNet>
          </NetworkSource>
          <ProgrammingLanguage>LAD</ProgrammingLanguage>
        </AttributeList>
      </SW.Blocks.CompileUnit>
    </ObjectList>
  </SW.Blocks.FC>
</Document>";

    private const string SampleSclOverlapAndAbs = @"FUNCTION ""FC_Aux"" : Void
BEGIN
    ""StatusWord"".%X0 := TRUE;
    ""StatusWord"" := 16#0001;
    %Q0.0 := TRUE;
END_FUNCTION";

    [Fact]
    public void DetectsMultiWriterSliceOverlapAbsoluteAddressUntitledNetworkAndRendersHtml()
    {
        var input = ExtensionWire.Json(new
        {
            projectName = "LineA <Safety>",
            includeHtmlReport = true,
            reportCulture = "zh-CN",
            resources = new[]
            {
                new { deviceId = "PLC_1", path = "Program blocks/FC_Drive.xml", xml = SampleLadWithWrites },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Aux.scl", xml = SampleSclOverlapAndAbs }
            }
        });

        var result = FeatureOperations.Execute("plc", "production_safety_audit_v16", input);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.False(result.GetProperty("passed").GetBoolean());
        Assert.Equal("high", result.GetProperty("riskLevel").GetString());

        var checks = result.GetProperty("checks");
        Assert.True(checks.GetProperty("multiWriterConflicts").GetInt32() >= 1);
        Assert.True(checks.GetProperty("sliceWriteOverlaps").GetInt32() >= 1);
        Assert.True(checks.GetProperty("directAbsoluteAddresses").GetInt32() >= 1);
        Assert.True(checks.GetProperty("untitledNetworks").GetInt32() >= 1);

        string html = result.GetProperty("htmlReport").GetString()!;
        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("LineA &lt;Safety&gt;", html);
        Assert.DoesNotContain("LineA <Safety>", html);
    }

    [Fact]
    public void FlagsSafetyBlockForReadOnlyProtection()
    {
        string safetyXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
<SW.Blocks.FB ID=""0""><AttributeList><Name>F_Estop</Name><ProgrammingLanguage>F_LAD</ProgrammingLanguage></AttributeList></SW.Blocks.FB>
</Document>";
        var input = ExtensionWire.Json(new
        {
            resources = new[] { new { deviceId = "PLC_1", path = "Safety/F_Estop.xml", xml = safetyXml } }
        });
        var result = FeatureOperations.Execute("plc", "production_safety_audit_v16", input);
        Assert.True(result.GetProperty("checks").GetProperty("safetyBlocksDetected").GetInt32() >= 1);
    }

    [Fact]
    public void ResolveDrawingCulturePrefersExplicitThenActiveProjectLanguageThenDefault()
    {
        Assert.Equal("en-US", ClassicXmlDocument.ResolveDrawingCulture("en-US", new[] { "de-DE", "zh-CN" }));
        Assert.Equal("de-DE", ClassicXmlDocument.ResolveDrawingCulture(null, new[] { "de-DE", "en-US" }));
        Assert.Equal("en-US", ClassicXmlDocument.ResolveDrawingCulture("   ", new[] { "", "en-US" }));
        Assert.Equal("zh-CN", ClassicXmlDocument.ResolveDrawingCulture(null, System.Array.Empty<string>()));
    }

    [Fact]
    public void IoTableAuditDetectsAddressMismatchMissingAndUndeclaredPhysicalIo()
    {
        string tagTableXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document>
  <Engineering version=""V16"" />
  <SW.Tags.PlcTagTable ID=""0"">
    <AttributeList><Name>Default tag table</Name></AttributeList>
    <ObjectList>
      <SW.Tags.PlcTag ID=""1"" CompositionName=""Tags"">
        <AttributeList><Name>MotorCmd</Name><LogicalAddress>%I0.1</LogicalAddress><DataTypeName>Bool</DataTypeName></AttributeList>
      </SW.Tags.PlcTag>
      <SW.Tags.PlcTag ID=""2"" CompositionName=""Tags"">
        <AttributeList><Name>SecretValve</Name><LogicalAddress>%Q0.5</LogicalAddress><DataTypeName>Bool</DataTypeName></AttributeList>
      </SW.Tags.PlcTag>
    </ObjectList>
  </SW.Tags.PlcTagTable>
</Document>";
        string csv = "符号,地址,数据类型,注释\nMotorCmd,%I0.0,Bool,电机命令\nMissingSensor,%I0.7,Bool,漏建变量\n";
        var input = ExtensionWire.Json(new
        {
            ioCsv = csv,
            resources = new[]
            {
                new { deviceId = "PLC_1", path = "PLC tags/Default.xml", xml = tagTableXml },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Drive.xml", xml = SampleLadWithWrites }
            }
        });
        var result = FeatureOperations.Execute("plc", "io_table_audit_v16", input);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.False(result.GetProperty("consistent").GetBoolean());
        var counts = result.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("addressMismatches").GetInt32());
        Assert.Equal(1, counts.GetProperty("missingInPlcDeclarations").GetInt32());
        Assert.Equal(1, counts.GetProperty("undeclaredPhysicalInPlc").GetInt32());
    }

    [Fact]
    public void BaselineDriftFlagsRemovedNegatedInterlockSafetyChangeAndTimerTampering()
    {
        string baseLad = SampleLadWithWrites.Replace(
            "<Part Name=\"Contact\" UId=\"23\" />",
            "<Part Name=\"Contact\" UId=\"23\"><Negated Name=\"operand\" /></Part>");
        string siteLad = SampleLadWithWrites;
        string baseScl = "FUNCTION \"FC_Timer\" : Void\nBEGIN\n    #T1(IN := TRUE, PT := T#5s);\nEND_FUNCTION";
        string siteScl = "FUNCTION \"FC_Timer\" : Void\nBEGIN\n    #T1(IN := TRUE, PT := T#60s);\n    %Q1.0 := TRUE;\nEND_FUNCTION";

        var input = ExtensionWire.Json(new
        {
            baselineResources = new[]
            {
                new { deviceId = "PLC_1", path = "Program blocks/FC_Drive.xml", xml = baseLad },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Timer.scl", xml = baseScl }
            },
            currentResources = new[]
            {
                new { deviceId = "PLC_1", path = "Program blocks/FC_Drive.xml", xml = siteLad },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Timer.scl", xml = siteScl }
            }
        });
        var result = FeatureOperations.Execute("plc", "baseline_drift_audit_v16", input);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.True(result.GetProperty("drifted").GetBoolean());
        Assert.Equal("high", result.GetProperty("riskLevel").GetString());
        Assert.True(result.GetProperty("riskCounts").GetProperty("high").GetInt32() >= 2);
        Assert.True(result.GetProperty("riskCounts").GetProperty("medium").GetInt32() >= 1);
    }
}
