using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using SiemensMCPServer;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using Xunit;

public sealed class ComfortV16PackageTests
{
    // 仅用于离线校验的合成夹具，不是博途导出的原生 V16 模板。
    private const string Screen = "<Document><Engineering version='V16'/><Hmi.Screen.Screen ID='0'><AttributeList><Name>PrototypeScreen</Name><Number>1</Number><Width>800</Width><Height>480</Height></AttributeList><ObjectList><Hmi.Screen.ScreenLayer ID='1' CompositionName='Layers'><AttributeList><Name>Layer</Name></AttributeList><ObjectList><Hmi.Screen.IOField ID='2' CompositionName='ScreenItems'><AttributeList><Name>PrototypeField</Name><Left>10</Left><Top>20</Top><Width>80</Width><Height>30</Height></AttributeList><LinkList><Tag TargetID='@OpenLink'><Name>PrototypeTag</Name></Tag></LinkList></Hmi.Screen.IOField></ObjectList></Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen></Document>";
    private const string Table = "<Document><Engineering version='V16'/><Hmi.Tag.TagTable ID='0'><AttributeList><Name>PrototypeTable</Name></AttributeList><ObjectList><Hmi.Tag.Tag ID='1' CompositionName='Tags'><AttributeList><Name>PrototypeTag</Name><LogicalAddress></LogicalAddress></AttributeList><LinkList><Connection TargetID='@OpenLink'><Name>PLC</Name></Connection><ControllerTag TargetID='@OpenLink'><Name>Counter</Name></ControllerTag><DataType TargetID='@OpenLink'><Name>Int</Name></DataType><HmiDataType TargetID='@OpenLink'><Name>Int</Name></HmiDataType></LinkList></Hmi.Tag.Tag></ObjectList></Hmi.Tag.TagTable></Document>";
    private static ClassicXmlEdit Edit(string path, string before, string after) => new ClassicXmlEdit { XPath = path, ExpectedValue = before, NewValue = after };
    private static ComfortV16BuildInput Input() => new ComfortV16BuildInput {
        TemplateDeviceType = "TP700 Comfort / 6AV2124-0GC01-0AX0",
        Target = new ComfortV16Target { DeviceType = "TP700 Comfort / 6AV2124-0GC01-0AX0", Width = 800, Height = 480,
            ExistingScreens = Array.Empty<ComfortV16ExistingScreen>(), ExistingTagTables = Array.Empty<string>(), ExistingTagNames = Array.Empty<string>() },
        Package = new ComfortPackageSpec { Resources = new[] {
            new ComfortResourceSpec { Kind = "screen", TemplateXml = Screen, Name = "操作画面", KeepTemplateMembers = false,
                Edits = new[] { Edit("//Hmi.Screen.Screen/AttributeList/Number", "1", "2") },
                Members = new[] { new ComfortMemberSpec { Prototype = "PrototypeField", Name = "计数显示", Edits = new[] { Edit("//Tag/Name", "PrototypeTag", "Count") } } } },
            new ComfortResourceSpec { Kind = "tagTable", TemplateXml = Table, Name = "运行变量", KeepTemplateMembers = false,
                Members = new[] { new ComfortMemberSpec { Prototype = "PrototypeTag", Name = "Count" } } }
        }, PlcSymbols = new[] { new ComfortPlcSymbol { Connection = "PLC", Symbol = "Counter", DataType = "Int" } } }
    };
    private static JsonElement Build(ComfortV16BuildInput input) => ComfortV16Package.Run("build_screen_package_v16", ExtensionWire.Json(input));

    [Fact]
    public void BuildsV16PackageAndKeepsNativeAcceptanceExplicitlyPending()
    {
        var result = Build(Input());
        Assert.False(result.GetProperty("nativeDeviceVerified").GetBoolean());
        Assert.False(result.GetProperty("nativeImportAccepted").GetBoolean());
        Assert.False(result.GetProperty("nativeCompileVerified").GetBoolean());
        Assert.Equal("not-run", result.GetProperty("nativeAcceptance").GetString());
        Assert.Equal(2, result.GetProperty("templates").GetArrayLength());
        var files = result.GetProperty("files").EnumerateArray().ToArray();
        var xml = files.Select(f => f.GetProperty("content").GetString()!).Single(x => x.Contains("<Hmi.Screen.Screen "));
        Assert.Contains("操作画面", xml); Assert.Contains("计数显示", xml); Assert.Contains("<Name>Count</Name>", xml);
        Assert.Equal("V16", XDocument.Parse(xml).Root!.Element("Engineering")!.Attribute("version")!.Value);
        Assert.Equal(Screen, Input().Package.Resources[0].TemplateXml);
    }

    [Theory]
    [InlineData("V15.1")]
    [InlineData("V17")]
    [InlineData("V160")]
    public void RefusesVersionRelabelingAndNonV16Templates(string version)
    {
        var input = Input(); input.Package.Resources[0].TemplateXml = Screen.Replace("V16", version);
        Assert.Throws<ArgumentException>(() => Build(input));
    }

    [Fact]
    public void RefusesDeviceDeclarationAndScreenSizeMismatch()
    {
        var input = Input(); input.TemplateDeviceType = "TP1200 Comfort";
        Assert.Throws<ArgumentException>(() => Build(input));
        input = Input(); input.Target.Width = 1280; Assert.Throws<ArgumentException>(() => Build(input));
        input = Input(); input.Package.Resources[0].Edits = new[] { Edit("//Hmi.Screen.Screen/AttributeList/Height", "480", "600") };
        Assert.Throws<ArgumentException>(() => Build(input));
    }

    [Fact]
    public void RefusesExistingScreenNumberNameTableAndGlobalTagCollisions()
    {
        var input = Input(); input.Target.ExistingScreens = new[] { new ComfortV16ExistingScreen { Name = "操作画面", Number = 99 } };
        Assert.Throws<InvalidOperationException>(() => Build(input));
        input = Input(); input.Target.ExistingScreens = new[] { new ComfortV16ExistingScreen { Name = "其他画面", Number = 2 } };
        Assert.Throws<InvalidOperationException>(() => Build(input));
        input = Input(); input.Target.ExistingTagTables = new[] { "运行变量" };
        Assert.Throws<InvalidOperationException>(() => Build(input));
        input = Input(); input.Target.ExistingTagNames = new[] { "count" };
        Assert.Throws<InvalidOperationException>(() => Build(input));
    }

    [Fact]
    public void RequiresExplicitInventoryAndValidatesGeneratedGeometry()
    {
        var input = Input(); input.Target.ExistingScreens = null!;
        Assert.Throws<ArgumentException>(() => Build(input));
        input = Input(); input.Package.Resources[0].Members[0].Edits = new[] { Edit("//Left", "10", "790"), Edit("//Tag/Name", "PrototypeTag", "Count") };
        Assert.Throws<ArgumentException>(() => Build(input));
        input = Input(); input.Package.Resources[0].TemplateXml = Screen.Replace("<Height>30</Height>", "");
        Assert.Throws<ArgumentException>(() => Build(input));
    }

    [Fact]
    public void RetainsUpstreamStaleEditIdentityAndBindingProtection()
    {
        var input = Input(); input.Package.Resources[0].Members[0].Edits[0].ExpectedValue = "stale";
        Assert.Throws<InvalidOperationException>(() => Build(input));
        input = Input(); input.Package.Resources[0].TemplateXml = Screen.Replace("ID='2'", "ID='1'");
        Assert.Throws<ArgumentException>(() => Build(input));
        input = Input(); input.Package.PlcSymbols = Array.Empty<ComfortPlcSymbol>();
        Assert.Throws<ArgumentException>(() => Build(input));
    }

    [Fact]
    public void InspectionReportsSuppliedProvenanceAndAvailablePrototypes()
    {
        var result = ComfortV16Package.Run("inspect_template_v16", ExtensionWire.Json(new { xml = Screen, declaredDeviceType = "TP700 Comfort" }));
        Assert.Equal(TextListDocument.Hash(Screen), result.GetProperty("sourceSha256").GetString());
        Assert.Equal("V16", result.GetProperty("engineeringVersion").GetString());
        Assert.Equal(800, result.GetProperty("width").GetInt32());
        Assert.False(result.GetProperty("nativeDeviceVerified").GetBoolean());
        Assert.Equal("PrototypeField", result.GetProperty("prototypes")[0].GetProperty("name").GetString());
    }

    [Fact]
    public void SchemaDescribesNestedPackageAndRejectsUnknownFields()
    {
        var schema = ExtensionWire.Json(ComfortV16Package.Schema("build_screen_package_v16"));
        Assert.True(schema.GetProperty("properties").GetProperty("package").GetProperty("properties").TryGetProperty("resources", out _));
        var json = JsonSerializer.Serialize(Input(), ExtensionWire.Options).Replace("\"templateDeviceType\":", "\"typo\":true,\"templateDeviceType\":");
        using var document = JsonDocument.Parse(json);
        Assert.Throws<JsonException>(() => ComfortV16Package.Run("build_screen_package_v16", document.RootElement));
        Assert.Throws<ArgumentException>(() => ComfortV16Package.Run("unsupported", document.RootElement));
    }

    [Fact]
    public void PackageReportAndInventoryHashesRemainCompatibleWithExistingWriter()
    {
        var result = Build(Input()); var files = result.GetProperty("files").EnumerateArray().ToArray();
        foreach (var file in files) Assert.Equal(TextListDocument.Hash(file.GetProperty("content").GetString()!), file.GetProperty("sha256").GetString());
        string fingerprint = TextListDocument.Hash(string.Join("\n", files.OrderBy(f => f.GetProperty("path").GetString(), StringComparer.Ordinal)
            .Select(f => f.GetProperty("path").GetString() + ":" + f.GetProperty("sha256").GetString())));
        Assert.Equal(fingerprint, result.GetProperty("sha256").GetString());
        using var report = JsonDocument.Parse(files.Single(f => f.GetProperty("path").GetString() == "package-report.json").GetProperty("content").GetString()!);
        Assert.Equal("V16", report.RootElement.GetProperty("version").GetString());
        Assert.False(report.RootElement.GetProperty("targetInventoryVerified").GetBoolean());
        using var index = JsonDocument.Parse(files.Single(f => f.GetProperty("path").GetString() == "export-index.json").GetProperty("content").GetString()!);
        Assert.Equal(index.RootElement.GetProperty("entries").GetArrayLength() + 2, files.Length);
    }

    [Fact]
    public void ClonedButtonPreservesEventMetadataAndRemapsItsOwnerReference()
    {
        var input = Input();
        input.Package.Resources[0].TemplateXml = Screen.Replace("Hmi.Screen.IOField", "Hmi.Screen.Button").Replace("</Hmi.Screen.Button>",
            "<ObjectList><Hmi.Event.Event ID='3' CompositionName='Events'><AttributeList><Name>Press</Name></AttributeList><LinkList><Owner TargetID='2'/></LinkList></Hmi.Event.Event></ObjectList></Hmi.Screen.Button>");
        var result = Build(input);
        string xml = result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("content").GetString()!).Single(x => x.Contains("<Hmi.Screen.Screen "));
        var button = XDocument.Parse(xml).Descendants("Hmi.Screen.Button").Single();
        Assert.Equal(button.Attribute("ID")!.Value, button.Descendants("Owner").Single().Attribute("TargetID")!.Value);
        Assert.Equal("Press", button.Descendants("Hmi.Event.Event").Single().Element("AttributeList")!.Element("Name")!.Value);
    }

    private static string GroupedScreen()
    {
        var document = XDocument.Parse(Screen);
        var field = document.Descendants("Hmi.Screen.IOField").Single();
        var layerItems = field.Parent!;
        field.Remove();
        field.Add(new XElement("ObjectList", new XElement("Hmi.Event.Event", new XAttribute("ID", "7"),
            new XAttribute("CompositionName", "Events"),
            new XElement("LinkList", new XElement("Owner", new XAttribute("TargetID", "#2"))))));
        XElement Group(string id, string name, XElement child) => new XElement("Hmi.Screen.Group",
            new XAttribute("ID", id), new XAttribute("CompositionName", "ScreenItems"),
            new XElement("AttributeList", new XElement("Name", name)), new XElement("ObjectList", child));
        layerItems.Add(Group("6", "PumpPrototype", Group("5", "ReadoutGroup", field)));
        return document.ToString();
    }

    [Fact]
    public void ClonesNestedGroupWithExplicitNamesAndKeepsInnerReferences()
    {
        var input = Input();
        input.Package.Resources[0].TemplateXml = GroupedScreen();
        input.Package.Resources[0].Members[0].Prototype = "PumpPrototype";
        var payload = JsonSerializer.SerializeToNode(input, ExtensionWire.Options)!;
        payload["package"]!["resources"]![0]!["members"]![0]!["childNames"] = new JsonObject
        {
            ["ReadoutGroup"] = "P101反馈",
            ["PrototypeField"] = "P101计数"
        };
        var result = ComfortV16Package.Run("build_screen_package_v16", JsonSerializer.SerializeToElement(payload));
        string xml = result.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("content").GetString()!)
            .Single(value => value.Contains("<Hmi.Screen.Screen "));
        var screen = XDocument.Parse(xml);
        var field = screen.Descendants("Hmi.Screen.IOField").Single();
        Assert.Equal("P101计数", field.Element("AttributeList")!.Element("Name")!.Value);
        Assert.Equal("Count", field.Element("LinkList")!.Element("Tag")!.Element("Name")!.Value);
        Assert.Equal("#" + field.Attribute("ID")!.Value, field.Descendants("Owner").Single().Attribute("TargetID")!.Value);
        Assert.Equal(new[] { "计数显示", "P101反馈" }, screen.Descendants("Hmi.Screen.Group").Select(group => group.Element("AttributeList")!.Element("Name")!.Value));
        Assert.DoesNotContain("PumpPrototype", xml);

        ((JsonObject)payload["package"]!["resources"]![0]!["members"]![0]!["childNames"]!).Remove("PrototypeField");
        Assert.Throws<ArgumentException>(() => ComfortV16Package.Run("build_screen_package_v16", JsonSerializer.SerializeToElement(payload)));
    }

    [Fact]
    public void GroupCloneEditsValidateNestedLineEndpoints()
    {
        var input = Input();
        var document = XDocument.Parse(GroupedScreen());
        var groupItems = document.Descendants("Hmi.Screen.Group").Last().Element("ObjectList")!;
        groupItems.Add(XElement.Parse("<Hmi.Screen.Line ID='8' CompositionName='ScreenItems'><AttributeList>" +
            "<Name>Rule</Name><Left>15</Left><Top>80</Top><Width>45</Width><Height>0</Height>" +
            "<StartLeft>60</StartLeft><StartTop>80</StartTop><EndLeft>15</EndLeft><EndTop>80</EndTop>" +
            "</AttributeList></Hmi.Screen.Line>"));
        input.Package.Resources[0].TemplateXml = document.ToString();
        var member = input.Package.Resources[0].Members[0];
        member.Prototype = "PumpPrototype";
        member.ChildNames = new System.Collections.Generic.Dictionary<string, string>
        {
            ["ReadoutGroup"] = "Readout", ["PrototypeField"] = "ReadoutValue", ["Rule"] = "Separator"
        };
        member.Edits = member.Edits.Concat(new[] { Edit("//Hmi.Screen.Line/AttributeList/Width", "45", "65"),
            Edit("//Hmi.Screen.Line/AttributeList/StartLeft", "60", "80") }).ToArray();
        var result = Build(input);
        var screen = result.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("content").GetString()!)
            .Single(xml => xml.Contains("<Hmi.Screen.Screen "));
        var line = XDocument.Parse(screen).Descendants("Hmi.Screen.Line").Single().Element("AttributeList")!;
        Assert.Equal("Separator", line.Element("Name")!.Value);
        Assert.Equal("80", line.Element("StartLeft")!.Value);
        Assert.Equal("15", line.Element("EndLeft")!.Value);
        member.Edits = member.Edits.Take(2).ToArray();
        Assert.Throws<ArgumentException>(() => Build(input));
    }
}
