using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed class MockRuntime : IMcpRuntime
    {
        private readonly string workspace;
        private readonly bool allowWrites;
        private readonly MockPanel? panel;
        private readonly RequestLane lane;
        private MockSession? session;
        public MockRuntime(string workspace, bool allowWrites, MockPanel? panel = null)
        {
            this.workspace = workspace; this.allowWrites = allowWrites;
            this.panel = panel;
            session = new MockSession(workspace, panel);
            lane = new RequestLane("模拟工程", 1, 32, cleanup: () => session?.Dispose());
        }
        private MockSession Session => session ?? (session = new MockSession(workspace, panel));
        private Task<object> Run(Func<object> action, CancellationToken token, [CallerMemberName] string name = "")
            => lane.EnqueueSnapshot(() => {
                try { return new { backend = "mock", simulation = true, nativeCompileVerified = false, data = action() }; }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new InvalidOperationException("[模拟] " + ex.GetBaseException().Message); }
            }, token, name);
        private static JsonElement Arguments(string json)
        {
            if (json == null || Encoding.UTF8.GetByteCount(json) > 4 * 1024 * 1024) throw new ArgumentException("参数超过 4 MiB。");
            using var document = JsonDocument.Parse(json, JsonDefaults.DocumentOptions);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("参数必须为 JSON 对象。");
            return document.RootElement.Clone();
        }
        public Task<object> ListExtensions(CancellationToken token) => Run(() => new {
            modules = new[] { "comfort", "plc" }.Select(module => new { module, version = "v16-mock-" + Program.Version, generation = "mock-in-process",
                operations = FeatureOperations.Describe(module).Where(op => op.Route == "local" || module == "comfort" && op.Preview && op.Route == "classicXml").ToArray() }).ToArray(),
            requests = lane.Snapshot(), scope = "直接复用纯逻辑扩展；没有外部 worker 或 Siemens 进程。"
        }, token);
        public Task<object> ReadExtension(string module, string operation, string argumentsJson, CancellationToken token)
            => Run(() => {
                if (module != "comfort" && module != "plc") throw new NotSupportedException("本模拟版仅提供 comfort/plc 扩展。");
                var descriptor = FeatureOperations.Describe(module).SingleOrDefault(op => op.Name == operation);
                if (descriptor == null || descriptor.Route != "local") throw new NotSupportedException("此扩展不属于模拟版的纯逻辑操作。");
                return FeatureOperations.Execute(module, operation, Arguments(argumentsJson));
            }, token);
        public Task<object> ReloadExtensions(string module, CancellationToken token)
            => Run(() => throw new NotSupportedException("模拟版没有外部扩展重载；重新启动即可载入新代码。"), token);
        public Task<object> PreviewExtension(string module, string operation, string targetId, string path, string fingerprint, string argumentsJson, CancellationToken token)
            => Run(() => Session.PreviewExtension(module, operation, targetId, path, fingerprint, Arguments(argumentsJson)), token);
        public Task<object> Versions(CancellationToken token) => Run(() => new {
            referencedApi = (string?)null, compatibleEngineeringVersions = new[] { "V16-MOCK" }, selectedEngineeringVersion = "V16-MOCK",
            writesEnabled = allowWrites, workspace, nativeEnvironmentProbed = false, nativeBackendAvailable = false, nativeAcceptance = "not-run"
        }, token);
        public Task<object> SelectVersion(string version, CancellationToken token) => Run(() => {
            if (version != "V16-MOCK") throw new ArgumentException("只能选择 V16-MOCK；此宿主没有原生版本切换功能。");
            return new { selectedEngineeringVersion = "V16-MOCK" };
        }, token);
        public Task<object> PrepareClassicBundle(string sourceDirectory, string[] categories, ClassicFolderName[] folderNames, CancellationToken token,
            bool repairXmlDeclaration = false, string targetVersion = "V15.1", string[]? selectedTextLists = null)
            => Run(() => throw new NotSupportedException("模拟流程使用 build_screen_package_v16 生成包，再执行 hmi_preview_import_bundle。"), token);
        public Task<object> Invoke(Func<IHmiSession, object> operation, CancellationToken token, bool writes = false, [CallerMemberName] string operationName = "")
            => Run(() => {
                if (writes && !allowWrites) throw new InvalidOperationException("未启用 --allow-writes，不能应用、编译或保存模拟工程。");
                return operation(Session);
            }, token, operationName);
        public Task<object> Detach(CancellationToken token) => Run(() => {
            session?.Dispose(); session = null;
            return new { attached = false, projectSaved = false, note = "已丢弃未保存的模拟修改；没有操作任何真实进程。" };
        }, token);
        public void Dispose() => lane.Dispose();
    }
}
