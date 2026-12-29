using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16TemplateExperienceTests
{
    private static JsonElement Run(object input) => FeatureOperations.Execute("plc", "expand_plc_template_v16", ExtensionWire.Json(input));
    private static string Code(JsonElement result, int index) => result.GetProperty("sources")[index].GetProperty("code").GetString()!;
    private static string Error(object input) => Assert.Throws<ArgumentException>(() => Run(input)).Message;

    [Fact] public void MappingUsesTheSameQuotedCsvGermanAddressesAndAccessFlagsAsTagGeneration()
    {
        string ioCsv = "sep=;\r\nAddress;Name;Comment;ExternalWritable;Data Type;invert;debounceMs\r\n" +
            "A0.0;Run;\"启动;电机\r\n第二行\";false;Bool;;\r\nEX0.0;Ready;开关;否;Bool;是;12";
        var result = Run(new { pattern = "io_mapping", ioCsv });
        var xml = XDocument.Parse(result.GetProperty("tagTableXml").GetString()!);
        var tags = xml.Descendants("SW.Tags.PlcTag").ToArray();
        Assert.Equal(2, tags.Length);
        Assert.Equal(new[] { "%Q0.0", "%I0.0" }, tags.Select(t => t.Descendants("LogicalAddress").Single().Value));
        Assert.All(tags, tag => Assert.Equal("false", tag.Descendants("ExternalWritable").Single().Value));
        Assert.Equal("启动;电机\n第二行", tags[0].Descendants("Text").Single().Value);
        Assert.Contains("\"Run\" := #iEmergencyStopOk", Code(result, 1));
        Assert.Contains("(NOT \"Ready\"), PT := T#12ms", Code(result, 1));
        Assert.Equal(2, Run(new { pattern = "io_mapping", ioCsv = "First,I1.0,Bool\nLast,Q1.0,Bool" }).GetProperty("pointCount").GetInt32());
    }

    [Fact] public void MappingPreservesWorkbookFieldsAndExplicitWordConversions()
    {
        var points = new[] {
            new { name = "Speed", address = "%IW16", dataType = "Word", comment = "Actual", externalWritable = false },
            new { name = "SetPoint", address = "%QW18", dataType = "Word", comment = "Target", externalWritable = false }
        };
        var result = Run(new { pattern = "io_mapping", points });
        Assert.Contains("WORD_TO_INT(\"Speed\")", Code(result, 1));
        Assert.Contains("\"SetPoint\" := INT_TO_WORD(", Code(result, 1));
        Assert.DoesNotContain("<ExternalWritable>true", result.GetProperty("tagTableXml").GetString());
    }

    [Theory]
    [InlineData("{\"name\":\"B\",\"address\":\"I1.0\",\"kind\":\"DO\"}", "kind")]
    [InlineData("{\"name\":\"B\",\"address\":\"Q1.0\",\"kind\":\"DQ\"}", "kind")]
    [InlineData("{\"address\":\"Q1.0\"}", "name")]
    [InlineData("{\"name\":\"B\",\"address\":\"Q1.0\",\"dataType\":\"Int\"}", "dataType")]
    [InlineData("{\"name\":\"B\",\"address\":\"Q1.0\",\"invert\":true}", "invert")]
    [InlineData("{\"name\":\"B\",\"address\":\"I1.0\",\"invert\":\"false\"}", "invert")]
    [InlineData("{\"name\":\"B\",\"address\":\"I1.0\",\"debounceMs\":-20}", "debounceMs")]
    [InlineData("{\"name\":\"B\",\"address\":\"IW2\",\"scaleMin\":1.0,\"scaleMax\":1.0}", "scaleMin")]
    [InlineData("{\"name\":\"B\",\"address\":\"I1.0\",\"debouceMs\":1}", "debounceMs")]
    public void IncorrectPointValuesCannotSilentlyChangeTheGeneratedLogic(string point, string field)
    {
        using var value = JsonDocument.Parse(point);
        Assert.Contains(field, Error(new { pattern = "io_mapping", points = new[] { value.RootElement } }));
    }

    [Theory]
    [InlineData("Real", "%MW10")]
    [InlineData("Bool", "%QB0")]
    [InlineData("Word", "%I0.1")]
    [InlineData("Time", "%MB0")]
    [InlineData("LReal", "%MD2")]
    public void KnownWidthConflictsAreRejectedBeforeGeneration(string dataType, string address)
    {
        var error = Assert.Throws<ArgumentException>(() => FeatureOperations.Execute("plc", "build_tag_table_v16",
            ExtensionWire.Json(new { tableName = "T", tags = new[] { new { name = "Conflict", address, dataType } }, strictOverlapCheck = false })));
        Assert.Contains("Conflict", error.Message);
        Assert.Contains(address, error.Message);
    }

    [Fact] public void EveryDeviceGetsAllItsWatchRowsAndDependenciesPrecedeTheirUse()
    {
        var devices = Enumerable.Range(1, 130).Select(n => new { name = "Device" + n.ToString("000") }).ToArray();
        JsonElement Page(int watchPageIndex) => Run(new { pattern = "device_array", devices, watchPageIndex });
        var start = Page(0);
        var end = Page(start.GetProperty("watchPage").GetProperty("nextIndex").GetInt32());
        Assert.Equal("DB", start.GetProperty("sources")[2].GetProperty("language").GetString());
        Assert.Contains("FUNCTION_BLOCK", Code(start, 3));
        Assert.Equal(128, start.GetProperty("watchPage").GetProperty("deviceCount").GetInt32());
        Assert.Equal(8, end.GetProperty("watchPage").GetProperty("entryCount").GetInt32());
        Assert.False(end.GetProperty("watchPage").GetProperty("hasMore").GetBoolean());
        Assert.NotEqual(start.GetProperty("watchTableName").GetString(), end.GetProperty("watchTableName").GetString());
        Assert.DoesNotContain("Device129", start.GetProperty("watchTableXml").GetString());
        Assert.Contains("Device130", end.GetProperty("watchTableXml").GetString());
        Assert.Throws<ArgumentException>(() => Page(2));
    }

    [Fact] public void StopResetAndTimeoutGuardTransitionsBeforeTheNextCase()
    {
        var result = Run(new { pattern = "state_machine", steps = new object[] { new { id = 0 }, new { id = 10, timeoutMs = 100 } } });
        string code = Code(result, 0);
        int stop = code.IndexOf("IF #tStopRequested THEN", StringComparison.Ordinal);
        Assert.Contains("#tStopRequested := #iStop OR #iReset", code);
        Assert.Contains("#sStepTimer(IN := NOT #tStopRequested AND NOT #iPause AND", code);
        Assert.Equal(2, code.Split("#sStepTimer(").Length);
        Assert.InRange(code.IndexOf("#sStepTimer(", StringComparison.Ordinal), 1, stop);
        int timeout = code.IndexOf("#sFaultCode := #sStep;", StringComparison.Ordinal);
        int next = code.IndexOf("REGION State_Transition", StringComparison.Ordinal);
        Assert.True(0 < stop && stop < timeout && timeout < next);
        Assert.Contains("RETURN;", code.Substring(stop, timeout - stop));
        Assert.Contains("RETURN;", code.Substring(timeout, next - timeout));
        Assert.Contains("#sStartEdge := #iStart AND NOT #sStartHeld;", code);
        Assert.Contains("IF #sStartEdge THEN", code);
        Assert.DoesNotContain("IF #iStart AND", code);
        Assert.Contains("nextStepId", Error(new { pattern = "state_machine", steps = new[] { new { id = 0, nextStepId = 8 }, new { id = 10, nextStepId = 0 } } }));
        Assert.Contains("32767", Error(new { pattern = "state_machine", steps = new[] { new { id = 0 }, new { id = 32768 } } }));
    }

    [Fact] public void InvalidDeviceAlarmAndTemplateFieldsAreActionable()
    {
        Assert.Contains("deviceType", Error(new { pattern = "device_array", deviceType = "bad", devices = new[] { new { name = "D" } } }));
        Assert.Contains("doCmd", Error(new { pattern = "device_array", devices = new[] { new { name = "D", doCmd = "I0.1" } } }));
        Assert.Contains("triggerSymbol", Error(new { pattern = "alarm_matrix", alarms = new[] { new { name = "High" } } }));
        Assert.Contains("severity", Error(new { pattern = "alarm_matrix", alarms = new[] { new { triggerSymbol = "A", severity = "Warn" } } }));
        Assert.Contains("rows[1]", Error(new { pattern = "custom_template", template = "{{speed}}", rows = new object[] { new { speed = 1 }, new { count = 1 } } }));
        Assert.Contains("index", Error(new { pattern = "custom_template", template = "{{index}}", rows = new[] { new { index = 6 } } }));
        Assert.Contains("2 Mi", Error(new { pattern = "custom_template", template = string.Concat(Enumerable.Repeat("{{v}}", 600)),
            rows = new[] { new { v = new string('a', 5000) } } }));
    }

    [Fact] public void TestBenchDoesNotRenameTheTargetOrDropMistypedStimuli()
    {
        var cases = new[] {
            new { inputs = new { startCode = 1 }, expect = new { Result = 0 } },
            new { inputs = new { startCode = 40000 }, expect = new { Result = 12 } }
        };
        Assert.Contains("targetBlockName", Error(new { pattern = "sil_testbench", cases }));
        Assert.Contains("targetBlockName", Error(new { pattern = "sil_testbench", targetBlockName = "Foo-1", cases }));
        Assert.Contains("inputs", Error(new { pattern = "sil_testbench", targetBlockName = "Foo", cases = new[] { new { inputs = "bad", expect = new { Result = 1 } } } }));
        Assert.Contains("in_startCode : DInt", Code(Run(new { pattern = "sil_testbench", targetBlockName = "Foo", cases }), 1));
    }
}
