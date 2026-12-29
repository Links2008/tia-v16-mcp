using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Mcp;
using Xunit;

namespace SiemensMCPServer.Tests;

// File/driver fixtures only. No worker, MCP transport or native application is started.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class ResourceOwnershipTests
{
    private sealed class Driver : IResourceProcessDriver
    {
        internal readonly Dictionary<int, ResourceIdentity> Processes = new();
        internal Action? Capturing;
        internal Driver() => Add(Process.GetCurrentProcess().Id, "100", @"c:\fixture\supervisor.exe");
        internal void Add(int pid = 100001, string created = "200", string executable = @"c:\fixture\worker.exe") => Processes[pid] = new ResourceIdentity { HostId = new string('f', 64), Pid = pid, Created = created, Executable = executable };
        public ResourceIdentity Capture(int pid) { Capturing?.Invoke(); return Processes[pid]; }
        public string State(ResourceIdentity identity) => !Processes.TryGetValue(identity.Pid, out var current) ? "absent" : current.Same(identity) ? "alive" : "different";
    }
    private sealed class Scratch : IDisposable
    {
        internal readonly string Root = Path.Combine(Path.GetTempPath(), "siemens-resource-contract-" + Guid.NewGuid().ToString("N"));
        internal string Resources => Path.Combine(Root, "resources");
        internal string FilePath(string id) => Path.Combine(Resources, id + ".json");
        internal JsonElement Read(string id) => JsonDocument.Parse(File.ReadAllBytes(FilePath(id))).RootElement.Clone();
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
    [Fact] public async System.Threading.Tasks.Task BriefLedgerContentionDoesNotReplayReservation()
    {
        using var temp = new Scratch();
        var store = new ResourceOwnership(temp.Root, new Driver());
        Directory.CreateDirectory(temp.Resources);
        using var held = new FileStream(Path.Combine(temp.Resources, "ledger.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        held.Lock(0, 1);
        var started = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = System.Threading.Tasks.Task.Run(() => { started.SetResult(true); return store.Begin("contention"); });
        try
        {
            await started.Task;
            await System.Threading.Tasks.Task.Delay(100);
            Assert.False(pending.IsCompleted);
        }
        finally { held.Unlock(0, 1); }
        string id = await pending;
        Assert.True(File.Exists(temp.FilePath(id)));
        Assert.Single(Directory.GetFiles(temp.Resources, "*.json"));
    }

    [Fact] public async System.Threading.Tasks.Task ColdLedgerCanWaitBeyondTheOldTwoSecondCutoffWithoutReplayingWork()
    {
        using var temp = new Scratch();
        Directory.CreateDirectory(temp.Resources);
        using var held = new FileStream(Path.Combine(temp.Resources, "ledger.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        held.Lock(0, 1);
        var started = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new ResourceOwnership(temp.Root, new Driver());
        var pending = System.Threading.Tasks.Task.Run(() => { started.SetResult(true); return store.Begin("slow handoff"); });
        try
        {
            await started.Task;
            await System.Threading.Tasks.Task.Delay(2250);
            Assert.False(pending.IsCompleted);
            Assert.Empty(Directory.GetFiles(temp.Resources, "*.json"));
        }
        finally { held.Unlock(0, 1); }
        string id = await pending;
        Assert.Equal(temp.FilePath(id), Assert.Single(Directory.GetFiles(temp.Resources, "*.json")));
    }

    [Fact] public void ContentionTimeoutNamesTheBusyLedgerAndDoesNotBreakTheOtherLock()
    {
        using var temp = new Scratch();
        Directory.CreateDirectory(temp.Resources);
        string path = Path.Combine(temp.Resources, "ledger.lock");
        using var held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var waiting = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        held.Lock(0, 1);
        try
        {
            var error = Assert.Throws<IOException>(() => ResourceOwnership.AcquireLedger(waiting, 45));
            Assert.Contains("ledger is busy", error.Message);
            Assert.Equal(33, error.HResult & 0xffff);
            Assert.Same(error, error.GetBaseException());
            Assert.Throws<IOException>(() => waiting.Lock(0, 1));
            Assert.Empty(Directory.GetFiles(temp.Resources, "*.json"));
        }
        finally { held.Unlock(0, 1); }
        ResourceOwnership.AcquireLedger(waiting, 45);
        waiting.Unlock(0, 1);
    }

    [Fact] public void EveryScanRevalidatesEvenSameSizeAndTimestampHistory()
    {
        using var temp = new Scratch();
        var store = new ResourceOwnership(temp.Root, new Driver(), maximum: 1);
        string first = store.Begin("first"); store.FailedLaunch(first, true);
        string second = store.Begin("second"); store.FailedLaunch(second, true);
        string path = temp.FilePath(first);
        var time = File.GetLastWriteTimeUtc(path);
        long length = new FileInfo(path).Length;
        string oldText = File.ReadAllText(path);
        string revised = oldText.Replace("\"state\":\"failed\"", "\"state\":\"active\"");
        Assert.NotEqual(oldText, revised);
        File.WriteAllText(path, revised);
        File.SetLastWriteTimeUtc(path, time);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.Throws<InvalidOperationException>(() => store.Begin("blocked"));
        Assert.Equal(revised, File.ReadAllText(path));
        Assert.Equal(2, Directory.GetFiles(temp.Resources, "*.json").Length);
    }

    [Fact] public void ParallelHistoryScanBlocksOnOneUnreadableOrConflictingRecord()
    {
        using var temp = new Scratch();
        Directory.CreateDirectory(temp.Resources);
        var store = new ResourceOwnership(temp.Root, new Driver(), maximum: 1);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var fixture = new ResourceRecord
        {
            OwnerId = new string('f', 32), Label = "fixture", State = "failed",
            Owner = new ResourceIdentity { HostId = new string('c', 64), Pid = 10002, Created = "200", Executable = @"C:\fixture\owner.exe" }
        };
        for (int i = 0; i < 97; i++)
        {
            fixture.ResourceId = i.ToString("x32");
            File.WriteAllBytes(temp.FilePath(fixture.ResourceId), JsonSerializer.SerializeToUtf8Bytes(fixture, options));
        }
        var last = temp.FilePath(fixture.ResourceId);
        var original = File.ReadAllBytes(last);
        using (var locked = new FileStream(last, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Begin("blocked by read error"));
        }
        Assert.Equal(original, File.ReadAllBytes(last));
        File.WriteAllText(last, "{}");
        Assert.Throws<InvalidDataException>(() => store.Begin("invalid record"));
        Assert.Equal("{}", File.ReadAllText(last));
        fixture.State = "active";
        File.WriteAllBytes(last, JsonSerializer.SerializeToUtf8Bytes(fixture, options));
        Assert.Throws<InvalidOperationException>(() => store.Begin("active claim"));
        Assert.Equal(97, Directory.GetFiles(temp.Resources, "*.json").Length);
        File.WriteAllBytes(last, original);
        string id = store.Begin("valid history");
        Assert.Equal("launching", temp.Read(id).GetProperty("state").GetString());
        Assert.Equal(98, Directory.GetFiles(temp.Resources, "*.json").Length);
    }

    [Fact] public void ReservationPrecedesWorkAndCleanupIntentPrecedesConfirmedExit()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add();
        var store = new ResourceOwnership(temp.Root, driver);
        string id = store.Begin("Pure worker ñ 😀 \u007f");
        Assert.Equal("launching", temp.Read(id).GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, temp.Read(id).GetProperty("process").ValueKind);
        store.Bind(id, 100001);
        byte[] before = File.ReadAllBytes(temp.FilePath(id));
        string request = store.BeginCleanup(id);
        Assert.Equal("dispatching", temp.Read(id).GetProperty("receipt").GetProperty("outcome").GetString());
        Assert.Equal("alive", driver.State(driver.Processes[100001]));
        driver.Processes.Remove(100001); store.CompleteCleanup(id, request, confirmedExited: true);
        Assert.Equal("terminated", temp.Read(id).GetProperty("state").GetString());
        string? output = Environment.GetEnvironmentVariable("SIEMENS_RESOURCE_CONTRACT_OUTPUT");
        if (output != null) {
            Directory.CreateDirectory(output);
            File.WriteAllBytes(Path.Combine(output, "private-before.json"), before);
            File.Copy(temp.FilePath(id), Path.Combine(output, "private-after.json"), overwrite: true);
        }
    }
    [Fact] public void AttachedUserSoftwareCanPredateOwnerAndNeverGetsPrivateCleanup()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add(created: "1");
        var store = new ResourceOwnership(temp.Root, driver);
        string id = store.Begin("User-owned application", attached: true); store.Bind(id, 100001);
        store.Barrier(id, "User-owned software/dirty state needs independent inspection.");
        Assert.Equal("report", temp.Read(id).GetProperty("cleanup_mode").GetString());
        Assert.Throws<InvalidOperationException>(() => store.BeginCleanup(id));
        store.ReleaseAttachment(id);
        Assert.Equal("released", temp.Read(id).GetProperty("state").GetString());
        Assert.True(driver.Processes.ContainsKey(100001));
        Assert.Equal(JsonValueKind.Null, temp.Read(id).GetProperty("receipt").ValueKind);
    }
    [Fact] public void UncertainCleanupKeepsBarrierAndRejectsAutomaticRetry()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add();
        var store = new ResourceOwnership(temp.Root, driver); string id = store.Begin("Pure worker"); store.Bind(id, 100001);
        string request = store.BeginCleanup(id); store.CompleteCleanup(id, request, confirmedExited: false);
        byte[] before = File.ReadAllBytes(temp.FilePath(id));
        Assert.Equal("uncertain", temp.Read(id).GetProperty("receipt").GetProperty("outcome").GetString());
        Assert.Equal("uncertain", temp.Read(id).GetProperty("state").GetString());
        Assert.Throws<InvalidOperationException>(() => store.BeginCleanup(id));
        Assert.Throws<InvalidOperationException>(() => store.CompleteCleanup(id, Guid.NewGuid().ToString("N"), true));
        Assert.Equal(before, File.ReadAllBytes(temp.FilePath(id)));
    }
    [Fact] public void NewGenerationCannotMutatePreviousClaimsOrBypassGlobalCapacity()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add();
        var first = new ResourceOwnership(temp.Root, driver, maximum: 1); string id = first.Begin("Reserved"); first.Bind(id, 100001);
        var second = new ResourceOwnership(temp.Root, driver, maximum: 1);
        byte[] before = File.ReadAllBytes(temp.FilePath(id));
        Assert.Throws<InvalidOperationException>(() => second.Begin("Must refuse"));
        Assert.Throws<InvalidOperationException>(() => second.BeginCleanup(id));
        Assert.Equal(before, File.ReadAllBytes(temp.FilePath(id)));
    }
    [Fact] public void PrivateClaimsRejectEarlierProcessesAndExistingForeignClaims()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add(created: "1");
        var store = new ResourceOwnership(temp.Root, driver);
        string early = store.Begin("Invalid earlier process");
        Assert.Throws<InvalidDataException>(() => store.Bind(early, 100001));
        driver.Add(created: "200");
        string attached = store.Begin("Existing attachment", attached: true); store.Bind(attached, 100001);
        string duplicate = store.Begin("Cannot adopt attachment as private");
        Assert.Throws<InvalidOperationException>(() => store.Bind(duplicate, 100001));
        Assert.Equal("attached", temp.Read(attached).GetProperty("ownership").GetString());
    }
    [Fact] public void AnotherRetainedAttachmentBlocksPrivateCleanup()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add();
        var store = new ResourceOwnership(temp.Root, driver);
        string worker = store.Begin("Pure worker"); store.Bind(worker, 100001);
        string attached = store.Begin("Other retained attachment", attached: true); store.Bind(attached, 100001);
        byte[] before = File.ReadAllBytes(temp.FilePath(worker));
        Assert.Throws<InvalidOperationException>(() => store.BeginCleanup(worker));
        Assert.Equal(before, File.ReadAllBytes(temp.FilePath(worker)));
    }
    [Fact] public void ASecondNativeHostCannotAttachThroughAnUnreleasedClaim()
    {
        using var temp = new Scratch(); var driver = new Driver(); driver.Add(created: "1");
        var first = new ResourceOwnership(temp.Root, driver);
        string held = first.Begin("First TIA attachment", attached: true); first.Bind(held, 100001);
        first.Barrier(held, "Native outcome needs inspection.");
        byte[] before = File.ReadAllBytes(temp.FilePath(held));
        var second = new ResourceOwnership(temp.Root, driver);
        string denied = second.Begin("Second TIA attachment", attached: true);
        Assert.Throws<InvalidOperationException>(() => second.Bind(denied, 100001));
        second.ReleaseAttachment(denied);
        Assert.Equal(before, File.ReadAllBytes(temp.FilePath(held)));
        first.ReleaseAttachment(held);
        string allowed = second.Begin("After explicit detach", attached: true); second.Bind(allowed, 100001);
        Assert.True(driver.Processes.ContainsKey(100001));
    }
    [Theory] [InlineData(true, "failed")] [InlineData(false, "uncertain")]
    public void FailedUnboundLaunchRetainsEvidenceWithoutProcessCleanup(bool exited, string state)
    {
        using var temp = new Scratch(); var store = new ResourceOwnership(temp.Root, new Driver());
        string id = store.Begin("Unbound launch"); store.FailedLaunch(id, exited);
        var record = temp.Read(id);
        Assert.Equal(state, record.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, record.GetProperty("receipt").ValueKind);
        Assert.Equal(exited, record.GetProperty("recovery_barrier").ValueKind == JsonValueKind.Null);
        byte[] before = File.ReadAllBytes(temp.FilePath(id));
        Assert.Throws<InvalidOperationException>(() => store.BeginCleanup(id));
        Assert.Throws<InvalidOperationException>(() => store.FailedLaunch(id, true));
        Assert.Equal(before, File.ReadAllBytes(temp.FilePath(id)));
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"schema_version\":1,\"schema_version\":1}")]
    [InlineData("{\"schema_version\":true}")]
    [InlineData("{\"schema_version\":2}")]
    public void InvalidRetainedRecordBlocksAdmissionWithoutReplacingEvidence(string json)
    {
        using var temp = new Scratch(); Directory.CreateDirectory(temp.Resources);
        string path = temp.FilePath(new string('a', 32)); File.WriteAllText(path, json);
        var store = new ResourceOwnership(temp.Root, new Driver());
        Assert.ThrowsAny<Exception>(() => store.Begin("Must refuse")); Assert.Equal(json, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(temp.Resources, "*.json"));
    }
    [Fact] public void ProtocolRevisionHasPythonCompatibleIntegerTimestampAndUnicodeEncoding()
    {
        var identity = new ResourceIdentity { HostId = new string('f', 64), Pid = 1001, Created = "100", Executable = @"c:\fixture\owner.exe" };
        var record = new ResourceRecord { Owner = identity, OwnerId = new string('b', 32), ResourceId = new string('a', 32), Label = "ñ 😀 \u007f", CreatedAt = 0, UpdatedAt = 1700000000.125 };
        string? output = Environment.GetEnvironmentVariable("SIEMENS_RESOURCE_CONTRACT_OUTPUT");
        if (output != null) {
            Directory.CreateDirectory(output);
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
            File.WriteAllBytes(Path.Combine(output, "canonical.json"), JsonSerializer.SerializeToUtf8Bytes(record, options));
            File.WriteAllText(Path.Combine(output, "canonical.sha256"), ResourceOwnership.Revision(record));
        }
        Assert.Equal(64, ResourceOwnership.Revision(record).Length);
    }
    [Fact] public void CrossRuntimeLedgerLockMatchesFrameworkByteRange()
    {
        string? root = Environment.GetEnvironmentVariable("SIEMENS_RESOURCE_LOCK_REGISTRY");
        if (root == null) return; // run explicitly with the retained Python contract coordinator
        var driver = new Driver(); driver.Add(); var store = new ResourceOwnership(root, driver);
        string id = store.Begin("Cross-runtime lock fixture");
        driver.Capturing = () => {
            File.WriteAllText(Path.Combine(root, "ready"), "locked");
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(Path.Combine(root, "release"))) {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("Contract coordinator did not release the fixture.");
                System.Threading.Thread.Sleep(10);
            }
        };
        store.Bind(id, 100001);
    }
}
