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
}
