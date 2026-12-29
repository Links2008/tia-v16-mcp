using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16BatchExperienceTests
{
    private static JsonElement Run(string op, object input) => FeatureOperations.Execute("plc", op, ExtensionWire.Json(input));

    [Theory]
    [InlineData("batch_tags", """{"tableName":"T","overwrite":"false"}""", "overwrite")]
    [InlineData("batch_tags", """{"tableName":"T","overWrite":false}""", "overWrite")]
    [InlineData("batch_tags", """{"tags":[{"externalWritable":1}]}""", "tags[0].externalWritable")]
    [InlineData("batch_tags", """{"tags":[{"address":false}]}""", "tags[0].address")]
    [InlineData("batch_tags", """{"tags":[{"name":"V","name":"V2"}]}""", "tags[0].name")]
    [InlineData("batch_tags", """{"constants":[{"value":123}]}""", "constants[0].value")]
    [InlineData("batch_tags", """{"constants":[],"tags":null}""", "tags")]
    [InlineData("patch_source", """{"edits":[{"replaceAll":"true"}]}""", "edits[0].replaceAll")]
    [InlineData("patch_source", """{"expectedSha25":"hash"}""", "expectedSha256")]
    [InlineData("create_instance_dbs", """{"items":"[]"}""", "items")]
    public void InvalidNestedJsonDoesNotFallBackToNativeDefaults(string action, string raw, string label)
    {
        using var doc = JsonDocument.Parse(raw);
        Assert.Contains(label, Assert.Throws<ArgumentException>(() => LadV16BatchInput.Validate(action, doc.RootElement)).Message);
    }

    [Fact] public void SharedNativePreflightRequiresValidFlagsWidthAndAnActiveCommentLanguage()
    {
        LadV16BatchInput.Validate("batch_tags", ExtensionWire.Json(new {
            tableName = "T", overwrite = false, tags = new[] { new { name = "In", address = "%E0.0", externalWritable = false } }
        }));
        LadV16BatchInput.Source(ExtensionWire.Json(new { code = "sample", cleanupSourceAfterGenerate = false }), 0);
        Assert.Throws<ArgumentException>(() => LadV16BatchInput.Source(ExtensionWire.Json(new { replaceExistingSource = "false" }), 1));
        Assert.Throws<ArgumentException>(() => LadV16BatchInput.Instance(ExtensionWire.Json(new { autoNumber = "false" }), 1));
        Assert.Equal("%I1.0", LadV16BatchInput.Address("In", "Bool", "%EX001.0"));
        Assert.Equal("", LadV16BatchInput.Address("Keep", "Int", ""));
        Assert.Throws<ArgumentException>(() => LadV16BatchInput.Address("WrongBit", "Bool", "%M1.10"));
        Assert.Throws<ArgumentException>(() => LadV16BatchInput.Address("TooWide", "Real", "%MW0"));
        Assert.Equal("zh-CN", LadV16BatchInput.CommentCulture("zh-CN", new[] { "en-US", "zh-CN" }).Name);
        Assert.Contains("en-US", Assert.Throws<ArgumentException>(() => LadV16BatchInput.CommentCulture("zh-CN", new[] { "en-US" })).Message);
    }

    [Fact] public void TwoDeviceGroupsMayUseTheSameEquipmentNamesWithoutReplacingEachOthersBlocks()
    {
        JsonElement Group(string groupName, int offset, string namingMode = "group") =>
            Run("expand_plc_template_v16", new { pattern = "device_array", groupName, namingMode, devices = new[] {
                new { name = "M1", diRun = $"M{offset}.0", diFault = $"M{offset}.1", doCmd = $"M{offset}.2" } } });
        var a = Group("LineA", 0);
        var b = Group("LineB", 1);
        var files = new[] { a, b }.SelectMany(g => g.GetProperty("sources").EnumerateArray()).ToArray();
        Assert.Equal(8, files.Select(x => x.GetProperty("name").GetString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(Run("lint_scl_v16", new { files }).GetProperty("ok").GetBoolean());
        Assert.Equal(6, new[] { a, b }.SelectMany(g => XDocument.Parse(g.GetProperty("tagTableXml").GetString()!)
            .Descendants("SW.Tags.PlcTag").Elements("AttributeList").Elements("Name").Select(x => x.Value)).Distinct().Count());
        var legacy = Group("LineA", 1, "legacy");
        Assert.Equal("FB_Motor_Ctrl", legacy.GetProperty("unitFbName").GetString());
        Assert.Contains("DI_M1_Run", legacy.GetProperty("tagTableXml").GetString());
        Assert.Throws<ArgumentException>(() => Group("A", 0, "typo"));
    }

    [Fact] public void AuditPaginatesAllWarningsAndKeepsProjectAndStationNamesEscaped()
    {
        var resources = Enumerable.Range(0, 78).Select(n => new { deviceId = "A<B", path = $"s{n}.scl",
            xml = $"FUNCTION \"FC_{n}\" : Void\nBEGIN\n%M{n}.0 := TRUE;\nEND_FUNCTION" }).ToArray();
        var seen = new HashSet<string>();
        int offset = 0;
        do
        {
            var page = Run("production_safety_audit_v16", new { resources, includeHtmlReport = true, offset, maxItems = 17 });
            Assert.Equal(78, page.GetProperty("warningCount").GetInt32());
            Assert.Contains("A&lt;B", page.GetProperty("htmlReport").GetString());
            Assert.DoesNotContain("A<B", page.GetProperty("htmlReport").GetString());
            foreach (var warning in page.GetProperty("warnings").EnumerateArray()) Assert.True(seen.Add(warning.GetProperty("path").GetString()!));
            if (!page.GetProperty("page").GetProperty("hasMore").GetBoolean()) break;
            offset = page.GetProperty("page").GetProperty("nextOffset").GetInt32();
            Assert.Equal(seen.Count, offset);
        } while (offset < 78);
        Assert.Equal(78, seen.Count);
        Assert.Throws<ArgumentException>(() => Run("production_safety_audit_v16", new { resources = new[] { resources[0], resources[0] } }));
    }

    [Fact] public void ACommentOnlyFileCannotPassTheProductionReview()
    {
        var audit = Run("production_safety_audit_v16", new { includeHtmlReport = true, resources = new[] {
            new { deviceId = "PLC", path = "Empty.scl", xml = "// no implementation\n(* multi-line *)" } } });
        Assert.False(audit.GetProperty("passed").GetBoolean());
        Assert.Equal("incomplete", audit.GetProperty("verdict").GetString());
        Assert.Contains("资料不完整", audit.GetProperty("htmlReport").GetString());
    }

    [Fact] public void DuplicateDefinitionsAreReportedBeforeChoosingAnImportOrder()
    {
        const string code = "FUNCTION \"FC_Drive\" : Void\nBEGIN\nEND_FUNCTION";
        var files = new[] { new { name = "A.scl", code }, new { name = "B.scl", code = code.Replace("Drive", "DRIVE") } };
        var lint = Run("lint_scl_v16", new { files });
        Assert.False(lint.GetProperty("ok").GetBoolean());
        Assert.Equal(0, lint.GetProperty("recommendedImportOrder").GetArrayLength());
        Assert.Contains("A.scl", lint.GetProperty("dependencyErrors")[0].GetString());
        Assert.Contains("B.scl", lint.GetProperty("dependencyErrors")[0].GetString());
        var sameNameDifferentUnits = files.Select((file, i) => new PlcSourceVelocity.SourceBatchEntry {
            Name = "Drive", UnitName = "Unit" + i, Code = file.code }).ToArray();
        Assert.Equal(2, PlcSourceVelocity.OrderSourcesByDependency(sameNameDifferentUnits, out _).Count);
        Assert.Throws<PlcSourceVelocity.DuplicateDeclaration>(() => PlcSourceVelocity.OrderSourcesByDependency(
            new[] { new PlcSourceVelocity.SourceBatchEntry { Name = "Both.scl", Code = code + "\n" + code } }, out _));
    }

    [Fact] public void DependencyCyclesExcludeDownstreamConsumersAndLocals()
    {
        PlcSourceVelocity.SourceBatchEntry Source(string name, string called) =>
            new() { Name = name, Code = $"FUNCTION \"{name}\" : Void\nBEGIN\n{called}\nEND_FUNCTION" };
        var files = new[] { Source("A", "\"B\"();"), Source("B", "\"A\"();"), Source("C", "\"A\"();"),
            Source("D", "\"E\"();"), Source("E", "\"D\"();"), Source("F", "#A := \"DB\".E;") };
        var plan = PlcSourceVelocity.OrderSourcesByDependency(files, out var cycles);
        Assert.Equal(2, cycles.Count);
        Assert.Equal(new[] { "A", "B" }, cycles[0]);
        Assert.Equal(new[] { "D", "E" }, cycles[1]);
        Assert.Equal("F", plan[0].Entry.Name);
        Assert.Empty(plan[0].DependsOnEntries);
    }

    [Fact] public void MassivePatchReportsWhichReplacementExceededTheSourceLimit()
    {
        var edit = new PlcSourceVelocity.SourcePatchEdit { Target = "x", Replacement = new string('a', 5000), ReplaceAll = true };
        var error = Assert.Throws<ArgumentException>(() => PlcSourceVelocity.ApplySourcePatches(new string('x', 1000), new[] { edit }, out _));
        Assert.Contains("#0", error.Message);
    }
}
