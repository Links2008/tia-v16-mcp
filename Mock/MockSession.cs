using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SiemensMCPServer.Mcp;
using TiaOpenness.Core.Mock;

namespace SiemensMCPServer.Mock
{
    internal sealed partial class MockSession : IHmiSession, IEngineeringBackend, IClassicResourceBackend, IHandoverSession, IScenarioSession, IHmiGenerationSession, IHmiInteractionSession, ICoupledScenarioSession
    {
        private readonly MockProjectStore store;
        private readonly MockTiaSession catalog = new MockTiaSession();
        private MockProjectState project;
        private EngineeringWorkflow engineering = null!;
        private ClassicXmlWorkflow classic = null!;
        private readonly ExtensionPlanStore extensionRoutes = new ExtensionPlanStore();
        private bool attached, modified, disposed;
        internal MockSession(string workspace, MockPanel? panel = null)
        {
            store = new MockProjectStore(workspace, panel);
            try { project = store.Load(); InvalidatePreviews(); }
            catch { store.Dispose(); throw; }
        }
        public void InvalidatePreviews()
        {
            engineering = new EngineeringWorkflow(this, store.OwnedPath("artifacts", "engineering-plans"));
            classic = new ClassicXmlWorkflow(this, store.OwnedPath("artifacts", "classic-plans")); extensionRoutes.Clear(); generatedHmiVersions.Clear(); hmiInteractionPlans.Clear();
        }
        public object ListProcesses() => new[] { new { processId = -16, projectPath = store.ProjectPath, synthetic = true, backend = "mock" } };
        public object Attach(int processId, string expectedProjectPath)
        {
            if (disposed) throw new ObjectDisposedException(nameof(MockSession));
            if (processId != -16) throw new ArgumentException("只接受 ListProcesses 返回的 synthetic processId=-16。");
            ExpectedProject(expectedProjectPath);
            // 复用上游设备目录和会话模型；完整资源内容由本模拟工程状态负责。
            catalog.Connect(false, false, "16.0"); catalog.OpenProject(store.ProjectPath); attached = true; InvalidatePreviews(); return Status();
        }
        public object Status()
        {
            var devices = attached ? catalog.ListDevices() : Array.Empty<TiaOpenness.Contracts.Models.DeviceInfo>();
            var panel = project.Panel;
            return new { backend = "mock", simulation = true, nativeCompileVerified = false, attached, processId = -16,
                projectPath = store.ProjectPath, projectModified = modified, revision = project.Revision, projectId = project.ProjectId, contentVersion = ContentVersion(project),
                hmis = devices.Where(d => d.Category == "Hmi").Select(d => new { hmiId = d.Id, label = "合成 V16 Comfort", name = d.Name, family = "classic", panelModel = panel.Model, panel.DeviceType, panel.Width, panel.Height }).ToArray(),
                plcs = devices.Where(d => d.Category == "Plc").Select(d => new { plcId = d.Id, label = "合成 V16 PLC", name = d.Name, family = "plc", onlineState = "Offline" }).ToArray() };
        }
        public object ApiCapabilities() => new { backend = "mock", simulation = true, nativeCompileVerified = false, tiaVersion = "V16", nativeEnvironmentProbed = false, nativeBackendAvailable = false,
            scope = "模拟工程编辑、独立/联动LAD与HMI模型回放、结构检查和保存重开；不执行真实PLC或Siemens原生编译。",
            panel = project.Panel, supportedPanels = MockPanel.Supported, versionControl = false, unified = false };
        private void CheckProject()
        {
            if (disposed) throw new ObjectDisposedException(nameof(MockSession));
            if (!attached) throw new InvalidOperationException("先使用返回的 synthetic 进程和模拟工程路径 Attach。");
        }
        private void ExpectedProject(string expected)
        {
            if (string.IsNullOrWhiteSpace(expected) || !Path.IsPathRooted(expected) || !string.Equals(Path.GetFullPath(expected), store.ProjectPath, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("只允许本工作区明确的 project.mock-tia.json；不打开真实 ap16 工程。");
        }
        private void Target(string target)
        {
            CheckProject(); if (target != "PLC_1" && target != "HMI_1") throw new ArgumentException("未知模拟工程目标。");
        }
        private static NotSupportedException Unsupported() => new NotSupportedException("模拟后端未实现该操作；没有访问真实 TIA 或设备。");
        public void Dispose() { if (disposed) return; disposed = true; attached = false; catalog.Dispose(); store.Dispose(); }
    }
}
