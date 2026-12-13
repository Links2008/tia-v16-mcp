using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class AuditRegressionTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "mock-audit-" + Guid.NewGuid().ToString("N"));
    private string ProjectFile => Path.Combine(workspace, "project.mock-tia.json");
    private static JsonElement Json(object data) => JsonSerializer.SerializeToElement(data, JsonDefaults.Options);
    private MockSession Open() { var session = new MockSession(workspace); session.Attach(-16, ProjectFile); return session; }
    private static string Fingerprint(MockSession session) => Json(session.ReadEngineeringObject("HMI_1", "")).GetProperty("fingerprint").GetString()!;
    public void Dispose() { if (Directory.Exists(workspace)) Directory.Delete(workspace, true); }

    [Fact] public void SaveRefusesExternalChangesAndReopenAcceptsReviewedDiskState()
    {
        using var session = Open(); session.Save(ProjectFile);
        var state = JsonSerializer.Deserialize<MockProjectState>(File.ReadAllText(ProjectFile), JsonDefaults.Options)!;
        state.Name = "external-change";
        string changed = JsonSerializer.Serialize(state, JsonDefaults.Options); File.WriteAllText(ProjectFile, changed);
        Assert.Throws<IOException>(() => session.Save(ProjectFile));
        Assert.Equal(changed, File.ReadAllText(ProjectFile));
        session.Reopen(ProjectFile); session.Save(ProjectFile);
        Assert.Equal("external-change", JsonDocument.Parse(File.ReadAllText(ProjectFile)).RootElement.GetProperty("name").GetString());
    }
    [Fact] public void FirstSaveCannotOverwriteAFileCreatedAfterOpening()
    {
        using var session = Open();
        string external = JsonSerializer.Serialize(MockSamples.CreateProject(), JsonDefaults.Options); File.WriteAllText(ProjectFile, external);
        Assert.Throws<IOException>(() => session.Save(ProjectFile));
        Assert.Equal(external, File.ReadAllText(ProjectFile));
    }
    [Fact] public void DeletedSavedFileIsNotSilentlyRecreated()
    {
        using var session = Open(); session.Save(ProjectFile); File.Delete(ProjectFile);
        Assert.Throws<IOException>(() => session.Save(ProjectFile)); Assert.False(File.Exists(ProjectFile));
    }
    [Theory][InlineData("path")][InlineData("name")][InlineData("nativeType")][InlineData("content")]
    public void SavedResourceIdentityAndContentMustAgree(string field)
    {
        Directory.CreateDirectory(workspace); var state = MockSamples.CreateProject(); var resource = state.Resources[0];
        if (field == "path") resource.Path = MockSamples.PlcBlocks + "/n:WrongIdentity";
        if (field == "name") resource.Name = "WrongIdentity";
        if (field == "nativeType") resource.NativeType = "Siemens.Engineering.Hmi.Screen.Screen";
        if (field == "content") resource.Content = "broken xml";
        string invalid = JsonSerializer.Serialize(state, JsonDefaults.Options); File.WriteAllText(ProjectFile, invalid);
        Assert.Throws<InvalidDataException>(() => { using var loaded = new MockSession(workspace); });
        Assert.Equal(invalid, File.ReadAllText(ProjectFile));
    }
    [Fact] public void SavedDuplicatePropertiesAreRejected()
    {
        Directory.CreateDirectory(workspace);
        string invalid = JsonSerializer.Serialize(MockSamples.CreateProject(), JsonDefaults.Options).Replace("\"revision\": 0", "\"revision\": 1, \"revision\": 0");
        File.WriteAllText(ProjectFile, invalid);
        Assert.Throws<JsonException>(() => { using var loaded = new MockSession(workspace); }); Assert.Equal(invalid, File.ReadAllText(ProjectFile));
    }
    [Fact] public async Task DuplicateExtensionArgumentsAreRejectedBeforeExecution()
    {
        using var runtime = new MockRuntime(workspace, true);
        const string input = "{\"name\":\"first\",\"name\":\"second\",\"language\":\"SCL\",\"code\":\"FUNCTION X : Void\\nBEGIN\\nEND_FUNCTION\",\"allowBlockReplacement\":false}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ReadExtension("plc", "inspect_source", input, CancellationToken.None));
    }
    [Theory][InlineData("1280", "480", "2")][InlineData("800", "600", "2")][InlineData("800", "480", "1")][InlineData("800", "480", "01")]
    public void NativeRejectedScreenDimensionsAndDuplicateNumbersAreRejectedAtPreview(string width, string height, string number)
    {
        using var session = Open(); string before = Fingerprint(session);
        var doc = XDocument.Parse(MockSamples.Screen); var attributes = doc.Root!.Element("Hmi.Screen.Screen")!.Element("AttributeList")!;
        attributes.Element("Name")!.Value = "AuditScreen"; attributes.Element("Width")!.Value = width;
        attributes.Element("Height")!.Value = height; attributes.Element("Number")!.Value = number;
        string directory = Path.Combine(workspace, "candidate"); Directory.CreateDirectory(directory); File.WriteAllText(Path.Combine(directory, "payload.xml"), doc.ToString());
        var target = Json(session.ReadEngineeringObject("HMI_1", MockSamples.Screens));
        Assert.Throws<ArgumentException>(() => session.PreviewEngineering("import", "HMI_1", MockSamples.Screens,
            target.GetProperty("fingerprint").GetString()!, null, "", null, directory, false));
        Assert.Equal(before, Fingerprint(session));
    }
    [Fact] public void EquivalentIntegerDimensionsCanBeImportedCompiledAndReopened()
    {
        using var session = Open(); var doc = XDocument.Parse(MockSamples.Screen);
        var fields = doc.Root!.Element("Hmi.Screen.Screen")!.Element("AttributeList")!;
        fields.Element("Name")!.Value = "EquivalentNumbers"; fields.Element("Number")!.Value = "02";
        fields.Element("Width")!.Value = "0800"; fields.Element("Height")!.Value = "+480";
        string directory = Path.Combine(workspace, "numeric"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "payload.xml"), doc.ToString());
        var state = Json(session.ReadEngineeringObject("HMI_1", MockSamples.Screens));
        var plan = Json(session.PreviewEngineering("import", "HMI_1", MockSamples.Screens, state.GetProperty("fingerprint").GetString()!, null, "", null, directory, false));
        session.ApplyEngineeringPlan(plan.GetProperty("planId").GetString()!, plan.GetProperty("candidateSha256").GetString()!);
        Assert.Equal(0, Json(session.Compile("HMI_1")).GetProperty("errors").GetInt32());
        session.Save(ProjectFile); session.Reopen(ProjectFile);
        Assert.Contains("EquivalentNumbers", Json(session.ReadEngineeringObject("HMI_1", MockSamples.Screens)).GetRawText());
    }
    [Fact] public void ClassicEditsCannotIntroduceDuplicateScreenNumbers()
    {
        using var session = Open();
        var doc = XDocument.Parse(MockSamples.Screen); var attributes = doc.Root!.Element("Hmi.Screen.Screen")!.Element("AttributeList")!;
        attributes.Element("Name")!.Value = "Second"; attributes.Element("Number")!.Value = "2";
        string directory = Path.Combine(workspace, "second"); Directory.CreateDirectory(directory); File.WriteAllText(Path.Combine(directory, "payload.xml"), doc.ToString());
        var target = Json(session.ReadEngineeringObject("HMI_1", MockSamples.Screens));
        var plan = Json(session.PreviewEngineering("import", "HMI_1", MockSamples.Screens, target.GetProperty("fingerprint").GetString()!, null, "", null, directory, false));
        session.ApplyEngineeringPlan(plan.GetProperty("planId").GetString()!, plan.GetProperty("candidateSha256").GetString()!);
        var original = session.ReadClassicResource("HMI_1", MockSamples.Screens + "/n:Main");
        string before = Fingerprint(session); var candidate = XDocument.Parse(File.ReadAllText(Path.Combine(original.Directory, original.XmlFile)));
        candidate.Root!.Element("Hmi.Screen.Screen")!.Element("AttributeList")!.Element("Number")!.Value = "2";
        string edit = Path.Combine(workspace, "edit"); Directory.CreateDirectory(edit); File.WriteAllText(Path.Combine(edit, original.XmlFile), candidate.ToString());
        Assert.Throws<ArgumentException>(() => session.ImportClassicResource(original, edit, original.Fingerprint));
        Assert.Equal(before, Fingerprint(session));
    }
}
