using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mcp
{
    internal static class Program
    {
        public static Task<int> Main(string[] args)
        {
#if V16_COMBINED
            // Plugin hosts read diagnostics as UTF-8 even on localized Windows installations.
            if (Console.IsErrorRedirected)
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush = true });
            // Choose the closed profile before constructing any Openness runtime or extension manager.
            if (args.Length == 0 || args.Length == 1 && args[0] == "--offline")
                return SiemensMCPServer.Offline.Program.Main(Array.Empty<string>());
            if (Array.IndexOf(args, "--offline") >= 0)
            {
                Console.Error.WriteLine("--offline cannot be combined with native options.");
                return Task.FromResult(1);
            }
#endif
            return RunAsync(args);
        }

        internal static async Task<int> RunAsync(string[] args, Func<string, IFeatureEngine, IHmiSession>? sessionFactory = null)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--version") {
                    Console.WriteLine(AppRelease.Identity(typeof(Program).Assembly));
                    return 0; // no SDK host, native resource owner, worker or TIA API is initialized
                }
                NativeLifecycleDiagnostics.Start();
                string? version = Environment.GetEnvironmentVariable("TIA_PORTAL_VERSION");
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SiemensMCPServer", "Mcp", "Sessions");
                bool writes = false;
                int? analysisParallelism = null;
                string? settingsFile = null;
                bool explicitArtifactRoot = false;
                string? extensionsRoot = null;
                foreach (string arg in args)
                {
                    if (arg == "--allow-writes") writes = true;
                    else if (arg.StartsWith("--tia-version=", StringComparison.Ordinal)) version = arg.Substring(14);
                    else if (arg.StartsWith("--artifact-root=", StringComparison.Ordinal)) { root = arg.Substring(16); explicitArtifactRoot = true; }
                    else if (arg.StartsWith("--extensions-root=", StringComparison.Ordinal)) extensionsRoot = arg.Substring(18);
                    else if (arg.StartsWith("--analysis-parallelism=", StringComparison.Ordinal)) {
                        if (!int.TryParse(arg.Substring(23), out int parallelism) || parallelism < 1 || parallelism > 8) throw new ArgumentException("Analysis parallelism must be 1..8.");
                        analysisParallelism = parallelism;
                    }
                    else if (arg.StartsWith("--settings-file=", StringComparison.Ordinal)) settingsFile = arg.Substring(16);
                    else throw new ArgumentException("Unknown option: " + arg);
                }
                var safeguards = new SafeguardStore(settingsFile);
                var initial = safeguards.Current();
                int metadataMemory = Math.Min(initial.MetadataJobMemoryMiB, initial.MaxOwnedJobMemoryMiB);
                // Only the separately compiled IHmiSession fixture supplies a
                // factory. Production exposes no namespace/fixture switch.
                string? testNamespace = sessionFactory == null ? null : "Local\\SiemensMCPServer-AdapterFixture-v2-" + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value + "-";
                OwnedWorkerJob.Install(1, metadataMemory);
                NativeHostLifetime.Install(initial.MaxMetadataFrontends, initial.StdioDrainTimeoutSeconds, testNamespace == null ? null : testNamespace + "metadata-");
                NativeLifecycleDiagnostics.Record("metadata-lifetime-installed", NativeHostLifetime.Identity);
                NativeWorkAdmission.Configure(initial.MaxMcpFrontends, initial.MaxProcessTreeSize, initial.MaxOwnedJobMemoryMiB, metadataMemory, testNamespace == null ? null : testNamespace + "work-");
                ResourceOwnership.Initialize(initial.MaxOwnedResources);
                if (!explicitArtifactRoot && initial.McpArtifactRoot.Length != 0) root = initial.McpArtifactRoot;
                var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
                builder.Logging.ClearProviders();
                builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                // Container ownership drains the STA queue and disposes workers before host exit.
                OpennessRuntime? runtimeInstance = null;
                builder.Services.AddSingleton(_ => runtimeInstance = new OpennessRuntime(version, root, writes, extensionsRoot, analysisParallelism ?? initial.AnalysisParallelism, sessionFactory, safeguards));
                builder.Services.AddSingleton<IMcpRuntime>(services => services.GetRequiredService<OpennessRuntime>());
                builder.Services.AddHostedService<StdioEofShutdown>();
                builder.Services.AddSingleton(new NativeGuidance(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "native-guidance")));
                builder.Services.AddMcpServer(options => {
                    options.ServerInfo = new ModelContextProtocol.Protocol.Implementation { Name = sessionFactory == null ? "siemens-mcp-server" : "siemens-mcp-server-fixture", Version = AppRelease.Identity(typeof(Program).Assembly) };
                    options.ServerInstructions = "Use explicit TIA process, project path, PLC and HMI IDs. Preview edits and inspect diffs before applying authorized changes; apply never saves, compile and save are separate tools. Background projects created or retrieved in headless TIA close on detach/exit, so save before detaching. F-CPU safety blocks (F_LAD/F_FBD/F_DB/F_STL) and ReadOnlyProjectPaths are hard write-protected (read/inspect/archive only). Do not retry an uncertain write; inspect current state first.";
                }).WithRequestFilters(filters => filters.AddCallToolFilter(next => async (request, token) => {
                    bool previous = ProgressHeartbeat.Requested.Value;
                    ProgressHeartbeat.Requested.Value = request.Params?.ProgressToken != null;
                    try { return await next(request, token).ConfigureAwait(false); }
                    finally { ProgressHeartbeat.Requested.Value = previous; }
                }).AddListToolsFilter(next => async (request, token) => {
                    var result = await next(request, token).ConfigureAwait(false);
                    // 工具清单在当前进程生命周期内保持不变，提升缓存 TTL 避免客户端每 5 秒重复拉取完整工具表。
                    result.TimeToLive = TimeSpan.FromMinutes(5);
                    result.CacheScope = ModelContextProtocol.Protocol.CacheScope.Private;
                    return result;
                })).WithStreamServerTransport(new NativeInputStream(Console.OpenStandardInput(65536), () => {
                    runtimeInstance?.BeginStop(); NativeHostLifetime.InputEnded();
                }), Console.OpenStandardOutput(65536)).WithTools<McpTools>().WithTools<NativeGuidanceTools>();
                using (var host = builder.Build()) {
                    var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
                    lifetime.ApplicationStopping.Register(() => { NativeLifecycleDiagnostics.Record("host-stopping"); runtimeInstance?.BeginStop(); NativeHostLifetime.BeginDrain("host-or-stdio-completion"); });
                    NativeHostLifetime.BindStop(lifetime.StopApplication);
                    await host.RunAsync().ConfigureAwait(false);
                }
                NativeLifecycleDiagnostics.Record("main-return-intent", new { code = NativeHostLifetime.ExitCode });
                NativeLifecycleDiagnostics.Flush();
                return NativeHostLifetime.ExitCode;
            }
            catch (Exception ex) { NativeLifecycleDiagnostics.Record("backend-error", new { type = ex.GetType().Name }); NativeLifecycleDiagnostics.Flush(); Console.Error.WriteLine(ex.Message); return 1; }
        }
    }
}
