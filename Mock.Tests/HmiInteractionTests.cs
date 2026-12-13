using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using SiemensMCPServer;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class HmiInteractionTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"hmi-click-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(root,"project.mock-tia.json");
    internal const string Main="p:ScreenFolder/p:Screens/n:Main",Second="p:ScreenFolder/p:Screens/n:Second";
    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,JsonDefaults.Options);
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    private MockSession Open(string counterAddress="%MW10",bool nativeEvent=false)
    {
        var model=MockSamples.CreateProject();var main=model.Resources.Single(r=>r.Path==Main);var doc=XDocument.Parse(main.Content);var list=doc.Descendants("Hmi.Screen.ScreenLayer").Single().Element("ObjectList")!;
        foreach(var n in new[]{"Setpoint","Navigate"}){var b=new XElement(list.Elements("Hmi.Screen.Button").First());b.SetAttributeValue("ID",(list.Elements().Count()+2).ToString("X"));b.Element("AttributeList")!.Element("Name")!.Value=n;list.Add(b);}
        if(nativeEvent)list.Elements("Hmi.Screen.Button").First().Add(XElement.Parse("<ObjectList><Hmi.Event.Event ID='9' CompositionName='Events'><AttributeList><Name>Press</Name></AttributeList></Hmi.Event.Event></ObjectList>"));main.Content=doc.ToString();
        model.Resources.Add(MockSamples.Resource("HMI_1",MockSamples.Screens,"Second","Siemens.Engineering.Hmi.Screen.Screen","xml",MockSamples.Screen.Replace("<Name>Main</Name>","<Name>Second</Name>").Replace("<Number>1</Number>","<Number>2</Number>")));
        var tags=model.Resources.Single(r=>r.Path==MockSamples.PlcTags+"/n:DefaultTags");doc=XDocument.Parse(tags.Content.Replace("%MW10",counterAddress));doc.Descendants("SW.Tags.PlcTagTable").Single().Element("ObjectList")!.Add(XElement.Parse("<SW.Tags.PlcTag ID='5' CompositionName='Tags'><AttributeList><Name>HmiCommand</Name><DataType>Bool</DataType><LogicalAddress>%M0.0</LogicalAddress></AttributeList></SW.Tags.PlcTag>"));tags.Content=doc.ToString();
        var hmi=model.Resources.Single(r=>r.Path==MockSamples.HmiTags+"/n:DefaultTags");doc=XDocument.Parse(hmi.Content);list=doc.Descendants("Hmi.Tag.TagTable").Single().Element("ObjectList")!;
        foreach(var pair in new[]{new{name="Command",symbol="HmiCommand"},new{name="Enable",symbol="StartButton"}}){var tag=new XElement(list.Elements("Hmi.Tag.Tag").First());tag.SetAttributeValue("ID",(list.Elements().Count()+1).ToString("X"));tag.Element("AttributeList")!.Element("Name")!.Value=pair.name;tag.Element("LinkList")!.Element("ControllerTag")!.Element("Name")!.Value=pair.symbol;list.Add(tag);}hmi.Content=doc.ToString();
        Directory.CreateDirectory(root);File.WriteAllText(Project,JsonSerializer.Serialize(model,JsonDefaults.Options),new UTF8Encoding(false));var s=new MockSession(root);s.Attach(-16,Project);return s;
    }
    internal static string ProgramJson()=>JsonSerializer.Serialize(new{format="mock-hmi-click-program-v1",writableTags=new[]{"Command","Count"},events=new[]{
        new{screenPath=Main,button="PrototypeButton",@event="click",enabledTag="Enable",actions=new object[]{new{kind="writeTag",tag="Command",value=true},new{kind="showScreen",screenPath=Second}}},
        new{screenPath=Main,button="Setpoint",@event="click",enabledTag="",actions=new object[]{new{kind="writeTag",tag="Count",value=12}}},
        new{screenPath=Main,button="Navigate",@event="click",enabledTag="",actions=new object[]{new{kind="showScreen",screenPath=Second}}},
        new{screenPath=Second,button="PrototypeButton",@event="click",enabledTag="",actions=new object[]{new{kind="writeTag",tag="Command",value=false},new{kind="showScreen",screenPath=Main}}}
    }},JsonDefaults.Options);
    private static object Values(bool command,int count,bool enabled)=>new object[]{new{tag="Command",value=command},new{tag="Count",value=count},new{tag="Enable",value=enabled}};
    private static object Step(string name,string screen,string button,bool connected,bool enable,bool command,int count,string expectScreen,string outcome)=>new{
        name,screenPath=screen,button,connectionAvailable=connected,observations=new[]{new{tag="Enable",value=enable}},expectScreen,expectOutcome=outcome,expectValues=Values(command,count,enable)};
    internal static string Suite()=>JsonSerializer.Serialize(new{name="HMI按钮工艺",scenarios=new[]{
        new{name="正常",category="normal",initialScreen=Main,connectionAvailable=true,initialValues=Values(false,0,true),steps=new[]{
            Step("设定整数",Main,"Setpoint",true,true,false,12,Main,"ok"),Step("启动并切屏",Main,"PrototypeButton",true,true,true,12,Second,"ok"),Step("停止并返回",Second,"PrototypeButton",true,true,false,12,Main,"ok")}},
        new{name="异常",category="abnormal",initialScreen=Main,connectionAvailable=true,initialValues=Values(false,0,false),steps=new[]{
            Step("禁用按钮",Main,"PrototypeButton",true,false,false,0,Main,"button_disabled"),Step("断连不写",Main,"PrototypeButton",false,true,false,0,Main,"connection_unavailable"),Step("离线仍可导航",Main,"Navigate",false,true,false,0,Second,"ok"),Step("断连停止拒绝",Second,"PrototypeButton",false,true,false,0,Second,"connection_unavailable")}},
        new{name="恢复",category="recovery",initialScreen=Second,connectionAvailable=false,initialValues=Values(true,12,true),steps=new[]{
            Step("断连保持",Second,"PrototypeButton",false,true,true,12,Second,"connection_unavailable"),Step("恢复后停止",Second,"PrototypeButton",true,true,false,12,Main,"ok"),Step("再启动",Main,"PrototypeButton",true,true,true,12,Second,"ok")}}
    }},JsonDefaults.Options);
    private static string Version(MockSession s)=>Json(s.Status()).GetProperty("contentVersion").GetString()!;
    private JsonElement Configure(MockSession s,string? program=null,bool replace=false)
    {var p=Json(s.PreviewHmiInteractions("HMI_1",Version(s),program??ProgramJson(),replace));s.ApplyHmiInteractions(p.GetProperty("planId").GetString()!,p.GetProperty("candidateSha256").GetString()!);return p;}
    [Fact] public void ConfigurationPersistsAndReplayDoesNotChangeEngineeringState()
    {
        using var s=Open();string oldVersion=Version(s);var plan=Json(s.PreviewHmiInteractions("HMI_1",oldVersion,ProgramJson(),false));Assert.Equal(oldVersion,Version(s));
        s.ApplyHmiInteractions(plan.GetProperty("planId").GetString()!,plan.GetProperty("candidateSha256").GetString()!);Assert.NotEqual(oldVersion,Version(s));
        s.Save(Project);s.Reopen(Project);Assert.True(Json(s.ReadHmiInteractions("HMI_1")).GetProperty("configured").GetBoolean());
        string before=Json(s.Status()).GetRawText(),file=TextListDocument.Hash(File.ReadAllBytes(Project));var result=Json(s.VerifyHmiScenarios("HMI_1",Version(s),Suite()));
        Assert.True(result.GetProperty("passed").GetBoolean());Assert.Equal(10,result.GetProperty("executedSteps").GetInt32());
        Assert.Equal(result.GetRawText(),Json(s.VerifyHmiScenarios("HMI_1",Version(s),Suite())).GetRawText());Assert.Equal(before,Json(s.Status()).GetRawText());Assert.Equal(file,TextListDocument.Hash(File.ReadAllBytes(Project)));
    }
    [Fact] public void HmiAndPlcEvidenceCoexistAndHmiIsReplayedOnReceive()
    {
        using var s=Open();Configure(s);string version=Version(s);s.VerifyHmiScenarios("HMI_1",version,Suite());s.VerifyScenarios("PLC_1",MockSamples.PlcBlocks+"/n:Main_LAD",version,ScenarioTests.Suite());
        s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var package=Json(s.ExportHandover(Project));Assert.Equal(5,package.GetProperty("evidenceCount").GetInt32());
        var result=Json(s.VerifyHandover(package.GetProperty("archivePath").GetString()!,package.GetProperty("sha256").GetString()!,true));Assert.True(result.GetProperty("hmiScenarioReplayVerified").GetBoolean());Assert.True(result.GetProperty("scenarioReplayVerified").GetBoolean());
    }
    [Fact] public void WrongExpectationStopsAndCannotExportPassingHandover()
    {
        using var s=Open();Configure(s);var spec=JsonNode.Parse(Suite())!;spec["scenarios"]![0]!["steps"]![0]!["expectValues"]![1]!["value"]=13;
        var result=Json(s.VerifyHmiScenarios("HMI_1",Version(s),spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal(1,result.GetProperty("executedSteps").GetInt32());Assert.Equal("not_run",result.GetProperty("scenarios")[1].GetProperty("status").GetString());
        s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
    [Theory][InlineData("notButton")][InlineData("missingScreen")][InlineData("readOnly")][InlineData("type")][InlineData("overflow")][InlineData("unknown")]
    public void InvalidEventProgramNeverChangesTheModel(string problem)
    {
        using var s=Open();var spec=JsonNode.Parse(ProgramJson())!;var e=spec["events"]![0]!;
        if(problem=="notButton")e["button"]="PrototypeField";if(problem=="missingScreen")e["actions"]![1]!["screenPath"]="missing";
        if(problem=="readOnly")e["actions"]![0]!["tag"]="Enable";if(problem=="type")e["actions"]![0]!["value"]=1;
        if(problem=="overflow")spec["events"]![1]!["actions"]![0]!["value"]=32768;if(problem=="unknown")e["event"]="press";
        string before=Version(s);Assert.ThrowsAny<Exception>(()=>s.PreviewHmiInteractions("HMI_1",before,spec.ToJsonString(),false));Assert.Equal(before,Version(s));
    }
    [Theory][InlineData("missingInitial")][InlineData("missingExpected")][InlineData("injectWrite")][InlineData("unknownButton")][InlineData("unknownOutcome")][InlineData("missingCategory")][InlineData("duplicateJson")]
    public void IncompleteOrForgedScenariosAreRejected(string problem)
    {
        using var s=Open();Configure(s);var spec=JsonNode.Parse(Suite())!;var scenario=spec["scenarios"]![0]!;var step=scenario["steps"]![0]!;
        if(problem=="missingInitial")scenario["initialValues"]=new JsonArray();if(problem=="missingExpected")step["expectValues"]=new JsonArray();
        if(problem=="injectWrite")step["observations"]=JsonNode.Parse("[{\"tag\":\"Command\",\"value\":true}]");if(problem=="unknownButton")step["button"]="Missing";
        if(problem=="unknownOutcome")step["expectOutcome"]="any-error";if(problem=="missingCategory")spec["scenarios"]![2]!["category"]="normal";
        string json=spec.ToJsonString();if(problem=="duplicateJson")json=json.Replace("\"name\":","\"name\":\"duplicate\",\"name\":");
        Assert.ThrowsAny<Exception>(()=>s.VerifyHmiScenarios("HMI_1",Version(s),json));
    }
    [Fact] public void NonActiveScreenIsAnExpectedBlockedEventAndForbidStillStops()
    {
        using var s=Open();Configure(s);var spec=JsonNode.Parse(Suite())!;var scenario=spec["scenarios"]![0]!;
        scenario["initialScreen"]=Second;var step=scenario["steps"]![0]!.DeepClone();step["expectOutcome"]="screen_not_active";step["expectScreen"]=Second;step["expectValues"]![1]!["value"]=0;scenario["steps"]=new JsonArray(step);
        var result=Json(s.VerifyHmiScenarios("HMI_1",Version(s),spec.ToJsonString()));Assert.True(result.GetProperty("passed").GetBoolean());Assert.Empty(result.GetProperty("scenarios")[0].GetProperty("steps")[0].GetProperty("writes").EnumerateArray());
        spec=JsonNode.Parse(Suite())!;spec["forbid"]=JsonNode.Parse("[[{\"tag\":\"Command\",\"value\":true}]]");
        result=Json(s.VerifyHmiScenarios("HMI_1",Version(s),spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal(2,result.GetProperty("executedSteps").GetInt32());
    }
    [Fact] public void InputPointWritesAndOverlappingAddressesAndNativeEventsAreRejected()
    {
        using(var s=Open()){var p=JsonNode.Parse(ProgramJson())!;p["writableTags"]!.AsArray().Add("Enable");p["events"]![0]!["actions"]![0]!["tag"]="Enable";Assert.Throws<NotSupportedException>(()=>s.PreviewHmiInteractions("HMI_1",Version(s),p.ToJsonString(),false));}
        using(var test=new HmiInteractionTests()){using var s=test.Open("%MW0");Assert.Throws<NotSupportedException>(()=>test.Configure(s));}
        using(var test=new HmiInteractionTests()){using var s=test.Open(nativeEvent:true);Assert.Throws<NotSupportedException>(()=>test.Configure(s));}
    }
    [Fact] public void CandidateTamperingAndWrongHashBlockApplyButAllowCorrectRetry()
    {
        using var s=Open();string before=Version(s);var p=Json(s.PreviewHmiInteractions("HMI_1",before,ProgramJson(),false));string id=p.GetProperty("planId").GetString()!,hash=p.GetProperty("candidateSha256").GetString()!;
        Assert.Throws<InvalidOperationException>(()=>s.ApplyHmiInteractions(id,new string('0',64)));
        string file=Path.Combine(p.GetProperty("artifactDirectory").GetString()!,"candidate.json"),text=File.ReadAllText(file);File.WriteAllText(file,text+" ",new UTF8Encoding(false));
        Assert.Throws<InvalidOperationException>(()=>s.ApplyHmiInteractions(id,hash));Assert.Equal(before,Version(s));File.WriteAllText(file,text,new UTF8Encoding(false));s.ApplyHmiInteractions(id,hash);Assert.Throws<InvalidOperationException>(()=>s.ApplyHmiInteractions(id,hash));
    }
    [Fact] public void ReplacementRequiresExplicitIntentAndInvalidatesOldHmiEvidence()
    {
        using var s=Open();Configure(s);string version=Version(s);s.VerifyHmiScenarios("HMI_1",version,Suite());
        Assert.Throws<InvalidOperationException>(()=>s.PreviewHmiInteractions("HMI_1",version,ProgramJson(),false));
        var p=JsonNode.Parse(ProgramJson())!;p["events"]![1]!["actions"]![0]!["value"]=13;Configure(s,p.ToJsonString(),true);
        Assert.NotEqual(version,Version(s));Assert.Throws<InvalidOperationException>(()=>s.VerifyHmiScenarios("HMI_1",version,Suite()));
        s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
    [Theory][InlineData("observation")][InlineData("engine")][InlineData("program")]
    public void RehashedHandoverCannotForgeHmiRuntimeEvidence(string part)
    {
        using var s=Open();Configure(s);s.VerifyHmiScenarios("HMI_1",Version(s),Suite());s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var package=Json(s.ExportHandover(Project));
        using var helper=new HandoverTests();string forged=helper.Rewrite(package.GetProperty("archivePath").GetString()!,files=>{
            if(part=="program"){var p=JsonNode.Parse(files["hmi-interactions.json"])!;p["program"]!["events"]![1]!["actions"]![0]!["value"]=13;files["hmi-interactions.json"]=Encoding.UTF8.GetBytes(p.ToJsonString());}
            else {var records=JsonNode.Parse(files["validation.json"])!.AsArray();var r=records.Single(r=>r!["kind"]!.GetValue<string>()=="hmiScenario")!["result"]!;
                if(part=="engine")r["engineVersion"]="forged";else r["scenarios"]![0]!["steps"]![0]!["checks"]![1]!["actual"]=13;files["validation.json"]=Encoding.UTF8.GetBytes(records.ToJsonString(JsonDefaults.Options));}
        });Assert.Throws<InvalidDataException>(()=>s.VerifyHandover(forged,TextListDocument.Hash(File.ReadAllBytes(forged)),false));
    }
    [Fact] public void PlcChangeAfterEventPreviewRejectsTheOldPlan()
    {
        using var s=Open();var p=Json(s.PreviewHmiInteractions("HMI_1",Version(s),ProgramJson(),false));
        const string path="p:BlockGroup/p:Blocks/n:FC_Main";var read=Json(s.ReadPlcObject("PLC_1",path));string old=read.GetProperty("state").GetProperty("attributes").EnumerateArray().Single(a=>a.GetProperty("name").GetString()=="SourceCode").GetProperty("value").GetString()!;
        var change=Json(s.PreviewPlc("edit","PLC_1",path,read.GetProperty("fingerprint").GetString()!,new[]{new EngineeringEdit{Attribute="SourceCode",ExpectedValue=old,NewValue=old+"\n// 新版本"}},"",null,"",false));
        s.ApplyEngineeringPlan(change.GetProperty("planId").GetString()!,change.GetProperty("candidateSha256").GetString()!);
        Assert.Throws<InvalidOperationException>(()=>s.ApplyHmiInteractions(p.GetProperty("planId").GetString()!,p.GetProperty("candidateSha256").GetString()!));Assert.False(Json(s.ReadHmiInteractions("HMI_1")).GetProperty("configured").GetBoolean());
    }
    [Fact] public void PackageWithoutHmiScenarioNeverClaimsInteractionAcceptance()
    {
        using var s=Open();Configure(s);s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var p=Json(s.ExportHandover(Project));
        var result=Json(s.VerifyHandover(p.GetProperty("archivePath").GetString()!,p.GetProperty("sha256").GetString()!,true));
        Assert.False(result.GetProperty("hmiScenarioReplayVerified").GetBoolean());Assert.Equal("not-run",result.GetProperty("hmiScenarioVerification").GetString());
    }
}
