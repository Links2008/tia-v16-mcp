using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Offline;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try {
            if (args.Length == 1 && args[0] == "--version") { Console.WriteLine(AppRelease.DisplayVersion); return 0; }
            OfflineOperations.ValidateArguments(args);
            // This profile registers no vendor or process-launch API route.
            // A one-process Job also rejects an accidental future child launch.
            OfflineLifetime.Install();
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
            builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
            builder.Logging.SetMinimumLevel(LogLevel.Warning);
            builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(3));
            builder.Services.AddHostedService<StdioEofShutdown>();
            builder.Services.AddMcpServer(options => {
                options.ServerInfo = new ModelContextProtocol.Protocol.Implementation { Name = "siemens-mcp-server-offline", Version = AppRelease.DisplayVersion };
                options.ServerInstructions = "V16 offline profile. Discover siemens_offline_catalog, then describe the operation. siemens_offline_analyze.input is one JSON string encoding the described object. V16 LAD/HMI generation transforms caller-supplied native templates into candidates only. SCL source inspection is not syntax checking. No file access, native TIA, attachment, workers, service or controller. Never report native compilation or runtime acceptance from offline results.";
            }).WithStreamServerTransport(new BoundedInputStream(Console.OpenStandardInput(65536)), Console.OpenStandardOutput(65536)).WithTools<OfflineTools>();
            using var host = builder.Build();
            // Bound drain even if a pure analysis fails to observe cancellation.
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
                _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => Environment.Exit(124)));
            await host.RunAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetBaseException().Message); return 1; }
    }
}
