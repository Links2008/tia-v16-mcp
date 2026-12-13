using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using Xunit;

public sealed class ClassicDrawingTests
{
    private static string Screen(string items) =>
        "<Document><Engineering version='V16'/><Hmi.Screen.Screen ID='0'><AttributeList><Name>Demo</Name><Number>1</Number><Width>800</Width><Height>480</Height><BackColor>239, 243, 247</BackColor></AttributeList>" +
        "<ObjectList><Hmi.Screen.ScreenLayer ID='1' CompositionName='Layers'><AttributeList><Name>Layer</Name></AttributeList><ObjectList>" +
        items + "</ObjectList></Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen></Document>";

    private static string Item(string id, string type, string name, int left, int top, int width, int height, string extra = "") =>
        $"<Hmi.Screen.{type} ID='{id}' CompositionName='ScreenItems'><AttributeList><Name>{name}</Name><Left>{left}</Left><Top>{top}</Top><Width>{width}</Width><Height>{height}</Height>{extra}</AttributeList></Hmi.Screen.{type}>";

    private static JsonElement Inspect(string xml) => FeatureOperations.Execute("comfort", "inspect_screen_drawing", ExtensionWire.Json(new { xml, culture = "zh-CN" }));

    private static JsonElement Arrange(string xml, string[] names, int width = 280)
    {
        var items = new ClassicXmlDocument(xml).LayoutCatalog(0, 200);
        var selection = ExtensionWire.Json(items).GetProperty("items").EnumerateArray().ToArray();
        return FeatureOperations.Execute("comfort", "arrange_screen_items", ExtensionWire.Json(new
        {
            snapshot = xml,
            arguments = new
            {
                action = "grid",
                items = names.Select(name => selection.Single(row => row.GetProperty("name").GetString() == name).GetProperty("selection")).ToArray(),
                grid = new { region = new { left = 32, top = 40, width, height = 156 }, columns = 2, gap = 12 }
            }
        }));
    }

    private static XElement Member(XDocument xml, string name) => xml.Descendants("AttributeList").Single(e => e.Element("Name")?.Value == name);

    [Fact]
    public void GridArrangesUnequalControlsWithoutChangingSizeOrBackingPanel()
    {
        string xml = Screen(Item("2", "Rectangle", "Backing", 20, 28, 330, 190) +
            Item("3", "Button", "A", 200, 160, 100, 44, "<Text>启动</Text>") +
            Item("4", "Button", "B", 240, 174, 60, 44) + Item("5", "Button", "C", 210, 150, 80, 50));
        var candidate = XDocument.Parse(Arrange(xml, new[] { "A", "B", "C" }).GetProperty("candidateXml").GetString()!);
        Assert.Equal("32", Member(candidate, "A").Element("Left")!.Value);
        Assert.Equal("144", Member(candidate, "B").Element("Left")!.Value);
        Assert.Equal("96", Member(candidate, "C").Element("Top")!.Value);
        Assert.Equal("80", Member(candidate, "C").Element("Width")!.Value);
        Assert.Equal("启动", Member(candidate, "A").Element("Text")!.Value);
        Assert.True(XNode.DeepEquals(Member(XDocument.Parse(xml), "Backing").Parent, Member(candidate, "Backing").Parent));
    }

    [Fact]
    public void GridRejectsFixedOverlapAndInsufficientSpace()
    {
        string controls = Item("2", "Button", "A", 200, 200, 100, 44) + Item("3", "Button", "B", 320, 200, 60, 44);
        Assert.Throws<ArgumentException>(() => Arrange(Screen(controls), new[] { "A", "B" }, 160));
        Assert.Throws<InvalidOperationException>(() => Arrange(Screen(controls + Item("4", "IOField", "Fixed", 40, 44, 48, 44)), new[] { "A", "B" }));
    }

    [Fact]
    public void InspectionFlagsDrawingIssuesAndEmitsSafePreviewWithExactLineEndpoints()
    {
        string xml = Screen(Item("2", "Button", "Start", 10, 15, 40, 30,
                "<Text>运行 &amp; 报警 &lt;img onerror='x'&gt;</Text><BackColor>120,120,120</BackColor><ForeColor>121,121,121</ForeColor>") +
            Item("3", "IOField", "Readout", 25, 20, 70, 44) + Item("4", "Button", "Outside", 780, 120, 80, 44) +
            Item("5", "Line", "Rule", 15, 90, 450, 0, "<StartLeft>465</StartLeft><StartTop>90</StartTop><EndLeft>15</EndLeft><EndTop>90</EndTop>"));
        var result = Inspect(xml);
        var counts = result.GetProperty("issueCounts");
        Assert.Equal(1, counts.GetProperty("outOfBounds").GetInt32());
        Assert.Equal(1, counts.GetProperty("overlap").GetInt32());
        Assert.Equal(1, counts.GetProperty("smallButton").GetInt32());
        Assert.Equal(1, counts.GetProperty("lowContrast").GetInt32());
        var svg = XDocument.Parse(result.GetProperty("svg").GetString()!);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal("0 0 800 480", svg.Root!.Attribute("viewBox")!.Value);
        var line = svg.Descendants(ns + "line").Single();
        Assert.Equal("465", line.Attribute("x1")!.Value);
        Assert.Equal("15", line.Attribute("x2")!.Value);
        Assert.Contains(svg.Descendants(ns + "text"), e => e.Value.Contains("运行 & 报警"));
        Assert.DoesNotContain(svg.Descendants(), e => e.Name.LocalName is "script" or "img" or "foreignObject");
        Assert.DoesNotContain(svg.Descendants().Attributes(), a => a.Name.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) || a.Name.LocalName == "href");
    }

    [Theory]
    [InlineData("宋体", "18", "宋体", "18")]
    [InlineData("url(test)", "999999", "Microsoft YaHei", "26")]
    public void NativeTextUsesSelectedCultureAndAlignment(string family, string size, string expected, string pixels)
    {
        var label = XElement.Parse(Item("2", "TextField", "Title", 20, 40, 200, 48,
            "<Text>测试</Text><HorizontalAlignment>Right</HorizontalAlignment><VerticalAlignment>Top</VerticalAlignment>"));
        label.Add(XElement.Parse($"""
            <ObjectList><Hmi.Globalization.MultiLingualFont ID="3" CompositionName="Font"><ObjectList>
              <Hmi.Globalization.FontItem ID="4" CompositionName="Items"><AttributeList><Culture>en-US</Culture><FontFamily>Arial</FontFamily><FontSize>12</FontSize></AttributeList></Hmi.Globalization.FontItem>
              <Hmi.Globalization.FontItem ID="5" CompositionName="Items"><AttributeList><Culture>zh-CN</Culture><FontFamily>{family}</FontFamily><FontSize>{size}</FontSize><FontStyle>Regular</FontStyle></AttributeList></Hmi.Globalization.FontItem>
            </ObjectList></Hmi.Globalization.MultiLingualFont></ObjectList>
            """));
        var svg = XDocument.Parse(Inspect(Screen(label.ToString())).GetProperty("svg").GetString()!);
        var text = Assert.Single(svg.Descendants(XName.Get("text", "http://www.w3.org/2000/svg")));
        Assert.StartsWith(expected, text.Attribute("font-family")!.Value);
        Assert.Equal(pixels, text.Attribute("font-size")!.Value);
        Assert.Equal("end", text.Attribute("text-anchor")!.Value);
        Assert.Equal("400", text.Attribute("font-weight")!.Value);
        Assert.True((double)text.Attribute("y")! < 64);
    }

    [Fact]
    public void NativeButtonPreviewShowsLocalizedReleasedCaption()
    {
        var button = XElement.Parse(Item("2", "Button", "PumpCommand", 24, 40, 180, 44));
        button.Add(XElement.Parse("""
            <ObjectList>
              <MultilingualText ID="3" CompositionName="TextOff"><ObjectList>
                <MultilingualTextItem ID="4" CompositionName="Items"><AttributeList><Culture>zh-CN</Culture><Text><body><p>启动水泵</p></body></Text></AttributeList></MultilingualTextItem>
                <MultilingualTextItem ID="5" CompositionName="Items"><AttributeList><Culture>en-US</Culture><Text><body><p>Start pump</p></body></Text></AttributeList></MultilingualTextItem>
              </ObjectList></MultilingualText>
              <MultilingualText ID="6" CompositionName="TextOn"><ObjectList>
                <MultilingualTextItem ID="7" CompositionName="Items"><AttributeList><Culture>zh-CN</Culture><Text><body><p>释放按钮</p></body></Text></AttributeList></MultilingualTextItem>
              </ObjectList></MultilingualText>
            </ObjectList>
            """));
        var svg = XDocument.Parse(Inspect(Screen(button.ToString())).GetProperty("svg").GetString()!);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal("启动水泵", Assert.Single(svg.Descendants(ns + "text")).Value);
    }

    [Theory]
    [InlineData("ProcessValue", "false", "[MCP_TestValue]")]
    [InlineData("ProcessValue", "true", "ValueField")]
    [InlineData("ProcessValue", "unknown", "ValueField")]
    [InlineData("Visible", "false", "ValueField")]
    public void NativeIoFieldPreviewLabelsOnlyADirectProcessValue(string property, string indirect, string expected)
    {
        var field = XElement.Parse(Item("2", "IOField", "ValueField", 24, 40, 224, 44));
        field.Add(XElement.Parse($"""
            <ObjectList><Hmi.Screen.Property ID="3" CompositionName="Properties">
              <AttributeList><Name>{property}</Name></AttributeList>
              <ObjectList><Hmi.Dynamic.TagConnectionDynamic ID="4" CompositionName="Dynamic">
                <AttributeList><Indirect>{indirect}</Indirect></AttributeList>
                <LinkList><Tag TargetID="@OpenLink"><Name>MCP_TestValue</Name></Tag></LinkList>
              </Hmi.Dynamic.TagConnectionDynamic></ObjectList>
            </Hmi.Screen.Property></ObjectList>
            """));
        var svg = XDocument.Parse(Inspect(Screen(field.ToString())).GetProperty("svg").GetString()!);
        XNamespace ns = "http://www.w3.org/2000/svg";
        Assert.Equal(expected, Assert.Single(svg.Descendants(ns + "text")).Value);
    }

    [Fact]
    public void PackageAppliesGridAfterPrototypeCloning()
    {
        string template = Screen(Item("2", "Button", "Prototype", 180, 180, 100, 44));
        var result = FeatureOperations.Execute("comfort", "build_screen_package", ExtensionWire.Json(new
        {
            resources = new[] { new
            {
                kind = "screen", templateXml = template, name = "New", keepTemplateMembers = false,
                members = new[] { new { prototype = "Prototype", name = "Run" }, new { prototype = "Prototype", name = "Stop" } },
                grids = new[] { new { names = new[] { "Run", "Stop" }, grid = new { region = new { left = 24, top = 60, width = 240, height = 60 }, gap = 12 } } }
            } },
            plcSymbols = Array.Empty<object>()
        }));
        var xml = XDocument.Parse(result.GetProperty("files").EnumerateArray().Single(f => f.GetProperty("path").GetString()!.EndsWith("/payload.xml", StringComparison.Ordinal)).GetProperty("content").GetString()!);
        Assert.Equal("24", Member(xml, "Run").Element("Left")!.Value);
        Assert.Equal("136", Member(xml, "Stop").Element("Left")!.Value);
        Assert.Equal("60", Member(xml, "Stop").Element("Top")!.Value);
        Assert.Equal(2, xml.Descendants("Hmi.Screen.Button").Attributes("ID").Select(a => a.Value).Distinct().Count());
    }

    [Fact]
    public void GridChoosesFittingColumnsAndPreservesCallerOrder()
    {
        string xml = Screen(Item("2", "Button", "A", 200, 200, 100, 44) + Item("3", "Button", "B", 320, 200, 60, 44));
        var rows = ExtensionWire.Json(new ClassicXmlDocument(xml).LayoutCatalog(0, 200)).GetProperty("items").EnumerateArray().Reverse().Select(i => i.GetProperty("selection")).ToArray();
        var output = FeatureOperations.Execute("comfort", "arrange_screen_items", ExtensionWire.Json(new
        {
            snapshot = xml, arguments = new { action = "grid", items = rows, grid = new { region = new { left = 24, top = 40, width = 110, height = 120 }, gap = 12 } }
        }));
        var doc = XDocument.Parse(output.GetProperty("candidateXml").GetString()!);
        Assert.Equal("40", Member(doc, "B").Element("Top")!.Value);
        Assert.Equal("96", Member(doc, "A").Element("Top")!.Value);
    }

    [Fact]
    public void GridKeepsTagLinksAndMultilingualTextExactly()
    {
        string button = Item("2", "Button", "Run", 400, 240, 100, 48)
            .Replace("</Hmi.Screen.Button>", "<LinkList><Tag TargetID='@OpenLink'><Name>Command</Name></Tag></LinkList>" +
                "<ObjectList><MultilingualText ID='3' CompositionName='Text'><ObjectList><MultilingualTextItem ID='4'><AttributeList><Culture>zh-CN</Culture><Text>启动泵组</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList></Hmi.Screen.Button>");
        string xml = Screen(button);
        var result = FeatureOperations.Execute("comfort", "arrange_screen_items", ExtensionWire.Json(new
        {
            snapshot = xml, arguments = new { action = "grid", items = ExtensionWire.Json(new ClassicXmlDocument(xml).LayoutCatalog(0, 200)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("selection")).ToArray(),
                grid = new { region = new { left = 40, top = 60, width = 160, height = 100 } } }
        }));
        var original = XDocument.Parse(xml).Descendants("Hmi.Screen.Button").Single();
        var candidate = XDocument.Parse(result.GetProperty("candidateXml").GetString()!).Descendants("Hmi.Screen.Button").Single();
        Assert.True(XNode.DeepEquals(original.Element("LinkList"), candidate.Element("LinkList")));
        Assert.True(XNode.DeepEquals(original.Element("ObjectList"), candidate.Element("ObjectList")));
        Assert.Equal("启动泵组", XDocument.Parse(Inspect(result.GetProperty("candidateXml").GetString()!).GetProperty("svg").GetString()!).Descendants(XName.Get("text", "http://www.w3.org/2000/svg")).Single().Value);
    }

    [Theory]
    [InlineData("stale")] [InlineData("mixedArguments")] [InlineData("outside")] [InlineData("group")] [InlineData("duplicateName")]
    public void InvalidGridRequestsFailBeforeChangingXml(string problem)
    {
        string xml = Screen(Item("2", "Button", "A", 200, 200, 100, 44));
        var selection = ExtensionWire.Json(new ClassicXmlDocument(xml).LayoutCatalog(0, 200)).GetProperty("items")[0].GetProperty("selection");
        var node = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(new
        {
            snapshot = xml, arguments = new { action = "grid", items = new[] { selection }, grid = new { region = new { left = 24, top = 40, width = 160, height = 120 } } }
        }, ExtensionWire.Options))!;
        if (problem == "stale") node["arguments"]!["items"]![0]!["expectedBounds"]!["left"] = 0;
        if (problem == "mixedArguments") node["arguments"]!["deltaX"] = 1;
        if (problem == "outside") node["arguments"]!["grid"]!["region"]!["left"] = 780;
        if (problem == "group")
            node["snapshot"] = xml.Replace("</Hmi.Screen.Button>", "<ObjectList>" + Item("3", "Button", "Child", 1, 1, 44, 44) + "</ObjectList></Hmi.Screen.Button>");
        if (problem == "duplicateName") node["arguments"]!["items"]!.AsArray().Add(node["arguments"]!["items"]![0]!.DeepClone());
        using var doc = JsonDocument.Parse(node.ToJsonString());
        Assert.ThrowsAny<Exception>(() => FeatureOperations.Execute("comfort", "arrange_screen_items", doc.RootElement));
    }

    [Fact]
    public void V16AllowsValidHorizontalLinesAndRejectsInconsistentEndpoints()
    {
        string xml = Screen(Item("2", "Line", "Rule", 15, 90, 450, 0, "<StartLeft>15</StartLeft><StartTop>90</StartTop><EndLeft>465</EndLeft><EndTop>90</EndTop>"));
        ComfortV16Package.ValidateProjectResource(xml, 800, 480);
        Assert.Throws<ArgumentException>(() => ComfortV16Package.ValidateProjectResource(xml.Replace("<EndLeft>465", "<EndLeft>464"), 800, 480));
    }

    [Fact]
    public void TextPreviewUsesExplicitBackgroundWhileUnknownContainersAreReported()
    {
        string xml = Screen(Item("2", "TextField", "Label", 20, 20, 200, 40, "<Text>许可状态</Text><BackColor>20,60,70</BackColor><ForeColor>250,250,250</ForeColor>"));
        var drawing = Inspect(xml);
        var svg = XDocument.Parse(drawing.GetProperty("svg").GetString()!);
        Assert.Contains(svg.Descendants(XName.Get("rect", "http://www.w3.org/2000/svg")), r => (string?)r.Attribute("fill") == "#143c46");
        string nested = xml.Replace("</Hmi.Screen.TextField>", "<ObjectList>" + Item("3", "Button", "Inner", 0, 0, 44, 44) + "</ObjectList></Hmi.Screen.TextField>");
        Assert.Equal(1, Inspect(nested).GetProperty("issueCounts").GetProperty("unsupportedGeometry").GetInt32());
    }

    [Fact]
    public void NestedGroupsProjectLocalBoundsAndLineEndpointsInLayerPaintOrder()
    {
        string line = Item("5", "Line", "Rule", 2, 3, 24, 0, "<StartLeft>26</StartLeft><StartTop>3</StartTop><EndLeft>2</EndLeft><EndTop>3</EndTop>");
        string structural = "<Hmi.Screen.Group ID='4' CompositionName='ScreenItems'><AttributeList><Name>Structural</Name></AttributeList><ObjectList>" + line + "</ObjectList></Hmi.Screen.Group>";
        string groups = Item("2", "Group", "Outer", 80, 40, 200, 100).Replace("</Hmi.Screen.Group>", "<ObjectList>" +
            Item("3", "Group", "Inner", -4, 10, 160, 80).Replace("</Hmi.Screen.Group>", "<ObjectList>" + structural + "</ObjectList></Hmi.Screen.Group>") + "</ObjectList></Hmi.Screen.Group>");
        string xml = Screen(groups).Replace("<Name>Layer</Name>", "<Name>Top</Name><Index>5</Index>")
            .Replace("</Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen>", "</Hmi.Screen.ScreenLayer>" +
                "<Hmi.Screen.ScreenLayer ID='6' CompositionName='Layers'><AttributeList><Name>Bottom</Name><Index>1</Index></AttributeList><ObjectList>" +
                Item("7", "Rectangle", "Backing", 0, 0, 220, 200) + "</ObjectList></Hmi.Screen.ScreenLayer></ObjectList></Hmi.Screen.Screen>");
        var result = Inspect(xml);
        Assert.Equal(3, result.GetProperty("renderedGroups").GetInt32());
        Assert.Equal("index", result.GetProperty("layerOrder").GetString());
        var layers = result.GetProperty("layers");
        Assert.Equal("Bottom", layers[0].GetProperty("name").GetString());
        XNamespace ns = "http://www.w3.org/2000/svg";
        var svg = XDocument.Parse(result.GetProperty("svg").GetString()!);
        Assert.Equal(new[] { "Bottom", "Top" }, svg.Root!.Elements(ns + "g").Select(g => g.Element(ns + "title")!.Value));
        var renderedLine = svg.Descendants(ns + "line").Single();
        Assert.Equal("102", renderedLine.Attribute("x1")!.Value);
        Assert.Equal("53", renderedLine.Attribute("y2")!.Value);
        Assert.Equal("78", renderedLine.Attribute("x2")!.Value);
        var isolated = FeatureOperations.Execute("comfort", "inspect_screen_drawing", ExtensionWire.Json(new { xml, layerXPath = layers[0].GetProperty("xPath").GetString() }));
        Assert.DoesNotContain(XDocument.Parse(isolated.GetProperty("svg").GetString()!).Descendants(), e => e.Name == ns + "line");
        Assert.Equal("xml", Inspect(xml.Replace("<Index>1</Index>", "<Index>5</Index>")).GetProperty("layerOrder").GetString());
        Assert.Equal(4, Inspect(xml.Replace("<Top>40</Top>", "")).GetProperty("issueCounts").GetProperty("unsupportedGeometry").GetInt32());
    }

    private const string PreviewPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGPgcnRLAQAB4AD2C561NQAAAABJRU5ErkJggg==";

    [Theory]
    [InlineData(PreviewPng, 1)]
    [InlineData("iVBORw0KGgoAAAANSUhEUgAAAAUAAAAFCAYAAAH6aBZzAAAAG0lEQVR4nGPgcnRLYYATqDy4EKY8dgZW9cgYAP3MF+5hbrmyAAAAAElFTkSuQmCC", 5)]
    public void DrawingEmbedsOneSafeImageForRepeatedReferencesAndReportsMissingAssets(string png, int expectedWidth)
    {
        string xml = Screen(Item("2", "GraphicView", "A", 10, 10, 60, 50, "<Graphic external='path'>art\\one.png</Graphic>") +
            Item("3", "GraphicView", "B", 85, 10, 60, 50, "<Graphic external='path'>art/two.png</Graphic>") +
            Item("4", "GraphicView", "Missing", 160, 10, 60, 50, "<Graphic external='path'>art/missing.png</Graphic>"));
        var result = FeatureOperations.Execute("comfort", "inspect_screen_drawing", ExtensionWire.Json(new
        {
            xml, attachments = new[] { new { path = "art/ONE.png", base64 = png }, new { path = "art/two.png", base64 = png } }
        }));
        XNamespace ns = "http://www.w3.org/2000/svg";
        var svg = XDocument.Parse(result.GetProperty("svg").GetString()!);
        Assert.StartsWith("data:image/png;base64,", svg.Descendants(ns + "image").Single().Attribute("href")!.Value);
        Assert.Equal(2, svg.Descendants(ns + "use").Count());
        Assert.Equal(expectedWidth, result.GetProperty("attachments")[0].GetProperty("width").GetInt32());
        Assert.Equal(1, result.GetProperty("issueCounts").GetProperty("missingAttachment").GetInt32());
        Assert.Equal(1, result.GetProperty("placeholderShapes").GetInt32());
        Assert.False(result.GetProperty("projectChanged").GetBoolean());
    }

    [Theory]
    [InlineData("../outside.png", PreviewPng)] [InlineData("https://example.org/file.png", PreviewPng)]
    [InlineData("NUL.png", PreviewPng)] [InlineData("art/picture.jpg", PreviewPng)]
    [InlineData("art/picture.png", "PHN2Zy8+")] [InlineData("art/picture.png", "iVBORw0KGgo=")]
    // PNG 结构和 CRC 合法，IDAT 的压缩像素流损坏。
    [InlineData("art/picture.png", "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAAA0lEQVT////5dGiwAAAAAElFTkSuQmCC")]
    [InlineData("art/picture.png", "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAB0lEQVR4nP8B4AD2c5G0MAAAAABJRU5ErkJggg==")]
    [InlineData("art/picture.png", "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGPgcnRLAQAB4AAAX0DiHAAAAABJRU5ErkJggg==")]
    [InlineData("art/picture.jpg", "/9j/wAALCAABAAEBAREA/9oACAEBAAA/AAD/2Q==")]
    public void DrawingRejectsUnsafeAttachmentInputs(string path, string base64)
    {
        Assert.Throws<ArgumentException>(() => FeatureOperations.Execute("comfort", "inspect_screen_drawing", ExtensionWire.Json(new
        {
            xml = Screen(""), attachments = new[] { new { path, base64 } }
        })));
    }

    [Theory]
    [InlineData("Ready\nStop\nCheck interlock")]
    [InlineData("<body><p>Ready<br/>Stop</p><p>Check interlock</p></body>")]
    [InlineData("&lt;body&gt;&lt;p&gt;Ready&lt;br/&gt;Stop&lt;/p&gt;&lt;p&gt;Check interlock&lt;/p&gt;&lt;/body&gt;")]
    public void DrawingKeepsStaticLineBreaksInsideOneClippedCaption(string content)
    {
        string xml = Screen(Item("2", "TextField", "Label", 20, 20, 280, 100, "<Text>" + content + "</Text>"));
        var result = Inspect(xml);
        XNamespace ns = "http://www.w3.org/2000/svg";
        var svg = XDocument.Parse(result.GetProperty("svg").GetString()!);
        var caption = svg.Descendants(ns + "text").Single();
        var lines = caption.Elements(ns + "tspan").ToArray();
        Assert.Equal(new[] { "Ready", "Stop", "Check interlock" }, lines.Select(line => line.Value));
        Assert.Equal("url(#caption-0)", (string?)caption.Attribute("clip-path"));
        var y = lines.Select(line => (double)line.Attribute("y")!).ToArray();
        Assert.Equal(y.OrderBy(value => value).Distinct(), y);
        Assert.All(y, value => Assert.InRange(value, 20, 120));
    }

    [Fact]
    public void DrawingDiagnosticPathCountsSameNameSiblingsOutsideScreenItems()
    {
        string unrelated = Item("2", "TextField", "Other", 0, 0, 50, 50).Replace("CompositionName='ScreenItems'", "CompositionName='Other'");
        string xml = Screen(unrelated + Item("3", "TextField", "Outside", 790, 20, 60, 40, "<Text>Test</Text>"));
        var issue = Inspect(xml).GetProperty("issues").EnumerateArray().Single();
        Assert.EndsWith("/Hmi.Screen.TextField[2]", issue.GetProperty("xPath").GetString());
    }
}
