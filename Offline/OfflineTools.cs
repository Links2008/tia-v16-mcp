using System;
using System.ComponentModel;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Offline;

[McpServerToolType]
internal sealed class OfflineTools
{
    private static readonly SemaphoreSlim Slots = new(2, 2);

    [McpServerTool(Name = "siemens_offline_catalog", ReadOnly = true, OpenWorld = false)]
    [Description("列出离线分析及 V16 LAD、SCL、经典 HMI 候选生成功能。无博途、设备或文件访问。")]
    public JsonElement Catalog() => ExtensionWire.Json(OfflineOperations.Catalog());

    [McpServerTool(Name = "siemens_offline_describe", ReadOnly = true, OpenWorld = false)]
    [Description("Get the exact input schema for one offline analysis operation before calling it.")]
    public CallToolResult Describe(string operation)
    {
        try
        {
            string schema = ExtensionWire.Json(OfflineOperations.Describe(operation)).GetRawText();
            return new CallToolResult { Content = new[] { new TextContentBlock { Text = schema } } };
        }
        catch (ArgumentException ex) { return Error(ex.Message); }
    }

    [McpServerTool(Name = "siemens_offline_analyze", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("分析或转换调用者提供的内容，生成 V16 LAD/HMI 候选或检查 SCL 源文件参数。先 catalog/describe。最多两个并发请求；无文件写入、原生导入或编译。")]
    public async Task<CallToolResult> Analyze(string operation,
        [Description("One JSON string encoding the object described by siemens_offline_describe.inputSchema. Serialize that object once; do not wrap it in another input/arguments envelope. Maximum 4 MiB of UTF-8 after MCP string decoding.")]
        string input, CancellationToken cancellationToken)
    {
        if (!Slots.Wait(0)) return Error("Offline analysis is busy (two active requests). Wait for completion.");
        try {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await Task.Run(() => OfflineOperations.Execute(operation, input), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var envelope = ExtensionWire.Json(new { profile = "direct-offline", nativeOperationsPerformed = false, result });
            return new CallToolResult { StructuredContent = envelope, Content = new[] { new TextContentBlock { Text = envelope.GetRawText() } } };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is ArgumentException or JsonException or System.IO.InvalidDataException or System.Xml.XmlException or FormatException
            or InvalidOperationException or NotSupportedException)
        { return Error(ex.Message); }
        catch (System.Collections.Generic.KeyNotFoundException) { return Error("A required operation argument is missing. Check siemens_offline_describe."); }
        catch (Exception) { return Error("Offline analysis failed unexpectedly. No native operation was performed."); }
        finally { Slots.Release(); }
    }

    private static CallToolResult Error(string message) => new() { IsError = true,
        Content = new[] { new TextContentBlock { Text = message.Length > 2048 ? message.Substring(0,2048) : message } } };
}
