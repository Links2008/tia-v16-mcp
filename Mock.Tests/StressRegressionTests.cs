using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class StressRegressionTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "mock-stress-regression-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(workspace)) Directory.Delete(workspace, true); }
    private MockSession LargeHmi(bool missingLastBinding)
    {
        var state = MockSamples.CreateProject();
        for (int index = 0; index < 60; index++)
        {
            var doc = XDocument.Parse(MockSamples.Screen); string name = "Large_" + index;
            var fields = doc.Root!.Element("Hmi.Screen.Screen")!.Element("AttributeList")!;
            fields.Element("Name")!.Value = name; fields.Element("Number")!.Value = (index + 2).ToString();
            if (missingLastBinding && index == 59) doc.Descendants("Tag").First().Element("Name")!.Value = "MissingTailTag";
            state.Resources.Add(MockSamples.Resource("HMI_1", MockSamples.Screens, name, "Siemens.Engineering.Hmi.Screen.Screen", "xml", doc.ToString()));
        }
        Directory.CreateDirectory(workspace); string path = Path.Combine(workspace, "project.mock-tia.json");
        File.WriteAllText(path, JsonSerializer.Serialize(state, JsonDefaults.Options));
        var session = new MockSession(workspace); session.Attach(-16, path); return session;
    }
    [Fact] public void WholeProjectHmiValidationIsNotLimitedToOneImportPackage()
    {
        using var session = LargeHmi(false);
        var result = JsonSerializer.SerializeToElement(session.Compile("HMI_1"), JsonDefaults.Options);
        Assert.Equal(0, result.GetProperty("errors").GetInt32());
        Assert.False(result.GetProperty("nativeCompileVerified").GetBoolean());
    }
    [Fact] public void LargeProjectValidationStillChecksTheLastScreen()
    {
        using var session = LargeHmi(true);
        var result = JsonSerializer.SerializeToElement(session.Compile("HMI_1"), JsonDefaults.Options);
        Assert.True(result.GetProperty("errors").GetInt32() > 0);
        Assert.Contains("MissingTailTag", result.GetProperty("messages").GetRawText());
    }
    [Fact] public void PublicPackageValidationKeepsItsExistingResourceLimit()
        => Assert.Throws<ArgumentException>(() => ComfortPackage.ValidateBindings(new ComfortBindingInput {
            ResourceXml = Enumerable.Repeat(MockSamples.Screen, 51).ToArray(), PlcSymbols = Array.Empty<ComfortPlcSymbol>() }));
}
