using System;
using System.IO;
using System.Text.Json;
using SiemensMCPServer;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;
using Xunit;

public sealed class AuditInputAndLeaseTests
{
    [Fact] public void SharedDeserializersRejectDuplicateFields()
    {
        const string data = "{\"name\":\"first\",\"name\":\"second\",\"language\":\"SCL\",\"code\":\"x\",\"allowBlockReplacement\":false}";
        using var document = JsonDocument.Parse(data);
        Assert.Throws<JsonException>(() => ExtensionWire.Parse<PlcSourceInput>(document.RootElement));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PlcSourceInput>(data, JsonDefaults.Options));
    }
    [Fact] public void ExpiredPreviewsReleaseCapacityButCanNeverBeApplied()
    {
        string directory = Path.Combine(Path.GetTempPath(), "preview-audit-" + Guid.NewGuid().ToString("N"));
        var now = new DateTime(2026, 10, 30, 0, 0, 0, DateTimeKind.Utc);
        var settings = new SafeguardSettings { PreviewLifetimeMinutes = 1, MaxPendingPreviews = 1 };
        var backend = new Backend(); var workflow = new EngineeringWorkflow(backend, directory, () => settings, () => now);
        var edits = new[] { new EngineeringEdit { Attribute = "Value", ExpectedValue = "before", NewValue = "after" } };
        try
        {
            var first = ExtensionWire.Json(workflow.Preview("edit", "mock", "", backend.State.Fingerprint, edits));
            Assert.Throws<InvalidOperationException>(() => workflow.Preview("edit", "mock", "", backend.State.Fingerprint, edits));
            now = now.AddMinutes(2);
            var next = ExtensionWire.Json(workflow.Preview("edit", "mock", "", backend.State.Fingerprint, edits));
            Assert.NotEqual(first.GetProperty("planId").GetString(), next.GetProperty("planId").GetString());
            Assert.Throws<InvalidOperationException>(() => workflow.Apply(first.GetProperty("planId").GetString()!, first.GetProperty("candidateSha256").GetString()!));
            Assert.Equal(0, backend.Applies);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    [Fact] public void ExpiredExtensionBindingsAreRemovedWhenNewPlansAreAdded()
    {
        var store = new ExtensionPlanStore();
        store.Add("old", new ExtensionPlanBinding { Module = "comfort", Generation = "v1", Hash = "a", ExpiresUtc = DateTime.UtcNow.AddMinutes(-1) });
        store.Add("live", new ExtensionPlanBinding { Module = "comfort", Generation = "v1", Hash = "b", ExpiresUtc = DateTime.UtcNow.AddHours(1) });
        Assert.Contains("Unknown", Assert.Throws<InvalidOperationException>(() => store.Take("old", "a", _ => "v1")).Message);
        Assert.Throws<InvalidOperationException>(() => store.Take("live", "wrong", _ => "v1"));
        Assert.Equal("b", store.Take("live", "b", _ => "v1").Hash);
    }
    [Fact] public void ExtensionBindingsFollowInnerInvalidationBeforeTheirOriginalExpiry()
    {
        var store = new ExtensionPlanStore();
        store.Add("invalidated", new ExtensionPlanBinding { Hash = "a", ExpiresUtc = DateTime.UtcNow.AddHours(1) });
        store.Add("live", new ExtensionPlanBinding { Hash = "b", ExpiresUtc = DateTime.UtcNow.AddHours(1) });
        store.Prune((id, _) => id == "live");
        Assert.Throws<InvalidOperationException>(() => store.Take("invalidated", "a", _ => ""));
        Assert.Equal("b", store.Take("live", "b", _ => "").Hash);
    }
    [Fact] public void ExpirySweepReadsSettingsOnlyABoundedNumberOfTimes()
    {
        int reads = 0; var now = DateTime.UtcNow;
        var policy = new PreviewPolicy(() => { reads++; return new SafeguardSettings { MaxPendingPreviews = 1000 }; }, () => now);
        var plans = new System.Collections.Generic.Dictionary<string, DateTime>();
        for (int index = 0; index < 500; index++) plans.Add(index.ToString(), now.AddHours(-2));
        policy.RequireCapacity(plans, value => value, value => value.AddMinutes(30));
        Assert.Empty(plans); Assert.InRange(reads, 1, 2);
    }
    [Fact] public void BundleMetadataCannotSelectTheLastDuplicateFormat()
    {
        string directory = Path.Combine(Path.GetTempPath(), "bundle-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "export-index.json"), "{\"format\":\"wrong\",\"format\":\"tia-engineering-export-v1\",\"entries\":[],\"failures\":[]}");
            Assert.Throws<JsonException>(() => TransferBundle.Read(directory));
        }
        finally { Directory.Delete(directory, true); }
    }
    private sealed class Backend : IEngineeringBackend
    {
        public int Applies;
        public EngineeringSnapshot State = new EngineeringSnapshot { TargetId = "mock", NativeType = "Mock.Resource", Attributes = new[] {
            new EngineeringValue { Name = "Value", Type = "System.String", Value = "before", Editable = true } } };
        public EngineeringSnapshot ReadEngineering(string targetId, string path) => State;
        public void ValidateCreation(EngineeringSnapshot state, string type, CreationArgument[] args) => throw new NotSupportedException();
        public object ExportEngineering(string targetId, string path, string directory, bool requireComplete) => throw new NotSupportedException();
        public object ValidateImport(EngineeringPlan plan) => throw new NotSupportedException();
        public object ApplyEngineering(EngineeringPlan plan) { Applies++; return new { }; }
    }
}
