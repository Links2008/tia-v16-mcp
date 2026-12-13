using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed class MockLadRuntime
    {
        internal readonly LadV16Graph Graph;
        internal readonly LadV16Writer[] Writers;
        internal readonly Dictionary<string,LadV16Symbol> Symbols;
        internal readonly Dictionary<string,string> Addresses=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Inputs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Outputs;
        internal readonly MockTimedGraph? Timed;
        internal int WorkPerScan=>Writers.Length+(Timed==null?0:Timed.Extended?Timed.Parts.Sum(p=>p.Inputs.Count):Timed.Parts.Count*2);
        internal MockLadRuntime(MockProjectState model,MockProjectResource resource,bool? timedMode)
        {
            if(resource.Format!="xml"||resource.Path.Substring(0,resource.Path.LastIndexOf('/'))!=MockSamples.PlcBlocks)throw new NotSupportedException("首批回放只支持已有LAD布尔块。");
            // 联动模式自动识别已支持时态部件；独立接口保留原来的显式开关。
            bool timed=timedMode??TransferFiles.Xml(resource.Content).Descendants(LadV16Document.Flg+"Part").Any(p=>new[]{"TON","TOF","TP","CTU","CTD","CTUD"}.Contains((string?)p.Attribute("Name")));
            Timed=timed?MockTimedGraph.Build(resource.Content):null;Graph=Timed?.Graph??new LadV16Document(resource.Content).AnalysisGraph();Writers=Graph.Writers.ToArray();
            bool ValidWriters(LadV16Network network)
            {
                var local=network.References.Where(r=>r.Role=="write").ToArray();if(local.Length==1)return true;
                return local.Length==2&&Timed?.Parts.SingleOrDefault(p=>p.NetworkId==network.Id)?.Kind=="CTUD"
                    &&!network.References.Where(r=>r.Role=="read").Any(r=>local.Any(w=>StringComparer.OrdinalIgnoreCase.Equals(w.Symbol.Key(Graph.BlockId),r.Symbol.Key(Graph.BlockId))));
            }
            if(Graph.Issues.Any()||Writers.Length==0||Writers.Length>32||Graph.Networks.Any(n=>n.Parts.Values.Any(p=>!new[]{"Contact","O","Coil"}.Contains(LadV16Network.Kind(p)))||!ValidWriters(n))
                ||Writers.Select(w=>w.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=Writers.Length)throw new NotSupportedException("回放只支持明确能流、受限线圈和时态模板，拒绝未知语义或重复写入。");
            Symbols=Graph.References.GroupBy(r=>r.Symbol.Key(Graph.BlockId),StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>g.First().Symbol,StringComparer.OrdinalIgnoreCase);
            if(Symbols.Count>256||Symbols.Values.Any(s=>s.Scope!="GlobalVariable"||s.Components.Length!=1))throw new NotSupportedException("仅支持至多256个明确的全局BOOL标签。");
            var declarations=model.Resources.Where(r=>r.TargetId=="PLC_1"&&r.Path.Substring(0,r.Path.LastIndexOf('/'))==MockSamples.PlcTags).SelectMany(r=>TransferFiles.Xml(r.Content).Root!.Element("SW.Tags.PlcTagTable")!.Descendants("SW.Tags.PlcTag"))
                .Select(t=>new{name=t.Element("AttributeList")?.Element("Name")?.Value??"",type=t.Element("AttributeList")?.Element("DataType")?.Value??"",address=t.Element("AttributeList")?.Element("LogicalAddress")?.Value??""}).ToArray();
            if(declarations.GroupBy(d=>d.name,StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()!=1))throw new ArgumentException("PLC标签声明有歧义。");
            foreach(var pair in Symbols)
            {
                var d=declarations.SingleOrDefault(d=>d.name.Equals(pair.Value.Components[0],StringComparison.OrdinalIgnoreCase));
                if(d==null||!d.type.Equals("Bool",StringComparison.OrdinalIgnoreCase))throw new NotSupportedException("所有回放符号必须有唯一BOOL标签声明。");
                Addresses.Add(pair.Key,d.address);if(Regex.IsMatch(d.address,@"^%I[0-9]+\.[0-7]$",RegexOptions.CultureInvariant))Inputs.Add(pair.Key);
            }
            Outputs=new HashSet<string>(Writers.Select(w=>w.Key),StringComparer.OrdinalIgnoreCase);if(Outputs.Overlaps(Inputs))throw new NotSupportedException("不接受对输入点写线圈的模型。");
            foreach(var writer in Writers)
            {
                var probe=new LadV16Evaluator(Symbols.Keys.ToDictionary(k=>k,k=>false,StringComparer.OrdinalIgnoreCase));var condition=probe.Input(writer.Network,writer.Reference.PartUid,"in");
                if(probe.Issues.Count!=0||!condition.Value.HasValue)throw new NotSupportedException("模型能流超出回放预算或不能完整求值。");
            }
            if(Timed!=null)foreach(var part in Timed.Parts)foreach(string pin in part.Inputs.Keys)part.Input(pin,Symbols.Keys.ToDictionary(k=>k,k=>false,StringComparer.OrdinalIgnoreCase));
        }
        internal Dictionary<string,bool> Values(LadV16Sample[] samples,int maximum)
        {
            if(samples==null||samples.Length>maximum)throw new ArgumentException("采样/预期数量超限。");var values=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
            foreach(var sample in samples){if(sample==null)throw new ArgumentException("值不能为null。");sample.Validate();string key=sample.Key(Graph.BlockId);
                if(sample.Scope!="GlobalVariable"||!Symbols.ContainsKey(key)||values.ContainsKey(key))throw new ArgumentException("符号未引用、重复或作用域不受支持。");values.Add(key,sample.Value);}
            return values;
        }
        internal void Reset(){if(Timed!=null)foreach(var part in Timed.Parts)part.Reset();}
        internal void Scan(Dictionary<string,bool> state,long now)
        {
            foreach(var network in Graph.Networks)
            {
                Timed?.Parts.SingleOrDefault(p=>p.NetworkId==network.Id)?.Scan(now,state);
                foreach(var writer in Writers.Where(w=>w.Network==network))
                {
                    var evaluator=new LadV16Evaluator(state);var condition=evaluator.Input(network,writer.Reference.PartUid,"in");
                    if(evaluator.Issues.Count!=0||!condition.Value.HasValue)throw new NotSupportedException("能流无法完整求值，不能报告验收通过。");
                    bool negated=network.Parts[writer.Reference.PartUid].Elements(LadV16Document.Flg+"Negated").Any();state[writer.Key]=condition.Value.Value!=negated;
                }
            }
        }
        internal int ValidateInstances(MockInstanceExpectation[]? rows)
        {
            if(Timed==null){if(rows!=null&&rows.Length!=0)throw new ArgumentException("布尔块没有时态实例。");return 0;}
            if(rows==null||rows.Length!=Timed.Parts.Count||rows.Any(e=>e==null)||rows.Select(e=>e.Instance).Distinct(StringComparer.Ordinal).Count()!=rows.Length)throw new ArgumentException("每步必须明确且无重复地核对全部实例。");
            int assertions=rows.Length*2;
            foreach(var e in rows)
            {
                var part=Timed.Parts.SingleOrDefault(p=>p.Instance==e.Instance)??throw new ArgumentException("未知实例。");
                if(part.Kind=="CTUD"?e.Q.HasValue||!e.Qu.HasValue||!e.Qd.HasValue:!e.Q.HasValue||e.Qu.HasValue||e.Qd.HasValue)throw new ArgumentException("CTUD须核对QU/QD，其他实例须核对Q。");
                if(part.IsTimer?(!e.EtMs.HasValue||e.EtMs<0||e.EtMs>part.Preset||e.Cv.HasValue):(!e.Cv.HasValue||e.Cv<(part.Kind=="CTU"?0:-32768)||e.Cv>32767||e.EtMs.HasValue))throw new ArgumentException("实例预期类型或范围无效。");
                if(part.Kind=="CTUD")assertions++;
            }
            return assertions;
        }
        internal JsonElement[] InstanceChecks(MockInstanceExpectation[] rows)=>rows.Select(e=>{
            var part=Timed!.Parts.Single(p=>p.Instance==e.Instance);long? et=part.IsTimer?part.State.ElapsedMs:(long?)null;int? cv=part.IsTimer?(int?)null:part.State.Count;
            if(part.Kind=="CTUD")return JsonSerializer.SerializeToElement(new{instance=e.Instance,kind=part.Kind,preset=part.Preset,expectedQu=e.Qu,actualQu=part.State.Q,expectedQd=e.Qd,actualQd=part.State.Qd,
                expectedCv=e.Cv,actualCv=cv,matched=e.Qu==part.State.Q&&e.Qd==part.State.Qd&&e.Cv==cv},JsonDefaults.Options);
            return JsonSerializer.SerializeToElement(new{instance=e.Instance,kind=part.Kind,preset=part.Preset,expectedQ=e.Q,actualQ=part.State.Q,expectedEtMs=e.EtMs,actualEtMs=et,expectedCv=e.Cv,actualCv=cv,matched=e.Q==part.State.Q&&e.EtMs==et&&e.Cv==cv},JsonDefaults.Options);
        }).ToArray();
    }
}
