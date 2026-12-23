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

    [Fact]
    public void ProductionAuditAvoidsTagTableAndSclFalsePositivesWhileCatchingReadWriteCrossSliceAndOrphanSet()
    {
        // 1. 合法变量表含 %Q0.0 不应被误报为硬编码绝对地址；带 SCoil/RCoil 配对不误报多写；但仅有 SCoil 检出孤儿置位
        string tagTableXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Tags.PlcTagTable ID=""0""><AttributeList><Name>Default tag table</Name></AttributeList>
    <ObjectList>
      <SW.Tags.PlcTag ID=""1"" CompositionName=""Tags""><AttributeList><Name>ValveOut</Name><LogicalAddress>%Q0.0</LogicalAddress><DataTypeName>Bool</DataTypeName></AttributeList></SW.Tags.PlcTag>
    </ObjectList>
  </SW.Tags.PlcTagTable>
</Document>";

        string sclCleanIfElseAndCall = @"FUNCTION_BLOCK ""FB_Clean""
VAR_INPUT
    Start : Bool := FALSE;
    Stop  : Bool := TRUE;
END_VAR
BEGIN
    (* ""FakeCommentVar"" := TRUE; %Q9.9 := TRUE; *)
    #Ton1(IN := #Start, PT := T#5s);
    IF #Start THEN
        ""ValveOut"" := TRUE;
    ELSE
        ""ValveOut"" := FALSE;
    END_IF;
    ""WordA"".%X0 := TRUE;
    ""WordA"".%B0 := 16#01;
    ""DB1"".Motor := 0;
    ""DB1"".Motor.Run := TRUE;
END_FUNCTION_BLOCK";

        string ladSrAndLatch = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Blocks.FC ID=""0""><AttributeList><Name>FC_Latch</Name><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList>
    <ObjectList>
      <SW.Blocks.CompileUnit ID=""1"" CompositionName=""CompileUnits"">
        <AttributeList><NetworkSource><FlgNet xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"">
          <Parts>
            <Access Scope=""GlobalVariable"" UId=""21""><Symbol><Component Name=""Trigger"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""22""><Symbol><Component Name=""PairedLatch"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""23""><Symbol><Component Name=""OrphanLatch"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""24""><Symbol><Component Name=""SrFlag"" /></Symbol></Access>
            <Part Name=""Contact"" UId=""31"" /><Part Name=""SCoil"" UId=""32"" /><Part Name=""SCoil"" UId=""33"" /><Part Name=""Sr"" UId=""34"" />
          </Parts>
          <Wires>
            <Wire UId=""40""><Powerrail /><NameCon UId=""31"" Name=""in"" /></Wire>
            <Wire UId=""41""><IdentCon UId=""21"" /><NameCon UId=""31"" Name=""operand"" /></Wire>
            <Wire UId=""42""><NameCon UId=""31"" Name=""out"" /><NameCon UId=""32"" Name=""in"" /><NameCon UId=""33"" Name=""in"" /><NameCon UId=""34"" Name=""s"" /></Wire>
            <Wire UId=""43""><IdentCon UId=""22"" /><NameCon UId=""32"" Name=""operand"" /></Wire>
            <Wire UId=""44""><IdentCon UId=""23"" /><NameCon UId=""33"" Name=""operand"" /></Wire>
            <Wire UId=""45""><IdentCon UId=""24"" /><NameCon UId=""34"" Name=""operand"" /></Wire>
          </Wires>
        </FlgNet></NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList>
        <ObjectList><MultilingualText ID=""10"" CompositionName=""Title""><ObjectList><MultilingualTextItem ID=""11"" CompositionName=""Items""><AttributeList><Culture>zh-CN</Culture><Text>Net1</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList>
      </SW.Blocks.CompileUnit>
      <SW.Blocks.CompileUnit ID=""2"" CompositionName=""CompileUnits"">
        <AttributeList><NetworkSource><FlgNet xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"">
          <Parts>
            <Access Scope=""GlobalVariable"" UId=""51""><Symbol><Component Name=""ResetCmd"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""52""><Symbol><Component Name=""PairedLatch"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""53""><Symbol><Component Name=""SrFlag"" /></Symbol></Access>
            <Part Name=""Contact"" UId=""61"" /><Part Name=""RCoil"" UId=""62"" /><Part Name=""Coil"" UId=""63"" />
          </Parts>
          <Wires>
            <Wire UId=""70""><Powerrail /><NameCon UId=""61"" Name=""in"" /></Wire>
            <Wire UId=""71""><IdentCon UId=""51"" /><NameCon UId=""61"" Name=""operand"" /></Wire>
            <Wire UId=""72""><NameCon UId=""61"" Name=""out"" /><NameCon UId=""62"" Name=""in"" /><NameCon UId=""63"" Name=""in"" /></Wire>
            <Wire UId=""73""><IdentCon UId=""52"" /><NameCon UId=""62"" Name=""operand"" /></Wire>
            <Wire UId=""74""><IdentCon UId=""53"" /><NameCon UId=""63"" Name=""operand"" /></Wire>
          </Wires>
        </FlgNet></NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList>
        <ObjectList><MultilingualText ID=""12"" CompositionName=""Title""><ObjectList><MultilingualTextItem ID=""13"" CompositionName=""Items""><AttributeList><Culture>zh-CN</Culture><Text>Net2</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList>
      </SW.Blocks.CompileUnit>
    </ObjectList>
  </SW.Blocks.FC>
</Document>";

        var input = ExtensionWire.Json(new
        {
            includeHtmlReport = true,
            resources = new[]
            {
                new { deviceId = "PLC_1", path = "PLC tags/Default.xml", xml = tagTableXml },
                new { deviceId = "PLC_1", path = "Program blocks/FB_Clean.scl", xml = sclCleanIfElseAndCall },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Latch.xml", xml = ladSrAndLatch }
            }
        });

        var result = FeatureOperations.Execute("plc", "production_safety_audit_v16", input);
        var checks = result.GetProperty("checks");
        // TagTable 中的 %Q0.0 与注释里的 %Q9.9 均不得误报
        Assert.Equal(0, checks.GetProperty("directAbsoluteAddresses").GetInt32());
        // readWrite(SrFlag) + Coil(SrFlag) 应检出 1 个多写；ValveOut 同块 IF/ELSE、Bool、IN 与 PairedLatch(SCoil/RCoil) 均不误报
        Assert.Equal(1, checks.GetProperty("multiWriterConflicts").GetInt32());
        // WordA.%X0 vs WordA.%B0 与 DB1.Motor vs DB1.Motor.Run 共 2 处重叠
        Assert.Equal(2, checks.GetProperty("sliceWriteOverlaps").GetInt32());
        // OrphanLatch 检出孤儿置位
        Assert.Equal(1, checks.GetProperty("orphanSetCoils").GetInt32());
        // HTML 报告包含 CSP 元标签
        Assert.Contains("Content-Security-Policy", result.GetProperty("htmlReport").GetString()!);
    }

    [Fact]
    public void IoTableAuditHandlesQuotesSemicolonDuplicateAddressesDataTypesAndSclUsage()
    {
        string tagTableXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Tags.PlcTagTable ID=""0""><AttributeList><Name>Default tag table</Name></AttributeList>
    <ObjectList>
      <SW.Tags.PlcTag ID=""1"" CompositionName=""Tags""><AttributeList><Name>PumpCmd</Name><LogicalAddress>%Q0.0</LogicalAddress><DataTypeName>Int</DataTypeName></AttributeList></SW.Tags.PlcTag>
    </ObjectList>
  </SW.Tags.PlcTagTable>
</Document>";
        string sclUser = "FUNCTION \"FC_Use\" : Void\nBEGIN\n    \"PumpCmd\" := 1;\nEND_FUNCTION";
        // 分号分隔 + 英寸引号 2" + 同一物理地址重复分配 + 数据类型不一致 (Bool vs Int)
        string csv = "符号;地址;数据类型;注释\nPumpCmd;A0.0;Bool;Valve 2\" Open\nClashValve;%Q0.0;Bool;Duplicate physical addr\n";

        var input = ExtensionWire.Json(new
        {
            ioCsv = csv,
            resources = new[]
            {
                new { deviceId = "PLC_1", path = "PLC tags/Default.xml", xml = tagTableXml },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Use.scl", xml = sclUser }
            }
        });
        var result = FeatureOperations.Execute("plc", "io_table_audit_v16", input);
        Assert.False(result.GetProperty("consistent").GetBoolean());
        var counts = result.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("duplicateAddresses").GetInt32());
        Assert.Equal(1, counts.GetProperty("dataTypeMismatches").GetInt32());
        // PumpCmd 在纯文本 .scl 中被使用，且 A0.0 规范化为 %Q0.0 不误报地址不一致
        Assert.Equal(0, counts.GetProperty("addressMismatches").GetInt32());
        Assert.Equal(1, counts.GetProperty("unusedInLogic").GetInt32()); // 仅 ClashValve 未用

        // 未闭合引号应明确抛 ArgumentException
        var badCsvInput = ExtensionWire.Json(new
        {
            ioCsv = "符号,地址\n\"Unclosed,%I0.0",
            resources = new[] { new { deviceId = "PLC_1", path = "PLC tags/Default.xml", xml = tagTableXml } }
        });
        Assert.Throws<System.ArgumentException>(() => FeatureOperations.Execute("plc", "io_table_audit_v16", badCsvInput));
    }

    [Fact]
    public void BaselineDriftIgnoresDocumentInfoNoiseAndCatchesSwappedNegatedInterlockAndSclNot()
    {
        string safetyBase = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" /><DocumentInfo><Created>2026-01-01T00:00:00Z</Created></DocumentInfo>
<SW.Blocks.FB ID=""0""><AttributeList><Name>F_Estop</Name><ProgrammingLanguage>F_LAD</ProgrammingLanguage></AttributeList></SW.Blocks.FB>
</Document>";
        string safetyReexported = safetyBase.Replace("2026-01-01T00:00:00Z", "2026-12-22T12:00:00Z");

        // 同数量常闭触点替换：基线常闭是 Estop，现场删掉 Estop 常闭却把 Aux 改成常闭（总数仍为 1）
        string baseLad = SampleLadWithWrites.Replace(
            "<Part Name=\"Contact\" UId=\"23\" />",
            "<Part Name=\"Contact\" UId=\"23\"><Negated Name=\"operand\" /></Part>");
        string swappedLad = baseLad.Replace("<Component Name=\"MotorCmd\" />", "<Component Name=\"OtherSig\" />");

        string baseScl = "FUNCTION \"FC_Safe\" : Void\nBEGIN\n    \"Run\" := NOT \"Estop\" AND \"Start\";\nEND_FUNCTION";
        string siteScl = "FUNCTION \"FC_Safe\" : Void\nBEGIN\n    \"Run\" := \"Start\";\nEND_FUNCTION";

        // 仅 DocumentInfo 时间戳变动时不应产生漂移
        var cleanDrift = FeatureOperations.Execute("plc", "baseline_drift_audit_v16", ExtensionWire.Json(new
        {
            baselineResources = new[] { new { deviceId = "PLC_1", path = "Safety/F_Estop.xml", xml = safetyBase } },
            currentResources = new[] { new { deviceId = "PLC_1", path = "Safety/F_Estop.xml", xml = safetyReexported } }
        }));
        Assert.False(cleanDrift.GetProperty("drifted").GetBoolean());

        // 替换特定常闭触点与删除 SCL NOT 均应触发 high 风险
        var realDrift = FeatureOperations.Execute("plc", "baseline_drift_audit_v16", ExtensionWire.Json(new
        {
            baselineResources = new[]
            {
                new { deviceId = "PLC_1", path = "Program blocks/FC_Drive.xml", xml = baseLad },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Safe.scl", xml = baseScl }
            },
            currentResources = new[]
            {
                new { deviceId = "PLC_1", path = "Program blocks/FC_Drive.xml", xml = swappedLad },
                new { deviceId = "PLC_1", path = "Program blocks/FC_Safe.scl", xml = siteScl }
            }
        }));
        Assert.True(realDrift.GetProperty("drifted").GetBoolean());
        Assert.Equal("high", realDrift.GetProperty("riskLevel").GetString());
        Assert.True(realDrift.GetProperty("riskCounts").GetProperty("high").GetInt32() >= 2);
    }

    [Fact]
    public void FbdGatesDiagnoseCorrectlyAndExtensionLineReaderHandlesMultipleFrames()
    {
        string fbdXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Blocks.FC ID=""0""><AttributeList><Name>FC_Fbd</Name><ProgrammingLanguage>FBD</ProgrammingLanguage></AttributeList>
    <ObjectList>
      <SW.Blocks.CompileUnit ID=""1"" CompositionName=""CompileUnits"">
        <AttributeList><NetworkSource><FlgNet xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"">
          <Parts>
            <Access Scope=""GlobalVariable"" UId=""21""><Symbol><Component Name=""InA"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""22""><Symbol><Component Name=""InB"" /></Symbol></Access>
            <Access Scope=""GlobalVariable"" UId=""23""><Symbol><Component Name=""OutQ"" /></Symbol></Access>
            <Part Name=""A"" UId=""30""><TemplateValue Name=""Card"" Type=""Cardinality"">2</TemplateValue></Part>
            <Part Name=""Coil"" UId=""31"" />
          </Parts>
          <Wires>
            <Wire UId=""40""><IdentCon UId=""21"" /><NameCon UId=""30"" Name=""in1"" /></Wire>
            <Wire UId=""41""><IdentCon UId=""22"" /><NameCon UId=""30"" Name=""in2"" /></Wire>
            <Wire UId=""42""><NameCon UId=""30"" Name=""out"" /><NameCon UId=""31"" Name=""in"" /></Wire>
            <Wire UId=""43""><IdentCon UId=""23"" /><NameCon UId=""31"" Name=""operand"" /></Wire>
          </Wires>
        </FlgNet></NetworkSource><ProgrammingLanguage>FBD</ProgrammingLanguage></AttributeList>
      </SW.Blocks.CompileUnit>
    </ObjectList>
  </SW.Blocks.FC>
</Document>";

        var diag = FeatureOperations.Execute("plc", "diagnose_lad_v16", ExtensionWire.Json(new
        {
            xml = fbdXml,
            expectedSha256 = TextListDocument.Hash(fbdXml),
            target = new { scope = "GlobalVariable", components = new[] { "OutQ" } },
            snapshot = new[]
            {
                new { scope = "GlobalVariable", components = new[] { "InA" }, value = true },
                new { scope = "GlobalVariable", components = new[] { "InB" }, value = false },
                new { scope = "GlobalVariable", components = new[] { "OutQ" }, value = false }
            }
        }));
        Assert.Equal("blocked", diag.GetProperty("status").GetString());

        using var sr = new System.IO.StringReader("{\"id\":1}\n{\"id\":2}\n{\"id\":3}");
        var reader = new ExtensionLineReader(sr);
        Assert.Equal("{\"id\":1}", reader.ReadLine());
        Assert.Equal("{\"id\":2}", reader.ReadLine());
        Assert.Equal("{\"id\":3}", reader.ReadLine());
        Assert.Null(reader.ReadLine());
    }

    [Fact]
    public void WatchTableBuilderGeneratesValidV16SimaticMlAndRejectsInvalidDisplayFormat()
    {
        var input = ExtensionWire.Json(new
        {
            tableName = "Commissioning_Line1",
            culture = "zh-CN",
            entries = new object[]
            {
                new { kind = "comment", comment = "=== 主电机调试区 ===" },
                new { kind = "tag", name = "\"MotorRun\"", address = "%Q0.0", displayFormat = "BOOL", comment = "主电机运行" },
                new { kind = "tag", name = "\"DB_Drive\".Speed", displayFormat = "REAL", comment = "当前转速" }
            }
        });
        var result = FeatureOperations.Execute("plc", "build_watch_table_v16", input);
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.False(result.GetProperty("isForceTable").GetBoolean());
        Assert.Equal(2, result.GetProperty("tagEntries").GetInt32());
        Assert.Equal(1, result.GetProperty("commentEntries").GetInt32());
        string xml = result.GetProperty("xml").GetString()!;
        Assert.Contains("SW.WatchAndForceTables.PlcWatchTable", xml);
        Assert.Contains("<DisplayFormat>Bool</DisplayFormat>", xml);
        Assert.Contains("<DisplayFormat>Float</DisplayFormat>", xml);
        Assert.Contains("主电机调试区", xml);
        Assert.DoesNotContain("PlcForceTable", xml);

        var badFmt = ExtensionWire.Json(new
        {
            tableName = "BadTable",
            entries = new object[] { new { kind = "tag", name = "X", displayFormat = "INVALID_FMT" } }
        });
        Assert.Throws<System.ArgumentException>(() => FeatureOperations.Execute("plc", "build_watch_table_v16", badFmt));
    }

    [Fact]
    public void GraphSequentialBlockParsesStepsTransitionsActionsAndDetectsDeadSteps()
    {
        string graphXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Blocks.FB ID=""0""><AttributeList><Name>FB_SeqProcess</Name><ProgrammingLanguage>GRAPH</ProgrammingLanguage></AttributeList>
    <ObjectList>
      <SW.Blocks.CompileUnit ID=""1"" CompositionName=""CompileUnits"">
        <AttributeList><NetworkSource>
          <Graph xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/Graph/v4"">
            <Sequence>
              <Steps>
                <Step Name=""Init"" Number=""1"" Init=""true"">
                  <Actions>
                    <Action Qualifier=""S""><Access Scope=""GlobalVariable"" UId=""10""><Symbol><Component Name=""ValveLatch"" /></Symbol></Access></Action>
                    <Action Qualifier=""N""><Call UId=""11""><CallInfo Name=""FB_Pump"" BlockType=""FB"" /></Call></Action>
                  </Actions>
                </Step>
                <Step Name=""StuckStep"" Number=""2"">
                  <Actions>
                    <Action Qualifier=""N""><Access Scope=""GlobalVariable"" UId=""12""><Symbol><Component Name=""RunLamp"" /></Symbol></Access></Action>
                  </Actions>
                </Step>
              </Steps>
              <Transitions>
                <Transition Name=""StartCond"" Number=""1"">
                  <Access Scope=""GlobalVariable"" UId=""20""><Symbol><Component Name=""StartBtn"" /></Symbol></Access>
                </Transition>
              </Transitions>
              <Connections>
                <Connection><NodeFrom><StepRef Number=""1"" /></NodeFrom><NodeTo><TransRef Number=""1"" /></NodeTo></Connection>
                <Connection><NodeFrom><TransRef Number=""1"" /></NodeFrom><NodeTo><StepRef Number=""2"" /></NodeTo></Connection>
              </Connections>
            </Sequence>
          </Graph>
        </NetworkSource><ProgrammingLanguage>GRAPH</ProgrammingLanguage></AttributeList>
      </SW.Blocks.CompileUnit>
    </ObjectList>
  </SW.Blocks.FB>
</Document>";

        var xref = FeatureOperations.Execute("plc", "static_cross_references_v16", ExtensionWire.Json(new
        {
            resources = new[] { new { deviceId = "PLC_1", path = "Program blocks/FB_SeqProcess.xml", xml = graphXml } }
        }));
        var rows = xref.GetProperty("page").GetProperty("items");
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("language").GetString() == "GRAPH" && r.GetProperty("symbol").GetString() == "ValveLatch" && r.GetProperty("access").GetString() == "write");
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("language").GetString() == "GRAPH" && r.GetProperty("symbol").GetString() == "StartBtn" && r.GetProperty("access").GetString() == "read");
        Assert.Contains(rows.EnumerateArray(), r => r.GetProperty("language").GetString() == "GRAPH" && r.GetProperty("symbol").GetString() == "FB_Pump" && r.GetProperty("access").GetString() == "call");

        var audit = FeatureOperations.Execute("plc", "production_safety_audit_v16", ExtensionWire.Json(new
        {
            resources = new[] { new { deviceId = "PLC_1", path = "Program blocks/FB_SeqProcess.xml", xml = graphXml } }
        }));
        var checks = audit.GetProperty("checks");
        Assert.Equal(1, checks.GetProperty("graphDeadSteps").GetInt32());
        Assert.Equal(1, checks.GetProperty("orphanSetCoils").GetInt32());
    }

    [Fact]
    public void HardwareNetworkAuditDetectsIoOverlapIpSubnetPnNamingAndSlotConflicts()
    {
        var input = ExtensionWire.Json(new
        {
            includeHtmlReport = true,
            reportCulture = "zh-CN",
            devices = new object[]
            {
                new
                {
                    deviceName = "PLC_Line1<script>",
                    simulationDuringBlockCompilationEnabled = false,
                    items = new object[]
                    {
                        new
                        {
                            name = "CPU_1515F-2_PN",
                            typeIdentifier = "OrderNumber:6ES7 515-2FM02-0AB0/V2.8",
                            depth = 0,
                            positionNumber = 1,
                            classification = "CPU",
                            ioSystems = new[] { "PROFINET_IO_1" },
                            addresses = System.Array.Empty<object>(),
                            interfaces = new object[]
                            {
                                new { name = "PROFINET_X1", kind = "Ethernet", subnet = "PN_IE_1", ipAddress = "192.168.10.10", subnetMask = "255.255.255.0", pnDeviceName = "plc-line1" }
                            }
                        },
                        new
                        {
                            name = "DI_16_Slot2",
                            typeIdentifier = "OrderNumber:6ES7 521-1BH00-0AB0/V2.1",
                            depth = 0,
                            positionNumber = 2,
                            classification = "DI",
                            ioSystems = new[] { "PROFINET_IO_1" },
                            addresses = new object[] { new { io = "Input", start = 0, length = 2 } },
                            interfaces = System.Array.Empty<object>()
                        },
                        new
                        {
                            name = "DI_16_Slot2_Dup",
                            typeIdentifier = "OrderNumber:6ES7 521-1BH00-0AB0/V2.1",
                            depth = 0,
                            positionNumber = 2,
                            classification = "DI",
                            ioSystems = new[] { "PROFINET_IO_1" },
                            addresses = new object[] { new { io = "Input", start = 1, length = 2 } },
                            interfaces = System.Array.Empty<object>()
                        }
                    }
                },
                new
                {
                    deviceName = "ET200SP_Station2",
                    items = new object[]
                    {
                        new
                        {
                            name = "IM_155_6_PN",
                            typeIdentifier = "OrderNumber:6ES7 155-6AU01-0BN0/V4.2",
                            depth = 0,
                            positionNumber = 0,
                            classification = "IM",
                            ioSystems = new[] { "PROFINET_IO_1" },
                            addresses = System.Array.Empty<object>(),
                            interfaces = new object[]
                            {
                                new { name = "X1", kind = "Ethernet", subnet = "PN_IE_1", ipAddress = "192.168.10.10", subnetMask = "255.255.255.0", pnDeviceName = "Bad_PN_Name" },
                                new { name = "X2", kind = "Ethernet", subnet = "PN_IE_1", ipAddress = "192.168.20.11", subnetMask = "255.255.255.0", pnDeviceName = "plc-line1" },
                                new { name = "X3", kind = "Ethernet", subnet = "PN_IE_2", ipAddress = "10.0.0.1", subnetMask = "255.0.255.0", pnDeviceName = "port-001" }
                            }
                        }
                    }
                }
            }
        });

        var result = FeatureOperations.Execute("plc", "hardware_network_audit_v16", input);
        Assert.True(result.GetProperty("staticAnalysisOnly").GetBoolean());
        Assert.Equal("fail", result.GetProperty("verdict").GetString());
        var byCode = result.GetProperty("summary").GetProperty("byCode");
        Assert.True(byCode.GetProperty("io_address_overlap").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("duplicate_slot_position").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("duplicate_ip_address").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("subnet_mismatch").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("invalid_ip_or_mask").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("duplicate_pn_device_name").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("invalid_pn_device_name").GetInt32() >= 2);
        Assert.True(byCode.GetProperty("safety_hardware_present").GetInt32() >= 1);
        Assert.True(byCode.GetProperty("simulation_compile_disabled").GetInt32() >= 1);

        string html = result.GetProperty("htmlReport").GetString()!;
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void HardwareNetworkAuditParsesCaxAutomationMlAndRejectsDtd()
    {
        string aml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<CAEXFile FileName=""line1.aml"">
  <InstanceHierarchy Name=""Line1"">
    <InternalElement Name=""PLC_1"">
      <InternalElement Name=""CPU_1511"">
        <Attribute Name=""TypeIdentifier""><Value>OrderNumber:6ES7 511-1AK02-0AB0/V2.8</Value></Attribute>
        <Attribute Name=""PositionNumber""><Value>1</Value></Attribute>
        <Attribute Name=""IoSystem""><Value>PN_SYS</Value></Attribute>
        <Attribute Name=""NetworkAddress""><Value>192.168.1.10</Value></Attribute>
        <Attribute Name=""SubnetMask""><Value>255.255.255.0</Value></Attribute>
        <Attribute Name=""Subnet""><Value>PN_IE</Value></Attribute>
        <Attribute Name=""PnDeviceName""><Value>CPU_UPPER_BAD</Value></Attribute>
        <Attribute Name=""InputStartAddress""><Value>0</Value></Attribute>
        <Attribute Name=""InputLength""><Value>4</Value></Attribute>
      </InternalElement>
      <InternalElement Name=""DI_Module"">
        <Attribute Name=""PositionNumber""><Value>2</Value></Attribute>
        <Attribute Name=""IoSystem""><Value>PN_SYS</Value></Attribute>
        <Attribute Name=""InputStartAddress""><Value>2</Value></Attribute>
        <Attribute Name=""InputLength""><Value>2</Value></Attribute>
      </InternalElement>
    </InternalElement>
  </InstanceHierarchy>
</CAEXFile>";

        var result = FeatureOperations.Execute("plc", "hardware_network_audit_v16", ExtensionWire.Json(new { amlXml = aml }));
        Assert.Equal("fail", result.GetProperty("verdict").GetString());
        var byCode = result.GetProperty("summary").GetProperty("byCode");
        Assert.Equal(1, byCode.GetProperty("io_address_overlap").GetInt32());
        Assert.Equal(1, byCode.GetProperty("invalid_pn_device_name").GetInt32());

        string xxe = "<!DOCTYPE foo [<!ENTITY xxe 'bad'>]><CAEXFile/>";
        Assert.ThrowsAny<System.Exception>(() => FeatureOperations.Execute("plc", "hardware_network_audit_v16", ExtensionWire.Json(new { amlXml = xxe })));
    }

    [Fact]
    public void HardwareNetworkAuditPassesCleanMultiStationTopology()
    {
        var input = ExtensionWire.Json(new
        {
            devices = new object[]
            {
                new
                {
                    deviceName = "PLC_Main",
                    simulationDuringBlockCompilationEnabled = true,
                    items = new object[]
                    {
                        new
                        {
                            name = "CPU_1511",
                            typeIdentifier = "OrderNumber:6ES7 511-1AK02-0AB0/V2.8",
                            depth = 0,
                            positionNumber = 1,
                            classification = "CPU",
                            ioSystems = new[] { "PN_SYS_1" },
                            addresses = System.Array.Empty<object>(),
                            interfaces = new object[]
                            {
                                new { name = "X1", kind = "Ethernet", subnet = "PN_IE_1", ipAddress = "192.168.1.10", subnetMask = "255.255.255.0", pnDeviceName = "plc-main" }
                            }
                        },
                        new
                        {
                            name = "DI_16",
                            typeIdentifier = "OrderNumber:6ES7 521-1BH00-0AB0/V2.1",
                            depth = 0,
                            positionNumber = 2,
                            classification = "DI",
                            ioSystems = new[] { "PN_SYS_1" },
                            addresses = new object[] { new { io = "Input", start = 0, length = 2 } },
                            interfaces = System.Array.Empty<object>()
                        }
                    }
                },
                new
                {
                    deviceName = "ET200SP_1",
                    items = new object[]
                    {
                        new
                        {
                            name = "IM_155_6",
                            typeIdentifier = "OrderNumber:6ES7 155-6AU01-0BN0/V4.2",
                            depth = 0,
                            positionNumber = 0,
                            classification = "IM",
                            ioSystems = new[] { "PN_SYS_1" },
                            addresses = new object[] { new { io = "Input", start = 2, length = 2 }, new { io = "Output", start = 0, length = 2 } },
                            interfaces = new object[]
                            {
                                new { name = "X1", kind = "Ethernet", subnet = "PN_IE_1", ipAddress = "192.168.1.20", subnetMask = "255.255.255.0", pnDeviceName = "et200sp-1.line1" }
                            }
                        }
                    }
                }
            }
        });

        var result = FeatureOperations.Execute("plc", "hardware_network_audit_v16", input);
        Assert.Equal("pass", result.GetProperty("verdict").GetString());
        Assert.Equal(0, result.GetProperty("summary").GetProperty("errorCount").GetInt32());
        Assert.Equal(0, result.GetProperty("summary").GetProperty("warningCount").GetInt32());
        Assert.Equal(2, result.GetProperty("ipPlan").GetArrayLength());
        Assert.Equal(3, result.GetProperty("ioAddressMap").GetArrayLength());
    }

    [Fact]
    public void ProductionAuditDetectsSameNetworkDoubleCoilSclInOutAndMemoryWidthOverlap()
    {
        // 1. 同 LAD 网络内两个输出线圈重复驱动同一个 MotorRun
        string doubleCoilLad = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Blocks.FC ID=""0""><AttributeList><Name>FC_DoubleCoil</Name><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList>
    <ObjectList>
      <SW.Blocks.CompileUnit ID=""1"" CompositionName=""CompileUnits"">
        <AttributeList><NetworkSource>
          <FlgNet xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"">
            <Parts>
              <Access Scope=""GlobalVariable"" UId=""21""><Symbol><Component Name=""RunCmd"" /></Symbol></Access>
              <Access Scope=""GlobalVariable"" UId=""22""><Symbol><Component Name=""MotorRun"" /></Symbol></Access>
              <Access Scope=""GlobalVariable"" UId=""23""><Symbol><Component Name=""MotorRun"" /></Symbol></Access>
              <Part Name=""Contact"" UId=""24"" />
              <Part Name=""Coil"" UId=""25"" />
              <Part Name=""Coil"" UId=""26"" />
            </Parts>
            <Wires>
              <Wire UId=""27""><Powerrail /><NameCon UId=""24"" Name=""in"" /></Wire>
              <Wire UId=""28""><IdentCon UId=""21"" /><NameCon UId=""24"" Name=""operand"" /></Wire>
              <Wire UId=""29""><NameCon UId=""24"" Name=""out"" /><NameCon UId=""25"" Name=""in"" /><NameCon UId=""26"" Name=""in"" /></Wire>
              <Wire UId=""30""><IdentCon UId=""22"" /><NameCon UId=""25"" Name=""operand"" /></Wire>
              <Wire UId=""31""><IdentCon UId=""23"" /><NameCon UId=""26"" Name=""operand"" /></Wire>
            </Wires>
          </FlgNet>
        </NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList>
        <ObjectList><MultilingualText ID=""2"" CompositionName=""Title""><ObjectList><MultilingualTextItem ID=""3"" CompositionName=""Items""><AttributeList><Culture>zh-CN</Culture><Text>双线圈测试</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList>
      </SW.Blocks.CompileUnit>
    </ObjectList>
  </SW.Blocks.FC>
</Document>";

        // 2. 纯文本 SCL：FB_Drive 声明 VAR_IN_OUT IoMotor；FC_Caller1 通过 InOut 写 DB1.M1，FC_Caller2 也直接写 DB1.M1，同时两处硬写 %Q0.0 且与 %MW10 / %M10.0 跨位宽重叠
        string sclDef = @"FUNCTION_BLOCK ""FB_Drive""
VAR_INPUT
  Enable : Bool;
END_VAR
VAR_IN_OUT
  IoMotor : Bool;
END_VAR
BEGIN
  #IoMotor := #Enable;
END_FUNCTION_BLOCK";

        string sclCaller1 = @"FUNCTION ""FC_Caller1"" : Void
BEGIN
  ""FB_Drive""(Enable := TRUE, IoMotor := ""DB1"".M1);
  %Q0.0 := TRUE;
  %MW10 := 123;
END_FUNCTION";

        string sclCaller2 = @"FUNCTION ""FC_Caller2"" : Void
BEGIN
  ""DB1"".M1 := FALSE;
  %Q0.0 := FALSE;
  %M10.0 := TRUE;
END_FUNCTION";

        var audit = FeatureOperations.Execute("plc", "production_safety_audit_v16", ExtensionWire.Json(new
        {
            resources = new[]
            {
                new { deviceId = "PLC_1", path = "Program blocks/FC_DoubleCoil.xml", xml = doubleCoilLad },
                new { deviceId = "PLC_1", path = "External sources/FB_Drive.scl", xml = sclDef },
                new { deviceId = "PLC_1", path = "External sources/FC_Caller1.scl", xml = sclCaller1 },
                new { deviceId = "PLC_1", path = "External sources/FC_Caller2.scl", xml = sclCaller2 }
            }
        }));

        Assert.False(audit.GetProperty("passed").GetBoolean());
        var checks = audit.GetProperty("checks");
        // MotorRun（同网络双线圈）+ DB1.M1（InOut 与直接赋值）+ %Q0.0（两处裸绝对地址写）= 3 处多写冲突
        Assert.Equal(3, checks.GetProperty("multiWriterConflicts").GetInt32());
        // %MW10 与 %M10.0 跨位宽内存重叠
        Assert.True(checks.GetProperty("memoryAddressOverlaps").GetInt32() >= 1);

        // 3. 验证 io_table_audit_v16 检出电气 CSV 跨位宽物理地址重叠（%QW0 与 %Q1.0）
        string csv = "Symbol,Address,DataType,Comment\nOutWord,%QW0,Word,输出字\nOutBit,%Q1.0,Bool,输出位\n";
        var ioAudit = FeatureOperations.Execute("plc", "io_table_audit_v16", ExtensionWire.Json(new
        {
            ioCsv = csv,
            resources = new[] { new { deviceId = "PLC_1", path = "External sources/FC_Caller1.scl", xml = sclCaller1 } }
        }));
        Assert.Contains(ioAudit.GetProperty("duplicateAddresses").EnumerateArray(),
            d => d.TryGetProperty("overlapKind", out var k) && k.GetString() == "cross_width_overlap");
    }

    [Fact]
    public void LadInterfaceRemoveBlocksLocalMultiInstanceTimerReference()
    {
        string fbXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<Document><Engineering version=""V16"" />
  <SW.Blocks.FB ID=""0"">
    <AttributeList>
      <Interface>
        <Sections xmlns=""http://www.siemens.com/automation/Openness/SW/Interface/v4"">
          <Section Name=""Input""><Member Name=""Start"" Datatype=""Bool"" /></Section>
          <Section Name=""Output""><Member Name=""Done"" Datatype=""Bool"" /></Section>
          <Section Name=""InOut"" />
          <Section Name=""Static"">
            <Member Name=""T_Run"" Datatype=""Bool"" />
            <Member Name=""UnusedFlag"" Datatype=""Bool"" />
          </Section>
          <Section Name=""Temp"" />
        </Sections>
      </Interface>
      <Name>FB_MultiInst</Name>
      <Number>10</Number>
      <ProgrammingLanguage>LAD</ProgrammingLanguage>
    </AttributeList>
    <ObjectList>
      <SW.Blocks.CompileUnit ID=""1"" CompositionName=""CompileUnits"">
        <AttributeList>
          <NetworkSource>
            <FlgNet xmlns=""http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4"">
              <Parts>
                <Access Scope=""LocalVariable"" UId=""21""><Symbol><Component Name=""Start"" /></Symbol></Access>
                <Access Scope=""LocalVariable"" UId=""22""><Symbol><Component Name=""Done"" /></Symbol></Access>
                <Part Name=""TON"" Version=""1.0"" UId=""23"">
                  <Instance Scope=""LocalVariable"" UId=""24""><Component Name=""T_Run"" /></Instance>
                </Part>
                <Part Name=""Coil"" UId=""25"" />
              </Parts>
              <Wires>
                <Wire UId=""26""><Powerrail /><NameCon UId=""23"" Name=""IN"" /></Wire>
                <Wire UId=""27""><IdentCon UId=""21"" /><NameCon UId=""23"" Name=""PT"" /></Wire>
                <Wire UId=""28""><NameCon UId=""23"" Name=""Q"" /><NameCon UId=""25"" Name=""in"" /></Wire>
                <Wire UId=""29""><IdentCon UId=""22"" /><NameCon UId=""25"" Name=""operand"" /></Wire>
              </Wires>
            </FlgNet>
          </NetworkSource>
          <ProgrammingLanguage>LAD</ProgrammingLanguage>
        </AttributeList>
      </SW.Blocks.CompileUnit>
    </ObjectList>
  </SW.Blocks.FB>
</Document>";

        string sha = TextListDocument.Hash(fbXml);
        // 删除被 <Instance Scope="LocalVariable"> 引用的 T_Run 必须被拦截
        Assert.Throws<System.InvalidOperationException>(() =>
            FeatureOperations.Execute("plc", "edit_lad_v16", ExtensionWire.Json(new
            {
                xml = fbXml,
                expectedSha256 = sha,
                networks = System.Array.Empty<object>(),
                declarations = new[] { new { section = "Static", action = "remove", name = "T_Run", expectedDataType = "Bool", dataType = "" } }
            })));

        // 删除未被引用的 UnusedFlag 应当成功
        var okRes = FeatureOperations.Execute("plc", "edit_lad_v16", ExtensionWire.Json(new
        {
            xml = fbXml,
            expectedSha256 = sha,
            networks = System.Array.Empty<object>(),
            declarations = new[] { new { section = "Static", action = "remove", name = "UnusedFlag", expectedDataType = "Bool", dataType = "" } }
        }));
        Assert.DoesNotContain("UnusedFlag", okRes.GetProperty("xml").GetString()!);
    }

    [Fact]
    public void PlcSourceVelocityOrdersDependenciesPatchesSafelyAndParsesCompilerLines()
    {
        // 1. 故意倒序提供 OB -> DB -> FB -> FC -> UDT，验证 Kahn 拓扑排序自动按依赖还原为 UDT -> FC -> FB -> DB -> OB
        var entries = new[]
        {
            new PlcSourceVelocity.SourceBatchEntry { Name = "MainOb", Language = "SCL", Code = "ORGANIZATION_BLOCK \"Main\"\nBEGIN\n  \"DB_Motors\".M1.Run := TRUE;\n  \"FB_Motor\"();\nEND_ORGANIZATION_BLOCK" },
            new PlcSourceVelocity.SourceBatchEntry { Name = "DbMotors", Language = "DB", Code = "DATA_BLOCK \"DB_Motors\"\nVAR\n  M1 : \"UDT_Motor\";\nEND_VAR\nBEGIN\nEND_DATA_BLOCK" },
            new PlcSourceVelocity.SourceBatchEntry { Name = "FbMotor", Language = "SCL", Code = "FUNCTION_BLOCK \"FB_Motor\"\nVAR_IN_OUT\n  Data : \"UDT_Motor\";\nEND_VAR\nBEGIN\n  \"FC_Scale\"();\nEND_FUNCTION_BLOCK" },
            new PlcSourceVelocity.SourceBatchEntry { Name = "FcScale", Language = "SCL", Code = "FUNCTION \"FC_Scale\" : Void\nBEGIN\nEND_FUNCTION" },
            new PlcSourceVelocity.SourceBatchEntry { Name = "UdtMotor", Language = "UDT", Code = "TYPE \"UDT_Motor\"\nSTRUCT\n  Run : Bool;\nEND_STRUCT;\nEND_TYPE" }
        };

        var ordered = PlcSourceVelocity.OrderSourcesByDependency(entries, out var cycles);
        Assert.Empty(cycles);
        var orderNames = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(ordered, x => x.Entry.Name));
        Assert.Equal(new[] { "UdtMotor", "FcScale", "FbMotor", "DbMotors", "MainOb" }, orderNames);

        // 循环依赖检出
        var cyclic = new[]
        {
            new PlcSourceVelocity.SourceBatchEntry { Name = "A", Code = "FUNCTION \"A\" : Void\nBEGIN\n  \"B\"();\nEND_FUNCTION" },
            new PlcSourceVelocity.SourceBatchEntry { Name = "B", Code = "FUNCTION \"B\" : Void\nBEGIN\n  \"A\"();\nEND_FUNCTION" }
        };
        PlcSourceVelocity.OrderSourcesByDependency(cyclic, out var cyc);
        Assert.NotEmpty(cyc);

        // 2. 精确局部补丁（唯一命中、多命中拒绝、replaceAll 放行）
        string src = "FUNCTION \"FC1\" : Void\nBEGIN\n  x := 1;\n  y := 1;\nEND_FUNCTION";
        Assert.Throws<System.InvalidOperationException>(() =>
            PlcSourceVelocity.ApplySourcePatches(src, new[] { new PlcSourceVelocity.SourcePatchEdit { Target = ":= 1;", Replacement = ":= 2;", ReplaceAll = false } }, out _));
        string patched = PlcSourceVelocity.ApplySourcePatches(src, new[]
        {
            new PlcSourceVelocity.SourcePatchEdit { Target = "x := 1;", Replacement = "x := 42;", ReplaceAll = false }
        }, out int repCount);
        Assert.Equal(1, repCount);
        Assert.Contains("x := 42;", patched);
        Assert.Contains("y := 1;", patched);

        // 3. 中英文编译器行号提取与代码片段定位
        Assert.Equal(12, PlcSourceVelocity.TryExtractCompilerLine("Syntax error at Line 12, Column 5: missing ';'"));
        Assert.Equal(3, PlcSourceVelocity.TryExtractCompilerLine("块 FC1 第 3 行存在未声明标识符"));
        Assert.Equal(4, PlcSourceVelocity.TryExtractCompilerLine("Error (4, 8): Type mismatch"));
        string snippet = PlcSourceVelocity.ExtractSnippetAroundLine(src, 3, radius: 1);
        Assert.Contains(">>> 3:   x := 1;", snippet);

        // 4. SimaticML 轻量接口摘要提取
        string blockXml = "<Document><Engineering version='V16'/><SW.Blocks.FB ID='0'><AttributeList><Name>FB_Demo</Name><Number>5</Number><ProgrammingLanguage>LAD</ProgrammingLanguage><MemoryLayout>Optimized</MemoryLayout><Interface><Sections xmlns='http://www.siemens.com/automation/Openness/SW/Interface/v4'><Section Name='Input'><Member Name='Enable' Datatype='Bool' /></Section><Section Name='Static'><Member Name='Speed' Datatype='Real' Remanence='Retain'><StartValue>10.0</StartValue></Member></Section></Sections></Interface></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1' CompositionName='CompileUnits'/></ObjectList></SW.Blocks.FB></Document>";
        var ifaceSummary = ExtensionWire.Json(PlcSourceVelocity.ExtractXmlInterfaceSummary(blockXml));
        Assert.Equal("FB_Demo", ifaceSummary.GetProperty("name").GetString());
        Assert.Equal(1, ifaceSummary.GetProperty("networkCount").GetInt32());
        Assert.Equal(2, ifaceSummary.GetProperty("sections").GetArrayLength());
    }
}
