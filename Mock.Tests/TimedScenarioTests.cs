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

public sealed class TimedScenarioTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"timed-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(root,"project.mock-tia.json");
    private const string Block="p:BlockGroup/p:Blocks/n:Main_LAD";
    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,JsonDefaults.Options);
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    internal static string Xml()
    {
        string timer=MockSamples.Lad.Replace("<Part Name='Coil' UId='24'/>","<Part Name='Coil' UId='24'/><Part Name='TON' Version='1.0' UId='40'><Instance Scope='GlobalVariable' UId='41'><Component Name='DelayDB'/></Instance></Part><Access Scope='LiteralConstant' UId='42'><Constant><ConstantType>Time</ConstantType><ConstantValue>T#100ms</ConstantValue></Constant></Access>")
            .Replace("<NameCon UId='24' Name='in'/></Wire>","<NameCon UId='40' Name='in'/></Wire><Wire UId='43'><IdentCon UId='42'/><NameCon UId='40' Name='pt'/></Wire><Wire UId='44'><NameCon UId='40' Name='q'/><NameCon UId='24' Name='in'/></Wire>");
        var doc=XDocument.Parse(timer);var ns=XNamespace.Get("http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4");
        var unit=new XElement(doc.Descendants("SW.Blocks.CompileUnit").Single());unit.SetAttributeValue("ID","D");unit.Element("ObjectList")!.Remove();
        unit.Descendants(ns+"FlgNet").Single().ReplaceWith(XElement.Parse("<FlgNet xmlns='"+ns+"'><Parts>"+
            "<Access Scope='GlobalVariable' UId='1'><Symbol><Component Name='MotorRun'/></Symbol></Access><Access Scope='GlobalVariable' UId='2'><Symbol><Component Name='StopButton'/></Symbol></Access><Access Scope='GlobalVariable' UId='3'><Symbol><Component Name='CountDone'/></Symbol></Access>"+
            "<Access Scope='LiteralConstant' UId='4'><Constant><ConstantType>Int</ConstantType><ConstantValue>2</ConstantValue></Constant></Access>"+
            "<Part Name='CTU' Version='1.0' UId='5'><TemplateValue Name='value_type' Type='Type'>Int</TemplateValue><Instance Scope='GlobalVariable' UId='6'><Component Name='CountDB'/></Instance></Part><Part Name='Coil' UId='7'/></Parts><Wires>"+
            "<Wire UId='8'><IdentCon UId='1'/><NameCon UId='5' Name='cu'/></Wire><Wire UId='9'><IdentCon UId='2'/><NameCon UId='5' Name='r'/></Wire><Wire UId='10'><IdentCon UId='4'/><NameCon UId='5' Name='pv'/></Wire><Wire UId='11'><NameCon UId='5' Name='q'/><NameCon UId='7' Name='in'/></Wire><Wire UId='12'><IdentCon UId='3'/><NameCon UId='7' Name='operand'/></Wire></Wires></FlgNet>"));
        doc.Descendants("SW.Blocks.FC").Single().Element("ObjectList")!.Add(unit);return doc.ToString();
    }
    private MockSession Open(string? xml=null)
    {
        Directory.CreateDirectory(root);var model=MockSamples.CreateProject();model.Resources.Single(r=>r.Path==Block).Content=xml??Xml();
        var tags=model.Resources.Single(r=>r.Path==MockSamples.PlcTags+"/n:DefaultTags");
        tags.Content=tags.Content.Replace("</ObjectList></SW.Tags.PlcTagTable>","<SW.Tags.PlcTag ID='5' CompositionName='Tags'><AttributeList><Name>CountDone</Name><DataType>Bool</DataType><LogicalAddress>%Q0.1</LogicalAddress></AttributeList></SW.Tags.PlcTag></ObjectList></SW.Tags.PlcTagTable>");
        File.WriteAllText(Project,JsonSerializer.Serialize(model,JsonDefaults.Options),new UTF8Encoding(false));var s=new MockSession(root);s.Attach(-16,Project);return s;
    }
    private static object Value(string name,bool value)=>new{components=new[]{name},value};
    private static object Step(string name,long advance,bool start,bool reset,long et,int count,int scans=1)=>new{name,advanceMs=advance,scans,
        inputs=new[]{Value("StartButton",start),Value("StopButton",reset)},expect=new[]{Value("MotorRun",et==100),Value("CountDone",count>=2)},
        expectInstances=new object[]{new{instance="DelayDB",q=et==100,etMs=et},new{instance="CountDB",q=count>=2,cv=count}}};
    private static object Scenario(string name,string category,object[] steps)=>new{name,category,resetInstances=true,
        initialState=new[]{Value("MotorRun",false),Value("CountDone",false)},steps};
    internal static string Suite()=>JsonSerializer.Serialize(new{name="延时完成与次数验收",virtualTime=true,scenarios=new[]{
        Scenario("正常","normal",new[]{Step("启动",0,true,false,0,0),Step("到时前",99,true,false,99,0),Step("恰好到时",1,true,false,100,1),Step("高电平保持",50,true,false,100,1,3),Step("撤销",0,false,false,0,1),Step("再次启动",0,true,false,0,1),Step("第二次完成",100,true,false,100,2)}),
        Scenario("异常","abnormal",new[]{Step("启动",0,true,false,0,0),Step("提前中断",80,false,false,0,0),Step("中断等待",500,false,false,0,0),Step("重开",0,true,false,0,0),Step("到时但同时复位",100,true,true,100,0),Step("解除复位仍高",1000,true,false,100,0),Step("撤销",0,false,false,0,0),Step("重启",0,true,false,0,0),Step("重新计数",100,true,false,100,1)}),
        Scenario("恢复","recovery",new[]{Step("启动",0,true,false,0,0),Step("完成",100,true,false,100,1),Step("停机复位",0,false,true,0,0),Step("解除复位重新开始",0,true,false,0,0),Step("恢复完成",100,true,false,100,1)})
    }},JsonDefaults.Options);
    private static string Version(MockSession s)=>Json(s.Status()).GetProperty("contentVersion").GetString()!;
    private object Run(MockSession s,string? spec=null)=>s.VerifyScenarios("PLC_1",Block,Version(s),spec??Suite());
    [Fact] public void VirtualTimeReplaysNormalAbnormalRecoveryWithoutChangingProject()
    {
        using var s=Open();string before=TextListDocument.Hash(File.ReadAllBytes(Project)),status=Json(s.Status()).GetRawText();
        var result=Json(Run(s));Assert.True(result.GetProperty("passed").GetBoolean());Assert.Equal("virtual-time-lad-replay-v1",result.GetProperty("format").GetString());
        Assert.Equal(23,result.GetProperty("executedScans").GetInt32());Assert.Equal(status,Json(s.Status()).GetRawText());Assert.Equal(before,TextListDocument.Hash(File.ReadAllBytes(Project)));
        Assert.Equal(Json(Run(s)).GetRawText(),result.GetRawText());
    }
    [Fact] public void TimedEvidenceIsReplayedAndTamperedObservationIsRejected()
    {
        using var s=Open();Assert.True(Json(Run(s)).GetProperty("passed").GetBoolean());s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);
        var package=Json(s.ExportHandover(Project));string path=package.GetProperty("archivePath").GetString()!;
        Assert.True(Json(s.VerifyHandover(path,package.GetProperty("sha256").GetString()!,true)).GetProperty("scenarioReplayVerified").GetBoolean());
        using var helper=new HandoverTests();string forged=helper.Rewrite(path,files=>{
            var records=JsonNode.Parse(files["validation.json"])!.AsArray();var record=records.Single(r=>r!["kind"]!.GetValue<string>()=="scenario")!;
            record["result"]!["scenarios"]![0]!["steps"]![0]!["instanceChecks"]![0]!["actualEtMs"]=1;files["validation.json"]=Encoding.UTF8.GetBytes(records.ToJsonString(JsonDefaults.Options));});
        Assert.Throws<InvalidDataException>(()=>s.VerifyHandover(forged,TextListDocument.Hash(File.ReadAllBytes(forged)),false));
    }
    [Fact] public void WrongInstanceExpectationStopsAndCannotBeHandedOver()
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;spec["scenarios"]![0]!["steps"]![0]!["expectInstances"]![0]!["etMs"]=1;
        var result=Json(Run(s,spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal(1,result.GetProperty("executedScans").GetInt32());
        Assert.Equal("not_run",result.GetProperty("scenarios")[1].GetProperty("status").GetString());s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
    [Fact] public void ScansDoNotAdvanceTimeAndForbiddenOutputStillStops()
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;spec["scenarios"]![0]!["steps"]![0]!["scans"]=100;
        Assert.True(Json(Run(s,spec.ToJsonString())).GetProperty("passed").GetBoolean());
        spec["forbid"]=JsonNode.Parse("[[{\"components\":[\"MotorRun\"],\"value\":true}]]");
        var result=Json(Run(s,spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());
        Assert.Equal("forbidden_combination",result.GetProperty("scenarios")[0].GetProperty("steps")[2].GetProperty("failure").GetString());
    }
    [Fact] public void InputFeedbackThroughOwnQIsRejected()
    {
        var doc=XDocument.Parse(Xml());var ns=XNamespace.Get("http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4");
        var wires=doc.Descendants(ns+"Wires").First();var rail=wires.Elements().Single(w=>(string?)w.Attribute("UId")=="25");
        var contact=rail.Element(ns+"NameCon")!;contact.Remove();rail.Remove();wires.Elements().Single(w=>(string?)w.Attribute("UId")=="44").Add(contact);
        using var s=Open(doc.ToString());Assert.Throws<NotSupportedException>(()=>Run(s));
    }
    [Fact] public void CtuRequiresExplicitIntTypeAndInstanceIdentifiersCannotBeReused()
    {
        Assert.Throws<NotSupportedException>(()=>MockTimedGraph.Build(Xml().Replace("<TemplateValue Name=\"value_type\" Type=\"Type\">Int</TemplateValue>","")));
        Assert.Throws<NotSupportedException>(()=>MockTimedGraph.Build(Xml().Replace("CountDB","delaydb")));
    }
    [Theory][InlineData("negative")][InlineData("overflow")][InlineData("missingTime")][InlineData("missingReset")][InlineData("missingInstance")][InlineData("duplicateInstance")][InlineData("wrongType")][InlineData("unknown")][InlineData("notVirtual")]
    public void InvalidSpecsAreRejectedBeforeExecution(string problem)
    {
        using var s=Open();var spec=JsonNode.Parse(Suite())!;var scenario=spec["scenarios"]![0]!;var step=scenario["steps"]![0]!;
        if(problem=="negative")step["advanceMs"]=-1;if(problem=="overflow")step["advanceMs"]=long.MaxValue;if(problem=="missingTime")step.AsObject().Remove("advanceMs");
        if(problem=="missingReset")scenario.AsObject().Remove("resetInstances");if(problem=="missingInstance")step["expectInstances"]=new JsonArray();
        if(problem=="duplicateInstance")step["expectInstances"]![1]!["instance"]="DelayDB";if(problem=="wrongType")step["expectInstances"]![0]!["cv"]=0;
        if(problem=="unknown")step["expectInstances"]![0]!["extra"]=true;if(problem=="notVirtual")spec.AsObject().Remove("virtualTime");
        Assert.ThrowsAny<Exception>(()=>Run(s,spec.ToJsonString()));
    }
    [Theory][InlineData("TONR")][InlineData("PT")][InlineData("zero")][InlineData("overflow")][InlineData("dynamic")][InlineData("duplicate")][InlineData("wide")][InlineData("port")][InlineData("modifier")]
    public void UnsupportedTemplateCannotProducePassingRecord(string problem)
    {
        string xml=Xml();if(problem=="TONR")xml=xml.Replace("Name=\"TON\"","Name=\"TONR\"");if(problem=="PT")xml=xml.Replace("Name=\"pt\"","Name=\"PT\"");
        if(problem=="zero")xml=xml.Replace("T#100ms","T#0ms");if(problem=="overflow")xml=xml.Replace("T#100ms","T#2147483648ms");
        if(problem=="dynamic")xml=xml.Replace("T#100ms","PresetTag");if(problem=="duplicate")xml=xml.Replace("CountDB","DelayDB");
        if(problem=="wide")xml=xml.Replace(">Int</TemplateValue>",">DInt</TemplateValue>");if(problem=="port")xml=xml.Replace("Name=\"cu\"","Name=\"en\"");
        if(problem=="modifier")xml=xml.Replace("<Instance Scope=\"GlobalVariable\" UId=\"41\">","<Negated Name=\"in\"/><Instance Scope=\"GlobalVariable\" UId=\"41\">");
        using var s=Open(xml);Assert.ThrowsAny<Exception>(()=>Run(s));
    }
}
