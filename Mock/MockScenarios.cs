using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockScenarioSuite
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public MockScenario[] Scenarios {get;set;}=Array.Empty<MockScenario>();
        public LadV16Sample[][] Forbid {get;set;}=Array.Empty<LadV16Sample[]>();
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public bool? VirtualTime {get;set;}
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockScenario
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public string Category {get;set;}="";
        [JsonRequired] public LadV16Sample[] InitialState {get;set;}=Array.Empty<LadV16Sample>();
        [JsonRequired] public MockScenarioStep[] Steps {get;set;}=Array.Empty<MockScenarioStep>();
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public bool? ResetInstances {get;set;}
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockScenarioStep
    {
        [JsonRequired] public string Name {get;set;}="";
        public LadV16Sample[] Inputs {get;set;}=Array.Empty<LadV16Sample>();
        [JsonRequired] public LadV16Sample[] Expect {get;set;}=Array.Empty<LadV16Sample>();
        public int Scans {get;set;}=1;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public long? AdvanceMs {get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public MockInstanceExpectation[]? ExpectInstances {get;set;}
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockInstanceExpectation
    {
        [JsonRequired] public string Instance {get;set;}="";
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public bool? Q {get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public long? EtMs {get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public int? Cv {get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public bool? Qu {get;set;}
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public bool? Qd {get;set;}
    }
    internal sealed partial class MockSession
    {
        private static object ReplayScenarios(MockProjectState model,string path,MockScenarioSuite suite)
        {
            var resource=model.Resources.SingleOrDefault(r=>r.TargetId=="PLC_1"&&r.Path==path)??throw new ArgumentException("选择当前工程中的一个 LAD 块。");
            if(resource.Format!="xml"||Parent(path)!=MockSamples.PlcBlocks)throw new NotSupportedException("首批回放只支持已有 LAD 布尔块。");
            if(suite==null)throw new ArgumentException("需要场景规格。");
            if(suite.VirtualTime.HasValue&&suite.VirtualTime!=true)throw new ArgumentException("virtualTime 只接受显式 true 或省略。");
            var runtime=new MockLadRuntime(model,resource,suite.VirtualTime==true);var timed=runtime.Timed;
            var symbols=runtime.Symbols;var inputs=runtime.Inputs;var outputs=runtime.Outputs;
            Dictionary<string,bool> Values(LadV16Sample[] samples,int maximum)=>runtime.Values(samples,maximum);
            LadV16Document.Name(suite.Name);
            if(suite.Scenarios==null||suite.Scenarios.Length<3||suite.Scenarios.Length>16||suite.Forbid==null||suite.Forbid.Length>32)throw new ArgumentException("需要3..16个场景和至多32个禁止组合。");
            var categories=new HashSet<string>(StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);int steps=0,scans=0,assertions=0;
            foreach(var scenario in suite.Scenarios)
            {
                if(scenario==null)throw new ArgumentException("场景不能为空。");LadV16Document.Name(scenario.Name);
                if(!names.Add(scenario.Name)||!new[]{"normal","abnormal","recovery"}.Contains(scenario.Category)||scenario.Steps==null||scenario.Steps.Length==0||scenario.Steps.Length>64)throw new ArgumentException("场景名称重复、类别无效或步骤超限。");
                categories.Add(scenario.Category);var initial=Values(scenario.InitialState,256);
                if(timed!=null?scenario.ResetInstances!=true:scenario.ResetInstances.HasValue)throw new ArgumentException("虚拟时间场景必须显式 resetInstances=true；布尔场景不接受实例设置。");
                long duration=0;
                if(!outputs.IsSubsetOf(initial.Keys))throw new ArgumentException("必须明确所有输出的初始状态。");
                var available=new HashSet<string>(initial.Keys,StringComparer.OrdinalIgnoreCase);
                foreach(var step in scenario.Steps)
                {
                    if(step==null)throw new ArgumentException("步骤不能为空。");LadV16Document.Name(step.Name);
                    var updates=Values(step.Inputs,64);var expected=Values(step.Expect,32);
                    if(!inputs.IsSupersetOf(updates.Keys)||!outputs.SetEquals(expected.Keys))throw new ArgumentException("只能注入声明的输入点，且每步必须覆盖全部模型输出。");
                    available.UnionWith(updates.Keys);
                    if(!available.IsSupersetOf(symbols.Keys)||step.Scans<1||step.Scans>100)throw new ArgumentException("缺失初始采样或扫描次数不在1..100范围。");
                    if(timed==null){if(step.AdvanceMs.HasValue||step.ExpectInstances!=null)throw new ArgumentException("布尔模式不接受时间或实例参数。");}
                    else
                    {
                        if(!step.AdvanceMs.HasValue||step.AdvanceMs<0||step.AdvanceMs>86400000||(duration+=step.AdvanceMs.Value)>86400000)throw new ArgumentException("每步必须给出非负 advanceMs，每场景总时长至多一天。");
                        assertions+=runtime.ValidateInstances(step.ExpectInstances);
                    }
                    steps++;scans+=step.Scans;assertions+=expected.Count;
                }
            }
            if(categories.Count!=3||steps>256||scans>4096||(long)scans*runtime.WorkPerScan>20000||assertions>4096)throw new ArgumentException("必须覆盖正常/异常/恢复，且总步骤、扫描或断言数量不能超限。");
            var forbidden=suite.Forbid.Select(p=>Values(p,32)).ToArray();
            if(forbidden.Any(p=>p.Count==0||!outputs.IsSupersetOf(p.Keys)))throw new ArgumentException("禁止组合必须明确引用模型输出。");
            bool Forbidden(Dictionary<string,bool> state)=>forbidden.Any(p=>p.All(v=>state[v.Key]==v.Value));
            bool passed=true;int executed=0;var results=new List<object>();
            foreach(var scenario in suite.Scenarios)
            {
                if(!passed){results.Add(new{name=scenario.Name,category=scenario.Category,status="not_run",steps=Array.Empty<object>()});continue;}
                var state=Values(scenario.InitialState,256);var rows=new List<object>();string? initialFailure=Forbidden(state)?"initial_forbidden_combination":null;
                long now=0;runtime.Reset();
                if(initialFailure!=null)passed=false;
                foreach(var step in scenario.Steps)
                {
                    if(!passed){rows.Add(new{name=step.Name,status="not_run"});continue;}
                    foreach(var pair in Values(step.Inputs,64))state[pair.Key]=pair.Value;
                    now+=step.AdvanceMs??0;
                    string? failure=null;int performed=0;
                    for(int scan=0;scan<step.Scans;scan++)
                    {
                        runtime.Scan(state,now);
                        performed++;executed++;if(Forbidden(state)){failure="forbidden_combination";break;}
                    }
                    var checks=Values(step.Expect,32).Select(p=>new{symbol=symbols[p.Key],expected=p.Value,actual=state[p.Key],matched=p.Value==state[p.Key]}).ToArray();
                    if(failure==null&&checks.Any(c=>!c.matched))failure="expectation_mismatch";
                    if(timed==null){passed=failure==null;rows.Add(new{name=step.Name,status=passed?"passed":"failed",scans=performed,failure,checks});}
                    else
                    {
                        var instanceChecks=runtime.InstanceChecks(step.ExpectInstances!);
                        if(failure==null&&instanceChecks.Any(c=>!c.GetProperty("matched").GetBoolean()))failure="instance_expectation_mismatch";
                        passed=failure==null;rows.Add(new{name=step.Name,status=passed?"passed":"failed",scans=performed,virtualTimeMs=now,failure,checks,instanceChecks});
                    }
                }
                results.Add(new{name=scenario.Name,category=scenario.Category,status=passed?"passed":"failed",initialFailure,steps=rows});
            }
            if(timed!=null)return new{format=timed.Extended?"virtual-time-lad-replay-v2":"virtual-time-lad-replay-v1",engineVersion=timed.Extended?"iec-time-int-v2":"ton-ctu-int-v1",passed,contentVersion=ContentVersion(model),sourceSha256=TextListDocument.Hash(resource.Content),path,
                specificationSha256=TextListDocument.Hash(JsonBytes(suite)),specification=suite,scenarios=results,executedScans=executed,simulation=true,
                mockReplayVerified=passed,nativeCompileVerified=false,runtimeVerified=false,projectChanged=false,
                scope=timed.Extended?"受限TON/TOF/TP(TIME)、CTU/CTD/CTUD(INT)模型；场景复位实例，首扫前推进虚拟时间，按网络顺序运行，每实例每扫描一次；步骤末核对Q/ET/CV或QU/QD/CV。非原生PLC时序或设备验收。"
                    :"受限 TON(TIME)/CTU(INT) 模型；场景复位实例，每步首扫前推进虚拟毫秒，同步内扫描不推进时间。按网络顺序运行，扫描末检查禁止组合，步骤末核对输出及实例。不是原生PLC时序或设备验收。"};
            return new{format="bool-lad-replay-v1",passed,contentVersion=ContentVersion(model),sourceSha256=TextListDocument.Hash(resource.Content),path,
                specificationSha256=TextListDocument.Hash(JsonBytes(suite)),specification=suite,scenarios=results,executedScans=executed,simulation=true,
                mockReplayVerified=passed,nativeCompileVerified=false,runtimeVerified=false,projectChanged=false,
                scope="独立初始状态下按导出网络顺序执行布尔模型；每次模型扫描后检查禁止组合，步骤末检查独立预期。没有真实时间、PLC扫描或设备行为认证。"};
        }
        public object VerifyScenarios(string plcId,string path,string expectedContentVersion,string scenariosJson)
        {
            lock(stateGate)
            {
                RequirePlc(plcId);
                if(ContentVersion(project)!=expectedContentVersion)throw new InvalidOperationException("工程内容版本已变化，请重新读取。");
                if(scenariosJson==null||Encoding.UTF8.GetByteCount(scenariosJson)>1024*1024)throw new ArgumentException("场景规格超过1 MiB。");
                var suite=JsonSerializer.Deserialize<MockScenarioSuite>(scenariosJson,JsonDefaults.Options)??throw new ArgumentException("场景为空。");
                var result=ReplayScenarios(project,path,suite);
                if(JsonBytes(result).Length>4*1024*1024)throw new ArgumentException("场景结果超过4 MiB，请缩小范围。");
                RememberEvidence("scenario","PLC_1",result);return result;
            }
        }
    }
}
