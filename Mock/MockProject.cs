using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockProjectState
    {
        [JsonRequired] public string Format { get; set; } = "siemens-mcp-mock-project-v1";
        [JsonRequired] public string Name { get; set; } = "V16 模拟工程";
        [JsonRequired] public string ProjectId { get; set; } = Guid.NewGuid().ToString("N");
        [JsonRequired] public long Revision { get; set; }
        [JsonRequired] public List<MockProjectResource> Resources { get; set; } = new List<MockProjectResource>();
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public MockHmiProgram? HmiInteractions { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PanelModel { get; set; }
        internal MockPanel Panel => MockPanel.Get(PanelModel);
        internal MockProjectState Copy() => JsonSerializer.Deserialize<MockProjectState>(JsonSerializer.Serialize(this, JsonDefaults.Options), JsonDefaults.Options)!;
        internal void Validate()
        {
            if(HmiInteractions!=null)MockHmiInteractionModel.ValidateShape(HmiInteractions);
            if (Format != "siemens-mcp-mock-project-v1" || Resources == null || Resources.Count > 2000 || Revision < 0 || !Guid.TryParseExact(ProjectId, "N", out _) || string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException("文件不是受支持的模拟工程。");
            if (Resources.Any(r => r == null || !new[] { "PLC_1", "HMI_1" }.Contains(r.TargetId) || string.IsNullOrWhiteSpace(r.Name) || r.Path == null || r.Content == null || r.Content.Length > 4 * 1024 * 1024
                || !new[] { "xml", "scl" }.Contains(r.Format) || string.IsNullOrEmpty(r.NativeType))) throw new InvalidDataException("模拟工程资源无效或超过大小限制。");
            if (Resources.Sum(r => (long)r.Content.Length) > 16 * 1024 * 1024 || Resources.GroupBy(r => r.TargetId + "\n" + r.Path, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1)) throw new InvalidDataException("模拟工程有重复资源或内容超过限制。");
        }
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class MockProjectResource
    {
        [JsonRequired] public string TargetId { get; set; } = "";
        [JsonRequired] public string Path { get; set; } = "";
        [JsonRequired] public string Name { get; set; } = "";
        [JsonRequired] public string NativeType { get; set; } = "";
        [JsonRequired] public string Format { get; set; } = "xml";
        [JsonRequired] public string Content { get; set; } = "";
        [JsonRequired] public bool IsConsistent { get; set; }
    }
    internal sealed class MockProjectStore : IDisposable
    {
        internal string Workspace { get; }
        internal string ProjectPath { get; }
        private readonly FileStream ownership;
        private readonly MockPanel? requestedPanel;
        private string? loadedProjectHash;
        internal MockProjectStore(string workspace, MockPanel? panel = null)
        {
            requestedPanel = panel;
            if (string.IsNullOrWhiteSpace(workspace) || !System.IO.Path.IsPathRooted(workspace)) throw new ArgumentException("模拟 workspace 必须是明确的绝对目录。");
            Workspace = System.IO.Path.GetFullPath(workspace).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            RejectLinks(Workspace); Directory.CreateDirectory(Workspace); RejectLinks(Workspace);
            ProjectPath = System.IO.Path.Combine(Workspace, "project.mock-tia.json");
            string lockPath = System.IO.Path.Combine(Workspace, ".mock-tia.lock"); RejectLinks(lockPath);
            ownership = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        internal static void RejectLinks(string path)
        {
            for (string? current = System.IO.Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = System.IO.Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("模拟工作区不能经过符号链接或 junction。");
        }
        internal string OwnedPath(params string[] parts)
        {
            string result = System.IO.Path.GetFullPath(System.IO.Path.Combine(new[] { Workspace }.Concat(parts).ToArray()));
            string prefix = Workspace + System.IO.Path.DirectorySeparatorChar;
            if (!result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("模拟文件路径超出显式工作区。");
            RejectLinks(result); return result;
        }
        internal MockProjectState Load(bool requireSaved = false)
        {
            RejectLinks(ProjectPath);
            if (!File.Exists(ProjectPath))
            {
                if (requireSaved) throw new FileNotFoundException("模拟工程尚未保存，无法重新打开。", ProjectPath);
                loadedProjectHash = null;
                return MockSamples.CreateProject(requestedPanel);
            }
            if (new FileInfo(ProjectPath).Length > 32 * 1024 * 1024) throw new InvalidDataException("模拟工程文件超过 32 MiB。");
            byte[] bytes = File.ReadAllBytes(ProjectPath);
            if (bytes.Length > 32 * 1024 * 1024) throw new InvalidDataException("模拟工程文件超过 32 MiB。");
            using var reader = new StreamReader(new MemoryStream(bytes, false), new UTF8Encoding(false, true), true);
            var state = JsonSerializer.Deserialize<MockProjectState>(reader.ReadToEnd(), JsonDefaults.Options) ?? throw new InvalidDataException("模拟工程内容为空。");
            state.Validate();
            try
            {
                var panel = state.Panel;
                if (requestedPanel != null && panel != requestedPanel)
                    throw new ArgumentException("启动时选择的面板与已保存工程不同，请使用工程记录的型号或省略 --panel。");
                foreach (var resource in state.Resources) MockProjectImports.ValidateStoredResource(resource, panel);
                MockProjectImports.ValidateScreenNumbers(state.Resources);
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is NotSupportedException || error is System.Xml.XmlException)
            { throw new InvalidDataException("模拟工程资源内容或身份不一致。", error); }
            loadedProjectHash = TextListDocument.Hash(bytes); return state;
        }
        internal void VerifyUnchanged() => RequireUnchangedProject();
        private void RequireUnchangedProject()
        {
            RejectLinks(ProjectPath); string? current = null;
            if (File.Exists(ProjectPath))
            {
                using var stream = File.OpenRead(ProjectPath); using var hash = SHA256.Create();
                current = BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
            if (current != loadedProjectHash) throw new IOException("模拟工程文件被外部修改、创建或删除；保存已取消。请先核对磁盘文件，必要时归档当前修改再重新打开。");
        }
        internal void Save(MockProjectState state, string? destination = null)
        {
            state.Validate(); string target = destination ?? ProjectPath;
            string owned = OwnedPath(System.IO.Path.GetRelativePath(Workspace, target));
            if (!owned.EndsWith(".mock-tia.json", StringComparison.OrdinalIgnoreCase)) throw new IOException("只保存明确的 .mock-tia.json 模拟状态。");
            bool projectFile = string.Equals(owned, ProjectPath, StringComparison.OrdinalIgnoreCase);
            if (projectFile) RequireUnchangedProject();
            string json = JsonSerializer.Serialize(state, JsonDefaults.Options);
            byte[] bytes = new UTF8Encoding(false).GetBytes(json);
            if (bytes.Length > 32 * 1024 * 1024) throw new InvalidDataException("模拟工程序列化超过 32 MiB。");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(owned)!); RejectLinks(owned);
            string temporary = owned + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes, 0, bytes.Length); output.Flush(true); }
                // 写临时文件后再次核对，防止覆盖已观察到的外部修改。
                if (projectFile) RequireUnchangedProject();
                if (projectFile && loadedProjectHash != null) File.Replace(temporary, owned, null); else File.Move(temporary, owned);
                if (projectFile) loadedProjectHash = TextListDocument.Hash(bytes);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        public void Dispose() => ownership.Dispose();
    }
}
