using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Offline;
using Xunit;

public sealed class LadV16SimulationTests
{
    private const string Old = "OrderNumber:6ES7 211-1AD30-0XB0/V2.2";
    private const string New = "OrderNumber:6ES7 211-1AE40-0XB0/V4.4";
    private const string F = "OrderNumber:6ES7 212-1AF40-0XB0/V4.4";
    private const string Other = "OrderNumber:6ES7 511-1AK02-0AB0/V2.8";
    private const string Plan = "plan_plcsim_v16";
    private const string Review = "review_f_standard_v16";
    private const string Diagnose = "diagnose_plcsim_v16";
    private static JsonElement Run(string op, object args) => OfflineOperations.Execute(op, ExtensionWire.Json(args));
    private static string? Verdict(JsonElement response) => response.GetProperty("verdict").GetString();

    [Fact]
    public void EverySelectedCpuHasOneRouteAndLegacyPairsAreExplicit()
    {
        var rows = Run("cpu_catalog_v16", new { }).GetProperty("items").EnumerateArray().ToArray();
        var routes = new List<string>();
        var targets = new HashSet<string>();
        foreach (var row in rows)
        {
            string id = row.GetProperty("selectedTypeIdentifier").GetString()!;
            var plan = Run(Plan, new { typeIdentifier = id });
            var route = plan.GetProperty("route").GetString()!;
            routes.Add(route);
            Assert.False(plan.GetProperty("runtimeVerified").GetBoolean());
            Assert.False(plan.GetProperty("safetyProgramVerified").GetBoolean());
            Assert.Equal(route == "direct", plan.GetProperty("sourceSimulationSupported").GetBoolean());
            Assert.Equal(route == "logic_only", plan.GetProperty("separateProjectRequired").GetBoolean());
            if (route == "f_read_only" || route == "unavailable") Assert.Equal("blocked", Verdict(plan));
            if (route != "logic_only") continue;
            Assert.Equal("confirm_logic_only_target", Verdict(plan));
            string target = plan.GetProperty("logicOnlyTarget").GetString()!;
            var match = rows.Single(r => r.GetProperty("selectedTypeIdentifier").GetString() == target);
            Assert.Equal(row.GetProperty("model").GetString(), match.GetProperty("model").GetString());
            Assert.Equal("passed", match.GetProperty("simulation").GetString());
            Assert.EndsWith("/V4.4", target);
            targets.Add(target);
        }
        Assert.Equal(39, routes.Count(x => x == "direct"));
        Assert.Equal(21, routes.Count(x => x == "logic_only"));
        Assert.Equal(12, targets.Count);
        Assert.Equal(28, routes.Count(x => x == "f_read_only"));
        Assert.Equal(3, routes.Count(x => x == "unavailable"));
    }

    [Fact]
    public void SourceConstraintsApplyEvenWhenTargetAcceptsTheType()
    {
        var ok = Run(Plan, new { typeIdentifier = Old, logicOnlyTarget = New, code = "x := %M114.1;" });
        Assert.Equal("requires_native_compile", Verdict(ok));
        Assert.True(ok.GetProperty("sourceCompileRequired").GetBoolean());
        Assert.False(ok.GetProperty("nativeCompileVerified").GetBoolean());
        foreach (string logicOnlyTarget in new[] { "", Old, F, Other })
            Assert.Equal("blocked", Verdict(Run(Plan, new { typeIdentifier = Old, logicOnlyTarget, code = "x := TRUE;" })));
        var bad = Run(Plan, new { typeIdentifier = Old, logicOnlyTarget = New, code = "a : WString; b : WChar;" });
        Assert.Equal("blocked", Verdict(bad));
        Assert.Contains("unsupported_data_type:WSTRING", bad.ToString());
        Assert.Equal("blocked", Verdict(Run(Plan, new { typeIdentifier = New.Replace("V4.4", "V4.3") })));
        Assert.Throws<ArgumentException>(() => Run(Plan, new { typeIdentifier = Old, runtimeVerified = true }));
    }

    [Fact]
    public void FReviewReportsOnlyStandardImplementationAndNeverAuthorizesGeneration()
    {
        const string xml = "<Document><Engineering version='V16'/><SW.Blocks.OB><AttributeList><Name>Main</Name>" +
            "<ProgrammingLanguage>SCL</ProgrammingLanguage></AttributeList><SW.Blocks.CompileUnit><NetworkSource>" +
            "<CallInfo><Instance><Component Name='CheckNetwork'/></Instance></CallInfo>" +
            "</NetworkSource></SW.Blocks.CompileUnit></SW.Blocks.OB></Document>";
        var ok = Run(Review, new { typeIdentifier = F, xml });
        Assert.Equal("reviewed_read_only", Verdict(ok));
        Assert.Equal("CheckNetwork", ok.GetProperty("structure").GetProperty("calledBlocks")[0].GetString());
        Assert.True(ok.GetProperty("readOnly").GetBoolean());
        Assert.Equal("blocked", Verdict(Run(Plan, new { typeIdentifier = F, xml })));
        Assert.Equal("blocked", Verdict(Run("check_cpu_compatibility_v16", new { typeIdentifier = F, xml })));
        Assert.Throws<ArgumentException>(() => LadV16Cpu.RequireXml(F, System.Xml.Linq.XDocument.Parse(xml)));
        Assert.Throws<ArgumentException>(() => Run(Review, new { typeIdentifier = New, xml }));
        Assert.Throws<ArgumentException>(() => Run(Review, new { typeIdentifier = F, xml = "<!DOCTYPE test>" + xml }));
        foreach (var input in new[] { xml.Replace("SCL", "F_FBD"), xml.Replace("Main", "FOB_RTG1"),
            xml.Replace("Main", "Main_Safety_RTG1"), xml.Replace("NetworkSource", "Interface"),
            xml.Replace("<Name>", "<IsFailsafe>true</IsFailsafe><Name>") })
            Assert.Equal("blocked", Verdict(Run(Review, new { typeIdentifier = F, xml = input })));
        Assert.Equal("blocked", Verdict(Run(Review, new { typeIdentifier = F })));
        Assert.Equal("blocked", Verdict(Run(Review, new { typeIdentifier = F, code = "S7_Failsafe := \"TRUE\"" })));
    }

    // Synthetic parser inputs. No simulator or actual F scan is represented by these values.
    private static Dictionary<string, string[]> Sample(string tick) => new()
    {
        ["BenchCode"] = new[] { "%MW110", "13040" }, ["BenchTick"] = new[] { "%MW112", tick },
        ["BenchPass"] = new[] { "%M114.0", "TRUE" }, ["Bench00"] = new[] { "%M114.1", "FALSE" },
        ["Bench01"] = new[] { "%M114.2", "FALSE" }, ["Bench10"] = new[] { "%M114.3", "FALSE" },
        ["Bench11"] = new[] { "%M114.4", "TRUE" }
    };
    private static JsonElement Verify(string typeIdentifier, string observedTypeIdentifier, Dictionary<string,string[]> second) =>
        Run("verify_plcsim_readback_v16", new { typeIdentifier, observedTypeIdentifier, expectedCode = 13040,
            samples = new[] { Sample("19999"), second } });

    [Theory]
    [InlineData(Old, New, "logic_only")]
    [InlineData(F, F, "f_read_only")]
    [InlineData(Other, Other, "direct")]
    public void ObservationsAreNeverAnAttestation(string source, string target, string route)
    {
        var ok = Verify(source, target, Sample("0"));
        Assert.True(ok.GetProperty("passed").GetBoolean());
        Assert.Equal(route, ok.GetProperty("route").GetString());
        Assert.False(ok.GetProperty("runtimeVerified").GetBoolean());
        Assert.False(ok.GetProperty("safetyProgramVerified").GetBoolean());
        Assert.False(Verify(source, Old, Sample("1")).GetProperty("passed").GetBoolean());
        Assert.False(Verify(source, target, Sample("19999")).GetProperty("passed").GetBoolean());
        Assert.False(Verify(source, target, Sample("20000")).GetProperty("passed").GetBoolean());
        foreach (string key in Sample("1").Keys)
        {
            var sample = Sample("0");
            sample[key][0] = "%MW0";
            Assert.False(Verify(source, target, sample).GetProperty("passed").GetBoolean());
            sample = Sample("0");
            sample[key][1] = "unknown";
            Assert.False(Verify(source, target, sample).GetProperty("passed").GetBoolean());
            sample.Remove(key);
            Assert.False(Verify(source, target, sample).GetProperty("passed").GetBoolean());
        }
    }

    [Theory]
    [InlineData("BenchPass")]
    [InlineData("BenchCode")]
    [InlineData("BenchTick")]
    [InlineData("Bench11")]
    public void MissingValuesDoNotInventASecondFailure(string tag)
    {
        var second = Sample("0");
        second.Remove(tag);
        var review = Verify(New, New, second);
        Assert.False(review.GetProperty("passed").GetBoolean());
        Assert.Equal("missing_sample:2:" + tag, Assert.Single(review.GetProperty("issues").EnumerateArray()).GetString());
        Assert.Equal(tag == "Bench11" ? 7 : 8, review.GetProperty("checks").GetInt32());
    }

    [Fact] public void AnUnusableOutputIsNotCountedAsAValidLogicCheck()
    {
        var second = Sample("0");
        second["Bench11"] = new[] { "%M114.0", "FALSE" };
        var review = Verify(New, New, second);
        Assert.Equal("wrong_address:2:Bench11", Assert.Single(review.GetProperty("issues").EnumerateArray()).GetString());
        Assert.Equal("000?", review.GetProperty("patterns")[1].GetString());
        Assert.Equal(7, review.GetProperty("checks").GetInt32());
        second["Bench11"] = new[] { "%M114.4", "?" };
        Assert.Equal("invalid_boolean:2:Bench11", Assert.Single(Verify(New, New, second).GetProperty("issues").EnumerateArray()).GetString());
        second["Bench11"][1] = "FALSE";
        Assert.Equal("logic_mismatch:2", Assert.Single(Verify(New, New, second).GetProperty("issues").EnumerateArray()).GetString());
    }

    [Fact] public void PlanningAndReadbackAgreeForEveryListedFirmware()
    {
        int combinations = 0;
        foreach (var row in Run("cpu_catalog_v16", new { }).GetProperty("items").EnumerateArray())
        foreach (var version in row.GetProperty("firmwareOptions").EnumerateArray())
        {
            string typeIdentifier = "OrderNumber:" + row.GetProperty("orderNumber").GetString() + "/" + version.GetString();
            var plan = Run(Plan, new { typeIdentifier });
            string target = plan.GetProperty("logicOnlyTarget").GetString() ?? typeIdentifier;
            var review = Verify(typeIdentifier, target, Sample("0"));
            Assert.Equal(plan.GetProperty("route").GetString(), review.GetProperty("route").GetString());
            Assert.DoesNotContain("wrong_observed_cpu", review.GetProperty("issues").ToString());
            if (typeIdentifier != row.GetProperty("selectedTypeIdentifier").GetString() ||
                plan.GetProperty("route").GetString() == "unavailable")
                Assert.False(review.GetProperty("passed").GetBoolean());
            combinations++;
        }
        Assert.Equal(343, combinations);
    }

    [Theory]
    [InlineData(New, "readback", "invalid_counter:1", "invalid_counter")]
    [InlineData(New, "readback", "pass_bit_false:2", "pass_bit_false")]
    [InlineData(New, "readback", "invalid_boolean:1:Bench11", "invalid_boolean")]
    [InlineData(F, "compile", "Compiling a failsafe device by openness is not supported.", "openness_f_restriction")]
    [InlineData(Other, "download", "OverwriteTargetLanguages", "language_confirmation")]
    [InlineData(Other, "run", "CPU STOP", "not_running")]
    [InlineData(New, "readback", "wrong_address", "wrong_address")]
    [InlineData(Old, "setup", "", "firmware_ineligible")]
    [InlineData(Other, "setup", "Unclassified message", "unknown")]
    public void DiagnosticsDoNotRetry(string typeIdentifier, string stage, string message, string expected)
    {
        var result = Run(Diagnose, new { typeIdentifier, stage, message });
        Assert.Contains(expected, result.GetProperty("findings").ToString());
        Assert.False(result.GetProperty("automaticRetry").GetBoolean());
        Assert.Throws<ArgumentException>(() => Run(Diagnose, new { typeIdentifier, stage = "other" }));
    }
}
