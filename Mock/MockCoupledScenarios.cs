using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockCoupledSuite
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public string[] FeedbackTags {get;set;}=Array.Empty<string>();
        [JsonRequired] public MockCoupledScenario[] Scenarios {get;set;}=Array.Empty<MockCoupledScenario>();
        public LadV16Sample[][] ForbidPlc {get;set;}=Array.Empty<LadV16Sample[]>();
        public MockHmiValue[][] ForbidHmi {get;set;}=Array.Empty<MockHmiValue[]>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockCoupledScenario
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public string Category {get;set;}="";
        [JsonRequired] public string InitialScreen {get;set;}="";
        [JsonRequired] public bool ConnectionAvailable {get;set;}
        [JsonRequired] public bool ResetInstances {get;set;}
        [JsonRequired] public LadV16Sample[] InitialPlcState {get;set;}=Array.Empty<LadV16Sample>();
        [JsonRequired] public MockHmiValue[] InitialHmiValues {get;set;}=Array.Empty<MockHmiValue>();
        [JsonRequired] public MockCoupledStep[] Steps {get;set;}=Array.Empty<MockCoupledStep>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockCoupledClick
    {
        [JsonRequired] public string ScreenPath {get;set;}="";
        [JsonRequired] public string Button {get;set;}="";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockCoupledStep
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public long AdvanceMs {get;set;}
        [JsonRequired] public int Scans {get;set;}=1;
        public bool? ConnectionAvailable {get;set;}
        public LadV16Sample[] Inputs {get;set;}=Array.Empty<LadV16Sample>();
        public MockCoupledClick? Click {get;set;}
        [JsonRequired] public LadV16Sample[] ExpectPlc {get;set;}=Array.Empty<LadV16Sample>();
        [JsonRequired] public MockHmiValue[] ExpectHmi {get;set;}=Array.Empty<MockHmiValue>();
        [JsonRequired] public MockInstanceExpectation[] ExpectInstances {get;set;}=Array.Empty<MockInstanceExpectation>();
        [JsonRequired] public string ExpectScreen {get;set;}="";
        [JsonRequired] public string ExpectOutcome {get;set;}="";
        [JsonRequired] public string ExpectQuality {get;set;}="";
    }
    internal sealed partial class MockSession
    {
        public object VerifyCoupledScenarios(string plcId,string hmiId,string path,string expectedContentVersion,string scenariosJson)
        {
            lock(stateGate)
            {
                RequirePlc(plcId);RequireHmi(hmiId);if(ContentVersion(project)!=expectedContentVersion)throw new InvalidOperationException("工程版本已变化，请重新读取。");
                if(scenariosJson==null||Encoding.UTF8.GetByteCount(scenariosJson)>1024*1024)throw new ArgumentException("联动规格超过1 MiB。");
                var suite=JsonSerializer.Deserialize<MockCoupledSuite>(scenariosJson,JsonDefaults.Options)??throw new ArgumentException("联动规格为空。");
                var result=ReplayCoupled(project,path,suite);if(JsonBytes(result).Length>4*1024*1024)throw new ArgumentException("联动记录超过4 MiB，请缩小场景。");
                RememberEvidence("coupledScenario","PLC_1+HMI_1",result);return result;
            }
        }
        private static object ReplayCoupled(MockProjectState project,string path,MockCoupledSuite suite)
        {
            if(suite==null)throw new ArgumentException("需要联动规格。");LadV16Document.Name(suite.Name);
            if(suite.FeedbackTags==null||suite.FeedbackTags.Length<1||suite.FeedbackTags.Length>64||suite.FeedbackTags.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=suite.FeedbackTags.Length)throw new ArgumentException("需要1..64个无重复的输出反馈标签。");
            var program=project.HmiInteractions??throw new InvalidOperationException("先配置HMI事件。");var hmi=MockHmiInteractionModel.Build(project,program,suite.FeedbackTags);
            var resource=project.Resources.SingleOrDefault(r=>r.TargetId=="PLC_1"&&r.Path==path)??throw new ArgumentException("请选择当前工程中的LAD块。");
            var plc=new MockLadRuntime(project,resource,null);var byName=plc.Symbols.ToDictionary(p=>p.Value.Components[0],p=>p.Key,StringComparer.OrdinalIgnoreCase);
            var binding=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var tag in hmi.Tags)
            {
                if(tag.Value.DataType!="Bool"||!byName.TryGetValue(tag.Value.PlcSymbol,out string? key))throw new NotSupportedException("联动首批只接受所选LAD实际引用的BOOL变量。");
                if(hmi.Writable.Contains(tag.Key)&&(plc.Outputs.Contains(key)||plc.Inputs.Contains(key)))throw new NotSupportedException("HMI命令不能同时由PLC线圈或输入点写入。");
                binding.Add(tag.Key,key);
            }
            if(hmi.Writable.Count==0||suite.FeedbackTags.Any(tag=>hmi.Writable.Contains(tag)||!plc.Outputs.Contains(binding[tag])))throw new NotSupportedException("联动须有HMI命令和独占PLC输出的只读反馈。");
            var addressKeys=new HashSet<string>(StringComparer.Ordinal);
            foreach(string address in plc.Addresses.Values)
            {
                var match=Regex.Match(address,@"\A%([IQM])([0-9]+)\.([0-7])\z",RegexOptions.CultureInvariant);
                if(!match.Success||!uint.TryParse(match.Groups[2].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint offset)
                    ||!addressKeys.Add(match.Groups[1].Value+":"+offset.ToString(CultureInfo.InvariantCulture)+":"+match.Groups[3].Value))throw new NotSupportedException("联动LAD地址不明确、重复或超出范围。");
            }
            Dictionary<string,JsonElement> HmiValues(MockHmiValue[] rows,bool all)
            {
                if(rows==null||rows.Length>64)throw new ArgumentException("HMI值超限。");var result=new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);
                foreach(var row in rows){if(row==null||row.Tag==null||result.ContainsKey(row.Tag))throw new ArgumentException("HMI值为空或重复。");result.Add(row.Tag,hmi.Value(row.Tag,row.Value));}
                if(all&&result.Count!=hmi.Tags.Count)throw new ArgumentException("必须明确全部受测HMI缓存值。");return result;
            }
            bool Equal(JsonElement a,JsonElement b)=>a.GetRawText()==b.GetRawText();
            if(suite.Scenarios==null||suite.Scenarios.Length<3||suite.Scenarios.Length>16||suite.ForbidPlc==null||suite.ForbidHmi==null||suite.ForbidPlc.Length>32||suite.ForbidHmi.Length>32)throw new ArgumentException("场景或禁止组合数量超限。");
            int steps=0,scans=0,assertions=0;var categories=new HashSet<string>(StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var scenario in suite.Scenarios)
            {
                if(scenario==null)throw new ArgumentException("场景不能为空。");LadV16Document.Name(scenario.Name);
                if(!names.Add(scenario.Name)||!new[]{"normal","abnormal","recovery"}.Contains(scenario.Category)||!scenario.ResetInstances||scenario.Steps==null||scenario.Steps.Length<1||scenario.Steps.Length>64)throw new ArgumentException("场景名称、类别、复位或步骤数量无效。");
                categories.Add(scenario.Category);hmi.Screen(scenario.InitialScreen);var initial=plc.Values(scenario.InitialPlcState,256);var cache=HmiValues(scenario.InitialHmiValues,true);
                if(initial.Count!=plc.Symbols.Count)throw new ArgumentException("必须明确全部LAD变量的初值。");
                if(scenario.ConnectionAvailable&&binding.Any(p=>cache[p.Key].GetBoolean()!=initial[p.Value]))throw new ArgumentException("连接正常时初始HMI与PLC值必须一致。");
                long duration=0;
                foreach(var step in scenario.Steps)
                {
                    if(step==null)throw new ArgumentException("步骤不能为空。");LadV16Document.Name(step.Name);
                    if(step.AdvanceMs<0||step.AdvanceMs>86400000||(duration+=step.AdvanceMs)>86400000||step.Scans<1||step.Scans>100)throw new ArgumentException("每场景虚拟时间至多一天，每步1..100次扫描。");
                    if(!plc.Inputs.IsSupersetOf(plc.Values(step.Inputs,64).Keys))throw new ArgumentException("只能注入明确PLC输入点，不能注入命令或输出。");
                    if(!plc.Outputs.SetEquals(plc.Values(step.ExpectPlc,32).Keys))throw new ArgumentException("每步必须核对全部PLC输出。");
                    hmi.Screen(step.ExpectScreen);assertions+=HmiValues(step.ExpectHmi,true).Count+step.ExpectPlc.Length+3;
                    if(step.ExpectInstances==null)throw new ArgumentException("实例预期不能为null。");assertions+=plc.ValidateInstances(step.ExpectInstances);
                    if(!new[]{"good","stale"}.Contains(step.ExpectQuality))throw new ArgumentException("必须明确反馈质量good/stale。");
                    if(step.Click==null){if(step.ExpectOutcome!="no_event")throw new ArgumentException("无点击步骤的结果须为no_event。");}
                    else if(step.Click.ScreenPath==null||step.Click.Button==null||!hmi.Events.ContainsKey(MockHmiInteractionModel.Key(step.Click.ScreenPath,step.Click.Button))
                        ||!new[]{"ok","screen_not_active","connection_unavailable","button_disabled"}.Contains(step.ExpectOutcome))throw new ArgumentException("点击或预期结果无效。");
                    steps++;scans+=step.Scans;
                }
            }
            if(categories.Count!=3||steps>256||scans>4096||(long)scans*plc.WorkPerScan>20000||assertions>4096)throw new ArgumentException("须覆盖正常/异常/恢复，且步骤、扫描、断言不得超限。");
            var forbidPlc=suite.ForbidPlc.Select(p=>plc.Values(p,32)).ToArray();var forbidHmi=suite.ForbidHmi.Select(p=>HmiValues(p,false)).ToArray();
            if(forbidPlc.Any(p=>p.Count==0||!plc.Outputs.IsSupersetOf(p.Keys))||forbidHmi.Any(p=>p.Count==0))throw new ArgumentException("禁止组合须引用PLC输出或受测HMI值。");
            bool PlcForbidden(Dictionary<string,bool> state)=>forbidPlc.Any(pattern=>pattern.All(p=>state[p.Key]==p.Value));
            bool HmiForbidden(Dictionary<string,JsonElement> state)=>forbidHmi.Any(pattern=>pattern.All(p=>Equal(state[p.Key],p.Value)));
            void Refresh(Dictionary<string,bool> state,Dictionary<string,JsonElement> cache){foreach(var p in binding)cache[p.Key]=JsonSerializer.SerializeToElement(state[p.Value]);}
            object[] HmiSnapshot(Dictionary<string,JsonElement> cache)=>cache.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>(object)new{tag=p.Key,value=p.Value}).ToArray();
            bool passed=true;int executedSteps=0,executedScans=0;var results=new List<object>();
            foreach(var scenario in suite.Scenarios)
            {
                if(!passed){results.Add(new{name=scenario.Name,category=scenario.Category,status="not_run",steps=Array.Empty<object>()});continue;}
                var state=plc.Values(scenario.InitialPlcState,256);var cache=HmiValues(scenario.InitialHmiValues,true);bool connected=scenario.ConnectionAvailable;string screen=scenario.InitialScreen;long now=0;plc.Reset();
                string? initialFailure=PlcForbidden(state)||HmiForbidden(cache)?"initial_forbidden_combination":null;if(initialFailure!=null)passed=false;var rows=new List<object>();
                foreach(var step in scenario.Steps)
                {
                    if(!passed){rows.Add(new{name=step.Name,status="not_run"});continue;}
                    now+=step.AdvanceMs;foreach(var p in plc.Values(step.Inputs,64))state[p.Key]=p.Value;if(step.ConnectionAvailable.HasValue)connected=step.ConnectionAvailable.Value;
                    if(connected)Refresh(state,cache);var beforeEvent=HmiSnapshot(cache);string beforeScreen=screen;
                    var click=step.Click==null?new MockHmiClickResult{Outcome="no_event",Screen=screen}:hmi.Click(screen,connected,cache,step.Click.ScreenPath,step.Click.Button);
                    foreach(var write in click.Writes)state[binding[write.Tag]]=write.Value.GetBoolean();screen=click.Screen;
                    string? failure=null;int performed=0;
                    for(int scan=0;scan<step.Scans;scan++){plc.Scan(state,now);performed++;executedScans++;if(PlcForbidden(state)){failure="plc_forbidden_combination";break;}}
                    if(connected)Refresh(state,cache);string quality=connected?"good":"stale";executedSteps++;
                    var plcChecks=plc.Values(step.ExpectPlc,32).Select(p=>new{symbol=plc.Symbols[p.Key],expected=p.Value,actual=state[p.Key],matched=p.Value==state[p.Key]}).ToArray();
                    var hmiChecks=HmiValues(step.ExpectHmi,true).Select(p=>new{tag=p.Key,expected=p.Value,actual=cache[p.Key],matched=Equal(p.Value,cache[p.Key])}).ToArray();
                    var instanceChecks=plc.InstanceChecks(step.ExpectInstances);
                    failure=failure??(HmiForbidden(cache)?"hmi_forbidden_combination":click.Outcome!=step.ExpectOutcome?"outcome_mismatch":screen!=step.ExpectScreen?"screen_mismatch":quality!=step.ExpectQuality?"quality_mismatch"
                        :plcChecks.Any(c=>!c.matched)?"plc_expectation_mismatch":hmiChecks.Any(c=>!c.matched)?"hmi_expectation_mismatch":instanceChecks.Any(c=>!c.GetProperty("matched").GetBoolean())?"instance_expectation_mismatch":null);
                    passed=failure==null;rows.Add(new{name=step.Name,status=passed?"passed":"failed",virtualTimeMs=now,scans=performed,outcome=click.Outcome,expectedOutcome=step.ExpectOutcome,
                        screenBefore=beforeScreen,screenAfter=screen,expectedScreen=step.ExpectScreen,connectionAvailable=connected,feedbackQuality=quality,expectedQuality=step.ExpectQuality,
                        hmiBeforeEvent=beforeEvent,writes=click.Writes,plcChecks,hmiChecks,instanceChecks,failure});
                }
                results.Add(new{name=scenario.Name,category=scenario.Category,status=passed?"passed":"failed",initialFailure,steps=rows});
            }
            return new{format="hmi-lad-coupled-replay-v1",engineVersion="hmi-lad-bool-time-v1",passed,plcId="PLC_1",hmiId="HMI_1",path,contentVersion=ContentVersion(project),
                sourceSha256=TextListDocument.Hash(resource.Content),hmiProgramSha256=TextListDocument.Hash(JsonBytes(program)),hmiSources=hmi.Sources,
                bindings=hmi.Tags.Select(p=>new{hmiTag=p.Key,plcSymbol=p.Value.PlcSymbol,address=p.Value.Address,role=hmi.Writable.Contains(p.Key)?"command":plc.Outputs.Contains(binding[p.Key])?"feedback":"input"}).ToArray(),
                specificationSha256=TextListDocument.Hash(JsonBytes(suite)),specification=suite,scenarios=results,executedSteps,executedScans,
                simulation=true,mockReplayVerified=passed,nativeCompileVerified=false,runtimeVerified=false,projectChanged=false,
                scope="虚拟时间BOOL联动：输入/连接更新→连接正常时刷新HMI→可选click写入PLC命令→LAD扫描→HMI反馈。断连PLC仍扫描，HMI缓存stale；每步和实例预期独立提供。非原生事件、实际通信、渲染或设备验收。"};
        }
    }
}
