using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Offline;
using Xunit;

public sealed class LadV16SessionRecoveryTests : IDisposable
{
    private static JsonElement Run(string op, object input) => OfflineOperations.Execute(op, ExtensionWire.Json(input));
    private static JsonElement Session(object input) => Run("xref_session_v16", input);
    private static readonly string Xml = Run("build_tag_table_v16", new { tableName = "Table", csv = "Start,I0.0\nReady,Q0.1" }).GetProperty("xml").GetString()!;
    private static object Resource(string deviceId = "PLC") => new { deviceId, path = "Table.xml", xml = Xml };
    private static object Mapping(string plcId, string connection = "Link") => new { hmiId = "Panel", connection, plcId };
    private readonly string sessionId = Session(new { action = "create" }).GetProperty("sessionId").GetString()!;
    public void Dispose() => Session(new { action = "close", sessionId });

    [Fact] public void InvalidMetadataNeverLeaksIntoCommittedSession()
    {
        var resources = new[] { Resource() };
        var revision = Session(new { action = "ingest", sessionId, resources }).GetProperty("revision").GetInt64();
        var input = new { action = "ingest", sessionId, resources, mappings = new[] { Mapping("P1"), Mapping("P2", "") } };
        Assert.Throws<ArgumentException>(() => Session(input));
        Assert.Throws<ArgumentException>(() => Session(new { action = "ingest", sessionId, resources,
            mappings = new[] { Mapping("P3") }, skippedProtected = new[] { "Hidden", "" } }));
        Assert.True(LadV16CrossReferenceSession.TrySnapshotSession(sessionId, out _, out var mappings, out var limitations));
        Assert.Empty(mappings);
        Assert.Empty(limitations);
        var summary = Session(new { action = "summary", sessionId });
        Assert.Equal(revision, summary.GetProperty("revision").GetInt64());
        Assert.Equal(0, summary.GetProperty("skippedProtectedCount").GetInt32());
    }

    [Theory]
    [InlineData("production_safety_audit_v16")]
    [InlineData("generate_plc_docs_v16")]
    [InlineData("plan_symbol_refactor_v16")]
    [InlineData("io_table_audit_v16")]
    public void ConflictingMappingsDoNotDependOnInputOrder(string operation)
    {
        var input = new Dictionary<string, object> { ["resources"] = new[] { Resource() } };
        if (operation == "io_table_audit_v16") input.Add("ioCsv", "Name,Address,Type\nStart,I0.0,Bool");
        if (operation == "plan_symbol_refactor_v16") { input.Add("oldSymbol", "Start"); input.Add("newSymbol", "Enable"); }
        var maps = new[] { Mapping("PLC"), Mapping("Other", "LINK") };
        foreach (var list in new[] { maps, maps.Reverse().ToArray() })
        {
            input["mappings"] = list;
            Assert.Contains("Conflicting PLC mappings", Assert.Throws<ArgumentException>(() => Run(operation, input)).Message);
        }
    }

    [Fact] public void RejectedChunkMustNotPoisonAlreadyAcceptedData()
    {
        var pending = Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml", totalChunks = 2, chunkIndex = 0, data = Xml.Substring(0, 40) });
        Assert.Equal(1, pending.GetProperty("missingChunks")[0].GetInt32());
        Assert.Throws<ArgumentException>(() => Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml",
            totalChunks = 2, chunkIndex = 0, data = "duplicate", expectedSha256 = new string('a', 64) }));
        var done = Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml", totalChunks = 2,
            chunkIndex = 1, data = Xml.Substring(40) });
        Assert.True(done.GetProperty("completed").GetBoolean());
        Assert.Equal(2, done.GetProperty("resourceRows").GetInt32());
        Assert.Empty(Session(new { action = "summary", sessionId }).GetProperty("pendingUploads").EnumerateArray());
    }

    [Fact] public void CancelOnlyDiscardsPendingUploadAndNeverDeletesCommittedResource()
    {
        var initial = Session(new { action = "ingest", sessionId, resources = new[] { Resource() } });
        Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml", totalChunks = 3, chunkIndex = 2, data = "partial" });
        var summary = Session(new { action = "summary", sessionId });
        Assert.Equal(2, summary.GetProperty("pendingUploads")[0].GetProperty("missingChunks").GetArrayLength());
        Assert.Throws<InvalidOperationException>(() => Session(new { action = "ingest", sessionId, resources = new[] { Resource() } }));
        Assert.False(Rename().GetProperty("safeToProceed").GetBoolean());
        var canceled = Session(new { action = "cancel_upload", sessionId, deviceId = "PLC", path = "Table.xml" });
        Assert.True(canceled.GetProperty("canceled").GetBoolean());
        Assert.True(canceled.GetProperty("indexed").GetBoolean());
        Assert.Equal(initial.GetProperty("revision").GetInt64(), canceled.GetProperty("revision").GetInt64());
        Assert.True(Rename().GetProperty("safeToProceed").GetBoolean());
    }

    private JsonElement Rename() => Run("plan_symbol_refactor_v16", new { sessionId, oldSymbol = "Start", newSymbol = "Enable" });

    [Fact] public void SkippedProtectedResourcesBlockCleanVerdictsAcrossSessionConsumers()
    {
        Session(new { action = "ingest", sessionId, resources = new[] { Resource() }, skippedProtected = new[] { "UnknownFC" } });
        var plan = Rename();
        Assert.False(plan.GetProperty("safeToProceed").GetBoolean());
        Assert.Contains("UnknownFC:protected", plan.GetProperty("limitations").ToString());
        var audit = Run("production_safety_audit_v16", new { sessionId });
        Assert.False(audit.GetProperty("passed").GetBoolean());
        Assert.Equal("incomplete", audit.GetProperty("verdict").GetString());
        Assert.Contains("UnknownFC:protected", audit.GetProperty("limitations").ToString());
        Assert.Contains("UnknownFC:protected", Run("generate_plc_docs_v16", new { sessionId }).GetProperty("markdown").GetString());
        var io = Run("io_table_audit_v16", new { sessionId, ioCsv = "Name,Address,Type\nStart,I0.0,Bool\nReady,Q0.1,Bool" });
        Assert.Contains("UnknownFC:protected", io.GetProperty("coverage").GetProperty("limitations").ToString());
        var hmi = Run("build_hmi_from_plc_v16", new { sessionId, hmiTableName = "Bench", connectionName = "Test" });
        Assert.Contains("UnknownFC:protected", hmi.GetProperty("sessionLimitations").ToString());
    }

    [Theory]
    [InlineData("retry")]
    [InlineData("cancel")]
    [InlineData("same_content")]
    public void FailedReplacementMustStayVisibleUntilResolved(string recovery)
    {
        Session(new { action = "ingest", sessionId, resources = new[] { Resource() } });
        Assert.True(Rename().GetProperty("safeToProceed").GetBoolean());
        var baseline = Session(new { action = "summary", sessionId });
        long expectedRevision = baseline.GetProperty("revision").GetInt64();
        Assert.Throws<InvalidOperationException>(() => Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml",
            totalChunks = 1, chunkIndex = 0, data = Xml, expectedSha256 = new string('0', 64), expectedRevision }));
        foreach (var action in new[] { "summary", "query", "impact" })
        {
            var response = Session(new { action, sessionId, symbol = "Start", expectedRevision });
            var item = Assert.Single(response.GetProperty("interruptedUploads").EnumerateArray());
            Assert.True(item.GetProperty("indexed").GetBoolean());
            Assert.Empty(response.GetProperty("pendingUploads").EnumerateArray());
            Assert.Contains("Table.xml:failed_upload", response.GetProperty("limitations").ToString());
        }
        Assert.False(Rename().GetProperty("safeToProceed").GetBoolean());
        if (recovery == "cancel") Assert.True(Session(new { action = "cancel_upload", sessionId, deviceId = "PLC", path = "Table.xml" }).GetProperty("canceled").GetBoolean());
        if (recovery == "same_content") Session(new { action = "ingest", sessionId, resources = new[] { Resource() } });
        if (recovery == "retry")
        {
            Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml", chunkIndex = 0, totalChunks = 2, data = Xml.Substring(0, 50) });
            Assert.Contains("pending_upload", Rename().GetProperty("limitations").ToString());
            Session(new { action = "ingest_chunk", sessionId, deviceId = "PLC", path = "Table.xml", chunkIndex = 1, totalChunks = 2, data = Xml.Substring(50) });
        }
        Assert.Empty(Session(new { action = "summary", sessionId }).GetProperty("interruptedUploads").EnumerateArray());
        Assert.True(Rename().GetProperty("safeToProceed").GetBoolean());
    }

    [Theory]
    [InlineData("production_safety_audit_v16")]
    [InlineData("io_table_audit_v16")]
    public void CoverageGapsCanBeReadPast32AndPagesRejectChangedSessions(string op)
    {
        string[] skipped = Enumerable.Range(0, 71).Select(i => "Hidden_" + i.ToString("D3")).ToArray();
        Session(new { action = "ingest", sessionId, resources = new[] { Resource() }, skippedProtected = skipped });
        var args = new Dictionary<string, object> { ["sessionId"] = sessionId, ["maxItems"] = 14 };
        if (op == "io_table_audit_v16") args.Add("ioCsv", "Name,Address,Type\nStart,I0.0,Bool\nReady,Q0.1,Bool");
        else args.Add("includeHtmlReport", true);
        var found = new List<string>();
        int count;
        while (true)
        {
            var result = Run(op, args);
            args["expectedSelectionSha256"] = result.GetProperty("selectionSha256").GetString()!;
            var scope = op == "io_table_audit_v16" ? result.GetProperty("coverage") : result;
            count = scope.GetProperty("limitationCount").GetInt32();
            foreach (var gap in scope.GetProperty("limitations").EnumerateArray())
            {
                found.Add(gap.GetString()!);
                if (op == "production_safety_audit_v16") Assert.Contains(gap.GetString()!, result.GetProperty("htmlReport").GetString());
            }
            Assert.Equal("incomplete", result.GetProperty("verdict").GetString());
            var next = result.GetProperty("page").GetProperty("nextOffset");
            if (next.ValueKind == JsonValueKind.Null) break;
            Assert.Equal(found.Count, next.GetInt32());
            args["offset"] = next.GetInt32();
        }
        Assert.Equal(count, found.Distinct().Count());
        foreach (string name in skipped) Assert.Contains(name + ":protected", found);
        Session(new { action = "ingest", sessionId, resources = new[] { Resource("Other") } });
        Assert.Contains("expectedSelectionSha256", Assert.Throws<ArgumentException>(() => Run(op, args)).Message);
    }

    [Theory]
    [InlineData("I am a note, not program logic")]
    [InlineData("FUNCTION \"Test\" : Void\nBEGIN\nEND_FUNCTION")]
    [InlineData("DATA_BLOCK \"DB1\"\nVAR\nCount : Int;\nEND_VAR\nBEGIN\nCount := 5;\nEND_DATA_BLOCK")]
    [InlineData("TYPE \"Type1\" STRUCT Flag : Bool; END_STRUCT; END_TYPE")]
    [InlineData("FUNCTION \"Test\" : Void\nBEGIN\n#x := TRUE;")]
    [InlineData("// text only")]
    [InlineData("NETWORK\nL %IB0\nT %QB2\nBE")]
    public void DefinitionsOrUnrecognizedTextCannotCertifyAProgram(string text)
    {
        var resources = new object[] { Resource(), new { deviceId = "PLC", path = "Source.scl", xml = text } };
        var audit = Run("production_safety_audit_v16", new { resources, includeHtmlReport = true });
        Assert.False(audit.GetProperty("passed").GetBoolean());
        Assert.Equal("incomplete", audit.GetProperty("verdict").GetString());
        Assert.Contains("PLC:program_not_provided", audit.GetProperty("htmlReport").GetString());
        var io = Run("io_table_audit_v16", new { resources, ioCsv = "Name,Address,Type\nStart,I0.0,Bool\nReady,Q0.1,Bool" });
        Assert.Equal("incomplete", io.GetProperty("verdict").GetString());
        Assert.NotEqual("supplied", io.GetProperty("coverage").GetProperty("program").GetString());
    }

    [Theory]
    [InlineData("\"Ready\" := \"Start\";")]
    [InlineData("FUNCTION \"Check\" : Void\nBEGIN\n #temp := TRUE;\nEND_FUNCTION")]
    [InlineData("FUNCTION_BLOCK \"Check\"\nBEGIN\n #child();\nEND_FUNCTION_BLOCK")]
    public void OneStationsBodyCannotStandInForAnotherStation(string text)
    {
        var items = new List<object> { Resource(), new { deviceId = "PLC", path = "Demo.scl", xml = text } };
        var first = Run("production_safety_audit_v16", new { resources = items });
        Assert.True(first.GetProperty("passed").GetBoolean(), first.ToString());
        items.Add(Resource("Other"));
        var audit = Run("production_safety_audit_v16", new { resources = items });
        Assert.False(audit.GetProperty("passed").GetBoolean());
        Assert.Equal("partial", audit.GetProperty("coverage").GetProperty("program").GetString());
        Assert.Equal("Other", Assert.Single(audit.GetProperty("coverage").GetProperty("uncheckedDevices").EnumerateArray()).GetString());
    }

    [Fact] public void StalePagesCannotBeMistakenForOneRevision()
    {
        Session(new { action = "ingest", sessionId, resources = new[] { Resource() } });
        var page = Session(new { action = "query", sessionId, maxItems = 1 });
        long expectedRevision = page.GetProperty("revision").GetInt64();
        int offset = page.GetProperty("page").GetProperty("nextOffset").GetInt32();
        var query = new { action = "query", sessionId, offset, expectedRevision };
        Assert.Equal(1, Session(query).GetProperty("page").GetProperty("count").GetInt32());
        Session(new { action = "ingest", sessionId, resources = new[] { Resource("Other") } });
        Assert.Contains("Stale", Assert.Throws<InvalidOperationException>(() => Session(query)).Message);
        Assert.Throws<InvalidOperationException>(() => Session(new { action = "remove", sessionId, deviceId = "PLC", path = "Table.xml", expectedRevision }));
        var summary = Session(new { action = "summary", sessionId });
        Assert.Equal(2, summary.GetProperty("resourceCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("topSymbols").EnumerateArray().Count(x => x.GetProperty("symbol").GetString() == "Start"));
    }

    [Fact] public void ImpactCountsAreNotCappedByTheDetailLimitAndBlocksRemainStationScoped()
    {
        var resources = new[] { "P1", "P2" }.Select(deviceId => new { deviceId, path = "Main.xml", xml = LadV16Tests.Sample() });
        Session(new { action = "ingest", sessionId, resources });
        var result = Session(new { action = "impact", sessionId, symbol = "Start", maxNodes = 1 });
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal(2, result.GetProperty("affectedBlockCount").GetInt32());
        Assert.Equal(2, result.GetProperty("counts").GetProperty("readers").GetInt32());
        Assert.Single(result.GetProperty("readers").EnumerateArray());
    }
}
