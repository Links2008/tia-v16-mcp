using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Offline;

namespace SiemensMCPServer.Mock
{
    internal static class Program
    {
        internal const string Version = "0.15.0";

        public static async Task<int> Main(string[] args)
        {
            try
            {
                if (args.Length == 1 && args[0] == "--version") { Console.WriteLine("SiemensMCPServer.Mock " + Version + " (simulation only)"); return 0; }
                var options = MockOptions.Parse(args);
                using var runtime = new MockRuntime(options.Workspace, options.AllowWrites, options.Panel);
                var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
                builder.Logging.ClearProviders();
                builder.Logging.AddConsole(logging => logging.LogToStandardErrorThreshold = LogLevel.Trace);
                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                builder.Services.AddSingleton<IMcpRuntime>(runtime);
                builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(5));
                builder.Services.AddHostedService<StdioEofShutdown>();
                builder.Services.AddMcpServer(server => {
                    server.ServerInfo = new ModelContextProtocol.Protocol.Implementation { Name = "siemens-mcp-server-mock", Version = Version };
                    server.ServerInstructions = "这是明确启用的模拟后端。仅操作 workspace 中的合成 PLC/HMI 工程；所有成功结果的 result.data 才是工具数据，外层 simulation=true/nativeCompileVerified=false。诊断是模拟或静态检查，不执行 PLC 扫描、不调用 Siemens 编译器、不证明 V16 原生兼容。PID=-16 是合成标识。使用现有工具的预览/应用/读回/保存流程；未实现功能返回错误。";
                }).WithRequestFilters(filters => filters.AddListToolsFilter(next => async (request, token) => {
                    var result = await next(request, token).ConfigureAwait(false);
                    foreach (var tool in result.Tools)
                    {
                        const string prefix = "[模拟后端] 只操作合成工程，不连接博途或执行原生编译；未实现的功能明确报错。接口参数说明：";
                        if (tool.Description == null || !tool.Description.StartsWith(prefix, StringComparison.Ordinal)) tool.Description = prefix + tool.Description;
                    }
                    return result;
                })).WithStreamServerTransport(new BoundedInputStream(Console.OpenStandardInput(65536)), Console.OpenStandardOutput(65536)).WithTools<McpTools>();
                using var host = builder.Build();
                await host.RunAsync().ConfigureAwait(false);
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("[模拟] " + ex.GetBaseException().Message); return 1; }
        }
    }
}
