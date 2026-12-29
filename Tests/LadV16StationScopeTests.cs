using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16StationScopeTests
{
    private static JsonElement Run(string op, object input) => FeatureOperations.Execute("plc", op, ExtensionWire.Json(input));
    private static JsonElement Session(object input) => Run("xref_session_v16", input);
    private static object Item(string deviceId, string path, string xml) => new { deviceId, path, xml };
    private static string Xml(string element, string fields, string entries = "") =>
        "\uFEFF<Document><Engineering version='V16'/><" + element + " ID='0'><AttributeList>" + fields +
        "</AttributeList><ObjectList>" + entries + "</ObjectList></" + element + "></Document>";

    [Theory]
    [InlineData("source")]
    [InlineData("xml")]
    [InlineData("session")]
    public void InOutSignaturesAndInstanceOwnershipDoNotLeakBetweenStations(string mode)
    {
        var definitions = new List<object>();
        var callers = new List<object>();
        foreach (string station in new[] { "PLC_A", "PLC_B" })
        {
            bool inOut = station == "PLC_A";
            var target = mode == "source" ? "Drive" : "Drive_DB";
            if (mode == "source")
                definitions.Add(Item(station, "Drive.scl", "FUNCTION_BLOCK \"Drive\"\n" +
                    (inOut ? "VAR_IN_OUT" : "VAR_INPUT") + "\nPayload : Bool;\nEND_VAR\nBEGIN\nEND_FUNCTION_BLOCK"));
            else
            {
                definitions.Add(Item(station, "Drive.xml", Xml("SW.Blocks.FB", "<Name>Drive</Name><Interface><Sections><Section Name='" +
                    (inOut ? "InOut" : "Input") + "'><Member Name='Payload' Datatype='Bool'/></Section></Sections></Interface>")));
                definitions.Add(Item(station, "Db.xml", Xml("SW.Blocks.InstanceDB", "<Name>Drive_DB</Name><InstanceOfName>Drive</InstanceOfName>")));
            }
            callers.Add(Item(station.ToLowerInvariant(), "Caller.scl", "FUNCTION \"Caller\" : Void\nBEGIN\n\"" + target +
                "\"(Payload := \"DB1\".Value);\nEND_FUNCTION"));
            callers.Add(Item(station, "Other.scl", "FUNCTION \"Other\" : Void\nBEGIN\n\"DB1\".Value := FALSE;\nEND_FUNCTION"));
        }
        string sessionId = "";
        try
        {
            if (mode == "session")
            {
                sessionId = Session(new { action = "create" }).GetProperty("sessionId").GetString()!;
                Session(new { action = "ingest", sessionId, resources = definitions });
            }
            else callers.AddRange(definitions);
            var audit = Run("production_safety_audit_v16", new { sessionId, resources = callers });
            Assert.Equal(1, audit.GetProperty("checks").GetProperty("multiWriterConflicts").GetInt32());
            Assert.Contains(audit.GetProperty("blockers").EnumerateArray(), b => b.TryGetProperty("plcId", out var owner) &&
                string.Equals("PLC_A", owner.GetString(), StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (sessionId.Length != 0) Session(new { action = "close", sessionId });
        }
    }

    [Fact] public void WatchTablesAreDiscoverableButNeverCountAsLogicOrCopiesOfAnOb()
    {
        string tag = Run("build_tag_table_v16", new { tableName = "PlcTags", csv = "Ready,M0.0" }).GetProperty("xml").GetString()!;
        string watch = Run("build_watch_table_v16", new { tableName = "OB1", entries = new object[] {
            new { kind = "comment", comment = "Commissioning" }, new { name = "\"Ready\"", displayFormat = "Bool" },
            new { name = "\"DB_Line\".State", displayFormat = "Int" }, new { address = "MX003.0", displayFormat = "BOOL" }
        } }).GetProperty("xml").GetString()!;
        string sessionId = Session(new { action = "create" }).GetProperty("sessionId").GetString()!;
        try
        {
            Session(new { sessionId, action = "ingest", resources = new[] {
                Item("P1", "PlcTags.xml", tag), Item("P1", "W.xml", watch), Item("P2", "PlcTags.xml", tag) } });
            var summary = Session(new { action = "summary", sessionId });
            Assert.Equal(1, summary.GetProperty("byResourceKind").GetProperty("PlcWatchTable").GetInt32());
            Assert.Equal(3, summary.GetProperty("byAccess").GetProperty("watch").GetInt32());
            Assert.Equal(0, summary.GetProperty("limitationCount").GetInt32());
            foreach (string symbol in new[] { "Ready", "DB_Line.State", "%M3.0" })
            {
                var impact = Session(new { action = "impact", sessionId, symbol, deviceId = "P1" });
                Assert.Equal(1, impact.GetProperty("counts").GetProperty("watches").GetInt32());
                Assert.Equal(0, impact.GetProperty("counts").GetProperty("readers").GetInt32());
                Assert.Equal(0, impact.GetProperty("affectedBlockCount").GetInt32());
                Assert.False(impact.GetProperty("reachesOb").GetBoolean());
                Assert.Equal("W.xml", impact.GetProperty("watches")[0].GetProperty("path").GetString());
            }
            const string ioCsv = "Name,Address,Type\nReady,M0.0,Bool";
            var audit = Run("io_table_audit_v16", new { sessionId, plcId = "P1", ioCsv, resources = new[] {
                Item("P1", "Run.scl", "FUNCTION \"Run\" : Void\nBEGIN\n\"Unused\" := TRUE;\nEND_FUNCTION") } });
            Assert.Equal(0, audit.GetProperty("counts").GetProperty("ambiguousSymbols").GetInt32());
            Assert.Equal(1, audit.GetProperty("counts").GetProperty("unusedInLogic").GetInt32());
            Assert.Equal(1, Run("io_table_audit_v16", new { sessionId, ioCsv }).GetProperty("counts").GetProperty("ambiguousSymbols").GetInt32());
            Assert.Throws<ArgumentException>(() => Run("io_table_audit_v16", new { sessionId, ioCsv, plcId = "NoSuchStation" }));
            var plan = Run("plan_symbol_refactor_v16", new { sessionId, oldSymbol = "Ready", newSymbol = "Ready2", deviceId = "P1" });
            Assert.Equal(2, plan.GetProperty("plcEditCount").GetInt32());
            Assert.Contains(plan.GetProperty("plcEdits").EnumerateArray(), x =>
                x.GetProperty("recommendedTool").GetString() == "plc_create_watch_table(dryRun=true)");
        }
        finally { Session(new { action = "close", sessionId }); }
    }

    [Theory]
    [InlineData("\"Line\".Speed", "\"Line\".Rate")]
    [InlineData("Line.Speed", "Line.Rate")]
    [InlineData("\"Line\".\"Speed\"", "\"Line\".\"Rate\"")]
    public void RefactorPreservesQuotedAndUnquotedPanelBindings(string symbol, string expected)
    {
        string db = Xml("SW.Blocks.GlobalDB", "<Name>Line</Name><Interface><Sections><Section Name='Static'>" +
            "<Member Name='Speed' Datatype='Int'/></Section></Sections></Interface>");
        string tags = Xml("Hmi.Tag.TagTable", "<Name>Tags</Name>",
            "<Hmi.Tag.Tag ID='1' CompositionName='Tags'><AttributeList><Name>Value</Name><AddressAccessMode>Symbolic</AddressAccessMode></AttributeList>" +
            "<LinkList><Connection TargetID='@OpenLink'><Name>Link</Name></Connection><ControllerTag TargetID='@OpenLink'><Name>" + symbol +
            "</Name></ControllerTag><DataType TargetID='@OpenLink'><Name>Int</Name></DataType><HmiDataType TargetID='@OpenLink'><Name>Int</Name></HmiDataType></LinkList>" +
            "</Hmi.Tag.Tag>");
        string screen = HmiReferenceFixture.Screen("Value").Replace("<Document>", "<Document><Engineering version='V16'/>");
        var mappings = new[] { new { hmiId = "Panel", connection = "Link", plcId = "P1" } };
        foreach (int uses in new[] { 0, 1, 3 })
        {
            var resources = new List<object> { Item("P1", "db.xml", db), Item("Panel", "Tags.xml", tags) };
            for (int i = 0; i < uses; i++) resources.Add(Item("Panel", "Screen" + i + ".xml", screen));
            var plan = Run("plan_symbol_refactor_v16", new { oldSymbol = "Line.Speed", newSymbol = "Line.Rate", resources, mappings });
            var edit = Assert.Single(plan.GetProperty("hmiEdits").EnumerateArray());
            Assert.Equal(1, plan.GetProperty("hmiEditCount").GetInt32());
            Assert.Equal("Tags.xml", edit.GetProperty("path").GetString());
            Assert.Equal(symbol, edit.GetProperty("beforeControllerSymbol").GetString());
            Assert.Equal(expected, edit.GetProperty("afterControllerSymbol").GetString());
            Assert.EndsWith("/ControllerTag[1]", edit.GetProperty("xPath").GetString());
            var refs = Run("static_cross_references_v16", new { resources, mappings, symbol = "Line.Speed" });
            var rows = refs.GetProperty("page").GetProperty("items").EnumerateArray().Where(x => x.GetProperty("access").GetString() == "binding").ToArray();
            Assert.Equal(Math.Max(1, uses), rows.Length);
            Assert.Equal(uses == 0 ? "Tags.xml" : "Screen0.xml", rows[0].GetProperty("path").GetString());
        }
        var parent = Run("plan_symbol_refactor_v16", new { oldSymbol = "Line", newSymbol = "Belt", exact = true, mappings,
            resources = new[] { Item("P1", "db.xml", db), Item("Panel", "Tags.xml", tags) } });
        Assert.False(parent.GetProperty("safeToProceed").GetBoolean());
        Assert.Contains(parent.GetProperty("blockedReasons").EnumerateArray(), v => v.GetString() == "members_excluded_by_exact");
    }

    [Fact] public void RenamePagesHaveNoTailLossOrFalseCleanVerdict()
    {
        string tag = Run("build_tag_table_v16", new { tableName = "Tags", csv = "Start,M0.0" }).GetProperty("xml").GetString()!;
        string watch = Run("build_watch_table_v16", new { tableName = "Watch", entries = new[] { new { name = "\"Start\"", displayFormat = "Bool" } } }).GetProperty("xml").GetString()!;
        var resources = new List<object> { Item("P1", "Tags.xml", tag) };
        for (int i = 0; i < 205; i++) resources.Add(Item("P1", "Watch" + i + ".xml", watch.Replace(">Watch<", ">Watch" + i + "<")));
        var first = Run("plan_symbol_refactor_v16", new { oldSymbol = "Start", newSymbol = "Enable", resources });
        Assert.Equal(206, first.GetProperty("plcEditCount").GetInt32());
        Assert.Equal(200, first.GetProperty("plcEdits").GetArrayLength());
        Assert.Equal("plc_preview_xml_import", first.GetProperty("plcEdits")[0].GetProperty("recommendedTool").GetString());
        Assert.Equal(200, first.GetProperty("page").GetProperty("nextOffset").GetInt32());
        var expectedSelectionSha256 = first.GetProperty("selectionSha256").GetString();
        resources.Reverse();
        var last = Run("plan_symbol_refactor_v16", new { oldSymbol = "Start", newSymbol = "Enable", resources, offset = 200, expectedSelectionSha256 });
        Assert.Equal(6, last.GetProperty("plcEdits").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, last.GetProperty("page").GetProperty("nextOffset").ValueKind);
        Assert.False(first.GetProperty("safeToProceed").GetBoolean());
        Assert.False(last.GetProperty("safeToProceed").GetBoolean());
        Assert.Equal(206, first.GetProperty("plcEdits").EnumerateArray().Concat(last.GetProperty("plcEdits").EnumerateArray())
            .Select(r => r.GetProperty("path").GetString()).Distinct().Count());
        resources.RemoveAt(0);
        Assert.Throws<ArgumentException>(() => Run("plan_symbol_refactor_v16", new { oldSymbol = "Start", newSymbol = "Enable", resources, offset = 200, expectedSelectionSha256 }));
        Assert.Throws<ArgumentException>(() => Run("plan_symbol_refactor_v16", new { oldSymbol = "Start", newSymbol = "DB.Enable", resources }));
    }
}
