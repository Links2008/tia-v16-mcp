using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class ScenarioTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"scenario-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(root,"project.mock-tia.json");
    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,JsonDefaults.Options);
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    private MockSession Open(){var s=new MockSession(root);s.Attach(-16,Project);return s;}
    internal static string Suite(bool wrong=false)=>JsonSerializer.Serialize(new {name="启停场景",scenarios=new[]{
        new {name="正常",category="normal",initialState=new[]{new{components=new[]{"MotorRun"},value=false}},steps=new[]{new{name="启动",inputs=new[]{new{components=new[]{"StartButton"},value=true}},expect=new[]{new{components=new[]{"MotorRun"},value=!wrong}},scans=1}}},
        new {name="异常",category="abnormal",initialState=new[]{new{components=new[]{"MotorRun"},value=false}},steps=new[]{new{name="无启动条件",inputs=new[]{new{components=new[]{"StartButton"},value=false}},expect=new[]{new{components=new[]{"MotorRun"},value=false}},scans=1}}},
        new {name="恢复",category="recovery",initialState=new[]{new{components=new[]{"MotorRun"},value=false}},steps=new[]{new{name="重新启动",inputs=new[]{new{components=new[]{"StartButton"},value=true}},expect=new[]{new{components=new[]{"MotorRun"},value=true}},scans=1}}}
    }},JsonDefaults.Options);
    private string Version(MockSession s)
    {s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);return Json(s.ExportHandover(Project)).GetProperty("contentVersion").GetString()!;}
    [Fact] public void ThreeCategoriesPassWithoutChangingEngineeringState()
    {
        using var s=Open();string version=Version(s),before=Json(s.Status()).GetRawText();
        var result=Json(s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,Suite()));
        Assert.True(result.GetProperty("passed").GetBoolean());Assert.Equal(version,result.GetProperty("contentVersion").GetString());
        Assert.False(result.GetProperty("runtimeVerified").GetBoolean());Assert.Equal(before,Json(s.Status()).GetRawText());
    }
    [Fact] public void WrongExpectationStopsAndBlocksValidatedHandover()
    {
        using var s=Open();string version=Version(s);
        var result=Json(s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,Suite(true)));
        Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal("not_run",result.GetProperty("scenarios")[1].GetProperty("status").GetString());
        Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
    [Fact] public void StaleVersionAndOutputInjectionAreRejected()
    {
        using var s=Open();string version=Version(s);
        Assert.Throws<InvalidOperationException>(()=>s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",new string('0',64),Suite()));
        Assert.Throws<ArgumentException>(()=>s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,Suite().Replace("StartButton","MotorRun")));
    }
    [Fact] public void SuccessfulScenarioIsIncludedAndReplayedByHandoverVerifier()
    {
        using var s=Open();string version=Version(s);s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,Suite());
        var package=Json(s.ExportHandover(Project));var verified=Json(s.VerifyHandover(package.GetProperty("archivePath").GetString()!,package.GetProperty("sha256").GetString()!,true));
        Assert.Equal("passed",verified.GetProperty("scenarioVerification").GetString());
    }
    [Theory][InlineData("missingInitial")][InlineData("missingInput")][InlineData("missingExpected")][InlineData("category")][InlineData("time")][InlineData("budget")]
    public void IncompleteOrUnsupportedSpecsNeverRun(string problem)
    {
        using var s=Open();string version=Version(s);var node=System.Text.Json.Nodes.JsonNode.Parse(Suite())!;var first=node["scenarios"]![0]!;
        if(problem=="missingInitial")first["initialState"]=new System.Text.Json.Nodes.JsonArray();
        if(problem=="missingInput")first["steps"]![0]!["inputs"]=new System.Text.Json.Nodes.JsonArray();
        if(problem=="missingExpected")first["steps"]![0]!["expect"]=new System.Text.Json.Nodes.JsonArray();
        if(problem=="category")node["scenarios"]![2]!["category"]="normal";
        if(problem=="time")first["steps"]![0]!["delayMs"]=100;
        if(problem=="budget")first["steps"]![0]!["scans"]=101;
        Assert.ThrowsAny<Exception>(()=>s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,node.ToJsonString()));
    }
    [Fact] public void ForbiddenOutputStopsAtFirstScan()
    {
        using var s=Open();string version=Version(s);var node=System.Text.Json.Nodes.JsonNode.Parse(Suite())!;
        node["forbid"]=System.Text.Json.Nodes.JsonNode.Parse("[[{\"components\":[\"MotorRun\"],\"value\":true}]]");node["scenarios"]![0]!["steps"]![0]!["scans"]=5;
        var result=Json(s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,node.ToJsonString()));
        Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal(1,result.GetProperty("executedScans").GetInt32());
        Assert.Equal("forbidden_combination",result.GetProperty("scenarios")[0].GetProperty("steps")[0].GetProperty("failure").GetString());
    }
    [Fact] public void RehashedHandoverCannotForgeScenarioObservations()
    {
        using var s=Open();string version=Version(s);s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,Suite());var p=Json(s.ExportHandover(Project));
        using var helper=new HandoverTests();string forged=helper.Rewrite(p.GetProperty("archivePath").GetString()!,files=>{
            var records=System.Text.Json.Nodes.JsonNode.Parse(files["validation.json"])!.AsArray();
            var record=records.Single(r=>r!["kind"]!.GetValue<string>()=="scenario")!;
            record["result"]!["scenarios"]![0]!["steps"]![0]!["checks"]![0]!["actual"]=false;
            files["validation.json"]=System.Text.Encoding.UTF8.GetBytes(records.ToJsonString(JsonDefaults.Options));
        });
        Assert.Throws<InvalidDataException>(()=>s.VerifyHandover(forged,SiemensMCPServer.TextListDocument.Hash(File.ReadAllBytes(forged)),false));
    }
    [Fact] public void SclIsRejectedAndChangedProjectCannotReuseScenarioEvidence()
    {
        using var s=Open();string version=Version(s);
        Assert.Throws<NotSupportedException>(()=>s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:FC_Main",version,Suite()));
        s.VerifyScenarios("PLC_1","p:BlockGroup/p:Blocks/n:Main_LAD",version,Suite());
        const string path="p:BlockGroup/p:Blocks/n:FC_Main";var read=Json(s.ReadPlcObject("PLC_1",path));
        string old=read.GetProperty("state").GetProperty("attributes").EnumerateArray().Single(a=>a.GetProperty("name").GetString()=="SourceCode").GetProperty("value").GetString()!;
        var plan=Json(s.PreviewPlc("edit","PLC_1",path,read.GetProperty("fingerprint").GetString()!,new[]{new EngineeringEdit{Attribute="SourceCode",ExpectedValue=old,NewValue=old+"\n// revision"}},"",null,"",false));
        s.ApplyEngineeringPlan(plan.GetProperty("planId").GetString()!,plan.GetProperty("candidateSha256").GetString()!);s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);
        Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
}
