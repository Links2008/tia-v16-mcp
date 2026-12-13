using System;
using System.IO;
using System.Text.Json;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class MockSessionTests : IDisposable
{
    private readonly string workspace = Path.Combine(Path.GetTempPath(), "siemens-mock-tests-" + Guid.NewGuid().ToString("N"));
    private string ProjectPath => Path.Combine(workspace, "project.mock-tia.json");
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonDefaults.Options);
    private MockSession Open()
    {
        var session = new MockSession(workspace); session.Attach(-16, ProjectPath); return session;
    }
    private static string Fingerprint(MockSession session) => Json(session.ReadPlcObject("PLC_1", "")).GetProperty("fingerprint").GetString()!;
    private static JsonElement PreviewSource(MockSession session, string name, string code) => Json(session.PreviewPlcSource("PLC_1", Fingerprint(session), name, "SCL", code, true));
    private static object Apply(MockSession session, JsonElement plan) => session.ApplyEngineeringPlan(plan.GetProperty("planId").GetString()!, plan.GetProperty("candidateSha256").GetString()!);
    private const string Source = "FUNCTION \"FC_Persist\" : Void\n// 模拟源代码\nBEGIN\n    ;\nEND_FUNCTION\n";
    public void Dispose() { if (Directory.Exists(workspace)) Directory.Delete(workspace, true); }

    [Theory]
    [InlineData("KP400", 480, 272)]
    [InlineData("KTP400", 480, 272)]
    [InlineData("KP700", 800, 480)]
    [InlineData("TP700", 800, 480)]
    [InlineData("KP900", 800, 480)]
    [InlineData("TP900", 800, 480)]
    [InlineData("KP1200", 1280, 800)]
    [InlineData("TP1200", 1280, 800)]
    [InlineData("KP1500", 1280, 800)]
    [InlineData("TP1500", 1280, 800)]
    [InlineData("TP1900", 1366, 768)]
    [InlineData("TP2200", 1920, 1080)]
    public void PanelInSavedModelControlsStatusValidationAndSurvivesReopen(string model, int width, int height)
    {
        var project = MockSamples.CreateProject();
        project.Resources.Find(r => r.Path == MockSamples.Screens + "/n:Main")!.Content = MockSamples.Screen
            .Replace("<Width>800</Width>", $"<Width>{width}</Width>").Replace("<Height>480</Height>", $"<Height>{height}</Height>");
        string json = JsonSerializer.Serialize(project, JsonDefaults.Options);
        Directory.CreateDirectory(workspace);
        File.WriteAllText(ProjectPath, "{\"panelModel\":" + JsonSerializer.Serialize(model) + "," + json.Substring(1));
        using var session = Open();
        var panel = Json(session.Status()).GetProperty("hmis")[0];
        Assert.Equal(model + " Comfort / synthetic", panel.GetProperty("deviceType").GetString());
        Assert.Equal(width, panel.GetProperty("width").GetInt32());
        Assert.Equal(height, panel.GetProperty("height").GetInt32());
        Assert.Equal("Success", Json(session.Compile("HMI_1")).GetProperty("state").GetString());
        session.Save(ProjectPath);
        Assert.Equal(panel.GetRawText(), Json(session.Reopen(ProjectPath)).GetProperty("hmis")[0].GetRawText());
    }

    [Fact] public void RequiresExplicitSyntheticAttachmentAndNeverOpensAp16()
    {
        using var session = new MockSession(workspace);
        Assert.Throws<InvalidOperationException>(() => session.ReadPlcObject("PLC_1", ""));
        Assert.Throws<ArgumentException>(() => session.Attach(-16, Path.Combine(workspace, "real.ap16")));
        Assert.False(File.Exists(Path.Combine(workspace, "real.ap16")));
    }
    [Fact] public void WorkspaceHasAnExclusiveLifetimeLock()
    {
        using (var first = Open()) Assert.ThrowsAny<IOException>(() => new MockSession(workspace));
        using var second = Open(); Assert.True(Json(second.Status()).GetProperty("attached").GetBoolean());
    }
    [Fact] public void SourceContentSurvivesSaveReopenAndNewSession()
    {
        using (var session = Open())
        {
            Apply(session, PreviewSource(session, "PersistSource", Source));
            Assert.Equal(Source, Json(session.ReadPlcResource("PLC_1", "p:BlockGroup/p:Blocks/n:FC_Persist")).GetProperty("sourceCode").GetString());
            Assert.False(Json(session.CompilePlc("PLC_1")).GetProperty("nativeCompileVerified").GetBoolean());
            session.Save(ProjectPath); session.Reopen(ProjectPath);
            Assert.False(Json(session.Status()).GetProperty("projectModified").GetBoolean());
        }
        using var reopened = Open();
        Assert.Equal(Source, Json(reopened.ReadPlcResource("PLC_1", "p:BlockGroup/p:Blocks/n:FC_Persist")).GetProperty("sourceCode").GetString());
    }
    [Fact] public void TamperedCandidateAndRepeatedApplyCannotChangeState()
    {
        using var session = Open(); string before = Fingerprint(session);
        var plan = PreviewSource(session, "PersistSource", Source);
        string candidate = Path.Combine(plan.GetProperty("artifactDirectory").GetString()!, "candidate-files", "payload.scl");
        File.AppendAllText(candidate, "// changed");
        Assert.Throws<InvalidOperationException>(() => Apply(session, plan)); Assert.Equal(before, Fingerprint(session));
        var valid = PreviewSource(session, "FreshSource", Source); Apply(session, valid);
        Assert.Throws<InvalidOperationException>(() => Apply(session, valid));
    }
    [Fact] public void ConcurrentPreviewsDetectStaleProjectAndFailedSourceRollsBack()
    {
        using var session = Open();
        var first = PreviewSource(session, "FirstSource", Source);
        var stale = PreviewSource(session, "SecondSource", Source.Replace("FC_Persist", "FC_Other"));
        Apply(session, first); string after = Fingerprint(session);
        Assert.Throws<InvalidOperationException>(() => Apply(session, stale)); Assert.Equal(after, Fingerprint(session));
        Assert.ThrowsAny<Exception>(() => PreviewSource(session, "BrokenSource", "FUNCTION \"Bad\" : Void\nBEGIN\n"));
        Assert.Equal(after, Fingerprint(session));
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"name\":\"bad\",\"projectId\":\"0123456789abcdef0123456789abcdef\",\"revision\":0,\"resources\":[]}")]
    [InlineData("{\"format\":\"siemens-mcp-mock-project-v1\",\"name\":\"bad\",\"revision\":0,\"resources\":[]}")]
    [InlineData("{\"format\":\"siemens-mcp-mock-project-v1\",\"name\":\"bad\",\"projectId\":\"0123456789abcdef0123456789abcdef\",\"revision\":0}")]
    public void MissingPersistedFieldsAreRejectedWithoutResettingState(string invalid)
    {
        Directory.CreateDirectory(workspace); File.WriteAllText(ProjectPath, invalid);
        Assert.Throws<JsonException>(() => new MockSession(workspace));
        Assert.Equal(invalid, File.ReadAllText(ProjectPath));
    }
    [Fact] public void ExportedPlcBundleRoundTripsExternalSourceIdentityAndExactContent()
    {
        using var session = Open(); Apply(session, PreviewSource(session, "PersistSource", Source));
        string directory = Json(session.ExportPlcObjects("PLC_1", "")).GetProperty("artifactDirectory").GetString()!;
        var plan = Json(session.PreviewPlc("bundle", "PLC_1", "", Fingerprint(session), null, "", null, directory, true));
        Apply(session, plan);
        Assert.Equal(Source, Json(session.ReadPlcResource("PLC_1", "p:BlockGroup/p:Blocks/n:FC_Persist")).GetProperty("sourceCode").GetString());
        Assert.Equal(Source, Json(session.ReadPlcResource("PLC_1", "p:ExternalSourceGroup/p:ExternalSources/n:PersistSource")).GetProperty("sourceCode").GetString());
    }
    [Fact] public void ExternalSourceEditPreservesItsNameAndDoesNotRegenerateBlocks()
    {
        using var session = Open(); Apply(session, PreviewSource(session, "PersistSource", Source));
        const string path = "p:ExternalSourceGroup/p:ExternalSources/n:PersistSource";
        string fingerprint = Json(session.ReadPlcObject("PLC_1", path)).GetProperty("fingerprint").GetString()!;
        string changed = Source.Replace("FC_Persist", "FC_Future");
        var plan = Json(session.PreviewPlc("edit", "PLC_1", path, fingerprint, new[] { new EngineeringEdit { Attribute = "SourceCode", ExpectedValue = Source, NewValue = changed } }, "", null, "", false));
        Apply(session, plan);
        Assert.Equal(changed, Json(session.ReadPlcResource("PLC_1", path)).GetProperty("sourceCode").GetString());
        Assert.Equal(Source, Json(session.ReadPlcResource("PLC_1", "p:BlockGroup/p:Blocks/n:FC_Persist")).GetProperty("sourceCode").GetString());
        Assert.Throws<System.Collections.Generic.KeyNotFoundException>(() => session.ReadPlcResource("PLC_1", "p:BlockGroup/p:Blocks/n:FC_Future"));
    }
}
