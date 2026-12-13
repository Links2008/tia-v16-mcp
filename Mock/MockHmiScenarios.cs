using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiValue
    {
        [JsonRequired] public string Tag {get;set;}="";
        [JsonRequired] public JsonElement Value {get;set;}
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiScenarioSuite
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public MockHmiScenario[] Scenarios {get;set;}=Array.Empty<MockHmiScenario>();
        public MockHmiValue[][] Forbid {get;set;}=Array.Empty<MockHmiValue[]>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiScenario
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public string Category {get;set;}="";
        [JsonRequired] public string InitialScreen {get;set;}="";
        [JsonRequired] public bool ConnectionAvailable {get;set;}
        [JsonRequired] public MockHmiValue[] InitialValues {get;set;}=Array.Empty<MockHmiValue>();
        [JsonRequired] public MockHmiStep[] Steps {get;set;}=Array.Empty<MockHmiStep>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiStep
    {
        [JsonRequired] public string Name {get;set;}="";
        [JsonRequired] public string ScreenPath {get;set;}="";
        [JsonRequired] public string Button {get;set;}="";
        public bool? ConnectionAvailable {get;set;}
        public MockHmiValue[] Observations {get;set;}=Array.Empty<MockHmiValue>();
        [JsonRequired] public string ExpectScreen {get;set;}="";
        [JsonRequired] public string ExpectOutcome {get;set;}="";
        [JsonRequired] public MockHmiValue[] ExpectValues {get;set;}=Array.Empty<MockHmiValue>();
    }
    internal sealed partial class MockSession
    {
        private static object ReplayHmiScenarios(MockProjectState project,MockHmiScenarioSuite suite)
        {
            var program=project.HmiInteractions??throw new InvalidOperationException("先配置并应用HMI模拟事件定义。");var model=MockHmiInteractionModel.Build(project,program);
            Dictionary<string,JsonElement> Values(MockHmiValue[] rows,bool all)
            {
                if(rows==null||rows.Length>64)throw new ArgumentException("HMI标签采样/预期超限。");var values=new Dictionary<string,JsonElement>(StringComparer.OrdinalIgnoreCase);
                foreach(var row in rows){if(row==null||row.Tag==null||values.ContainsKey(row.Tag))throw new ArgumentException("标签值为空或重复。");values.Add(row.Tag,model.Value(row.Tag,row.Value));}
                if(all&&values.Count!=model.Tags.Count)throw new ArgumentException("必须明确全部受测标签的初值/预期。");return values;
            }
            bool Equal(JsonElement a,JsonElement b)=>a.GetRawText()==b.GetRawText();
            if(suite==null)throw new ArgumentException("需要HMI场景规格。");LadV16Document.Name(suite.Name);
            if(suite.Scenarios==null||suite.Scenarios.Length<3||suite.Scenarios.Length>16||suite.Forbid==null||suite.Forbid.Length>32)throw new ArgumentException("需要3..16个场景，至多32个禁止组合。");
            var categories=new HashSet<string>(StringComparer.Ordinal);var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);int stepCount=0,assertions=0;
            foreach(var scenario in suite.Scenarios)
            {
                if(scenario==null)throw new ArgumentException("场景不能为null。");LadV16Document.Name(scenario.Name);
                if(!names.Add(scenario.Name)||!new[]{"normal","abnormal","recovery"}.Contains(scenario.Category)||scenario.Steps==null||scenario.Steps.Length<1||scenario.Steps.Length>64)throw new ArgumentException("场景名称/类别或步骤数量无效。");
                categories.Add(scenario.Category);model.Screen(scenario.InitialScreen);Values(scenario.InitialValues,true);
                foreach(var step in scenario.Steps)
                {
                    if(step==null)throw new ArgumentException("步骤不能为null。");LadV16Document.Name(step.Name);
                    if(step.ScreenPath==null||step.Button==null||!model.Events.ContainsKey(MockHmiInteractionModel.Key(step.ScreenPath,step.Button)))throw new ArgumentException("步骤引用未配置的按钮click事件。");
                    model.Screen(step.ExpectScreen);
                    if(!new[]{"ok","screen_not_active","connection_unavailable","button_disabled"}.Contains(step.ExpectOutcome))throw new ArgumentException("未知预期结果码。");
                    if(Values(step.Observations,false).Keys.Any(k=>model.Writable.Contains(k)))throw new ArgumentException("不能通过观察值注入可写变量。");
                    assertions+=Values(step.ExpectValues,true).Count+2;stepCount++;
                }
            }
            if(categories.Count!=3||stepCount>256||assertions>4096)throw new ArgumentException("必须覆盖正常/异常/恢复，且步骤/断言预算不能超限。");
            var forbidden=suite.Forbid.Select(p=>Values(p,false)).ToArray();if(forbidden.Any(p=>p.Count==0))throw new ArgumentException("禁止组合不能为空。");
            bool Forbidden(Dictionary<string,JsonElement> state)=>forbidden.Any(pattern=>pattern.All(p=>Equal(state[p.Key],p.Value)));
            bool passed=true;int executed=0;var scenarios=new List<object>();
            foreach(var scenario in suite.Scenarios)
            {
                if(!passed){scenarios.Add(new{name=scenario.Name,category=scenario.Category,status="not_run",steps=Array.Empty<object>()});continue;}
                string screen=scenario.InitialScreen;bool connected=scenario.ConnectionAvailable;var state=Values(scenario.InitialValues,true);var steps=new List<object>();
                string? initialFailure=Forbidden(state)?"initial_forbidden_combination":null;if(initialFailure!=null)passed=false;
                foreach(var step in scenario.Steps)
                {
                    if(!passed){steps.Add(new{name=step.Name,status="not_run"});continue;}
                    if(step.ConnectionAvailable.HasValue)connected=step.ConnectionAvailable.Value;foreach(var p in Values(step.Observations,false))state[p.Key]=p.Value;
                    string before=screen;var click=model.Click(screen,connected,state,step.ScreenPath,step.Button);string outcome=click.Outcome;screen=click.Screen;var writes=click.Writes;
                    executed++;var checks=Values(step.ExpectValues,true).Select(p=>new{tag=p.Key,expected=p.Value,actual=state[p.Key],matched=Equal(p.Value,state[p.Key])}).ToArray();
                    string? failure=Forbidden(state)?"forbidden_combination":outcome!=step.ExpectOutcome?"outcome_mismatch":screen!=step.ExpectScreen?"screen_mismatch":checks.Any(c=>!c.matched)?"value_mismatch":null;
                    passed=failure==null;steps.Add(new{name=step.Name,status=passed?"passed":"failed",outcome,expectedOutcome=step.ExpectOutcome,screenBefore=before,screenAfter=screen,expectedScreen=step.ExpectScreen,
                        connectionAvailable=connected,writes,checks,failure});
                }
                scenarios.Add(new{name=scenario.Name,category=scenario.Category,status=passed?"passed":"failed",initialFailure,steps});
            }
            return new{format="hmi-interaction-replay-v1",engineVersion="hmi-click-bool-int-v1",passed,hmiId="HMI_1",contentVersion=ContentVersion(project),programSha256=TextListDocument.Hash(JsonBytes(program)),
                sources=model.Sources,specificationSha256=TextListDocument.Hash(JsonBytes(suite)),specification=suite,scenarios,executedSteps=executed,
                simulation=true,mockReplayVerified=passed,nativeCompileVerified=false,runtimeVerified=false,projectChanged=false,
                scope="受限HMI click模型：BOOL/INT白名单写入、显式使能/连接状态、已有画面切换；运行值仅在回放器。未知动作拒绝，拒绝事件不写变量/切屏。不执行原生事件、PLC扫描、真实通信或渲染。"};
        }
    }
}
