using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class HandoverManifest
    {
        [JsonRequired] public string Format { get; set; } = "siemens-mock-handover-v2";
        [JsonRequired] public string ProjectId { get; set; } = "";
        [JsonRequired] public string ContentVersion { get; set; } = "";
        [JsonRequired] public TransferFile[] Files { get; set; } = Array.Empty<TransferFile>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class HandoverEvidence
    {
        [JsonRequired] public string Kind { get; set; } = "";
        [JsonRequired] public string TargetId { get; set; } = "";
        [JsonRequired] public string ContentVersion { get; set; } = "";
        [JsonRequired] public string ProjectId { get; set; } = "";
        [JsonRequired] public DateTime RecordedUtc { get; set; }
        [JsonRequired] public JsonElement Result { get; set; }
    }
    internal sealed partial class MockSession
    {
        private readonly Dictionary<string,HandoverEvidence> handoverEvidence = new Dictionary<string,HandoverEvidence>(StringComparer.Ordinal);
        private static byte[] JsonBytes(object value) => new UTF8Encoding(false).GetBytes(JsonSerializer.Serialize(value,JsonDefaults.Options));
        private static MockProjectResource[] Ordered(MockProjectState state) => state.Resources.OrderBy(r=>r.TargetId,StringComparer.Ordinal).ThenBy(r=>r.Path,StringComparer.Ordinal).ToArray();
        private static string ContentVersion(MockProjectState state)
        {
            string resources=TextListDocument.Hash(JsonBytes(new {state.Format,state.ProjectId,state.Name,resources=Ordered(state).Select(r=>new{r.TargetId,r.Path,r.Name,r.NativeType,r.Format,r.Content}) }));
            if(state.Panel.Model!=MockPanel.DefaultModel)resources=TextListDocument.Hash(JsonBytes(new{resourcesVersion=resources,panelModel=state.Panel.Model}));
            return state.HmiInteractions==null?resources:TextListDocument.Hash(JsonBytes(new{resourcesVersion=resources,hmiInteractions=state.HmiInteractions}));
        }
        private void RememberEvidence(string kind,string target,object result)
            => handoverEvidence[kind+":"+target]=new HandoverEvidence {Kind=kind,TargetId=target,ContentVersion=ContentVersion(project),ProjectId=project.ProjectId,
                RecordedUtc=DateTime.UtcNow,Result=JsonSerializer.SerializeToElement(result,JsonDefaults.Options)};
        private static Dictionary<string,byte[]> HandoverData(MockProjectState state)
        {
            state.Validate();var panel=state.Panel;foreach(var r in state.Resources)MockProjectImports.ValidateStoredResource(r,panel);MockProjectImports.ValidateScreenNumbers(state.Resources);
            string version=ContentVersion(state);var files=new Dictionary<string,byte[]>(StringComparer.Ordinal){["project.json"]=JsonBytes(state)};
            if(state.HmiInteractions!=null){MockHmiInteractionModel.Build(state,state.HmiInteractions);files.Add("hmi-interactions.json",JsonBytes(new{contentVersion=version,program=state.HmiInteractions,simulation=true,nativeEventVerified=false}));}
            var resources=Ordered(state);var index=new List<object>();int number=0;
            foreach(var r in resources)
            {
                string category=r.TargetId=="HMI_1"?"hmi/resources":Parent(r.Path)==MockSamples.PlcTags?"io/sources":"plc/programs";
                string file=category+"/"+(number++).ToString("D5",System.Globalization.CultureInfo.InvariantCulture)+"."+r.Format;
                files.Add(file,new UTF8Encoding(false).GetBytes(r.Content));
                index.Add(new{r.TargetId,r.Path,r.Name,r.NativeType,r.Format,file,sha256=TextListDocument.Hash(files[file])});
            }
            files.Add("resources.json",JsonBytes(new{contentVersion=version,resources=index}));
            var io=resources.Where(r=>r.TargetId=="PLC_1"&&Parent(r.Path)==MockSamples.PlcTags).SelectMany(r=>XmlRoot(r).Descendants("SW.Tags.PlcTag").Select(t=>new{
                sourcePath=r.Path,name=t.Element("AttributeList")?.Element("Name")?.Value??"",dataType=t.Element("AttributeList")?.Element("DataType")?.Value??"",
                logicalAddress=t.Element("AttributeList")?.Element("LogicalAddress")?.Value??""})).ToArray();
            files.Add("io.json",JsonBytes(new{contentVersion=version,io,physicalMappingVerified=false}));
            var hmiResources=resources.Where(r=>r.TargetId=="HMI_1").Select(r=>new HmiResourceInput{HmiId=r.TargetId,Path=r.Path,Xml=r.Content}).ToArray();
            var hmi=hmiResources.Length==0?null:HmiReferenceAnalyzer.Analyze(new HmiAnalysisInput{Resources=hmiResources,
                ConnectionMappings=new[]{new HmiConnectionMapping{HmiId="HMI_1",Connection="PLC_Connection",ControllerId="PLC_1"}},ExportReportedComplete=true});
            files.Add("hmi-bindings.json",JsonBytes(new{contentVersion=version,tags=hmi?.Tags??Array.Empty<HmiTagDeclaration>(),
                references=hmi?.References??Array.Empty<HmiReferenceOccurrence>(),diagnostics=hmi?.Diagnostics??Array.Empty<AnalysisDiagnostic>(),nativeBindingVerified=false}));
            return files;
        }
        private static void ValidateEvidence(HandoverEvidence[] evidence,string version,string projectId,string projectHash)
        {
            if(evidence==null||evidence.Length<3||evidence.Length>6)throw new InvalidDataException("需要同版本诊断及保存记录，最多各一项PLC、HMI和联动场景记录。");
            var expected=new HashSet<string>(new[]{"compile:PLC_1","compile:HMI_1","save:project"},StringComparer.Ordinal);
            if(evidence.Any(e=>e?.Kind=="scenario"))expected.Add("scenario:PLC_1");
            if(evidence.Any(e=>e?.Kind=="hmiScenario"))expected.Add("hmiScenario:HMI_1");
            if(evidence.Any(e=>e?.Kind=="coupledScenario"))expected.Add("coupledScenario:PLC_1+HMI_1");
            foreach(var e in evidence)
            {
                if(e==null||!expected.Remove(e.Kind+":"+e.TargetId)||e.ContentVersion!=version||e.ProjectId!=projectId||e.RecordedUtc.Kind!=DateTimeKind.Utc
                    ||e.Result.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("验证记录缺失、重复或不属于此工程版本。");
                var r=e.Result;
                if(!r.GetProperty("simulation").GetBoolean()||r.GetProperty("nativeCompileVerified").GetBoolean())throw new InvalidDataException("模拟记录不能冒充原生验证。");
                if(e.Kind=="compile") {
                    if(r.GetProperty("targetId").GetString()!=e.TargetId||r.GetProperty("errors").GetInt32()!=0||r.GetProperty("state").GetString()!="Success"||r.GetProperty("executionVerified").GetBoolean())throw new InvalidDataException("诊断记录未通过或冒充扫描执行。");
                } else if(e.Kind=="scenario") {
                    if(!new[]{"bool-lad-replay-v1","virtual-time-lad-replay-v1","virtual-time-lad-replay-v2"}.Contains(r.GetProperty("format").GetString())||!r.GetProperty("passed").GetBoolean()||r.GetProperty("runtimeVerified").GetBoolean()
                        ||r.GetProperty("contentVersion").GetString()!=version)throw new InvalidDataException("场景未通过、版本不匹配或冒充实际运行。");
                } else if(e.Kind=="hmiScenario") {
                    if(r.GetProperty("format").GetString()!="hmi-interaction-replay-v1"||!r.GetProperty("passed").GetBoolean()||r.GetProperty("runtimeVerified").GetBoolean()
                        ||r.GetProperty("hmiId").GetString()!="HMI_1"||r.GetProperty("contentVersion").GetString()!=version)throw new InvalidDataException("HMI场景未通过或版本不匹配。");
                } else if(e.Kind=="coupledScenario") {
                    if(r.GetProperty("format").GetString()!="hmi-lad-coupled-replay-v1"||!r.GetProperty("passed").GetBoolean()||r.GetProperty("runtimeVerified").GetBoolean()
                        ||r.GetProperty("plcId").GetString()!="PLC_1"||r.GetProperty("hmiId").GetString()!="HMI_1"||r.GetProperty("contentVersion").GetString()!=version)throw new InvalidDataException("联动场景未通过或版本不匹配。");
                } else if(!r.GetProperty("projectSaved").GetBoolean()||r.GetProperty("projectFileSha256").GetString()!=projectHash)throw new InvalidDataException("保存记录与归档模型字节不一致。");
            }
            if(expected.Count!=0)throw new InvalidDataException("缺少必要的同版本验证记录。");
        }
        public object ExportHandover(string expectedProjectPath)
        {
            lock(stateGate)
            {
                CheckProject();ExpectedProject(expectedProjectPath);
                if(modified)throw new InvalidOperationException("先明确保存当前工程，再导出交接包。");
                store.VerifyUnchanged();var files=HandoverData(project);string version=ContentVersion(project);
                var evidence=handoverEvidence.Values.OrderBy(e=>e.Kind+e.TargetId,StringComparer.Ordinal).ToArray();
                try{ValidateEvidence(evidence,version,project.ProjectId,TextListDocument.Hash(files["project.json"]));}
                catch(Exception e){throw new InvalidOperationException("当前版本证据不完整或已过期；请重新诊断 PLC/HMI 并保存。",e);}
                files.Add("validation.json",JsonBytes(evidence));
                if(files.Count>5000||files.Values.Sum(b=>(long)b.Length)>128L*1024*1024)throw new InvalidDataException("交接资料超过数量或大小限制。");
                var manifest=new HandoverManifest{Format=evidence.Any(e=>e.Kind=="coupledScenario")?"siemens-mock-handover-v4":project.HmiInteractions==null?"siemens-mock-handover-v2":"siemens-mock-handover-v3",ProjectId=project.ProjectId,ContentVersion=version,Files=files.OrderBy(f=>f.Key,StringComparer.Ordinal)
                    .Select(f=>new TransferFile{Path=f.Key,Bytes=f.Value.Length,Sha256=TextListDocument.Hash(f.Value)}).ToArray()};
                files.Add("handover-manifest.json",JsonBytes(manifest));
                string destination=store.OwnedPath("handovers",Guid.NewGuid().ToString("N")+".zip"),temporary=destination+".partial";
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);MockProjectStore.RejectLinks(temporary);bool owned=false;
                try
                {
                    using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {owned=true;using(var archive=new ZipArchive(output,ZipArchiveMode.Create,true))foreach(var file in files.OrderBy(f=>f.Key,StringComparer.Ordinal))
                        {using var member=archive.CreateEntry(file.Key,CompressionLevel.Optimal).Open();member.Write(file.Value,0,file.Value.Length);}output.Flush(true);}
                    string hash=HashArchive(temporary);VerifyPackage(temporary,hash,version);
                    store.VerifyUnchanged();File.Move(temporary,destination);
                    return new{archivePath=destination,sha256=hash,contentVersion=version,projectId=project.ProjectId,resources=project.Resources.Count,
                        evidenceCount=evidence.Length,simulation=true,nativeCompileVerified=false,projectChanged=false,signatureVerified=false};
                }
                finally{if(owned&&File.Exists(temporary))File.Delete(temporary);}
            }
        }
        private static string HashArchive(string path)
        {using var input=File.OpenRead(path);using var sha=SHA256.Create();return BitConverter.ToString(sha.ComputeHash(input)).Replace("-","").ToLowerInvariant();}
        private static object VerifyPackage(string path,string expectedHash,string? currentVersion)
        {
            if(!Path.IsPathRooted(path)||expectedHash==null||expectedHash.Length!=64||expectedHash.Any(c=>"0123456789abcdef".IndexOf(c)<0))throw new ArgumentException("需要绝对 ZIP 路径和明确的整包 SHA256。");
            MockProjectStore.RejectLinks(path);using var hold=File.OpenRead(path);
            if(hold.Length>64L*1024*1024)throw new InvalidDataException("交接 ZIP 超过 64 MiB。");
            if(HashArchive(path)!=expectedHash)throw new InvalidDataException("整包 SHA256 不匹配。");
            using var archive=TransferZip.Open(path);
            if(archive.MemberCount!=archive.Inventory.Length||archive.Inventory.Length>5001||archive.Inventory.Sum(f=>f.Bytes)>128L*1024*1024)throw new InvalidDataException("交接包成员或展开大小超限。");
            byte[] Read(string name,int maximum){var item=archive.Inventory.SingleOrDefault(f=>f.Path==name)??throw new InvalidDataException("交接成员缺失: "+name);if(item.Bytes>maximum)throw new InvalidDataException("交接成员超限: "+name);return archive.Read(name);}
            var manifest=JsonSerializer.Deserialize<HandoverManifest>(Read("handover-manifest.json",4*1024*1024),JsonDefaults.Options)??throw new InvalidDataException("清单为空。");
            if(!new[]{"siemens-mock-handover-v1","siemens-mock-handover-v2","siemens-mock-handover-v3","siemens-mock-handover-v4"}.Contains(manifest.Format)||manifest.Files==null||manifest.Files.Length>5000)throw new InvalidDataException("不支持的交接格式。");
            var actual=archive.Inventory.Where(f=>f.Path!="handover-manifest.json").ToArray();
            if(manifest.Files.Any(f=>f==null)||manifest.Files.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=manifest.Files.Length
                ||TransferFiles.Hash(manifest.Files.OrderBy(f=>f.Path,StringComparer.Ordinal).ToArray())!=TransferFiles.Hash(actual))throw new InvalidDataException("成员集合、长度或 SHA256 与清单不一致。");
            var model=JsonSerializer.Deserialize<MockProjectState>(Read("project.json",32*1024*1024),JsonDefaults.Options)??throw new InvalidDataException("模型为空。");
            model.Validate();string version=ContentVersion(model);
            if(model.HmiInteractions!=null&&!new[]{"siemens-mock-handover-v3","siemens-mock-handover-v4"}.Contains(manifest.Format))throw new InvalidDataException("HMI事件定义需要交接v3/v4格式。");
            if(manifest.ProjectId!=model.ProjectId||manifest.ContentVersion!=version)throw new InvalidDataException("清单与工程内容版本不一致。");
            var derived=HandoverData(model);
            if(!derived.Keys.Concat(new[]{"validation.json"}).OrderBy(k=>k,StringComparer.Ordinal).SequenceEqual(actual.Select(f=>f.Path)))throw new InvalidDataException("交接包存在额外或缺失的资料。");
            foreach(var pair in derived)if(!pair.Value.SequenceEqual(Read(pair.Key,32*1024*1024)))throw new InvalidDataException("派生程序、I/O 或 HMI 资料不属于同一版本: "+pair.Key);
            var evidence=JsonSerializer.Deserialize<HandoverEvidence[]>(Read("validation.json",4*1024*1024),JsonDefaults.Options)!;
            ValidateEvidence(evidence,version,model.ProjectId,TextListDocument.Hash(derived["project.json"]));
            var scenario=evidence.SingleOrDefault(e=>e.Kind=="scenario");
            if(scenario!=null)
            {
                if(manifest.Format=="siemens-mock-handover-v1")throw new InvalidDataException("旧格式不包含场景证明。");
                var spec=JsonSerializer.Deserialize<MockScenarioSuite>(scenario.Result.GetProperty("specification").GetRawText(),JsonDefaults.Options)!;
                var replay=ReplayScenarios(model,scenario.Result.GetProperty("path").GetString()!,spec);
                if(!JsonBytes(replay).SequenceEqual(JsonBytes(scenario.Result)))throw new InvalidDataException("场景记录与当前归档模型重放结果不同。");
            }
            var hmiScenario=evidence.SingleOrDefault(e=>e.Kind=="hmiScenario");
            if(hmiScenario!=null)
            {
                if(!new[]{"siemens-mock-handover-v3","siemens-mock-handover-v4"}.Contains(manifest.Format))throw new InvalidDataException("HMI场景需要交接v3/v4。");
                var spec=JsonSerializer.Deserialize<MockHmiScenarioSuite>(hmiScenario.Result.GetProperty("specification").GetRawText(),JsonDefaults.Options)!;
                if(!JsonBytes(ReplayHmiScenarios(model,spec)).SequenceEqual(JsonBytes(hmiScenario.Result)))throw new InvalidDataException("HMI场景记录与归档模型重放不同。");
            }
            var coupled=evidence.SingleOrDefault(e=>e.Kind=="coupledScenario");
            if(coupled!=null)
            {
                if(manifest.Format!="siemens-mock-handover-v4")throw new InvalidDataException("联动场景需要交接v4。");
                var spec=JsonSerializer.Deserialize<MockCoupledSuite>(coupled.Result.GetProperty("specification").GetRawText(),JsonDefaults.Options)!;
                if(!JsonBytes(ReplayCoupled(model,coupled.Result.GetProperty("path").GetString()!,spec)).SequenceEqual(JsonBytes(coupled.Result)))throw new InvalidDataException("联动场景记录与归档模型重放不同。");
            }
            if(HashArchive(path)!=expectedHash)throw new InvalidDataException("核验期间归档发生变化。");
            bool? match=currentVersion==null?(bool?)null:currentVersion==version;
            return new{ok=match!=false,integrityVerified=true,evidenceVersionMatched=true,workspaceMatch=match,contentVersion=version,projectId=model.ProjectId,
                files=actual.Length,resources=model.Resources.Count,sha256=expectedHash,simulation=true,nativeCompileVerified=false,runtimeVerified=false,signatureVerified=false,
                scenarioVerification=scenario==null?"not-run":"passed",scenarioReplayVerified=scenario!=null,
                hmiScenarioVerification=hmiScenario==null?"not-run":"passed",hmiScenarioReplayVerified=hmiScenario!=null,
                coupledScenarioVerification=coupled==null?"not-run":"passed",coupledScenarioReplayVerified=coupled!=null,
                scope="只读校验 ZIP、精确资料与记录版本；未认证来源或真实 PLC。workspaceMatch=null 表示未比较当前工程。"};
        }
        public object VerifyHandover(string archivePath,string expectedArchiveSha256,bool compareCurrentProject)
        {lock(stateGate){if(compareCurrentProject){CheckProject();store.VerifyUnchanged();}return VerifyPackage(archivePath,expectedArchiveSha256,compareCurrentProject?ContentVersion(project):null);}}
    }
}
