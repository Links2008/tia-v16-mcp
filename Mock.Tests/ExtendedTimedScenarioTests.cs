using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class ExtendedTimedScenarioTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"timed2-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(root,"project.mock-tia.json");
    private const string Block="p:BlockGroup/p:Blocks/n:Main_LAD";
    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,JsonDefaults.Options);
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    private static string[] Pins(string kind)=>kind=="CTUD"?new[]{"cu","cd","r","ld"}:kind=="CTD"?new[]{"cd","ld"}:new[]{"in"};
    private static readonly string[] Names={"StartButton","StopButton","ResetButton","LoadButton"};
    internal static string Xml(string kind)
    {
        var doc=XDocument.Parse(MockSamples.Lad);var ns=XNamespace.Get("http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4");var net=doc.Descendants(ns+"FlgNet").Single();
        var parts=new XElement(ns+"Parts");var wires=new XElement(ns+"Wires");net.ReplaceNodes(parts,wires);int next=1;string Id()=>(next++).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var part=new XElement(ns+"Part",new XAttribute("Name",kind),new XAttribute("Version","1.0"),new XAttribute("UId",Id()));parts.Add(part);string uid=(string)part.Attribute("UId")!;
        if(kind.StartsWith("C",StringComparison.Ordinal))part.Add(new XElement(ns+"TemplateValue",new XAttribute("Name","value_type"),new XAttribute("Type","Type"),"Int"));
        part.Add(new XElement(ns+"Instance",new XAttribute("Scope","GlobalVariable"),new XAttribute("UId",Id()),new XElement(ns+"Component",new XAttribute("Name","StateDB"))));
        XElement Pin(string id,string name)=>new XElement(ns+"NameCon",new XAttribute("UId",id),new XAttribute("Name",name));
        void Wire(XElement a,XElement b)=>wires.Add(new XElement(ns+"Wire",new XAttribute("UId",Id()),a,b));
        string Symbol(string name){string id=Id();parts.Add(new XElement(ns+"Access",new XAttribute("Scope","GlobalVariable"),new XAttribute("UId",id),new XElement(ns+"Symbol",new XElement(ns+"Component",new XAttribute("Name",name)))));return id;}
        var pins=Pins(kind);for(int i=0;i<pins.Length;i++)Wire(new XElement(ns+"IdentCon",new XAttribute("UId",Symbol(Names[i]))),Pin(uid,pins[i]));
        string preset=Id();bool timer=!kind.StartsWith("C",StringComparison.Ordinal);
        parts.Add(new XElement(ns+"Access",new XAttribute("Scope","LiteralConstant"),new XAttribute("UId",preset),new XElement(ns+"Constant",new XElement(ns+"ConstantType",timer?"Time":"Int"),new XElement(ns+"ConstantValue",timer?"T#100ms":"2"))));
        Wire(new XElement(ns+"IdentCon",new XAttribute("UId",preset)),Pin(uid,timer?"pt":"pv"));
        string[] outputs=kind=="CTUD"?new[]{"qu","qd"}:new[]{"q"};
        for(int i=0;i<outputs.Length;i++){string coil=Id();parts.Add(new XElement(ns+"Part",new XAttribute("Name","Coil"),new XAttribute("UId",coil)));Wire(Pin(uid,outputs[i]),Pin(coil,"in"));Wire(new XElement(ns+"IdentCon",new XAttribute("UId",Symbol(i==0?"MotorRun":"CountDone"))),Pin(coil,"operand"));}
        return doc.ToString();
    }
    private MockSession Open(string kind)
    {
        var model=MockSamples.CreateProject();model.Resources.Single(r=>r.Path==Block).Content=Xml(kind);
        var tags=model.Resources.Single(r=>r.Path==MockSamples.PlcTags+"/n:DefaultTags");var doc=XDocument.Parse(tags.Content);var list=doc.Descendants("SW.Tags.PlcTagTable").Single().Element("ObjectList")!;
        foreach(var row in new[]{new{name="ResetButton",address="%I0.2"},new{name="LoadButton",address="%I0.3"},new{name="CountDone",address="%Q0.1"}})
            list.Add(new XElement("SW.Tags.PlcTag",new XAttribute("ID",(list.Elements().Count()+1).ToString("X")),new XAttribute("CompositionName","Tags"),new XElement("AttributeList",new XElement("Name",row.name),new XElement("DataType","Bool"),new XElement("LogicalAddress",row.address))));
        tags.Content=doc.ToString();Directory.CreateDirectory(root);File.WriteAllText(Project,JsonSerializer.Serialize(model,JsonDefaults.Options),new UTF8Encoding(false));
        var s=new MockSession(root);s.Attach(-16,Project);return s;
    }
    private static object Value(string name,bool value)=>new{components=new[]{name},value};
    internal static string Suite(string kind)
    {
        object Step(string name,long ms,bool a,bool b,bool c,bool d,bool q,int value,bool qd=false)
        {
            var bits=new[]{a,b,c,d};object expected=kind=="CTUD"?new{instance="StateDB",qu=q,qd,cv=value}:kind=="CTD"?(object)new{instance="StateDB",q,cv=value}:new{instance="StateDB",q,etMs=value};
            return new{name,advanceMs=ms,inputs=Pins(kind).Select((_,i)=>Value(Names[i],bits[i])).ToArray(),expect=kind=="CTUD"?new[]{Value("MotorRun",q),Value("CountDone",qd)}:new[]{Value("MotorRun",q)},expectInstances=new[]{expected}};
        }
        object T(string n,long ms,bool input,bool q,int et)=>Step(n,ms,input,false,false,false,q,et);
        object D(string n,bool input,bool load,int cv)=>Step(n,0,input,load,false,false,cv<=0,cv);
        object U(string n,bool up,bool down,bool reset,bool load,int cv)=>Step(n,0,up,down,reset,load,cv>=2,cv,cv<=0);
        object[][] steps=kind=="TOF"?new[]{
            new[]{T("初始",0,false,false,0),T("接通",0,true,true,0),T("断开",10,false,true,0),T("到时前",99,false,true,99),T("到时",1,false,false,100)},
            new[]{T("接通",0,true,true,0),T("断开",0,false,true,0),T("恢复取消延时",50,true,true,0),T("再次断开",0,false,true,0),T("重新到时",100,false,false,100)},
            new[]{T("接通",0,true,true,0),T("断开",0,false,true,0),T("到时",100,false,false,100),T("重新接通",0,true,true,0)}}
            :kind=="TP"?new[]{
            new[]{T("触发",0,true,true,0),T("短按松开",50,false,true,50),T("到时前",49,false,true,99),T("到时清零",1,false,false,0)},
            new[]{T("触发",0,true,true,0),T("松开",20,false,true,20),T("期间再按不续期",20,true,true,40),T("原期限结束",60,true,false,100),T("持续高不重启",100,true,false,100)},
            new[]{T("触发",0,true,true,0),T("到时且低",100,false,false,0),T("重新触发",0,true,true,0),T("再次到时",100,true,false,100)}}
            :kind=="CTD"?new[]{
            new[]{D("装载",true,true,2),D("解除装载保持高",true,false,2),D("低",false,false,2),D("第一沿",true,false,1),D("低",false,false,1),D("第二沿",true,false,0),D("低",false,false,0),D("可减为负",true,false,-1)},
            new[]{D("初始零",false,false,0),D("同时装载优先",true,true,2),D("持续高",true,false,2),D("低",false,false,2),D("新沿",true,false,1),D("重新装载",true,true,2)},
            new[]{D("装载",false,true,2),D("解除装载",false,false,2),D("下降计数",true,false,1),D("恢复装载",false,true,2),D("新沿",true,false,1)}}
            :new[]{
            new[]{U("复位",false,false,true,false,0),U("加一",true,false,false,false,1),U("低",false,false,false,false,1),U("加二",true,false,false,false,2),U("减一",false,true,false,false,1),U("低",false,false,false,false,1),U("减二",false,true,false,false,0)},
            new[]{U("同时沿抵消",true,true,false,false,0),U("低",false,false,false,false,0),U("装载优先",true,true,false,true,2),U("复位优先于装载",true,true,true,true,0),U("解除但仍高",true,true,false,false,0),U("低",false,false,false,false,0),U("再次同时沿",true,true,false,false,0)},
            new[]{U("复位",false,false,true,false,0),U("装载",false,false,false,true,2),U("解除",false,false,false,false,2),U("减一",false,true,false,false,1),U("加一",true,false,false,false,2),U("低",false,false,false,false,2),U("两沿不改变",true,true,false,false,2)}};
        return JsonSerializer.Serialize(new{name=kind+"验收",virtualTime=true,scenarios=new[]{"normal","abnormal","recovery"}.Select((category,i)=>new{name=category,category,resetInstances=true,
            initialState=kind=="CTUD"?new[]{Value("MotorRun",false),Value("CountDone",false)}:new[]{Value("MotorRun",false)},steps=steps[i]}).ToArray()},JsonDefaults.Options);
    }
    [Theory][InlineData("TOF")][InlineData("TP")][InlineData("CTD")][InlineData("CTUD")]
    public void ActualTemplateReplayAndHandoverCoverAllThreeCategories(string kind)
    {
        using var s=Open(kind);string version=Json(s.Status()).GetProperty("contentVersion").GetString()!;
        var result=Json(s.VerifyScenarios("PLC_1",Block,version,Suite(kind)));Assert.True(result.GetProperty("passed").GetBoolean());Assert.Equal("virtual-time-lad-replay-v2",result.GetProperty("format").GetString());
        Assert.Equal(result.GetRawText(),Json(s.VerifyScenarios("PLC_1",Block,version,Suite(kind))).GetRawText());
        s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);var package=Json(s.ExportHandover(Project));
        Assert.True(Json(s.VerifyHandover(package.GetProperty("archivePath").GetString()!,package.GetProperty("sha256").GetString()!,true)).GetProperty("scenarioReplayVerified").GetBoolean());
    }
    [Theory][InlineData("missingQu")][InlineData("missingQd")][InlineData("fakeQ")][InlineData("wrongCv")]
    public void CtudRequiresBothStatusesAndIndependentCount(string problem)
    {
        using var s=Open("CTUD");var spec=JsonNode.Parse(Suite("CTUD"))!;var expected=spec["scenarios"]![0]!["steps"]![0]!["expectInstances"]![0]!;
        if(problem=="missingQu")expected.AsObject().Remove("qu");if(problem=="missingQd")expected.AsObject().Remove("qd");if(problem=="fakeQ")expected["q"]=false;
        string version=Json(s.Status()).GetProperty("contentVersion").GetString()!;
        if(problem=="wrongCv"){expected["cv"]=1;var result=Json(s.VerifyScenarios("PLC_1",Block,version,spec.ToJsonString()));Assert.False(result.GetProperty("passed").GetBoolean());Assert.Equal("not_run",result.GetProperty("scenarios")[1].GetProperty("status").GetString());}
        else Assert.Throws<ArgumentException>(()=>s.VerifyScenarios("PLC_1",Block,version,spec.ToJsonString()));
    }
}
