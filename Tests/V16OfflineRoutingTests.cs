using System;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Offline;
using Xunit;

public sealed class V16OfflineRoutingTests
{
    [Theory]
    [InlineData("inspect_lad_v16")]
    [InlineData("build_lad_v16")]
    [InlineData("edit_lad_v16")]
    [InlineData("inspect_template_v16")]
    [InlineData("build_screen_package_v16")]
    [InlineData("inspect_source")]
    public void V16OperationsAreDiscoverableWithoutNativeAccess(string operation)
    {
        var catalog = ExtensionWire.Json(OfflineOperations.Catalog());
        Assert.Contains(catalog.GetProperty("operations").EnumerateArray(), x => x.GetProperty("name").GetString() == operation);
        var described = ExtensionWire.Json(OfflineOperations.Describe(operation));
        Assert.Equal("object", described.GetProperty("inputSchema").GetProperty("type").GetString());
        Assert.False(catalog.GetProperty("nativeEngineeringAvailable").GetBoolean());
        Assert.False(catalog.GetProperty("filesystemAccessAvailable").GetBoolean());
    }

    [Fact]
    public void SclSourceIsPreservedAndNoNativeCompilationIsInferred()
    {
        const string source = "FUNCTION \"示例函数\" : Void\nBEGIN\n// 保留中文和原始代码\nEND_FUNCTION\n";
        var result = OfflineOperations.Execute("inspect_source", ExtensionWire.Json(new {
            name = "Example", language = "SCL", code = source, allowBlockReplacement = true
        }));
        Assert.Equal(source, result.GetProperty("source").GetProperty("code").GetString());
        Assert.Equal("payload.scl", result.GetProperty("fileName").GetString());
        Assert.False(result.TryGetProperty("nativeCompileVerified", out var verified) && verified.GetBoolean());
    }

    [Theory]
    [InlineData("plc_compile")]
    [InlineData("hmi_compile")]
    [InlineData("tia_save_project")]
    public void NativeActionsRemainUnavailableInTheOfflineServer(string operation)
        => Assert.Throws<ArgumentException>(() => OfflineOperations.Execute(operation, "{}"));

    [Fact]
    public void InspectingSourceDoesNotRequirePermissionToReplaceNativeBlocks()
    {
        var input = ExtensionWire.Json(new {
            name = "ReadOnly", language = "SCL", code = "FUNCTION Test : Void\nBEGIN\nEND_FUNCTION", allowBlockReplacement = false
        });
        var result = OfflineOperations.Execute("inspect_source", input);
        Assert.False(result.GetProperty("source").GetProperty("allowBlockReplacement").GetBoolean());
        Assert.Throws<ArgumentException>(() => FeatureOperations.Execute("plc", "prepare_source", input));
    }
}
