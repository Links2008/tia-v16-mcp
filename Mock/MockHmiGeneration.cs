using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockHmiGenerationSpec
    {
        [JsonRequired] public ComfortGenerationResource[] Resources {get;set;}=Array.Empty<ComfortGenerationResource>();
    }
    internal sealed partial class MockSession
    {
        private readonly Dictionary<string,string> generatedHmiVersions=new Dictionary<string,string>(StringComparer.Ordinal);
        public object PreviewHmiGeneration(string hmiId,string expectedContentVersion,string specificationJson)
        {
            lock(stateGate)
            {
                RequireHmi(hmiId);string version=ContentVersion(project);
                if(version!=expectedContentVersion)throw new InvalidOperationException("工程内容版本已变化，请重新读取后生成。");
                if(specificationJson==null||Encoding.UTF8.GetByteCount(specificationJson)>1024*1024)throw new ArgumentException("生成规格必须为不超过1 MiB的JSON。");
                var spec=JsonSerializer.Deserialize<MockHmiGenerationSpec>(specificationJson,JsonDefaults.Options)??throw new ArgumentException("需要生成规格。");
                if(spec.Resources==null||spec.Resources.Length==0||spec.Resources.Length>50||spec.Resources.Any(r=>r==null))throw new ArgumentException("需要1..50个资源。");
                var existing=project.Resources.Where(r=>r.TargetId==hmiId).ToArray();
                var panel=project.Panel;
                foreach(var resource in existing)ComfortV16Package.ValidateProjectResource(resource.Content,panel.Width,panel.Height,simulateGroups:true);
                var target=new ComfortV16Target {DeviceType=panel.DeviceType,Width=panel.Width,Height=panel.Height,
                    ExistingScreens=existing.Where(r=>Parent(r.Path)==MockSamples.Screens).Select(r=>new ComfortV16ExistingScreen{Name=r.Name,Number=uint.Parse(XmlRoot(r).Element("AttributeList")!.Element("Number")!.Value,System.Globalization.CultureInfo.InvariantCulture)}).ToArray(),
                    ExistingTagTables=existing.Where(r=>Parent(r.Path)==MockSamples.HmiTags).Select(r=>r.Name).ToArray(),
                    ExistingTagNames=existing.Where(r=>Parent(r.Path)==MockSamples.HmiTags).SelectMany(r=>XmlRoot(r).Descendants("Hmi.Tag.Tag").Select(t=>t.Element("AttributeList")!.Element("Name")!.Value)).ToArray()};
                var sources=new List<object>();var requests=new List<ComfortResourceSpec>();
                foreach(var request in spec.Resources)
                {
                    if(request.TemplatePath==null||request.TemplatePath.Length>4096)throw new ArgumentException("模板路径无效。");
                    var template=Resource(hmiId,request.TemplatePath);string parent=Parent(template.Path);
                    if(template.Format!="xml"||(parent!=MockSamples.Screens&&parent!=MockSamples.HmiTags))throw new NotSupportedException("模板必须是当前HMI的画面或标签表。");
                    sources.Add(new{template.Path,sha256=TextListDocument.Hash(template.Content)});
                    requests.Add(request.WithTemplate(parent==MockSamples.Screens?"screen":"tagTable", template.Content));
                }
                var generated=ComfortV16Package.Build(new ComfortV16BuildInput {Target=target,TemplateDeviceType=target.DeviceType,
                    Package=new ComfortPackageSpec{Resources=requests.ToArray(),PlcSymbols=PlcSymbols()}},existing.Select(r=>r.Content).ToArray(),simulateGroups:true);
                var files=JsonSerializer.Deserialize<ComfortPackageFile[]>(generated.GetProperty("files").GetRawText(),JsonDefaults.Options)!;
                string specificationHash=TextListDocument.Hash(JsonBytes(spec));
                var report=files.Single(f=>f.Path=="package-report.json");
                report.Content=JsonSerializer.Serialize(new{format="mock-hmi-generation-v1",contentVersion=version,specificationSha256=specificationHash,
                    specification=spec,templates=sources,target,validation=generated.GetProperty("validation"),simulation=true,
                    modelInventoryVerified=true,nativeDeviceVerified=false,nativeCompileVerified=false},JsonDefaults.Options);report.Sha256=TextListDocument.Hash(report.Content);
                if(files.Sum(f=>(long)Encoding.UTF8.GetByteCount(f.Content))>4*1024*1024)throw new ArgumentException("生成包含证据超过4 MiB。");
                var candidate=project.Copy();
                var drawings=new List<object>();
                foreach(var file in files.Where(f=>f.Path.EndsWith("/payload.xml",StringComparison.Ordinal)))
                {
                    string collection=TransferFiles.Xml(file.Content).Root!.Element("Hmi.Screen.Screen")!=null?MockSamples.Screens:MockSamples.HmiTags;
                    candidate.Resources.Add(MockProjectImports.Xml(hmiId,collection,file.Content,panel));
                }
                candidate.Validate();MockProjectImports.ValidateScreenNumbers(candidate.Resources);
                int drawingNumber = 0;
                foreach (var request in spec.Resources.Where(r => r.Grids?.Length > 0 || r.Members.Any(member => member.ChildNames != null)))
                {
                    var screen = candidate.Resources.Single(r => r.TargetId == hmiId && r.Name == request.Name && Parent(r.Path) == MockSamples.Screens);
                    var drawing = JsonSerializer.SerializeToElement(
                        new ClassicXmlDocument(screen.Content).InspectDrawing("zh-CN", TextListDocument.Hash(screen.Content)), JsonDefaults.Options);
                    string? svgPath = null;
                    string? svgHash = null;
                    if (drawing.GetProperty("previewAvailable").GetBoolean())
                    {
                        string svg = drawing.GetProperty("svg").GetString()!;
                        svgPath = store.OwnedPath("artifacts", "drawing-previews", Guid.NewGuid().ToString("N"),
                            (drawingNumber++).ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + ".svg");
                        Directory.CreateDirectory(Path.GetDirectoryName(svgPath)!);
                        byte[] svgBytes = new UTF8Encoding(false, true).GetBytes(svg);
                        using (var output = new FileStream(svgPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                            output.Write(svgBytes, 0, svgBytes.Length);
                        svgHash = TextListDocument.Hash(svgBytes);
                    }
                    drawings.Add(new
                    {
                        screen.Path, sourceSha256 = TextListDocument.Hash(screen.Content), svgPath, svgSha256 = svgHash,
                        issueCounts = drawing.GetProperty("issueCounts"), previewAvailable = drawing.GetProperty("previewAvailable"), nativeRenderVerified = false
                    });
                }
                string directory=store.OwnedPath("artifacts","hmi-generated",Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
                foreach(var file in files.OrderBy(f=>f.Path=="export-index.json"))
                {
                    if(TextListDocument.Hash(file.Content)!=file.Sha256)throw new InvalidDataException("生成文件摘要不一致。");
                    string path=TransferBundle.SafePath(directory,file.Path);Directory.CreateDirectory(Path.GetDirectoryName(path)!);MockProjectStore.RejectLinks(path);
                    byte[] bytes=new UTF8Encoding(false,true).GetBytes(file.Content);using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);output.Write(bytes,0,bytes.Length);
                }
                var preview=JsonSerializer.SerializeToElement(PreviewEngineering("bundle",hmiId,"",ReadEngineering(hmiId,"").Fingerprint,null,"",null,directory,false),JsonDefaults.Options);
                string id=preview.GetProperty("planId").GetString()!;
                foreach(string expired in generatedHmiVersions.Keys.Where(key=>!engineering.ContainsPlan(key)).ToArray())generatedHmiVersions.Remove(expired);
                generatedHmiVersions.Add(id,version);
                return new{planId=id,candidateSha256=preview.GetProperty("candidateSha256").GetString(),contentVersion=version,specificationSha256=specificationHash,
                    templates=sources,target,validation=generated.GetProperty("validation"),drawingPreviews=drawings,nativePreview=preview,sourceDirectory=directory,
                    generatedPackageSha256=new ComfortPackageResult{Files=files}.Sha256,simulation=true,nativeCompileVerified=false,projectChanged=false,projectSaved=false,
                    nextStep="核对候选后调用hmi_apply_object_plan；应用前再次核对完整工程版本。随后诊断、保存、重开，原生验收另行执行。"};
            }
        }
    }
}
