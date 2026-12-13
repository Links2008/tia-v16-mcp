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

public sealed class CoupledScenarioTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"coupled-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(root,"project.mock-tia.json");
    internal const string Block="p:BlockGroup/p:Blocks/n:Main_LAD",Main="p:ScreenFolder/p:Screens/n:Main",Second="p:ScreenFolder/p:Screens/n:Second";
    private static JsonElement Json(object v)=>JsonSerializer.SerializeToElement(v,JsonDefaults.Options);
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    internal static string Lad()=>MockSamples.Lad.Replace("Name='StartButton'","Name='HmiCommand'")
        .Replace("<Part Name='Coil' UId='24'/>","<Part Name='Coil' UId='24'/><Part Name='Contact' UId='32'/><Access Scope='GlobalVariable' UId='33'><Symbol><Component Name='Permit'/></Symbol></Access><Part Name='TON' Version='1.0' UId='40'><Instance Scope='GlobalVariable' UId='41'><Component Name='DelayDB'/></Instance></Part><Access Scope='LiteralConstant' UId='42'><Constant><ConstantType>Time</ConstantType><ConstantValue>T#100ms</ConstantValue></Constant></Access>")
        .Replace("<NameCon UId='24' Name='in'/></Wire>","<NameCon UId='32' Name='in'/></Wire><Wire UId='34'><IdentCon UId='33'/><NameCon UId='32' Name='operand'/></Wire><Wire UId='35'><NameCon UId='32' Name='out'/><NameCon UId='40' Name='in'/></Wire><Wire UId='43'><IdentCon UId='42'/><NameCon UId='40' Name='pt'/></Wire><Wire UId='44'><NameCon UId='40' Name='q'/><NameCon UId='24' Name='in'/></Wire>");
    internal static string ProgramJson()=>JsonSerializer.Serialize(new{format="mock-hmi-click-program-v1",writableTags=new[]{"Command"},events=new[]{
        new{screenPath=Main,button="Run",@event="click",enabledTag="Enable",actions=new object[]{new{kind="writeTag",tag="Command",value=true},new{kind="showScreen",screenPath=Second}}},
        new{screenPath=Second,button="Stop",@event="click",enabledTag="",actions=new object[]{new{kind="writeTag",tag="Command",value=false},new{kind="showScreen",screenPath=Main}}},
        new{screenPath=Second,button="Status",@event="click",enabledTag="Motor_Run",actions=new object[]{new{kind="showScreen",screenPath=Second}}}
    }},JsonDefaults.Options);
    private MockSession Open(string? lad=null)
    {
        var model=MockSamples.CreateProject();model.Resources.Single(r=>r.Path==Block).Content=lad??Lad();model.Resources.Single(r=>r.Path==Main).Content=MockSamples.Screen.Replace("<Name>PrototypeButton</Name>","<Name>Run</Name>");
        var doc=XDocument.Parse(MockSamples.Screen.Replace("<Name>Main</Name>","<Name>Second</Name>").Replace("<Number>1</Number>","<Number>2</Number>").Replace("<Name>PrototypeButton</Name>","<Name>Stop</Name>"));var list=doc.Descendants("Hmi.Screen.ScreenLayer").Single().Element("ObjectList")!;
        var status=new XElement(list.Elements("Hmi.Screen.Button").Single());status.SetAttributeValue("ID","4");status.Element("AttributeList")!.Element("Name")!.Value="Status";status.Element("AttributeList")!.Element("Top")!.Value="150";list.Add(status);
        model.Resources.Add(MockSamples.Resource("HMI_1",MockSamples.Screens,"Second","Siemens.Engineering.Hmi.Screen.Screen","xml",doc.ToString()));
        var tags=model.Resources.Single(r=>r.Path==MockSamples.PlcTags+"/n:DefaultTags");doc=XDocument.Parse(tags.Content.Replace("<Name>StartButton</Name>","<Name>Permit</Name>"));doc.Descendants("SW.Tags.PlcTagTable").Single().Element("ObjectList")!.Add(XElement.Parse("<SW.Tags.PlcTag ID='5' CompositionName='Tags'><AttributeList><Name>HmiCommand</Name><DataType>Bool</DataType><LogicalAddress>%M0.0</LogicalAddress></AttributeList></SW.Tags.PlcTag>"));tags.Content=doc.ToString();
        var hmi=model.Resources.Single(r=>r.Path==MockSamples.HmiTags+"/n:DefaultTags");doc=XDocument.Parse(hmi.Content);list=doc.Descendants("Hmi.Tag.TagTable").Single().Element("ObjectList")!;
        foreach(var row in new[]{new{name="Command",symbol="HmiCommand"},new{name="Enable",symbol="Permit"}}){var t=new XElement(list.Elements("Hmi.Tag.Tag").First());t.SetAttributeValue("ID",(list.Elements().Count()+1).ToString("X"));t.Element("AttributeList")!.Element("Name")!.Value=row.name;t.Element("LinkList")!.Element("ControllerTag")!.Element("Name")!.Value=row.symbol;list.Add(t);}hmi.Content=doc.ToString();
        model.HmiInteractions=JsonSerializer.Deserialize<MockHmiProgram>(ProgramJson(),JsonDefaults.Options);Directory.CreateDirectory(root);File.WriteAllText(Project,JsonSerializer.Serialize(model,JsonDefaults.Options),new UTF8Encoding(false));
        var s=new MockSession(root);s.Attach(-16,Project);return s;
    }
    private static object P(string n,bool v)=>new{components=new[]{n},value=v};
    private static object H(string n,bool v)=>new{tag=n,value=v};
    private static object Step(string name,long ms,string? button,bool connected,bool permit,bool command,bool plcMotor,bool hmiMotor,int et,string screen,string outcome,int scans=1)=>new{
        name,advanceMs=ms,scans,connectionAvailable=connected,inputs=new[]{P("Permit",permit)},click=button==null?null:new{screenPath=button=="Run"?Main:Second,button},
        expectPlc=new[]{P("MotorRun",plcMotor)},expectHmi=new[]{H("Command",command),H("Enable",permit),H("Motor_Run",hmiMotor)},expectScreen=screen,expectOutcome=outcome,expectQuality=connected?"good":"stale",
        expectInstances=new[]{new{instance="DelayDB",q=plcMotor,etMs=et}}};
    private static object Case(string name,string category,bool command,bool permit,bool connected,string initialScreen,object[] steps)=>new{
        name,category,initialScreen,connectionAvailable=connected,resetInstances=true,initialPlcState=new[]{P("HmiCommand",command),P("Permit",permit),P("MotorRun",false)},
        initialHmiValues=new[]{H("Command",command),H("Enable",permit),H("Motor_Run",false)},steps};
    internal static string Suite()=>JsonSerializer.Serialize(new{name="HMI驱动延时反馈",feedbackTags=new[]{"Motor_Run"},scenarios=new[]{
        Case("正常","normal",false,true,true,Main,new[]{
            Step("启动",0,"Run",true,true,true,false,false,0,Second,"ok",3),Step("反馈未到禁用状态按钮",0,"Status",true,true,true,false,false,0,Second,"button_disabled"),
            Step("99毫秒",99,null,true,true,true,false,false,99,Second,"no_event"),Step("100毫秒",1,null,true,true,true,true,true,100,Second,"no_event"),
            Step("反馈使能状态按钮",0,"Status",true,true,true,true,true,100,Second,"ok"),Step("停止",0,"Stop",true,true,false,false,false,0,Main,"ok")}),
        Case("异常","abnormal",false,false,true,Main,new[]{
            Step("许可无效",0,"Run",true,false,false,false,false,0,Main,"button_disabled"),Step("恢复许可启动",0,"Run",true,true,true,false,false,0,Second,"ok"),
            Step("PLC许可中断复位计时",50,null,true,false,true,false,false,0,Second,"no_event"),Step("故障期间仍可停止",0,"Stop",true,false,false,false,false,0,Main,"ok"),
            Step("恢复许可重新启动",0,"Run",true,true,true,false,false,0,Second,"ok"),
            Step("断连仍扫描",100,null,false,true,true,true,false,100,Second,"no_event"),Step("断连不能写停止",0,"Stop",false,true,true,true,false,100,Second,"connection_unavailable")}),
        Case("恢复","recovery",true,true,false,Second,new[]{
            Step("断连开始计时",0,null,false,true,true,false,false,0,Second,"no_event"),Step("断连到时",100,null,false,true,true,true,false,100,Second,"no_event"),
            Step("重连先刷新再判断按钮",0,"Status",true,true,true,true,true,100,Second,"ok"),Step("停止复位",0,"Stop",true,true,false,false,false,0,Main,"ok"),
            Step("重新启动",0,"Run",true,true,true,false,false,0,Second,"ok"),Step("再次到时",100,null,true,true,true,true,true,100,Second,"no_event"),Step("停止",0,"Stop",true,true,false,false,false,0,Main,"ok")})
    }},JsonDefaults.Options);
    private static string Version(MockSession s)=>Json(s.Status()).GetProperty("contentVersion").GetString()!;
    private object Run(MockSession s,string? suite=null)=>s.VerifyCoupledScenarios("PLC_1","HMI_1",Block,Version(s),suite??Suite());
    [Fact] public void ButtonsDriveLadAndFeedbackStalesThenRefreshesBeforeClick()
    {
        using var s=Open();string before=Json(s.Status()).GetRawText(),file=TextListDocument.Hash(File.ReadAllBytes(Project));var result=Json(Run(s));Assert.True(result.GetProperty("passed").GetBoolean());
        Assert.Equal(20,result.GetProperty("executedSteps").GetInt32());Assert.Equal(22,result.GetProperty("executedScans").GetInt32());
        Assert.Equal("stale",result.GetProperty("scenarios")[1].GetProperty("steps")[5].GetProperty("feedbackQuality").GetString());
        var refreshed=result.GetProperty("scenarios")[2].GetProperty("steps")[2].GetProperty("hmiBeforeEvent");Assert.True(refreshed.EnumerateArray().Single(v=>v.GetProperty("tag").GetString()=="Motor_Run").GetProperty("value").GetBoolean());
        Assert.Equal(result.GetRawText(),Json(Run(s)).GetRawText());Assert.Equal(before,Json(s.Status()).GetRawText());Assert.Equal(file,TextListDocument.Hash(File.ReadAllBytes(Project)));
    }
    [Fact] public void CoupledEvidenceIsReplayedWhenReceivingTheVersionedPackage()
    {
        using var s=Open();Run(s);s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var package=Json(s.ExportHandover(Project));
        var verified=Json(s.VerifyHandover(package.GetProperty("archivePath").GetString()!,package.GetProperty("sha256").GetString()!,true));Assert.True(verified.GetProperty("coupledScenarioReplayVerified").GetBoolean());
    }
    [Fact] public void WrongFeedbackStopsAndBlocksPassingEvidence()
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;spec["scenarios"]![0]!["steps"]![0]!["expectHmi"]![2]!["value"]=true;
        var result=Json(Run(s,spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal(1,result.GetProperty("executedSteps").GetInt32());Assert.Equal("not_run",result.GetProperty("scenarios")[1].GetProperty("status").GetString());
        s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
    [Theory][InlineData("injectOutput")][InlineData("injectCommand")][InlineData("missingInitial")][InlineData("missingCache")][InlineData("missingFeedback")][InlineData("fakeObservation")][InlineData("negativeTime")][InlineData("missingQuality")]
    [InlineData("reset")][InlineData("initialMismatch")][InlineData("scanBudget")][InlineData("timeBudget")][InlineData("missingPlc")][InlineData("missingInstances")]
    public void InvalidCouplingSpecsNeverRun(string problem)
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;var scenario=spec["scenarios"]![0]!;var step=scenario["steps"]![0]!;
        if(problem=="injectOutput")step["inputs"]![0]!["components"]![0]="MotorRun";if(problem=="injectCommand")step["inputs"]![0]!["components"]![0]="HmiCommand";
        if(problem=="missingInitial")scenario["initialPlcState"]=new JsonArray();if(problem=="missingCache")scenario["initialHmiValues"]=new JsonArray();
        if(problem=="missingFeedback")spec["feedbackTags"]=new JsonArray();if(problem=="fakeObservation")step["observations"]=JsonNode.Parse("[{\"tag\":\"Motor_Run\",\"value\":true}]");
        if(problem=="negativeTime")step["advanceMs"]=-1;if(problem=="missingQuality")step.AsObject().Remove("expectQuality");
        if(problem=="reset")scenario["resetInstances"]=false;if(problem=="initialMismatch")scenario["initialHmiValues"]![2]!["value"]=true;
        if(problem=="scanBudget")step["scans"]=101;if(problem=="timeBudget")step["advanceMs"]=86400001;
        if(problem=="missingPlc")step["expectPlc"]=new JsonArray();if(problem=="missingInstances")step["expectInstances"]=new JsonArray();
        Assert.ThrowsAny<Exception>(()=>Run(s,spec.ToJsonString()));
    }
    [Theory][InlineData("outputWrite")][InlineData("int")][InlineData("inputFeedback")]
    public void CouplingRejectsMultipleWritersUnsupportedTypesAndNonOutputFeedback(string problem)
    {
        using var s=Open();var p=JsonNode.Parse(ProgramJson())!;
        if(problem=="outputWrite"){p["writableTags"]![0]="Motor_Run";p["events"]![0]!["actions"]![0]!["tag"]="Motor_Run";p["events"]![1]!["actions"]![0]!["tag"]="Motor_Run";}
        if(problem=="int"){p["writableTags"]!.AsArray().Add("Count");p["events"]![0]!["actions"]!.AsArray().Insert(0,JsonNode.Parse("{\"kind\":\"writeTag\",\"tag\":\"Count\",\"value\":1}"));}
        var plan=Json(s.PreviewHmiInteractions("HMI_1",Version(s),p.ToJsonString(),true));s.ApplyHmiInteractions(plan.GetProperty("planId").GetString()!,plan.GetProperty("candidateSha256").GetString()!);
        var suite=JsonNode.Parse(Suite())!;if(problem=="inputFeedback")suite["feedbackTags"]![0]="Enable";
        Assert.Throws<NotSupportedException>(()=>Run(s,suite.ToJsonString()));
    }
    [Fact] public void UnknownLadNeverFallsBackToAFalsePassingBooleanModel()
    {using var s=Open(Lad().Replace("Name='TON'","Name='TONR'"));Assert.Throws<NotSupportedException>(()=>Run(s));}
    [Fact] public void WrongQualityFailsEvenWhenTheCachedValueMatches()
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;spec["scenarios"]![1]!["steps"]![5]!["expectQuality"]="good";
        var result=Json(Run(s,spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal("quality_mismatch",result.GetProperty("scenarios")[1].GetProperty("steps")[5].GetProperty("failure").GetString());
    }
    [Theory][InlineData("plc")][InlineData("hmi")]
    public void ExistingForbiddenChecksStillStopTheCoupledReplay(string target)
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;
        if(target=="plc")spec["forbidPlc"]=JsonNode.Parse("[[{\"components\":[\"MotorRun\"],\"value\":true}]]");else spec["forbidHmi"]=JsonNode.Parse("[[{\"tag\":\"Motor_Run\",\"value\":true}]]");
        spec["scenarios"]![0]!["steps"]![3]!["scans"]=5;var result=Json(Run(s,spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal(4,result.GetProperty("executedSteps").GetInt32());
        if(target=="plc")Assert.Equal(1,result.GetProperty("scenarios")[0].GetProperty("steps")[3].GetProperty("scans").GetInt32());
    }
    [Fact] public void UntimedBooleanBlockFeedsBackWithinTheSameClickStep()
    {
        var doc=XDocument.Parse(Lad());XNamespace ns="http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
        doc.Descendants(ns+"Part").Single(e=>(string?)e.Attribute("UId")=="40").Remove();doc.Descendants(ns+"Access").Single(e=>(string?)e.Attribute("UId")=="42").Remove();
        doc.Descendants(ns+"Wire").Where(e=>new[]{"43","44"}.Contains((string?)e.Attribute("UId"))).Remove();doc.Descendants(ns+"NameCon").Single(e=>(string?)e.Attribute("UId")=="40").SetAttributeValue("UId","24");
        using var s=Open(doc.ToString());var spec=JsonNode.Parse(Suite())!;var first=spec["scenarios"]![0]!;var start=first["steps"]![0]!.DeepClone();var stop=first["steps"]![5]!.DeepClone();
        start["scans"]=1;start["expectPlc"]![0]!["value"]=true;start["expectHmi"]![2]!["value"]=true;start["expectInstances"]=new JsonArray();stop["expectInstances"]=new JsonArray();
        var cases=new JsonArray();foreach(string category in new[]{"normal","abnormal","recovery"}){var c=first.DeepClone();c["name"]=category;c["category"]=category;c["steps"]=new JsonArray(start.DeepClone(),stop.DeepClone());cases.Add(c);}spec["scenarios"]=cases;
        var result=Json(Run(s,spec.ToJsonString()));Assert.True(result.GetProperty("passed").GetBoolean());Assert.Equal(6,result.GetProperty("executedScans").GetInt32());
    }
    [Theory][InlineData("plc")][InlineData("hmi")][InlineData("quality")][InlineData("engine")]
    public void RehashedCoupledEvidenceIsStillComparedWithActualReplay(string part)
    {
        using var s=Open();Run(s);s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var p=Json(s.ExportHandover(Project));
        using var helper=new HandoverTests();string forged=helper.Rewrite(p.GetProperty("archivePath").GetString()!,files=>{
            var records=JsonNode.Parse(files["validation.json"])!.AsArray();var result=records.Single(r=>r!["kind"]!.GetValue<string>()=="coupledScenario")!["result"]!;var step=result["scenarios"]![0]!["steps"]![0]!;
            if(part=="plc")step["plcChecks"]![0]!["actual"]=true;if(part=="hmi")step["hmiChecks"]![2]!["actual"]=true;if(part=="quality")step["feedbackQuality"]="stale";if(part=="engine")result["engineVersion"]="forged";
            files["validation.json"]=Encoding.UTF8.GetBytes(records.ToJsonString(JsonDefaults.Options));
        });Assert.Throws<InvalidDataException>(()=>s.VerifyHandover(forged,TextListDocument.Hash(File.ReadAllBytes(forged)),false));
    }
    [Fact] public void IndependentAndCoupledRecordsCanAllCoexistInOneVersion()
    {
        using var s=Open();Run(s);string version=Version(s);
        var categories=new[]{"normal","abnormal","recovery"};
        string plc=JsonSerializer.Serialize(new{name="独立PLC",virtualTime=true,scenarios=categories.Select(c=>new{name=c,category=c,resetInstances=true,
            initialState=new[]{P("HmiCommand",true),P("Permit",true),P("MotorRun",false)},steps=new[]{
                new{name="开始",advanceMs=0,expect=new[]{P("MotorRun",false)},expectInstances=new[]{new{instance="DelayDB",q=false,etMs=0}}},
                new{name="到时",advanceMs=100,expect=new[]{P("MotorRun",true)},expectInstances=new[]{new{instance="DelayDB",q=true,etMs=100}}}}}).ToArray()},JsonDefaults.Options);
        s.VerifyScenarios("PLC_1",Block,version,plc);
        string hmi=JsonSerializer.Serialize(new{name="独立HMI",scenarios=categories.Select(c=>new{name=c,category=c,initialScreen=Main,connectionAvailable=true,
            initialValues=new[]{H("Command",false),H("Enable",true),H("Motor_Run",false)},steps=new[]{new{name="仅点击",screenPath=Main,button="Run",expectScreen=Second,expectOutcome="ok",
                expectValues=new[]{H("Command",true),H("Enable",true),H("Motor_Run",false)}}}}).ToArray()},JsonDefaults.Options);
        s.VerifyHmiScenarios("HMI_1",version,hmi);s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var p=Json(s.ExportHandover(Project));Assert.Equal(6,p.GetProperty("evidenceCount").GetInt32());
        var verified=Json(s.VerifyHandover(p.GetProperty("archivePath").GetString()!,p.GetProperty("sha256").GetString()!,true));Assert.True(verified.GetProperty("scenarioReplayVerified").GetBoolean());Assert.True(verified.GetProperty("hmiScenarioReplayVerified").GetBoolean());Assert.True(verified.GetProperty("coupledScenarioReplayVerified").GetBoolean());
    }
}
