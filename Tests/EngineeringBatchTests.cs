using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer;
using SiemensMCPServer.Mcp;
using Xunit;

public sealed class EngineeringBatchTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "engineering-batch-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    private sealed class Backend : IEngineeringBackend
    {
        public int Applies; public string Value = "old";
        public EngineeringSnapshot ReadEngineering(string target, string path) => new EngineeringSnapshot { TargetId = target, Path = path, NativeType = "test", Attributes = new[] { new EngineeringValue { Name = "Value", Value = Value, Type = "System.String", Editable = true } } };
        public void ValidateCreation(EngineeringSnapshot s, string t, CreationArgument[] a) => throw new NotSupportedException();
        public object ExportEngineering(string t, string p, string d, bool c) => throw new NotSupportedException();
        public object ValidateImport(EngineeringPlan p) => throw new NotSupportedException();
        public object ApplyEngineering(EngineeringPlan p) { Applies++; return new { }; }
    }
    private static EngineeringBatchItem Item(Backend backend, string target = "plc", string path = "n:a") => new EngineeringBatchItem {
        Family = target == "plc" ? "plc" : "hmi", TargetId = target, Path = path, Action = "edit", ExpectedFingerprint = backend.ReadEngineering(target, path).Fingerprint,
        Edits = new[] { new EngineeringEdit { Attribute = "Value", ExpectedValue = "old", NewValue = "new" } } };
    private static object Preview(EngineeringWorkflow flow, EngineeringBatchItem i) => flow.Preview(i.Action, i.TargetId, i.Path, i.ExpectedFingerprint, i.Edits, sourceDirectory: i.SourceDirectory, overwrite: i.Overwrite);
    [Fact] public void MixedBatchProducesIndividualGuardedPlansWithoutApplying()
    {
        var backend = new Backend(); var flow = new EngineeringWorkflow(backend, root);
        var result = JsonSerializer.SerializeToElement(flow.PreviewBatch(new[] { Item(backend), Item(backend, "hmi") }, i => Preview(flow, i)), JsonDefaults.Options);
        Assert.Equal(2, result.GetProperty("plans").GetArrayLength()); Assert.Equal(0, backend.Applies);
        Assert.False(result.GetProperty("batchApplyAvailable").GetBoolean());
        foreach (var plan in result.GetProperty("plans").EnumerateArray()) Assert.True(flow.ContainsPlan(plan.GetProperty("planId").GetString()!));
    }
    [Fact] public void LaterFailureRevokesOnlyThisBatch()
    {
        var backend = new Backend(); var flow = new EngineeringWorkflow(backend, root);
        var prior = JsonSerializer.SerializeToElement(Preview(flow, Item(backend, path: "n:prior")), JsonDefaults.Options);
        string? created = null; int count = 0;
        Assert.Throws<InvalidOperationException>(() => flow.PreviewBatch(new[] { Item(backend), Item(backend,"hmi") }, i => {
            if (++count == 2) throw new InvalidOperationException("后项失败");
            var result = JsonSerializer.SerializeToElement(Preview(flow, i), JsonDefaults.Options); created = result.GetProperty("planId").GetString(); return result;
        }));
        Assert.NotNull(created); Assert.False(flow.ContainsPlan(created!));
        Assert.True(flow.ContainsPlan(prior.GetProperty("planId").GetString()!)); Assert.Equal(0, backend.Applies);
    }
    [Theory] [InlineData("n:a")] [InlineData("n:%61")] [InlineData("n:a/n:child")]
    public void DuplicateEncodedAliasAndNestedScopesAreRejected(string second)
    {
        var backend = new Backend(); var flow = new EngineeringWorkflow(backend, root); int calls = 0;
        Assert.Throws<ArgumentException>(() => flow.PreviewBatch(new[] { Item(backend), Item(backend,path:second) }, i => { calls++; return Preview(flow,i); })); Assert.Equal(0,calls);
    }
    [Fact] public void CapacityFailureDoesNotLeaveBatchPlans()
    {
        var backend = new Backend(); var flow = new EngineeringWorkflow(backend, root, () => new SafeguardSettings { MaxPendingPreviews = 1 });
        Assert.Throws<InvalidOperationException>(() => flow.PreviewBatch(new[] { Item(backend), Item(backend,"hmi") }, i => Preview(flow,i)));
        foreach (string file in Directory.GetFiles(root,"preview.json",SearchOption.AllDirectories)) {
            using var doc = JsonDocument.Parse(File.ReadAllText(file)); Assert.False(flow.ContainsPlan(doc.RootElement.GetProperty("planId").GetString()!));
        }
    }
    [Fact] public void InvalidBatchSizeAndIgnoredFieldsAreRejected()
    {
        var backend = new Backend(); var flow = new EngineeringWorkflow(backend, root);
        Assert.Throws<ArgumentException>(() => flow.PreviewBatch(Array.Empty<EngineeringBatchItem>(), i => Preview(flow,i)));
        Assert.Throws<ArgumentException>(() => flow.PreviewBatch(Enumerable.Range(0,33).Select(n=>Item(backend,path:"n:"+n)).ToArray(), i => Preview(flow,i)));
        var item=Item(backend); item.SourceDirectory="ignored";
        Assert.Throws<ArgumentException>(()=>flow.PreviewBatch(new[]{item},i=>Preview(flow,i)));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public void DriftOrTamperingDuringBatchRevokesAllNewPlans(bool tamper)
    {
        var backend=new Backend(); var flow=new EngineeringWorkflow(backend,root); var ids=new System.Collections.Generic.List<string>(); string? first=null;
        Assert.Throws<InvalidOperationException>(()=>flow.PreviewBatch(new[]{Item(backend),Item(backend,"hmi")},i=> {
            var p=JsonSerializer.SerializeToElement(Preview(flow,i),JsonDefaults.Options); ids.Add(p.GetProperty("planId").GetString()!);
            if (first==null) first=p.GetProperty("artifactDirectory").GetString();
            else if(tamper) File.AppendAllText(Path.Combine(first,"candidate.json")," "); else backend.Value="changed";
            return p;
        }));
        Assert.All(ids,id=>Assert.False(flow.ContainsPlan(id))); Assert.Equal(0,backend.Applies);
    }
    [Theory] [InlineData("$projectGraphics/n:Logo","$projectGraphics/n:Logo")] [InlineData("","$projectGraphics/n:Logo")] [InlineData("","")]
    public void SharedProjectGraphicsScopesCannotOverlapAcrossHmis(string a,string b)
    {
        var backend=new Backend(); var flow=new EngineeringWorkflow(backend,root);
        var first=Item(backend,"hmi1",a); var second=Item(backend,"hmi2",b);
        foreach(var item in new[]{first,second}) if(item.Path.Length==0) { item.Action="bundle"; item.Edits=null; item.SourceDirectory=root; }
        int calls=0;
        Assert.Throws<ArgumentException>(()=>flow.PreviewBatch(new[]{first,second},i=>{ calls++; return Preview(flow,i); }));
        Assert.Equal(0,calls);
    }
    [Fact] public void LongPreparationCannotReturnExpiredPartialBatch()
    {
        var backend=new Backend(); var now=DateTime.UtcNow;
        var flow=new EngineeringWorkflow(backend,root,utcNow:()=>now); var ids=new System.Collections.Generic.List<string>();
        Assert.Throws<InvalidOperationException>(()=>flow.PreviewBatch(new[]{Item(backend),Item(backend,"hmi")},i=> {
            var p=JsonSerializer.SerializeToElement(Preview(flow,i),JsonDefaults.Options); ids.Add(p.GetProperty("planId").GetString()!);
            if(ids.Count==1) now=now.AddDays(1); return p;
        }));
        Assert.All(ids,id=>Assert.False(flow.ContainsPlan(id)));
    }
}
