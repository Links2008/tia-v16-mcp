using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed partial class MockSession
    {
        private static string[] Collections(string target) => target == "PLC_1"
            ? new[] { MockSamples.PlcBlocks, MockSamples.PlcTags, MockSamples.PlcSources } : new[] { MockSamples.Screens, MockSamples.HmiTags };
        private static bool Below(string candidate, string scope) => scope.Length == 0 || candidate == scope || candidate.StartsWith(scope + "/", StringComparison.Ordinal);
        private static string Parent(string path) => path.LastIndexOf('/') < 0 ? "" : path.Substring(0, path.LastIndexOf('/'));
        private MockProjectResource Resource(string target, string path, MockProjectState? state = null) => (state ?? project).Resources.SingleOrDefault(r => r.TargetId == target && r.Path == path) ?? throw new KeyNotFoundException("未知模拟资源路径: " + path);
        private static XElement XmlRoot(MockProjectResource resource) => TransferFiles.Xml(resource.Content).Root!.Elements().Single(e => e.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal) || e.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal));
        private static EngineeringValue Value(string name, string value, bool editable = false, string type = "System.String") => new EngineeringValue { Name = name, Value = value, Type = type, Editable = editable };
        public EngineeringSnapshot ReadEngineering(string targetId, string path)
        {
            Target(targetId); if (path == null) throw new ArgumentException("资源路径不能为 null。");
            return Snapshot(targetId, path, project);
        }
        private static EngineeringSnapshot Snapshot(string targetId, string path, MockProjectState source)
        {
            var resource = source.Resources.SingleOrDefault(r => r.TargetId == targetId && r.Path == path);
            var snapshot = new EngineeringSnapshot { TargetId = targetId, Path = path, CanExport = true };
            if (resource != null)
            {
                snapshot.NativeType = resource.NativeType;
                var attributes = new List<EngineeringValue> { Value("ContentSha256", TextListDocument.Hash(resource.Content)), Value("IsConsistent", resource.IsConsistent ? "true" : "false", type: "System.Boolean") };
                if (resource.Format == "scl") { attributes.Add(Value("Name", resource.Name)); attributes.Add(Value("SourceCode", resource.Content, true)); }
                else foreach (var field in XmlRoot(resource).Element("AttributeList")?.Elements().Where(e => !e.HasElements) ?? Enumerable.Empty<XElement>())
                {
                    bool editable = !new[] { "Name", "Number", "ProgrammingLanguage", "MemoryLayout" }.Contains(field.Name.LocalName);
                    string type = int.TryParse(field.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ? "System.Int32" : field.Value == "true" || field.Value == "false" ? "System.Boolean" : "System.String";
                    attributes.Add(Value(field.Name.LocalName, field.Value, editable, type));
                }
                if (attributes.GroupBy(a => a.Name, StringComparer.Ordinal).Any(g => g.Count() > 1)) throw new InvalidDataException("资源属性重名，不能生成无歧义快照。");
                snapshot.Attributes = attributes.ToArray(); return snapshot;
            }
            string[] collections = Collections(targetId);
            bool collection = collections.Contains(path, StringComparer.Ordinal);
            if (path.Length != 0 && !collection && !collections.Any(c => Parent(c) == path)) throw new KeyNotFoundException("未知模拟组合路径: " + path);
            snapshot.NativeType = targetId == "PLC_1" ? "Siemens.Engineering.SW.PlcSoftware" : "Siemens.Engineering.Hmi.HmiTarget";
            snapshot.CanImport = collection;
            var contained = source.Resources.Where(r => r.TargetId == targetId && Below(r.Path, path)).OrderBy(r => r.Path, StringComparer.Ordinal).ToArray();
            snapshot.Attributes = new[] { Value("Name", path.Length == 0 ? targetId : path.Split('/').Last()), Value("SubtreeSha256", TextListDocument.Hash(JsonSerializer.Serialize(contained, JsonDefaults.Options))) };
            snapshot.Children = collection ? contained.Select(r => new EngineeringChild { Path = r.Path, Label = r.Name, NativeType = r.NativeType }).ToArray()
                : collections.Where(c => path.Length == 0 || Parent(c) == path).Select(c => path.Length == 0 ? Parent(c) : c).Distinct().Select(c => new EngineeringChild { Path = c, Label = c.Split('/').Last().Substring(2), NativeType = "Mock.Composition" }).ToArray();
            return snapshot;
        }
        public object ReadEngineeringObject(string targetId, string path)
        {
            var state = ReadEngineering(targetId, path); return new { fingerprint = state.Fingerprint, state, backend = "mock", fingerprintScope = "模拟目标子树内容及标量属性。" };
        }
        public object ReadPlcObject(string plcId, string path) { RequirePlc(plcId); return ReadEngineeringObject(plcId, path); }
        private void RequirePlc(string target) { Target(target); if (target != "PLC_1") throw new ArgumentException("需要模拟 PLC 目标。"); }
        private void RequireHmi(string target) { Target(target); if (target != "HMI_1") throw new ArgumentException("需要模拟经典 HMI 目标。"); }
        public object ListPlcs()
        {
            CheckProject(); return new { plcs = new[] { new { plcId = "PLC_1", name = "PLC_1", family = "plc", onlineState = "Offline", synthetic = true } } };
        }
        public object ReadPlcResource(string plcId, string path)
        {
            RequirePlc(plcId); var resource = Resource(plcId, path); var state = ReadEngineering(plcId, path);
            return new { plcId, path, fingerprint = state.Fingerprint, contentSha256 = TextListDocument.Hash(resource.Content),
                xml = resource.Format == "xml" ? resource.Content : null, sourceCode = resource.Format == "scl" ? resource.Content : null,
                sourceLanguage = resource.Format == "scl" ? "SCL" : null, simulation = true, nativeCompileVerified = false };
        }
        public object ListScreens(string hmiId)
        {
            RequireHmi(hmiId); return new { hmiId, family = "classic", screens = project.Resources.Where(r => r.TargetId == hmiId && Parent(r.Path) == MockSamples.Screens).Select(r => new { name = r.Name, screenPath = r.Path }).ToArray() };
        }
        public object ListScreenItems(string hmiId, string screenPath)
        {
            RequireHmi(hmiId); var resource = Resource(hmiId, screenPath);
            if (resource.NativeType != "Siemens.Engineering.Hmi.Screen.Screen") throw new ArgumentException("目标不是模拟画面。");
            return new { hmiId, screenPath, items = XmlRoot(resource).Descendants().Where(e => (string?)e.Attribute("CompositionName") == "ScreenItems").Select(e => new {
                name = ClassicXmlDocument.ObjectNameField(e)?.Value, nativeType = e.Name.LocalName,
                xmlSelector = "//*[@ID='" + (string?)e.Attribute("ID") + "']", inspectionOnly = true
            }).ToArray() };
        }
        public object ExportEngineeringObject(string targetId, string path)
        {
            string destination = store.OwnedPath("artifacts", "exports", Guid.NewGuid().ToString("N"));
            return ExportEngineering(targetId, path, destination, true);
        }
        public object ExportPlcObjects(string plcId, string path) { RequirePlc(plcId); return ExportEngineeringObject(plcId, path); }
        public object ExportEngineering(string targetId, string path, string directory, bool requireComplete)
        {
            var snapshot = ReadEngineering(targetId, path);
            string destination = store.OwnedPath(Path.GetRelativePath(store.Workspace, directory));
            if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any()) throw new IOException("导出目录必须为空。");
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "object.json"), JsonSerializer.Serialize(snapshot, JsonDefaults.Options), new UTF8Encoding(false));
            var entries = new List<TransferResource>(); int index = 0;
            foreach (var resource in project.Resources.Where(r => r.TargetId == targetId && Below(r.Path, path)).OrderBy(r => r.Path, StringComparer.Ordinal))
            {
                string relative = "objects/" + (index++).ToString("D5", CultureInfo.InvariantCulture) + "/native";
                string folder = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar)); Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, resource.Format == "xml" ? "resource.xml" : "resource.scl"), resource.Content, new UTF8Encoding(false));
                entries.Add(new TransferResource { Path = resource.Path, ImportPath = Parent(resource.Path), NativeType = resource.NativeType, SourceDirectory = relative });
            }
            File.WriteAllText(Path.Combine(destination, "export-index.json"), JsonSerializer.Serialize(new { format = "tia-engineering-export-v1", targetId, path, entries, failures = Array.Empty<object>(), simulation = true }, JsonDefaults.Options), new UTF8Encoding(false));
            var files = TransferFiles.Inventory(destination);
            return new { targetId, path, artifactDirectory = destination, files, sha256 = TransferFiles.Hash(files), exportedResources = entries.Count, complete = true,
                scope = "模拟工程快照与精确内容文件；不是 Siemens 归档。", simulation = true, nativeCompileVerified = false };
        }
    }
}
