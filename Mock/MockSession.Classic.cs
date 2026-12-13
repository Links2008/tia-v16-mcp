using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed partial class MockSession
    {
        private static object ClassicResult(object value)
        {
            var result = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(value, JsonDefaults.Options), JsonDefaults.Options)!;
            result["simulation"] = JsonSerializer.SerializeToElement(true);
            result["nativeCompileVerified"] = JsonSerializer.SerializeToElement(false);
            return result;
        }
        private MockProjectResource ClassicCandidate(string target, string path, string xml)
        {
            var resource = MockProjectImports.Xml(target, Parent(path), xml, project.Panel);
            if (resource.Path != path) throw new InvalidOperationException("经典资源的名称和路径不能通过 XML 编辑更改。");
            var document = TransferFiles.Xml(xml); var root = document.Root!.Elements().Single(e => e.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal));
            if (document.Descendants().Attributes().Any(a => a.Name.LocalName == "UId")
                || document.Descendants().Any(e => string.Equals((string?)e.Attribute("external"), "path", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("模拟经典资源编辑只支持独立 XML；不接受 UId 格式或外部附件。");
            NativeXmlIds.Normalize(new XDocument(document)); NativeXmlIds.VerifyReferences(root, document);
            return resource;
        }
        private ClassicResource ExportClassic(MockProjectResource resource, string category)
        {
            byte[] bytes = new UTF8Encoding(false, true).GetBytes(resource.Content);
            if (bytes.Length > 4 * 1024 * 1024) throw new ArgumentException("模拟经典 XML 超过 4 MiB。");
            string directory = store.OwnedPath("artifacts", category, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory); MockProjectStore.RejectLinks(directory);
            string file = store.OwnedPath(Path.GetRelativePath(store.Workspace, Path.Combine(directory, "resource.xml")));
            using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) output.Write(bytes, 0, bytes.Length);
            return new ClassicResource { HmiId = resource.TargetId, Path = resource.Path, Directory = directory, XmlFile = "resource.xml", Editable = true };
        }
        public ClassicResource ReadClassicResource(string hmiId, string path)
        {
            lock (stateGate)
            {
                RequireHmi(hmiId); var resource = Resource(hmiId, path);
                if (resource.Format != "xml") throw new NotSupportedException("目标不是模拟经典 XML 资源。");
                var parsed = ClassicCandidate(hmiId, path, resource.Content);
                if (parsed.Name != resource.Name || parsed.NativeType != resource.NativeType) throw new InvalidDataException("模拟资源元数据与 XML 不一致。");
                return ExportClassic(resource, "classic-exports");
            }
        }
        public object ReadClassicXml(string hmiId, string path)
        {
            lock (stateGate) { RequireHmi(hmiId); return ClassicResult(classic.Read(hmiId, path)); }
        }
        public object PreviewClassicXml(string hmiId, string path, string fingerprint, ClassicXmlEdit[] edits)
        {
            lock (stateGate) { RequireHmi(hmiId); return ClassicResult(classic.Preview(hmiId, path, fingerprint, edits)); }
        }
        public object PreviewClassicBehaviors(string hmiId, string path, string fingerprint, ClassicBehaviorChange[] changes)
        {
            lock (stateGate) { RequireHmi(hmiId); return ClassicResult(classic.PreviewBehaviors(hmiId, path, fingerprint, changes)); }
        }
        public object ApplyClassicXml(string planId, string candidateSha256)
        {
            lock (stateGate) { CheckProject(); return ClassicResult(classic.Apply(planId, candidateSha256)); }
        }
        public void ImportClassicResource(ClassicResource before, string candidateDirectory, string expectedFingerprint)
        {
            lock (stateGate)
            {
                if (before == null || before.XmlFile != "resource.xml") throw new ArgumentException("需要本模拟宿主导出的单 XML 资源。");
                RequireHmi(before.HmiId);
                var fresh = ReadClassicResource(before.HmiId, before.Path);
                if (fresh.Fingerprint != expectedFingerprint) throw new InvalidOperationException("模拟画面在预览后已变化，请重新读取。");
                string directory = store.OwnedPath(Path.GetRelativePath(store.Workspace, candidateDirectory));
                if (!Directory.Exists(directory) || Directory.GetDirectories(directory).Length != 0) throw new ArgumentException("候选目录必须是工作区中的独立 XML 目录。");
                var files = Directory.GetFiles(directory);
                if (files.Length != 1 || Path.GetFileName(files[0]) != "resource.xml") throw new ArgumentException("只允许一个 resource.xml，不接受附加文件。");
                string file = store.OwnedPath(Path.GetRelativePath(store.Workspace, files[0]));
                if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new ArgumentException("候选经典 XML 超过 4 MiB。");
                string candidateHash = TransferFiles.SemanticHash(directory);
                string xml = NativeXmlValidation.Read(File.ReadAllBytes(file));
                var candidate = ClassicCandidate(before.HmiId, before.Path, xml);
                var original = Resource(before.HmiId, before.Path);
                if (candidate.Name != original.Name || candidate.NativeType != original.NativeType) throw new InvalidOperationException("候选资源身份与原资源不一致。");
                var next = project.Copy();
                int index = next.Resources.FindIndex(r => r.TargetId == before.HmiId && r.Path == before.Path);
                next.Resources[index] = candidate;
                var readback = ExportClassic(Resource(before.HmiId, before.Path, next), "classic-readback");
                if (readback.Fingerprint != candidateHash || TransferFiles.SemanticHash(directory) != candidateHash)
                    throw new InvalidOperationException("模拟导入读回或候选文件已变化，事务未提交。");
                next.Revision = checked(project.Revision + 1); next.Validate();
                MockProjectImports.ValidateScreenNumbers(next.Resources);
                project = next; modified = true;
            }
        }
        public object PreviewExtension(string module, string operation, string targetId, string path, string fingerprint, JsonElement arguments)
        {
            lock (stateGate)
            {
                CheckProject();
                if (module != "comfort") throw new NotSupportedException("模拟扩展预览仅实现 comfort 经典 XML 路径。");
                RequireHmi(targetId);
                var descriptor = FeatureOperations.Describe(module).SingleOrDefault(item => item.Name == operation);
                if (descriptor == null || !descriptor.Preview || descriptor.Route != "classicXml")
                    throw new NotSupportedException("该操作没有已实现的模拟经典 XML 预览路径。");
                if (arguments.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(arguments.GetRawText()) > 4 * 1024 * 1024)
                    throw new ArgumentException("扩展参数必须为不超过 4 MiB 的 JSON 对象。");
                JsonElement generated = default;
                var preview = classic.PreviewTransformed(targetId, path, fingerprint,
                    xml => {
                        generated = FeatureOperations.Execute(module, operation, ExtensionWire.Json(new { snapshot = xml, arguments }));
                        return generated.GetProperty("candidateXml").GetString()!;
                    }, new Func<object>(() => new { module, operation, arguments, changes = generated.GetProperty("changes") }));
                var native = JsonSerializer.SerializeToElement(preview, JsonDefaults.Options);
                string id = native.GetProperty("planId").GetString()!, hash = native.GetProperty("candidateSha256").GetString()!;
                extensionRoutes.Prune((pendingId, _) => classic.ContainsPlan(pendingId));
                extensionRoutes.Add(id, new ExtensionPlanBinding { Module = module, Generation = "mock", Route = "classicXml", Hash = hash,
                    ExpiresUtc = native.GetProperty("expiresUtc").GetDateTime() });
                return new { planId = id, candidateSha256 = hash, module, operation, nativePreview = native, projectSaved = false,
                    simulation = true, nativeCompileVerified = false };
            }
        }
        public object ApplyExtension(string id, string hash)
        {
            lock (stateGate)
            {
                CheckProject();
                extensionRoutes.Take(id, hash, _ => "mock");
                return ApplyClassicXml(id, hash);
            }
        }
    }
}
