using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Mcp;
namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiProgram
    {
        [JsonRequired] public string Format {get;set;}="mock-hmi-click-program-v1";
        [JsonRequired] public string[] WritableTags {get;set;}=Array.Empty<string>();
        [JsonRequired] public MockHmiEvent[] Events {get;set;}=Array.Empty<MockHmiEvent>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiEvent
    {
        [JsonRequired] public string ScreenPath {get;set;}="";
        [JsonRequired] public string Button {get;set;}="";
        [JsonRequired] public string Event {get;set;}="click";
        public string EnabledTag {get;set;}="";
        [JsonRequired] public MockHmiAction[] Actions {get;set;}=Array.Empty<MockHmiAction>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiAction
    {
        [JsonRequired] public string Kind {get;set;}="";
        public string Tag {get;set;}="";
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public JsonElement Value {get;set;}
        public string ScreenPath {get;set;}="";
    }
    internal sealed partial class MockSession
    {
        private sealed class HmiInteractionPlan
        {internal string Version="",Hash="",File="";internal MockHmiProgram Program=null!;internal bool Replace;internal DateTime Created,Expires;}
        private readonly Dictionary<string,HmiInteractionPlan> hmiInteractionPlans=new Dictionary<string,HmiInteractionPlan>(StringComparer.Ordinal);
        private readonly PreviewPolicy hmiInteractionPolicy=new PreviewPolicy();
        public object ReadHmiInteractions(string hmiId)
        {
            lock(stateGate){RequireHmi(hmiId);var p=project.HmiInteractions;return new{configured=p!=null,contentVersion=ContentVersion(project),program=p,
                programSha256=p==null?null:TextListDocument.Hash(JsonBytes(p)),simulation=true,nativeCompileVerified=false};}
        }
        public object PreviewHmiInteractions(string hmiId,string expectedContentVersion,string programJson,bool replaceExisting)
        {
            lock(stateGate)
            {
                RequireHmi(hmiId);string version=ContentVersion(project);if(version!=expectedContentVersion)throw new InvalidOperationException("工程版本已变化，请重新读取。");
                if(project.HmiInteractions!=null&&!replaceExisting)throw new InvalidOperationException("已有事件定义；替换需显式replaceExisting=true。");
                if(programJson==null||Encoding.UTF8.GetByteCount(programJson)>1024*1024)throw new ArgumentException("事件定义超过1 MiB。");
                var p=JsonSerializer.Deserialize<MockHmiProgram>(programJson,JsonDefaults.Options)??throw new ArgumentException("事件定义为空。");
                var model=MockHmiInteractionModel.Build(project,p);hmiInteractionPolicy.RequireCapacity(hmiInteractionPlans,v=>v.Created,v=>v.Expires);
                string id=Guid.NewGuid().ToString("N"),directory=store.OwnedPath("artifacts","hmi-interaction-plans",id),file=Path.Combine(directory,"candidate.json");
                byte[] bytes=JsonBytes(new{format="mock-hmi-interaction-plan-v1",contentVersion=version,replaceExisting,program=p});string hash=TextListDocument.Hash(bytes);
                Directory.CreateDirectory(directory);MockProjectStore.RejectLinks(file);using(var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))stream.Write(bytes,0,bytes.Length);
                var pending=new HmiInteractionPlan{Version=version,Hash=hash,File=file,Program=p,Replace=replaceExisting,Created=hmiInteractionPolicy.Now,Expires=hmiInteractionPolicy.Expires};
                hmiInteractionPlans.Add(id,pending);
                return new{planId=id,candidateSha256=hash,contentVersion=version,programSha256=TextListDocument.Hash(JsonBytes(p)),program=p,bindings=model.Tags.Values.ToArray(),
                    sources=model.Sources,artifactDirectory=directory,expiresUtc=pending.Expires,simulation=true,nativeCompileVerified=false,projectChanged=false,projectSaved=false};
            }
        }
        public object ApplyHmiInteractions(string planId,string candidateSha256)
        {
            lock(stateGate)
            {
                CheckProject();if(!hmiInteractionPlans.TryGetValue(planId,out var p))throw new InvalidOperationException("事件计划不存在或已应用。");
                if(hmiInteractionPolicy.Expired(p.Created,p.Expires)){hmiInteractionPlans.Remove(planId);throw new InvalidOperationException("事件计划已过期。");}
                hmiInteractionPolicy.RequireApply();if(p.Replace&&!hmiInteractionPolicy.Current.AllowOverwrite)throw new InvalidOperationException("安全设置禁止替换现有事件。");
                MockProjectStore.RejectLinks(p.File);
                using var held=File.OpenRead(p.File);
                if(candidateSha256!=p.Hash||held.Length>2*1024*1024||TextListDocument.Hash(File.ReadAllBytes(p.File))!=p.Hash
                    ||TextListDocument.Hash(JsonBytes(new{format="mock-hmi-interaction-plan-v1",contentVersion=p.Version,replaceExisting=p.Replace,program=p.Program}))!=p.Hash)throw new InvalidOperationException("事件计划或候选摘要改变。");
                if(ContentVersion(project)!=p.Version)throw new InvalidOperationException("事件预览后工程版本已变化，必须重新预览。");
                MockHmiInteractionModel.Build(project,p.Program);var next=project.Copy();next.HmiInteractions=p.Program;next.Revision=checked(project.Revision+1);
                foreach(var r in next.Resources.Where(r=>r.TargetId=="HMI_1"))r.IsConsistent=false;next.Validate();
                if(TextListDocument.Hash(JsonBytes(next.Copy().HmiInteractions!))!=TextListDocument.Hash(JsonBytes(p.Program)))throw new InvalidDataException("事件定义序列化读回不一致。");
                hmiInteractionPlans.Remove(planId);project=next;modified=true;
                return new{state="applied",contentVersion=ContentVersion(project),programSha256=TextListDocument.Hash(JsonBytes(p.Program)),readbackVerified=true,simulation=true,nativeCompileVerified=false,projectSaved=false};
            }
        }
        public object VerifyHmiScenarios(string hmiId,string expectedContentVersion,string scenariosJson)
        {
            lock(stateGate)
            {
                RequireHmi(hmiId);if(ContentVersion(project)!=expectedContentVersion)throw new InvalidOperationException("工程版本已变化，请重新读取。");
                if(scenariosJson==null||Encoding.UTF8.GetByteCount(scenariosJson)>1024*1024)throw new ArgumentException("HMI场景规格超过1 MiB。");
                var suite=JsonSerializer.Deserialize<MockHmiScenarioSuite>(scenariosJson,JsonDefaults.Options)??throw new ArgumentException("HMI场景为空。");
                var result=ReplayHmiScenarios(project,suite);if(JsonBytes(result).Length>4*1024*1024)throw new ArgumentException("HMI场景记录超过4 MiB。");
                RememberEvidence("hmiScenario","HMI_1",result);return result;
            }
        }
    }
}
