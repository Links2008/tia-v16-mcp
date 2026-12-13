using System;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16DiagnosticsTests
{
    private static object Symbol(string name) => new { scope = "GlobalVariable", components = new[] { name } };
    private static object Sample(string name, bool value) => new { scope = "GlobalVariable", components = new[] { name }, value };
    private static JsonElement Invoke(string operation, object value) => FeatureOperations.Execute("plc", operation, ExtensionWire.Json(value));
    private static JsonElement Diagnose(string xml, params object[] samples) => Invoke("diagnose_lad_v16", new {
        xml, expectedSha256 = TextListDocument.Hash(xml), target = Symbol("Motor"), snapshot = samples });
    [Fact] public void FalseContactExplainsBlockedOutputWithoutClaimingRuntimeVerification()
    {
        var result = Diagnose(LadV16Tests.Sample(), Sample("Start", false), Sample("Motor", false));
        Assert.Equal("blocked", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("runtimeVerified").GetBoolean());
        Assert.False(result.GetProperty("programMatchVerified").GetBoolean());
        Assert.Contains("Start", result.GetProperty("writers")[0].GetProperty("unmet").GetRawText());
    }
    [Fact] public void MissingSampleAndStaleSourceAreNotSuccessfulDiagnoses()
    {
        string xml = LadV16Tests.Sample();
        var result = Diagnose(xml, Sample("Motor", false));
        Assert.Equal("unknown", result.GetProperty("status").GetString());
        Assert.Contains("Start", result.GetProperty("missingSymbols").GetRawText());
        Assert.Throws<InvalidOperationException>(() => Invoke("diagnose_lad_v16", new {
            xml, expectedSha256 = new string('0', 64), target = Symbol("Motor"), snapshot = Array.Empty<object>() }));
    }
    [Fact] public void NegatedContactAndConflictingSampleAreExplained()
    {
        string xml = LadV16Tests.Sample().Replace("<Part Name='Contact' UId='23'/>", "<Part Name='Contact' UId='23'><Negated Name='operand'/></Part>");
        var result = Diagnose(xml, Sample("Start", false), Sample("Motor", false));
        Assert.Equal("condition_disagrees", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("writers")[0].GetProperty("writtenValue").GetBoolean());
    }
    [Theory] [InlineData("SCoil")] [InlineData("RCoil")]
    public void SetResetNeedsHistory(string instruction)
        => Assert.Equal("history_required", Diagnose(LadV16Tests.Sample(instruction), Sample("Start", false), Sample("Motor", false)).GetProperty("status").GetString());
    [Fact] public void UnknownInstructionRemainsAnExplicitBlindSpot()
    {
        string xml = LadV16Tests.Sample().Replace("Name='Contact'", "Name='FutureContact'");
        var result = Diagnose(xml, Sample("Start", true), Sample("Motor", false));
        Assert.Equal("unsupported_context", result.GetProperty("status").GetString());
        Assert.False(result.GetProperty("analysisComplete").GetBoolean());
    }
    [Fact] public void TraceReturnsRealReadWriteSitesAndDependencies()
    {
        string xml = LadV16Tests.Sample();
        var result = Invoke("trace_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), target = Symbol("Motor") });
        Assert.Contains("Start", result.GetProperty("dependencies").GetRawText());
        Assert.Equal("24", result.GetProperty("sites")[0].GetProperty("partUid").GetString());
        Assert.Equal("write", result.GetProperty("sites")[0].GetProperty("role").GetString());
    }
    [Fact] public void ChangedOutputPropagatesToAnotherSuppliedBlock()
    {
        string first = LadV16Tests.Sample(), second = first.Replace("Template", "Indicator").Replace("Start", "Motor").Replace("Name='Motor'/></Symbol></Access><Part", "Name='Lamp'/></Symbol></Access><Part");
        var result = Invoke("change_impact_lad_v16", new { controllerId = "PLC_1",
            before = new[] { new { id = "main", xml = first }, new { id = "indicator", xml = second } },
            after = new[] { new { id = "main", xml = first.Replace("Name='Start'", "Name='Enable'") }, new { id = "indicator", xml = second } } });
        Assert.True(result.GetProperty("codeChanged").GetBoolean());
        Assert.Contains("Motor", result.GetProperty("affectedSymbols").GetRawText());
        Assert.Contains("Lamp", result.GetProperty("affectedSymbols").GetRawText());
        Assert.False(result.GetProperty("runtimeVerified").GetBoolean());
        Assert.True(result.GetProperty("retestRecommendations").GetArrayLength() > 0);
    }
}
