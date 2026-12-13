using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed class MockHmiTag
    {
        public string Name {get;set;}="";
        public string PlcSymbol {get;set;}="";
        public string DataType {get;set;}="";
        public string Address {get;set;}="";
    }
    internal sealed class MockHmiWrite
    {
        public string Tag {get;set;}="";
        public string PlcSymbol {get;set;}="";
        public JsonElement Before {get;set;}
        public JsonElement Value {get;set;}
    }
    internal sealed class MockHmiClickResult
    {
        internal string Outcome="",Screen="";
        internal readonly List<MockHmiWrite> Writes=new List<MockHmiWrite>();
    }
    internal sealed class MockHmiInteractionModel
    {
        internal readonly Dictionary<string,MockHmiTag> Tags=new Dictionary<string,MockHmiTag>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,MockHmiEvent> Events=new Dictionary<string,MockHmiEvent>(StringComparer.OrdinalIgnoreCase);
        internal readonly Dictionary<string,XElement> Screens=new Dictionary<string,XElement>(StringComparer.Ordinal);
        internal readonly HashSet<string> Writable=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal object[] Sources=Array.Empty<object>();
        internal static string Key(string screen,string button)=>screen+"\n"+button;
        private static void Name(string? value,int maximum=128)
        {if(string.IsNullOrWhiteSpace(value)||value.Length>maximum||value.Any(char.IsControl)||value!=value.Trim())throw new ArgumentException("交互名称/路径为空、含控制字符或超过范围。");}
        internal static void ValidateShape(MockHmiProgram p)
        {
            if(p.Format!="mock-hmi-click-program-v1"||p.WritableTags==null||p.WritableTags.Length>64||p.Events==null||p.Events.Length<1||p.Events.Length>64)throw new ArgumentException("需要受支持的交互格式、至多64可写标签和1..64个按钮事件。");
            foreach(string tag in p.WritableTags)Name(tag);
            if(p.WritableTags.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=p.WritableTags.Length)throw new ArgumentException("可写标签白名单重复。");
            foreach(var e in p.Events)
            {
                if(e==null||e.Event!="click"||e.EnabledTag==null||e.Actions==null||e.Actions.Length<1||e.Actions.Length>16)throw new ArgumentException("只支持click事件和1..16项动作。");
                Name(e.ScreenPath,4096);Name(e.Button);if(e.EnabledTag.Length!=0)Name(e.EnabledTag);
                for(int i=0;i<e.Actions.Length;i++)
                {
                    var a=e.Actions[i];if(a==null||a.Tag==null||a.ScreenPath==null)throw new ArgumentException("动作字段不能为null。");
                    if(a.Kind=="writeTag")
                    {
                        Name(a.Tag);if(a.ScreenPath.Length!=0||!new[]{JsonValueKind.True,JsonValueKind.False,JsonValueKind.Number}.Contains(a.Value.ValueKind))throw new ArgumentException("写入仅接受明确的BOOL/INT值，不接受额外画面字段。");
                    }
                    else if(a.Kind=="showScreen")
                    {Name(a.ScreenPath,4096);if(i!=e.Actions.Length-1||a.Tag.Length!=0||a.Value.ValueKind!=JsonValueKind.Undefined)throw new ArgumentException("画面切换只能是最后一项，且不接受变量/值。");}
                    else throw new NotSupportedException("未知HMI模拟动作。");
                }
            }
            if(p.Events.Select(e=>Key(e.ScreenPath,e.Button)).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=p.Events.Length)throw new ArgumentException("同一按钮存在重复click事件。");
            if(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(p,JsonDefaults.Options))>1024*1024)throw new ArgumentException("事件定义超过1 MiB。");
        }
        private static string Field(XElement node,string name)
        {
            var values=node.Elements("AttributeList").Elements(name).ToArray();
            if(values.Length!=1||values[0].HasElements||values[0].HasAttributes)throw new ArgumentException("需要唯一标量字段: "+name);
            return values[0].Value;
        }
        private static string Link(XElement node,string name)
        {
            var links=node.Elements("LinkList").Elements(name).ToArray();
            if(links.Length!=1||links[0].Attributes().Count()!=1||(string?)links[0].Attribute("TargetID")!="@OpenLink"||links[0].Elements().Count()!=1
                ||links[0].Element("Name")==null||links[0].Element("Name")!.HasElements)throw new NotSupportedException("仅支持明确的静态符号链接: "+name);
            return links[0].Element("Name")!.Value;
        }
        internal void Screen(string path)
        {
            if(!Screens.TryGetValue(path,out var screen))throw new ArgumentException("画面路径不属于当前HMI: "+path);
            if(screen.Descendants().Any(n=>n.Name.LocalName.StartsWith("Hmi.Event.",StringComparison.Ordinal)||new[]{"Events","EventHandlers","Dynamizations","Animations"}.Contains((string?)n.Attribute("CompositionName"))))
                throw new NotSupportedException("关联画面含原生事件/动态行为，本模拟事件引擎不能混合解释。");
        }
        internal JsonElement Value(string tag,JsonElement value)
        {
            if(!Tags.TryGetValue(tag,out var declaration))throw new ArgumentException("标签不在受测模型中: "+tag);
            if(declaration.DataType=="Bool"&&(value.ValueKind==JsonValueKind.True||value.ValueKind==JsonValueKind.False))return JsonSerializer.SerializeToElement(value.GetBoolean());
            if(declaration.DataType=="Int"&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt32(out int number)&&number>=-32768&&number<=32767)return JsonSerializer.SerializeToElement(number);
            throw new ArgumentException("HMI变量值类型或INT范围不符: "+tag);
        }
        internal MockHmiClickResult Click(string screen,bool connected,Dictionary<string,JsonElement> state,string eventScreen,string button)
        {
            var e=Events[Key(eventScreen,button)];bool needsConnection=e.EnabledTag.Length!=0||e.Actions.Any(a=>a.Kind=="writeTag");
            string outcome=!screen.Equals(e.ScreenPath,StringComparison.Ordinal)?"screen_not_active":needsConnection&&!connected?"connection_unavailable"
                :e.EnabledTag.Length!=0&&!state[e.EnabledTag].GetBoolean()?"button_disabled":"ok";
            var result=new MockHmiClickResult{Outcome=outcome,Screen=screen};
            if(outcome=="ok")foreach(var action in e.Actions)
            {
                if(action.Kind=="showScreen")result.Screen=action.ScreenPath;
                else {var value=Value(action.Tag,action.Value);result.Writes.Add(new MockHmiWrite{Tag=action.Tag,PlcSymbol=Tags[action.Tag].PlcSymbol,Before=state[action.Tag],Value=value});state[action.Tag]=value;}
            }
            return result;
        }
        internal static MockHmiInteractionModel Build(MockProjectState project,MockHmiProgram p,string[]? additionalReadTags=null)
        {
            if(additionalReadTags!=null){if(additionalReadTags.Length>64)throw new ArgumentException("额外读取标签超过64个。");foreach(string name in additionalReadTags)Name(name);}
            ValidateShape(p);var result=new MockHmiInteractionModel();result.Writable.UnionWith(p.WritableTags);
            var hmi=project.Resources.Where(r=>r.TargetId=="HMI_1").ToArray();
            var panel = project.Panel;
            foreach(var r in hmi){MockProjectImports.ValidateStoredResource(r,panel);ComfortV16Package.ValidateProjectResource(r.Content,panel.Width,panel.Height,simulateGroups:true);var root=TransferFiles.Xml(r.Content).Root!;if(root.Element("Hmi.Screen.Screen")!=null)result.Screens.Add(r.Path,root.Element("Hmi.Screen.Screen")!);}
            var plc=project.Resources.Where(r=>r.TargetId=="PLC_1"&&r.Path.StartsWith(MockSamples.PlcTags+"/n:",StringComparison.Ordinal)).SelectMany(r=>TransferFiles.Xml(r.Content).Descendants("SW.Tags.PlcTag"))
                .Select(t=>new{ name=Field(t,"Name"),type=Field(t,"DataType"),address=Field(t,"LogicalAddress") }).ToArray();
            var binding=ComfortPackage.ValidateProjectBindings(new ComfortBindingInput{ResourceXml=hmi.Select(r=>r.Content).ToArray(),PlcSymbols=plc.Select(t=>new ComfortPlcSymbol{Connection="PLC_Connection",Symbol=t.name,DataType=t.type}).ToArray()});
            if(!binding.Valid)throw new ArgumentException("HMI绑定校验未通过: "+string.Join(";",binding.Errors));
            var tags=hmi.SelectMany(r=>TransferFiles.Xml(r.Content).Descendants("Hmi.Tag.Tag")).ToArray();
            var required=p.WritableTags.Concat(p.Events.Where(e=>e.EnabledTag.Length!=0).Select(e=>e.EnabledTag)).Concat(p.Events.SelectMany(e=>e.Actions).Where(a=>a.Kind=="writeTag").Select(a=>a.Tag)).Concat(additionalReadTags??Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(required.Length>64)throw new ArgumentException("受测标签最多64个。");
            foreach(string name in required)
            {
                var matches=tags.Where(t=>Field(t,"Name").Equals(name,StringComparison.OrdinalIgnoreCase)).ToArray();if(matches.Length!=1)throw new ArgumentException("HMI标签缺失或有歧义: "+name);
                var t=matches[0];string symbol=Link(t,"ControllerTag"),type=Link(t,"DataType");
                if(Link(t,"Connection")!="PLC_Connection"||(!type.Equals("Bool",StringComparison.OrdinalIgnoreCase)&&!type.Equals("Int",StringComparison.OrdinalIgnoreCase))
                    ||t.Descendants("LinkList").Elements("Tag").Any()||t.Descendants().Any(n=>n.Name.LocalName.Contains("Multiplex",StringComparison.OrdinalIgnoreCase)))throw new NotSupportedException("仅支持PLC_Connection上的静态BOOL/INT符号绑定。");
                var declaration=plc.Single(d=>d.name.Equals(symbol,StringComparison.OrdinalIgnoreCase));
                var item=new MockHmiTag{Name=Field(t,"Name"),PlcSymbol=declaration.name,DataType=type.Equals("Bool",StringComparison.OrdinalIgnoreCase)?"Bool":"Int",Address=declaration.address};
                if(!Regex.IsMatch(item.Address,item.DataType=="Bool"?@"^%[IQM][0-9]+\.[0-7]$":@"^%[IQM]W[0-9]+$",RegexOptions.CultureInvariant))throw new NotSupportedException("标签地址形状不在支持范围。");
                if(result.Writable.Contains(name)&&item.Address.StartsWith("%I",StringComparison.OrdinalIgnoreCase))throw new NotSupportedException("不能通过HMI写入PLC输入点。");
                result.Tags.Add(name,item);
            }
            if(result.Tags.Values.Select(t=>t.PlcSymbol).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=result.Tags.Count)throw new NotSupportedException("本批要求受测HMI标签与PLC符号一对一，拒绝别名混写。");
            var ranges=result.Tags.Values.Select(t=>{
                var match=Regex.Match(t.Address,@"^%([IQM])W?([0-9]+)(?:\.([0-7]))?$",RegexOptions.CultureInvariant);
                if(!uint.TryParse(match.Groups[2].Value,out uint offset))throw new NotSupportedException("变量地址超出模型范围。");
                long first=(long)offset*8+(t.DataType=="Bool"?int.Parse(match.Groups[3].Value,System.Globalization.CultureInfo.InvariantCulture):0);
                return new{area=match.Groups[1].Value,first,last=first+(t.DataType=="Bool"?0:15)};
            }).ToArray();
            for(int i=0;i<ranges.Length;i++)for(int j=0;j<i;j++)if(ranges[i].area==ranges[j].area&&ranges[i].first<=ranges[j].last&&ranges[j].first<=ranges[i].last)
                throw new NotSupportedException("受测变量地址重叠，本模型不推断别名或位/字覆盖。");
            foreach(var e in p.Events)
            {
                result.Screen(e.ScreenPath);var buttons=result.Screens[e.ScreenPath].Descendants("Hmi.Screen.Button")
                    .Where(button=>string.Equals(ClassicXmlDocument.ObjectNameField(button)?.Value,e.Button,StringComparison.OrdinalIgnoreCase)).ToArray();
                if(buttons.Length!=1)throw new ArgumentException("事件必须关联唯一已有按钮: "+e.Button);
                if(e.EnabledTag.Length!=0&&result.Tags[e.EnabledTag].DataType!="Bool")throw new ArgumentException("使能标签必须为BOOL。");
                foreach(var a in e.Actions)
                {
                    if(a.Kind=="showScreen")result.Screen(a.ScreenPath);
                    else {if(!result.Writable.Contains(a.Tag))throw new ArgumentException("写入目标不在白名单: "+a.Tag);result.Value(a.Tag,a.Value);}
                }
                result.Events.Add(Key(e.ScreenPath,e.Button),e);
            }
            result.Sources=project.Resources.Where(r=>r.TargetId=="HMI_1"||r.Path.StartsWith(MockSamples.PlcTags+"/n:",StringComparison.Ordinal)).OrderBy(r=>r.Path,StringComparer.Ordinal)
                .Select(r=>(object)new{r.TargetId,r.Path,sha256=TextListDocument.Hash(r.Content)}).ToArray();return result;
        }
    }
}
