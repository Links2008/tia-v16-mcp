using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed class MockTimedPart
    {
        internal string NetworkId="",Uid="",Instance="",Kind="";
        internal int Preset;
        internal LadV16Network Network=null!;
        internal readonly Dictionary<string,string> OutputUids=new Dictionary<string,string>();
        internal readonly Dictionary<string,XElement> Outputs=new Dictionary<string,XElement>();
        internal readonly Dictionary<string,XElement> Inputs=new Dictionary<string,XElement>();
        internal readonly Dictionary<string,XElement> Accesses=new Dictionary<string,XElement>();
        internal MockTimedState State=null!;
        internal bool IsTimer=>MockTimedState.IsTimer(Kind);
        internal string[] InputPins=>IsTimer?new[]{"in"}:Kind=="CTU"?new[]{"cu","r"}:Kind=="CTD"?new[]{"cd","ld"}:new[]{"cu","cd","r","ld"};
        private void Refresh(){foreach(var output in Outputs)output.Value.Value=(output.Key=="qd"?State.Qd:State.Q)?"true":"false";}
        internal void Reset(){State=new MockTimedState(Kind,Preset);Refresh();}
        internal bool Input(string pin,Dictionary<string,bool> values)
        {
            var wire=Inputs[pin];var ident=wire.Element(LadV16Document.Flg+"IdentCon");
            if(ident!=null)
            {
                var access=Accesses[LadV16Network.Uid(ident)];var symbol=LadV16Network.Symbol(access);
                if(symbol!=null)return values[symbol.Key(Network.BlockId)];
                return LadV16Network.BooleanLiteral(access)??throw new NotSupportedException("定时计数的输入必须为 BOOL。");
            }
            var evaluator=new LadV16Evaluator(values);var condition=evaluator.Input(Network,Uid,"timed-"+pin);
            if(evaluator.Issues.Count!=0||!condition.Value.HasValue||OutputUids.Values.Any(uid=>evaluator.Nodes.ContainsKey(Network.Id+":out:"+uid)))
                throw new NotSupportedException("定时计数的输入不能依赖本实例输出或未知能流。");
            return condition.Value.Value;
        }
        internal void Scan(long now,Dictionary<string,bool> values)
        {
            State.Step(now,Input(IsTimer?"in":Kind=="CTD"?"cd":"cu",values),
                (Kind=="CTU"||Kind=="CTUD")&&Input("r",values),(Kind=="CTD"||Kind=="CTUD")&&Input("ld",values),Kind=="CTUD"&&Input("cd",values));
            Refresh();
        }
    }
    internal sealed class MockTimedGraph
    {
        internal LadV16Graph Graph=null!;
        internal readonly List<MockTimedPart> Parts=new List<MockTimedPart>();
        internal bool Extended=>Parts.Any(p=>p.Kind!="TON"&&p.Kind!="CTU");
        internal static MockTimedGraph Build(string xml)
        {
            _=new LadV16Document(xml);var doc=TransferFiles.Xml(xml);var ns=LadV16Document.Flg;var result=new MockTimedGraph();
            foreach(var net in doc.Descendants(ns+"FlgNet"))
            {
                var parts=net.Element(ns+"Parts")!;var wires=net.Element(ns+"Wires")!;
                var timed=parts.Elements(ns+"Part").Where(p=>new[]{"TON","TOF","TP","CTU","CTD","CTUD"}.Contains((string?)p.Attribute("Name"))).ToArray();
                if(timed.Length>1)throw new NotSupportedException("每网络最多一个定时或计数实例，避免隐含调用顺序。");
                foreach(var part in timed)
                {
                    string uid=LadV16Network.Uid(part),kind=(string)part.Attribute("Name")!;
                    bool timer=MockTimedState.IsTimer(kind);
                    var instance=part.Element(ns+"Instance");
                    if(part.Attributes().Any(a=>!new[]{"UId","Name","Version"}.Contains(a.Name.ToString()))||(string?)part.Attribute("Version")!="1.0"
                        ||part.Elements().Any(e=>e.Name!=ns+"Instance"&&e.Name!=ns+"TemplateValue")||part.Elements(ns+"Instance").Count()!=1
                        ||instance==null||(string?)instance.Attribute("Scope")!="GlobalVariable"||instance.Attributes().Any(a=>a.Name!="UId"&&a.Name!="Scope")
                        ||instance.Elements().Count()!=1||instance.Element(ns+"Component")==null||instance.Element(ns+"Component")!.HasElements
                        ||instance.Element(ns+"Component")!.Attributes().Any(a=>a.Name!="Name"))throw new NotSupportedException("仅接受明确的全局单组件 Instance 与 Version=1.0，无未知修饰。");
                    string name=(string?)instance.Element(ns+"Component")!.Attribute("Name")??"";LadV16Document.Name(name);
                    var templates=part.Elements(ns+"TemplateValue").ToArray();
                    if(templates.Length>1||(!timer&&templates.Length!=1)||templates.Any(t=>(string?)t.Attribute("Name")!=(timer?"time_type":"value_type")
                        ||(string?)t.Attribute("Type")!="Type"||t.Value!=(timer?"Time":"Int")||t.HasElements||t.Attributes().Any(a=>a.Name!="Name"&&a.Name!="Type")))
                        throw new NotSupportedException("仅支持 TIME 定时与 INT 计数类型。");
                    var item=new MockTimedPart{NetworkId=(string)net.Ancestors("SW.Blocks.CompileUnit").Single().Attribute("ID")!,Uid=uid,Kind=kind,Instance=name};
                    foreach(var a in parts.Elements(ns+"Access"))item.Accesses.Add(LadV16Network.Uid(a),new XElement(a));
                    var pins=wires.Elements().SelectMany(w=>w.Elements(ns+"NameCon")).Where(p=>LadV16Network.Uid(p)==uid).ToArray();
                    string[] allowed=item.InputPins.Concat(timer?new[]{"pt","q","et"}:kind=="CTUD"?new[]{"pv","qu","qd","cv"}:new[]{"pv","q","cv"}).ToArray();
                    if(pins.Any(p=>!allowed.Contains((string?)p.Attribute("Name"))))throw new NotSupportedException("未知定时计数端口。");
                    XElement Wire(string pin)=>pins.SingleOrDefault(p=>(string?)p.Attribute("Name")==pin)?.Parent??throw new NotSupportedException("缺少端口: "+pin);
                    string presetPin=timer?"pt":"pv";var presetWire=Wire(presetPin);var presetIdent=presetWire.Element(ns+"IdentCon");
                    if(presetWire.Elements().Count()!=2||presetIdent==null||!item.Accesses.TryGetValue(LadV16Network.Uid(presetIdent),out var access))throw new NotSupportedException("预设必须单独连接固定常量。");
                    item.Preset=Preset(access,kind);presetWire.Remove();
                    foreach(string pin in item.InputPins)
                    {
                        var wire=Wire(pin);var endpoints=wire.Elements().ToArray();
                        if(endpoints.Any(e=>e.Name!=ns+"NameCon"&&e.Name!=ns+"IdentCon"&&e.Name!=ns+"Powerrail"))throw new NotSupportedException("输入接线含未知端点。");
                        if(wire.Elements(ns+"IdentCon").Any())
                        {
                            if(endpoints.Length!=2||wire.Elements(ns+"IdentCon").Count()!=1)throw new NotSupportedException("直接 BOOL 输入接线不明确。");
                            var a=item.Accesses[LadV16Network.Uid(wire.Element(ns+"IdentCon")!)];
                            if(LadV16Network.Symbol(a)==null&&!LadV16Network.BooleanLiteral(a).HasValue)throw new NotSupportedException("输入类型必须是 BOOL。");
                        }
                        item.Inputs.Add(pin,new XElement(wire));
                        wire.Elements(ns+"NameCon").Where(p=>LadV16Network.Uid(p)==uid&&(string?)p.Attribute("Name")==pin).Remove();
                        if(wire.Elements().Count()==1){if(wire.Element(ns+"IdentCon")!=null)wire.Remove();else wire.Add(new XElement(ns+"OpenCon"));}
                    }
                    var numeric=pins.SingleOrDefault(p=>(string?)p.Attribute("Name")== (timer?"et":"cv"))?.Parent;
                    if(numeric!=null){if(numeric.Elements().Count()!=2||numeric.Element(ns+"OpenCon")==null)throw new NotSupportedException("ET/CV 仅从实例观察，不支持数值标签写入。");numeric.Remove();}
                    int next=checked(net.Descendants().Attributes("UId").Select(a=>int.Parse(a.Value,CultureInfo.InvariantCulture)).Max()+1);
                    int NewId()=>checked(next++);
                    var replacements=new List<XElement>();
                    foreach(string outputPin in kind=="CTUD"?new[]{"qu","qd"}:new[]{"q"})
                    {
                        var endpoint=pins.SingleOrDefault(p=>(string?)p.Attribute("Name")==outputPin);var wire=endpoint?.Parent;
                        if(kind=="CTUD"&&(wire==null||wire.Elements().Count()==2&&wire.Element(ns+"OpenCon")!=null)){wire?.Remove();continue;}
                        if(wire==null||wire.Elements().Any(e=>e.Name!=ns+"NameCon")||wire.Elements().Count()<2)throw new NotSupportedException("Q/QU/QD必须连接明确布尔能流，不直接写标签。");
                        string outputUid=replacements.Count==0?uid:NewId().ToString(CultureInfo.InvariantCulture);
                        endpoint!.SetAttributeValue("Name","out");endpoint.SetAttributeValue("UId",outputUid);item.OutputUids.Add(outputPin,outputUid);
                        int constant=NewId();parts.Add(new XElement(ns+"Access",new XAttribute("Scope","LiteralConstant"),new XAttribute("UId",constant),
                            new XElement(ns+"Constant",new XElement(ns+"ConstantType","Bool"),new XElement(ns+"ConstantValue","false"))));
                        replacements.Add(new XElement(ns+"Part",new XAttribute("Name","Contact"),new XAttribute("UId",outputUid)));
                        wires.Add(new XElement(ns+"Wire",new XAttribute("UId",NewId()),new XElement(ns+"Powerrail"),new XElement(ns+"NameCon",new XAttribute("UId",outputUid),new XAttribute("Name","in"))),
                            new XElement(ns+"Wire",new XAttribute("UId",NewId()),new XElement(ns+"IdentCon",new XAttribute("UId",constant)),new XElement(ns+"NameCon",new XAttribute("UId",outputUid),new XAttribute("Name","operand"))));
                    }
                    if(replacements.Count==0)throw new NotSupportedException("至少一个状态输出须连接能流。");part.ReplaceWith(replacements);
                    result.Parts.Add(item);
                }
            }
            if(result.Parts.Count==0||result.Parts.Count>16||result.Parts.Select(p=>p.Instance).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=result.Parts.Count)
                throw new NotSupportedException("需要1..16个独立实例；重复使用同一实例被拒绝。");
            result.Graph=new LadV16Document(doc.ToString(SaveOptions.DisableFormatting)).AnalysisGraph();
            foreach(var item in result.Parts)
            {
                item.Network=result.Graph.Networks.Single(n=>n.Id==item.NetworkId);
                foreach(var output in item.OutputUids)item.Outputs.Add(output.Key,item.Network.Operand(output.Value)!.Element(ns+"Constant")!.Element(ns+"ConstantValue")!);
                foreach(var input in item.Inputs)
                {
                    var ident=input.Value.Element(ns+"IdentCon");
                    if(ident==null)item.Network.Ports.Add(item.Uid+":timed-"+input.Key,input.Value);
                    else {var symbol=LadV16Network.Symbol(item.Accesses[LadV16Network.Uid(ident)]);if(symbol!=null)item.Network.References.Add(new LadV16Reference{
                        BlockId=result.Graph.BlockId,NetworkId=item.NetworkId,PartUid=item.Uid,AccessUid=LadV16Network.Uid(ident),Pin=input.Key,Instruction=item.Kind,Role="read",Symbol=symbol});}
                }
                item.Reset();
            }
            return result;
        }
        private static int Preset(XElement access,string kind)
        {
            var ns=LadV16Document.Flg;var constant=access.Element(ns+"Constant");
            if((string?)access.Attribute("Scope")!="LiteralConstant"||access.Attributes().Any(a=>a.Name!="Scope"&&a.Name!="UId")||access.Elements().Count()!=1||constant==null
                ||constant.Attributes().Any()||constant.Elements().Count()!=2||constant.Elements().Any(e=>e.HasElements||e.Attributes().Any())
                ||constant.Elements(ns+"ConstantType").Count()!=1||constant.Elements(ns+"ConstantValue").Count()!=1
                ||constant.Element(ns+"ConstantType")!.Value!=(MockTimedState.IsTimer(kind)?"Time":"Int"))throw new NotSupportedException("预设常量结构或类型不受支持。");
            string value=constant.Element(ns+"ConstantValue")!.Value;long parsed;
            if(MockTimedState.IsTimer(kind))
            {
                var match=Regex.Match(value,@"^T#([0-9]+)(ms|s)$",RegexOptions.CultureInvariant);
                if(!match.Success||!long.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out parsed)||parsed>int.MaxValue)throw new NotSupportedException("PT 限正整数 T#毫秒ms 或 T#秒s。");
                parsed*=match.Groups[2].Value=="s"?1000:1;
            }
            else if(!long.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out parsed))throw new NotSupportedException("PV 限正整数 INT。");
            if(parsed<1||parsed>(MockTimedState.IsTimer(kind)?int.MaxValue:32767))throw new NotSupportedException("PT/PV 超出首批正预设范围。");
            return (int)parsed;
        }
    }
}
