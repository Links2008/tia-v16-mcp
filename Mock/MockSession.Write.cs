using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed partial class MockSession
    {
        public object PreviewEngineering(string action, string targetId, string path, string fingerprint, EngineeringEdit[]? edits, string nativeType, CreationArgument[]? arguments, string sourceDirectory, bool overwrite)
        {
            Target(targetId);
            if (!new[] { "edit", "import", "bundle", "source" }.Contains(action, StringComparer.Ordinal)) throw Unsupported();
            return engineering.Preview(action, targetId, path, fingerprint, edits, nativeType, arguments, sourceDirectory, overwrite);
        }
        public object ApplyEngineeringPlan(string planId, string candidateSha256) { CheckProject(); return engineering.Apply(planId, candidateSha256); }
        public object PreviewEngineeringBatch(EngineeringBatchItem[] items)
        {
            CheckProject();
            return engineering.PreviewBatch(items, item => {
                if (item.Family == "plc") RequirePlc(item.TargetId); else RequireHmi(item.TargetId);
                return PreviewEngineering(item.Action, item.TargetId, item.Path, item.ExpectedFingerprint, item.Edits, "", null, item.SourceDirectory, item.Overwrite);
            });
        }
        public object PreviewPlc(string action, string plcId, string path, string fingerprint, EngineeringEdit[]? edits, string nativeType, CreationArgument[]? arguments, string sourceDirectory, bool overwrite)
        {
            RequirePlc(plcId); return PreviewEngineering(action, plcId, path, fingerprint, edits, nativeType, arguments, sourceDirectory, overwrite);
        }
        public object PreviewPlcXmlImport(string plcId, string path, string fingerprint, string candidateXml, bool overwrite)
        {
            RequirePlc(plcId); MockProjectImports.Xml(plcId, path, candidateXml, project.Panel);
            string directory = store.OwnedPath("artifacts", "input-candidates", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "payload.xml"), candidateXml, new UTF8Encoding(false));
            return PreviewPlc("import", plcId, path, fingerprint, null, "", null, directory, overwrite);
        }
        public object PreviewPlcSource(string plcId, string fingerprint, string name, string language, string code, bool allowBlockReplacement)
        {
            RequirePlc(plcId);
            if (language != "SCL") throw new NotSupportedException("本模拟源生成只支持 SCL 声明结构；没有 STL 执行引擎。");
            var input = new PlcSourceInput { Name = name, Language = language, Code = code, AllowBlockReplacement = allowBlockReplacement }; input.Validate(); MockProjectImports.Source(code);
            string directory = store.OwnedPath("artifacts", "input-candidates", Guid.NewGuid().ToString("N")); PlcSourceFiles.Write(directory, input);
            return PreviewPlc("source", plcId, "", fingerprint, null, "", null, directory, true);
        }
        public object ValidateImport(EngineeringPlan plan)
        {
            var resources = Imports(plan);
            return new { resources = resources.Select(r => new { r.Path, r.Name, r.NativeType, r.Format, sha256 = TextListDocument.Hash(r.Content) }).ToArray(), simulation = true, nativeImportAccepted = false };
        }
        private MockProjectResource DirectoryResource(string target, string collection, string directory, string? externalSourceName = null)
        {
            var files = TransferFiles.Inventory(directory);
            if (files.Length != 1) throw new NotSupportedException("模拟资源导入仅接受单个 XML/SCL 文件，不处理图形 sidecar。");
            string file = TransferBundle.SafePath(directory, files[0].Path);
            string text = File.ReadAllText(file, new UTF8Encoding(false, true));
            if (Path.GetExtension(file).Equals(".xml", StringComparison.OrdinalIgnoreCase)) return MockProjectImports.Xml(target, collection, text, project.Panel);
            if (Path.GetExtension(file).Equals(".scl", StringComparison.OrdinalIgnoreCase) && target == "PLC_1")
                return MockProjectImports.SourceResource(target, collection, text, externalSourceName ?? Path.GetFileNameWithoutExtension(file));
            throw new NotSupportedException("资源格式与所选模拟组合不一致。");
        }
        private MockProjectResource[] Imports(EngineeringPlan plan)
        {
            Target(plan.Before.TargetId); string directory = Path.Combine(plan.Directory, "candidate-files");
            var resources = new List<MockProjectResource>();
            if (plan.Action == "source")
            {
                RequirePlc(plan.Before.TargetId);
                if (plan.Before.Path != "") throw new ArgumentException("源生成需要 PLC 根快照。");
                var source = PlcSourceFiles.Read(directory);
                if (source.Language != "SCL") throw Unsupported();
                resources.Add(MockProjectImports.Source(source.Code));
                var external = MockSamples.Resource("PLC_1", MockSamples.PlcSources, source.Name, "Siemens.Engineering.SW.ExternalSources.ExternalSource", "scl", source.Code);
                if (project.Resources.Any(r => r.TargetId == external.TargetId && r.Path.Equals(external.Path, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("外部源名称已存在，请使用新的 sourceName。");
                resources.Add(external);
            }
            else if (plan.Action == "import") resources.Add(DirectoryResource(plan.Before.TargetId, plan.Before.Path, directory));
            else if (plan.Action == "bundle")
            {
                foreach (var entry in TransferBundle.Read(directory))
                {
                    if (!Below(entry.ImportPath, plan.Before.Path) || !Collections(plan.Before.TargetId).Contains(entry.ImportPath, StringComparer.Ordinal)) throw new ArgumentException("导入包超出选中子树或使用未支持的模拟文件夹。");
                    string identityPrefix = entry.ImportPath + "/n:";
                    if (!entry.Path.StartsWith(identityPrefix, StringComparison.Ordinal)) throw new ArgumentException("导入清单缺少明确资源身份。");
                    string manifestName = Uri.UnescapeDataString(entry.Path.Substring(identityPrefix.Length));
                    var resource = DirectoryResource(plan.Before.TargetId, entry.ImportPath, TransferBundle.SafePath(directory, entry.SourceDirectory), manifestName);
                    if (resource.Path != entry.Path || resource.NativeType != entry.NativeType) throw new ArgumentException("导入包清单身份与文件内容不一致。");
                    resources.Add(resource);
                }
            }
            else throw Unsupported();
            if (resources.GroupBy(r => r.TargetId + "\n" + r.Path, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) throw new ArgumentException("候选包含重复资源。");
            if (!plan.Overwrite && resources.Any(r => project.Resources.Any(old => old.TargetId == r.TargetId && old.Path.Equals(r.Path, StringComparison.OrdinalIgnoreCase)))) throw new InvalidOperationException("目标资源已存在；需要明确 overwrite。");
            MockProjectImports.ValidateScreenNumbers(project.Resources.Where(old => !resources.Any(r => old.TargetId == r.TargetId && old.Path.Equals(r.Path, StringComparison.OrdinalIgnoreCase))).Concat(resources));
            return resources.ToArray();
        }
        private readonly object stateGate = new object();
        public object ApplyEngineering(EngineeringPlan plan)
        {
            lock (stateGate)
            {
                if(generatedHmiVersions.TryGetValue(Path.GetFileName(plan.Directory),out var version)&&ContentVersion(project)!=version)
                    throw new InvalidOperationException("生成预览后PLC/HMI工程内容已变化，必须重新生成候选。");
                var current = ReadEngineering(plan.Before.TargetId, plan.Before.Path);
                if (current.Fingerprint != plan.Before.Fingerprint) throw new InvalidOperationException("预览后模拟工程已变化，请重新读取。");
                if (plan.Action != "edit")
                {
                    string baseline = Path.Combine(plan.Directory, "apply-baseline"); ExportEngineering(plan.Before.TargetId, plan.Before.Path, baseline, true);
                    if (TransferFiles.SemanticHash(baseline) != plan.BaselineHash) throw new InvalidOperationException("预览后模拟内容基线已变化。");
                }
                var next = project.Copy();
                MockProjectResource[] changed;
                if (plan.Action == "edit") changed = new[] { EditResource(next, plan) };
                else
                {
                    changed = Imports(plan);
                    foreach (var resource in changed)
                    {
                        next.Resources.RemoveAll(r => r.TargetId == resource.TargetId && r.Path.Equals(resource.Path, StringComparison.OrdinalIgnoreCase));
                        next.Resources.Add(resource);
                    }
                }
                next.Revision = checked(project.Revision + 1); next.Validate();
                MockProjectImports.ValidateScreenNumbers(next.Resources);
                var readback = changed.Select(r => Snapshot(r.TargetId, r.Path, next)).ToArray();
                foreach (var resource in changed)
                    if (TextListDocument.Hash(Resource(resource.TargetId, resource.Path, next).Content) != TextListDocument.Hash(resource.Content)) throw new InvalidOperationException("模拟内容读回不一致，未提交。");
                if (plan.Action == "edit" && plan.Candidate!.Attributes.Where(a => a.Editable).Any(expected => readback[0].Attributes.Single(a => a.Name == expected.Name).Value != expected.Value)) throw new InvalidOperationException("模拟属性读回不一致，未提交。");
                // 所有解析、基线、读回校验完成后才替换唯一状态引用。
                project = next; modified = true;
                return new { simulation = true, nativeCompileVerified = false, readbackVerified = true, resources = readback, projectSaved = false, revision = project.Revision };
            }
        }
        private MockProjectResource EditResource(MockProjectState next, EngineeringPlan plan)
        {
            var resource = Resource(plan.Before.TargetId, plan.Before.Path, next);
            var expected = plan.Candidate ?? throw new ArgumentException("编辑计划缺少候选快照。");
            if (resource.Format == "scl")
            {
                string code = expected.Attributes.Single(a => a.Name == "SourceCode").Value;
                var parsed = MockProjectImports.Source(code);
                bool externalSource = resource.NativeType == "Siemens.Engineering.SW.ExternalSources.ExternalSource" && Parent(resource.Path) == MockSamples.PlcSources;
                if (!externalSource && (parsed.Name != resource.Name || parsed.NativeType != resource.NativeType)) throw new ArgumentException("标量编辑不能改变源代码块身份。");
                // 外部源是独立文本对象；编辑只更新源内容，不隐式重新生成任何块。
                resource.Content = code;
            }
            else
            {
                var document = TransferFiles.Xml(resource.Content);
                var root = document.Root!.Elements().Single(e => "Siemens.Engineering." + e.Name == resource.NativeType);
                foreach (var value in expected.Attributes.Where(a => a.Editable))
                {
                    var field = root.Element("AttributeList")!.Elements().Single(e => e.Name.LocalName == value.Name && !e.HasElements);
                    field.Value = value.Value;
                }
                string xml = document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
                var parsed = MockProjectImports.Xml(resource.TargetId, Parent(resource.Path), xml, next.Panel);
                if (parsed.Path != resource.Path || parsed.NativeType != resource.NativeType) throw new ArgumentException("标量编辑改变了资源身份。");
                resource.Content = xml;
            }
            resource.IsConsistent = false; return resource;
        }
        public object Save(string expectedProjectPath)
        {
            lock (stateGate)
            {
                CheckProject(); ExpectedProject(expectedProjectPath); store.Save(project); modified = false;
                var result = new { projectPath = store.ProjectPath, projectSaved = true, revision = project.Revision, simulation = true, nativeCompileVerified = false,
                    projectFileSha256=TextListDocument.Hash(File.ReadAllBytes(store.ProjectPath)) };
                RememberEvidence("save","project",result);return result;
            }
        }
        public object Reopen(string expectedProjectPath)
        {
            lock (stateGate)
            {
                CheckProject(); ExpectedProject(expectedProjectPath);
                if (modified) throw new InvalidOperationException("存在未保存的模拟修改；先明确保存，重新打开不会隐式丢弃。");
                var loaded = store.Load(requireSaved: true); project = loaded; InvalidatePreviews(); return Status();
            }
        }
        public object Archive(string expectedProjectPath)
        {
            lock (stateGate)
            {
                CheckProject(); ExpectedProject(expectedProjectPath);
                string destination = store.OwnedPath("archives", DateTime.UtcNow.ToString("yyyyMMddTHHmmssfff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N") + ".mock-tia.json");
                store.Save(project, destination);
                return new { projectPath = store.ProjectPath, archivePath = destination, sha256 = TextListDocument.Hash(File.ReadAllBytes(destination)), bytes = new FileInfo(destination).Length,
                    format = "mock-state-json", projectSaved = false, simulation = true, nativeCompileVerified = false };
            }
        }
    }
}
