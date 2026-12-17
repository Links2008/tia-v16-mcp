using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer;
using SiemensMCPServer.Mcp;
using Xunit;

namespace SiemensMCPServer.Tests;

public sealed class SafeguardTests
{
    [Fact] public void GeneratedNativePilotPolicyUsesTheStrictProductionWireContract()
    {
        using var temp = new Scratch();
        string path = Path.Combine(temp.Root, "pilot.json");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "native-pilot-policy.json"), path);
        var policy = new SafeguardStore(path).Current();
        Assert.False(policy.McpWritesEnabled); Assert.False(policy.DesktopWritesEnabled);
        foreach (var operation in new[] { GuardedOperation.Apply, GuardedOperation.Compile, GuardedOperation.Save,
            GuardedOperation.Archive, GuardedOperation.Reopen, GuardedOperation.Delete, GuardedOperation.Overwrite,
            GuardedOperation.SourceReplacement, GuardedOperation.ProjectTextImport })
            Assert.Throws<InvalidOperationException>(() => policy.Require(operation, mcp: true));
        Assert.Equal(1, policy.MaxMcpFrontends); Assert.Equal(1, policy.AnalysisParallelism);
        Assert.Equal(1, policy.MaxMetadataFrontends); Assert.Equal(128, policy.MetadataJobMemoryMiB);
        Assert.Equal(8, policy.MaxOwnedResources); Assert.Equal(8, policy.MaxProcessTreeSize);
        Assert.Equal(1024, policy.MaxOwnedJobMemoryMiB); Assert.Equal(15, policy.StdioDrainTimeoutSeconds);
    }
    private sealed class Scratch : IDisposable
    {
        internal string Root = Path.Combine(Path.GetTempPath(), "siemens-policy-tests-" + Guid.NewGuid().ToString("N"));
        internal Scratch() => Directory.CreateDirectory(Root);
        public void Dispose() => Directory.Delete(Root, true);
    }
    [Fact] public void StoresRoundTripPermissionsAndRetainPreviousPolicy()
    {
        using var temp = new Scratch(); var store = new SafeguardStore(Path.Combine(temp.Root, "safeguards.json"));
        var first = store.Load(); Assert.Equal("absent", first.Hash); Assert.True(first.Settings.DesktopWritesEnabled);
        first.Settings.McpWritesEnabled = false; first.Settings.RequiredProjectPath = Path.Combine(temp.Root, "Project.ap15_1");
        var saved = store.Save(first.Settings, first.Hash);
        Assert.False(new SafeguardStore(store.FilePath).Current().McpWritesEnabled);
        saved.Settings.AllowDelete = false; store.Save(saved.Settings, saved.Hash);
        Assert.False(store.Current().AllowDelete);
        Assert.True(new SafeguardStore(store.FilePath + ".previous").Current().AllowDelete);
        Assert.DoesNotContain("identityChecks", File.ReadAllText(store.FilePath));
    }
    [Fact] public void ConcurrentEditorsCannotOverwriteASavedPolicy()
    {
        using var temp = new Scratch(); var a = new SafeguardStore(Path.Combine(temp.Root, "safeguards.json")); var b = new SafeguardStore(a.FilePath);
        var first = a.Load(); var stale = b.Load(); first.Settings.AllowSave = false; a.Save(first.Settings, first.Hash);
        stale.Settings.AllowSave = true;
        Assert.Throws<IOException>(() => b.Save(stale.Settings, stale.Hash)); Assert.False(a.Current().AllowSave);
    }
    [Theory]
    [InlineData("null")][InlineData("[]")][InlineData("{\"allowSave\":false,\"allowSave\":true}")]
    [InlineData("{\"allowSave\":false,\"AllowSave\":true}")][InlineData("{\"alllowSave\":false}")]
    [InlineData("{\"schemaVersion\":2}")][InlineData("{\"previewLifetimeMinutes\":0}")]
    [InlineData("{\"nativeQueueCapacity\":1001}")][InlineData("{\"workerTimeoutSeconds\":0}")]
    [InlineData("{\"analysisParallelism\":9}")][InlineData("{\"requiredProjectPath\":\"relative\"}")]
    [InlineData("{\"maxMcpFrontends\":0}")][InlineData("{\"maxMcpFrontends\":17}")]
    [InlineData("{\"maxOwnedResources\":0}")][InlineData("{\"maxOwnedResources\":257}")]
    [InlineData("{\"maxProcessTreeSize\":0}")][InlineData("{\"maxProcessTreeSize\":257}")]
    [InlineData("{\"stdioDrainTimeoutSeconds\":0}")][InlineData("{\"stdioDrainTimeoutSeconds\":601}")]
    public void InvalidPolicyNeverFallsBackOrOverwritesEvidence(string json)
    {
        using var temp = new Scratch(); string path = Path.Combine(temp.Root, "safeguards.json"); File.WriteAllText(path, json);
        var store = new SafeguardStore(path); Assert.ThrowsAny<Exception>(() => store.Current());
        Assert.ThrowsAny<Exception>(() => store.Save(new SafeguardSettings(), "absent")); Assert.Equal(json, File.ReadAllText(path));
    }
    [Fact] public void AnObservedPolicyCannotDisappearIntoPermissiveDefaults()
    {
        using var temp = new Scratch(); var store = new SafeguardStore(Path.Combine(temp.Root, "safeguards.json"));
        var snapshot = store.Load(); snapshot.Settings.McpWritesEnabled = false; store.Save(snapshot.Settings, snapshot.Hash);
        File.Delete(store.FilePath); Assert.Throws<InvalidDataException>(() => store.Current());
    }
    [Fact] public void DesktopAndMcpWritePermissionsAreIndependentCeilings()
    {
        var settings = new SafeguardSettings { McpWritesEnabled = false };
        settings.Require(GuardedOperation.Save); Assert.Throws<InvalidOperationException>(() => settings.Require(GuardedOperation.Save, mcp: true));
        settings.McpWritesEnabled = true; settings.DesktopWritesEnabled = false;
        settings.Require(GuardedOperation.Save, mcp: true); Assert.Throws<InvalidOperationException>(() => settings.Require(GuardedOperation.Save));
        settings.Require(GuardedOperation.ExtensionReload); settings.AllowExtensionReload = false;
        Assert.Throws<InvalidOperationException>(() => settings.Require(GuardedOperation.ExtensionReload, mcp: true));
    }
    [Theory]
    [InlineData("AllowApply", GuardedOperation.Apply)][InlineData("AllowCompile", GuardedOperation.Compile)]
    [InlineData("AllowSave", GuardedOperation.Save)][InlineData("AllowArchive", GuardedOperation.Archive)]
    [InlineData("AllowReopen", GuardedOperation.Reopen)][InlineData("AllowDelete", GuardedOperation.Delete)]
    [InlineData("AllowOverwrite", GuardedOperation.Overwrite)][InlineData("AllowSourceReplacement", GuardedOperation.SourceReplacement)]
    [InlineData("AllowProjectTextImport", GuardedOperation.ProjectTextImport)][InlineData("AllowExtensionReload", GuardedOperation.ExtensionReload)]
    public void EachPermissionBlocksItsOperation(string property, object operationValue)
    {
        var operation = (GuardedOperation)operationValue;
        CheckPermission(property, operation);
    }
    private void CheckPermission(string property, GuardedOperation operation)
    {
        var settings = new SafeguardSettings(); typeof(SafeguardSettings).GetProperty(property)!.SetValue(settings, false);
        Assert.Throws<InvalidOperationException>(() => settings.Require(operation));
        Assert.Throws<InvalidOperationException>(() => settings.Require(operation, mcp: true));
    }
    [Fact] public void PinnedProjectAppliesToSubsequentReadsAndWrites()
    {
        using var temp = new Scratch(); var settings = new SafeguardSettings { RequiredProjectPath = Path.Combine(temp.Root, "One.ap15_1") };
        settings.RequireProject(settings.RequiredProjectPath);
        Assert.Throws<InvalidOperationException>(() => settings.RequireProject(Path.Combine(temp.Root, "Other.ap15_1")));
    }
    [Fact] public void PropertyGridExposesEveryEditableSettingAndKeepsInvariantsReadonly()
    {
        var properties = TypeDescriptor.GetProperties(typeof(SafeguardSettings)).Cast<PropertyDescriptor>().Where(p => p.IsBrowsable).ToArray();
        Assert.Contains(properties, p => p.Name == "McpWritesEnabled" && !p.IsReadOnly);
        Assert.Contains(properties, p => p.Name == "MaxMcpFrontends" && !p.IsReadOnly);
        Assert.Contains(properties, p => p.Name == "MaxMetadataFrontends" && !p.IsReadOnly);
        Assert.Contains(properties, p => p.Name == "MetadataJobMemoryMiB" && !p.IsReadOnly);
        Assert.Contains(properties, p => p.Name == "MaxOwnedJobMemoryMiB" && !p.IsReadOnly);
        Assert.Contains(properties, p => p.Name == "IdentityChecks" && p.IsReadOnly);
        foreach (var property in properties) Assert.False(string.IsNullOrEmpty(property.Category));
        var writable = typeof(SafeguardSettings).GetProperties().Where(p => p.CanWrite && p.Name != "SchemaVersion").Select(p => p.Name).OrderBy(n => n);
        Assert.Equal(writable, properties.Where(p => !p.IsReadOnly).Select(p => p.Name).OrderBy(n => n));
    }
    [Fact] public void PreviewRelaxationNeverExtendsAnExistingDeadlineAndTighteningAppliesImmediately()
    {
        var settings = new SafeguardSettings { PreviewLifetimeMinutes = 5, MaxPendingPreviews = 1 };
        var now = DateTime.UtcNow; var policy = new PreviewPolicy(() => settings, () => now);
        var created = now; var deadline = policy.Expires;
        settings.PreviewLifetimeMinutes = 60; now = created.AddMinutes(6); Assert.True(policy.Expired(created, deadline));
        settings.PreviewLifetimeMinutes = 2; now = created.AddMinutes(3); Assert.True(policy.Expired(created, deadline));
        Assert.Throws<InvalidOperationException>(() => policy.RequireCapacity(1));
    }
    [Fact] public void RealTextWorkflowRejectsExpiredPreviewBeforeBackendEffect()
    {
        using var temp = new Scratch(); var backend = new TextBackend(); var settings = new SafeguardSettings { PreviewLifetimeMinutes = 1 };
        var now = DateTime.UtcNow;
        var workflow = new TextListWorkflow(backend, temp.Root, settings: () => settings, utcNow: () => now);
        var plan = JsonSerializer.SerializeToElement(workflow.Preview("hmi", "Messages_TL", new TextListDocument(backend.Xml).Fingerprint,
            new[] { new TextEdit { Entry = "7", Culture = "en-US", ExpectedText = "Old & ready", NewText = "Changed" } }));
        now = now.AddMinutes(2); settings.PreviewLifetimeMinutes = 120;
        Assert.Throws<InvalidOperationException>(() => workflow.Apply(plan.GetProperty("planId").GetString()!, plan.GetProperty("candidateSha256").GetString()!));
        Assert.Equal(0, backend.Imports);
    }
    [Fact] public void RevokingApplyAfterTextPreviewPreventsTheImport()
    {
        using var temp = new Scratch(); var backend = new TextBackend(); var settings = new SafeguardSettings();
        var workflow = new TextListWorkflow(backend, temp.Root, settings: () => settings);
        var plan = JsonSerializer.SerializeToElement(workflow.Preview("hmi", "Messages_TL", new TextListDocument(backend.Xml).Fingerprint,
            new[] { new TextEdit { Entry = "7", Culture = "en-US", ExpectedText = "Old & ready", NewText = "Changed" } }));
        settings.AllowApply = false;
        Assert.Throws<InvalidOperationException>(() => workflow.Apply(plan.GetProperty("planId").GetString()!, plan.GetProperty("candidateSha256").GetString()!));
        Assert.Equal(0, backend.Imports);
    }
    private sealed class TextBackend : ITextListBackend
    {
        internal string Xml = TextListTests.Fixture(); internal int Imports;
        public string ReadTextList(string hmiId, string listName) => Xml;
        public void ImportTextList(string hmiId, string listName, string fingerprint, string candidateXml) { Imports++; Xml = candidateXml; }
    }

    [Fact]
    public void ReadOnlyProjectsAllowedGroupsAndProtectedPatternsEnforceWriteBoundaries()
    {
        using var temp = new Scratch();
        string prodDir = Path.Combine(temp.Root, "Prod");
        string prodCopyDir = Path.Combine(temp.Root, "ProdCopy");
        string prodProject = Path.Combine(prodDir, "Line1.ap16");
        string copyProject = Path.Combine(prodCopyDir, "Line1.ap16");

        var settings = new SafeguardSettings
        {
            ReadOnlyProjectPaths = new[] { prodDir },
            AllowedWriteGroups = new[] { "Sandbox", "Area1/Draft" },
            ProtectedObjectPatterns = new[] { "^Interlock_", "EmergencyStop", "^OB1$" },
            MaxTiaArchiveMiB = 1024
        };
        settings.Validate();

        // 只读主工程允许只读检查，但严禁写入；同前缀兄弟目录不受误伤
        settings.RequireProject(prodProject);
        Assert.True(settings.IsReadOnlyProject(prodProject));
        Assert.False(settings.IsReadOnlyProject(copyProject));
        Assert.Throws<InvalidOperationException>(() => settings.RequireProjectWrite(prodProject));
        settings.RequireProjectWrite(copyProject);

        // 分组白名单校验（同时验证真实 Openness p: 前缀路径与普通路径）
        settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Sandbox/p:Blocks/n:MotorCtrl", "MotorCtrl");
        settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Sandbox/p:Blocks");
        settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Area1/p:Groups/n:Draft/p:Groups/n:Sub/p:Blocks/n:ValveFB", "ValveFB");
        settings.RequireWriteTarget(copyProject, "", "DemoFC", explicitGroup: "Sandbox");
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "", "DemoFC"));
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Blocks"));
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Production/p:Blocks/n:MotorCtrl", "MotorCtrl"));
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "", "DemoFC", explicitGroup: "Sandbox2"));

        // 受保护对象正则黑名单校验（含仅传 Openness 路径自动提取叶节点名）
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Sandbox/p:Blocks/n:Interlock_Main"));
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Sandbox/p:Blocks/n:EmergencyStop_FB", "EmergencyStop_FB"));
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "p:BlockGroup/p:Groups/n:Sandbox/p:Blocks/n:OB1"));
        Assert.Throws<InvalidOperationException>(() => settings.RequireWriteTarget(copyProject, "", "OB1", explicitGroup: "Sandbox"));

        // 非法边界配置在 Validate 时硬拒绝
        Assert.Throws<InvalidDataException>(() => new SafeguardSettings { MaxTiaArchiveMiB = 63 }.Validate());
        Assert.Throws<InvalidDataException>(() => new SafeguardSettings { MaxTiaArchiveMiB = 4097 }.Validate());
        Assert.Throws<InvalidDataException>(() => new SafeguardSettings { ReadOnlyProjectPaths = new[] { "relative\\path" } }.Validate());
        Assert.Throws<InvalidDataException>(() => new SafeguardSettings { AllowedWriteGroups = new[] { "../Escape" } }.Validate());
        Assert.Throws<InvalidDataException>(() => new SafeguardSettings { ProtectedObjectPatterns = new[] { "[unclosed" } }.Validate());
    }

    private sealed class FakeBlock
    {
        public string Name { get; set; } = "";
        public string ProgrammingLanguage { get; set; } = "LAD";
        public bool IsFailsafe { get; set; }
        public object? Parent { get; set; }
    }

    [Fact]
    public void SafetyGuardBlocksFailsafeObjectsXmlAndSourcesWhileAllowingStandardBlocks()
    {
        var standardSafetyNamed = new FakeBlock { Name = "SafetyDoor_FB", ProgrammingLanguage = "LAD", IsFailsafe = false };
        Assert.False(SafetyGuard.IsSafetyObject(standardSafetyNamed, out _));
        SafetyGuard.RequireNotSafety(standardSafetyNamed, "edit");

        foreach (string lang in new[] { "F_LAD", "F_FBD", "F_DB", "F_STL", "F_CALL", "F_PROG" })
        {
            var safeBlock = new FakeBlock { Name = "Main_Safety", ProgrammingLanguage = lang };
            Assert.True(SafetyGuard.IsSafetyObject(safeBlock, out _));
            Assert.Throws<InvalidOperationException>(() => SafetyGuard.RequireNotSafety(safeBlock, "edit"));
        }

        // 子对象沿 Parent 链上溯识别安全父块
        var childUnderSafe = new FakeBlock { Name = "CompileUnit", ProgrammingLanguage = "LAD", Parent = new FakeBlock { Name = "F_Main", ProgrammingLanguage = "F_LAD" } };
        Assert.True(SafetyGuard.IsSafetyObject(childUnderSafe, out _));
        Assert.Throws<InvalidOperationException>(() => SafetyGuard.RequireNotSafety(childUnderSafe, "delete"));

        // IsFailsafe 标志对象
        var failsafeDb = new FakeBlock { Name = "F_SysDB", ProgrammingLanguage = "DB", IsFailsafe = true };
        Assert.True(SafetyGuard.IsSafetyObject(failsafeDb, out _));

        // XML 拦截与放行
        string standardXml = "<Document><Engineering version='V16'/><SW.Blocks.FC ID='0'><AttributeList><Name>StandardFC</Name><ProgrammingLanguage>FBD</ProgrammingLanguage></AttributeList></SW.Blocks.FC></Document>";
        SafetyGuard.RequireNotSafetyXml(TransferFiles.Xml(standardXml), "import");
        foreach (string lang in new[] { "F_LAD", "F_FBD", "F_DB", "F_STL" })
        {
            string badXml = standardXml.Replace("<ProgrammingLanguage>FBD</ProgrammingLanguage>", "<ProgrammingLanguage>" + lang + "</ProgrammingLanguage>");
            Assert.Throws<InvalidOperationException>(() => SafetyGuard.RequireNotSafetyXml(TransferFiles.Xml(badXml), "import"));
        }
        string failsafeTagXml = standardXml.Replace("<ProgrammingLanguage>FBD</ProgrammingLanguage>", "<ProgrammingLanguage>DB</ProgrammingLanguage><IsFailsafe>true</IsFailsafe>");
        Assert.Throws<InvalidOperationException>(() => SafetyGuard.RequireNotSafetyXml(TransferFiles.Xml(failsafeTagXml), "import"));

        // 源码标记拦截与放行
        SafetyGuard.RequireNotSafetySource("FUNCTION \"Normal\" : Void\nBEGIN\nEND_FUNCTION", "source");
        Assert.Throws<InvalidOperationException>(() => SafetyGuard.RequireNotSafetySource("FUNCTION_BLOCK \"FB1\"\n{ S7_Failsafe := 'TRUE' }\nBEGIN\nEND_FUNCTION_BLOCK", "source"));
    }
}
