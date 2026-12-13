using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class MockClassicTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "siemens-mock-classic-" + Guid.NewGuid().ToString("N"));
    private const string ScreenPath = "p:ScreenFolder/p:Screens/n:Main";
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonDefaults.Options);
    private MockSession Open()
    {
        var session = new MockSession(workspace); session.Attach(-16, Path.Combine(workspace, "project.mock-tia.json")); return session;
    }
    public void Dispose() { if (Directory.Exists(workspace)) Directory.Delete(workspace, true); }
    private static ClassicXmlEdit[] Move(string old, string next) => new[] { new ClassicXmlEdit {
        XPath = "//Hmi.Screen.IOField/AttributeList/Left", ExpectedValue = old, NewValue = next } };
    private static JsonElement Read(MockSession session) => Json(session.ReadClassicXml("HMI_1", ScreenPath));
    private static object Apply(MockSession session, JsonElement plan) => session.ApplyClassicXml(plan.GetProperty("planId").GetString()!, plan.GetProperty("candidateSha256").GetString()!);
    private string Candidate(string xml, bool extra = false)
    {
        string directory = Path.Combine(workspace, "candidates", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "resource.xml"), xml, new UTF8Encoding(false));
        if (extra) File.WriteAllText(Path.Combine(directory, "extra.txt"), "不允许的附件");
        return directory;
    }

    [Fact] public void ReadsClassicXmlWithoutChangingModelAndMarksSimulation()
    {
        using var session = Open(); var before = Json(session.Status()); var resource = Read(session);
        Assert.True(resource.GetProperty("simulation").GetBoolean()); Assert.False(resource.GetProperty("nativeCompileVerified").GetBoolean());
        Assert.Contains("PrototypeField", resource.GetProperty("xml").GetString());
        Assert.Equal(before.GetProperty("revision").GetInt64(), Json(session.Status()).GetProperty("revision").GetInt64());
        Assert.Equal(resource.GetProperty("fingerprint").GetString(), Read(session).GetProperty("fingerprint").GetString());
    }

    [Fact] public void ClassicPreviewIsSingleUseAndRejectsStaleTarget()
    {
        using var session = Open(); var before = Read(session); string fingerprint = before.GetProperty("fingerprint").GetString()!;
        var first = Json(session.PreviewClassicXml("HMI_1", ScreenPath, fingerprint, Move("10", "35")));
        var stale = Json(session.PreviewClassicXml("HMI_1", ScreenPath, fingerprint, Move("10", "40")));
        Assert.Equal(before.GetProperty("xml").GetString(), Read(session).GetProperty("xml").GetString());
        Assert.Equal("applied", Json(Apply(session, first)).GetProperty("state").GetString());
        string after = Read(session).GetProperty("xml").GetString()!;
        Assert.Contains("<Left>35</Left>", after);
        Assert.Throws<InvalidOperationException>(() => Apply(session, stale));
        Assert.Throws<InvalidOperationException>(() => Apply(session, first));
        Assert.Equal(after, Read(session).GetProperty("xml").GetString());
    }

    [Fact] public void IdentityChangeAndExtraFilesFailWithoutPartialCommit()
    {
        using var session = Open(); var before = session.ReadClassicResource("HMI_1", ScreenPath); string fingerprint = before.Fingerprint;
        string original = File.ReadAllText(Path.Combine(before.Directory, before.XmlFile));
        Assert.ThrowsAny<Exception>(() => session.ImportClassicResource(before, Candidate(original.Replace("<Name>Main</Name>", "<Name>Other</Name>")), fingerprint));
        Assert.ThrowsAny<Exception>(() => session.ImportClassicResource(before, Candidate(original.Replace("<Left>10</Left>", "<Left>15</Left>"), extra: true), fingerprint));
        Assert.Equal(fingerprint, session.ReadClassicResource("HMI_1", ScreenPath).Fingerprint);
        Assert.Equal(0, Json(session.Status()).GetProperty("revision").GetInt64());
    }

    [Fact] public void ComfortExtensionReusesClassicPreviewAndPreservesHashRetry()
    {
        using var session = Open(); var resource = Read(session);
        var layout = FeatureOperations.Execute("comfort", "inspect_screen_layout", ExtensionWire.Json(new { xml = resource.GetProperty("xml").GetString() }));
        var selection = layout.GetProperty("items").EnumerateArray().First(row => row.GetProperty("name").GetString() == "PrototypeField").GetProperty("selection");
        var plan = Json(session.PreviewExtension("comfort", "arrange_screen_items", "HMI_1", ScreenPath,
            resource.GetProperty("fingerprint").GetString()!, ExtensionWire.Json(new { action = "move", items = new[] { selection }, deltaX = 5, deltaY = 0 })));
        string id = plan.GetProperty("planId").GetString()!, hash = plan.GetProperty("candidateSha256").GetString()!;
        Assert.Throws<InvalidOperationException>(() => session.ApplyExtension(id, new string('0', 64)));
        Assert.Equal(resource.GetProperty("xml").GetString(), Read(session).GetProperty("xml").GetString());
        Assert.Equal("applied", Json(session.ApplyExtension(id, hash)).GetProperty("state").GetString());
        Assert.Contains("<Left>15</Left>", Read(session).GetProperty("xml").GetString());
        Assert.Throws<InvalidOperationException>(() => session.ApplyExtension(id, hash));
        Assert.Throws<NotSupportedException>(() => session.PreviewExtension("unified", "edit_object", "HMI_1", ScreenPath, "", ExtensionWire.Json(new { })));
    }

    [Fact] public void DanglingNativeIdsAndOutsideWorkspaceCandidatesAreRejected()
    {
        using var session = Open(); var before = session.ReadClassicResource("HMI_1", ScreenPath); string fingerprint = before.Fingerprint;
        string original = File.ReadAllText(Path.Combine(before.Directory, before.XmlFile));
        string invalid = original.Replace("<LinkList><Tag", "<LinkList><Owner TargetID='missing'/><Tag");
        Assert.ThrowsAny<Exception>(() => session.ImportClassicResource(before, Candidate(invalid), fingerprint));
        Assert.ThrowsAny<IOException>(() => session.ImportClassicResource(before, Path.GetTempPath(), fingerprint));
        Assert.Equal(fingerprint, session.ReadClassicResource("HMI_1", ScreenPath).Fingerprint);
    }
}
