using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using System.Security.Cryptography;
using Xunit;

public sealed class LadV16TableDeliveryTests
{
    private static JsonElement Run(string operation, object input) => FeatureOperations.Execute("plc", operation, ExtensionWire.Json(input));
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private const string Tags = "build_tag_table_v16", Hmi = "build_hmi_from_plc_v16";
    private static string Table(string name, string address, bool visible = true) =>
        Run(Tags, new { tableName = "Tags", tags = new[] { new { name, address, externalVisible = visible } } }).GetProperty("xml").GetString()!;
    private static object Resource(string xml, string deviceId = "P1", string path = "Tags.xml") => new { deviceId, path, xml };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeUnicodeXmlRoundTripsWithoutPartialImportCandidates(bool hmi)
    {
        var tags = Enumerable.Range(0, 640).Select(i => new { name = "中文信号" + i, address = "%MW" + 2 * i,
            comment = string.Concat(Enumerable.Repeat("左🚈 <&>\r\n右", 18)) }).ToArray();
        string xml = Run(Tags, new { tableName = "T", tags }).GetProperty("xml").GetString()!;
        string op = hmi ? Hmi : Tags;
        var input = (hmi ? ExtensionWire.Json(new { hmiTableName = "H", connectionName = "C", resources = new[] { Resource(xml) } }) :
            ExtensionWire.Json(new { tableName = "T", tags })).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
        var complete = Run(op, input);
        string hash = complete.GetProperty("sha256").GetString()!;
        int index = 0;
        var text = new StringBuilder();
        while (true)
        {
            input["xmlChunkIndex"] = ExtensionWire.Json(index);
            var page = Run(op, input);
            Assert.False(page.TryGetProperty("xml", out _));
            Assert.Equal(hash, page.GetProperty("sha256").GetString());
            Assert.InRange(Encoding.UTF8.GetByteCount(page.GetRawText()), 1, 1024 * 1024);
            var chunk = page.GetProperty("xmlChunk");
            string part = chunk.GetProperty("text").GetString()!;
            Assert.Equal(Hash(part), chunk.GetProperty("chunkSha256").GetString());
            Assert.Equal(index, chunk.GetProperty("index").GetInt32());
            text.Append(part);
            input["expectedXmlSha256"] = ExtensionWire.Json(hash);
            if (chunk.GetProperty("nextIndex").ValueKind == JsonValueKind.Null)
            {
                Assert.Equal(index + 1, chunk.GetProperty("count").GetInt32());
                Assert.Equal(Encoding.UTF8.GetByteCount(text.ToString()), chunk.GetProperty("totalUtf8Bytes").GetInt32());
                break;
            }
            index = chunk.GetProperty("nextIndex").GetInt32();
            Assert.InRange(index, 1, 40);
        }
        Assert.True(index > 0);
        Assert.Equal(complete.GetProperty("xml").GetString(), text.ToString());
        Assert.Equal(hash, Hash(text.ToString()));
        Assert.Equal(tags.Length, XDocument.Parse(text.ToString()).Descendants(hmi ? "Hmi.Tag.Tag" : "SW.Tags.PlcTag").Count());
    }

    [Fact] public void ChunksRequireMatchingWholeTableAndFullValidation()
    {
        const string csv = "Name,Address\nA,%M0.0";
        string hash = Run(Tags, new { tableName = "T", csv, xmlChunkIndex = 0 }).GetProperty("sha256").GetString()!;
        Assert.Contains("expectedXmlSha256", Assert.Throws<ArgumentException>(() => Run(Tags, new { tableName = "T", csv, xmlChunkIndex = 1 })).Message);
        Assert.Contains("变化", Assert.Throws<ArgumentException>(() => Run(Tags, new { tableName = "Updated", csv, xmlChunkIndex = 1, expectedXmlSha256 = hash })).Message);
        Assert.Contains("范围", Assert.Throws<ArgumentException>(() => Run(Tags, new { tableName = "T", csv, xmlChunkIndex = 1, expectedXmlSha256 = hash })).Message);
        Assert.Contains("重叠", Assert.Throws<ArgumentException>(() => Run(Tags, new { tableName = "T", csv = csv + "\nB,%MW0", xmlChunkIndex = 0 })).Message);
        Assert.Contains("marker_out_of_range", Assert.Throws<ArgumentException>(() => Run(Tags, new { tableName = "T", csv = csv + "\nB,%MW4095",
            xmlChunkIndex = 0, targetCpu = "OrderNumber:6ES7 211-1AE40-0XB0/V4.4" })).Message);
    }

    [Fact] public void ExplicitFiltersNeverSilentlyExpandOrPartiallyMatch()
    {
        var resources = new[] { Resource(Table("Run", "%M0.0")), Resource(Table("Stop", "%M0.1"), "P2") };
        JsonElement Build(string[]? filterSymbols, string plcId = "P1") => Run(Hmi, new { resources, plcId, hmiTableName = "T", connectionName = "Link", filterSymbols });
        foreach (var invalid in new string[]?[] { null, Array.Empty<string>(), new[] { " " }, new[] { "Run", "" }, new[] { "Run", "Stop" } })
            Assert.Contains("filterSymbols", Assert.Throws<ArgumentException>(() => Build(invalid)).Message);
        Assert.Contains("plcId", Assert.Throws<ArgumentException>(() => Build(new[] { "Run" }, "P3")).Message);
        Assert.Equal(1, Build(new[] { "run" }).GetProperty("tagCount").GetInt32());
        string xml = Build(new[] { "Stop" }, "P2").GetProperty("xml").GetString()!;
        Assert.Contains(">Stop<", xml);
        Assert.DoesNotContain(">Run<", xml);
    }

    [Fact] public void InaccessibleCopiesCannotBeMaskedByADuplicatePublicDeclaration()
    {
        var resources = new[] { Resource(Table("Secret", "%M0.0", false)), Resource(Table("Secret", "%M0.1"), path: "Other.xml") };
        Assert.Contains("Duplicate PLC symbol", Assert.Throws<ArgumentException>(() => Run(Hmi, new { resources, hmiTableName = "T", connectionName = "Link" })).Message);
    }

    [Fact] public void AlarmPagesKeepIdentifiersAndXmlStable()
    {
        string xml = Run(Tags, new { tableName = "T", csv = "Name,Address,Type\nAlarmA,MW0,Word\nAlarmB,MW2,Word" }).GetProperty("xml").GetString()!;
        JsonElement Page(int alarmOffset) => Run(Hmi, new { hmiTableName = "T", connectionName = "Link", resources = new[] { Resource(xml) }, alarmOffset, alarmLimit = 17 });
        var first = Page(0);
        var last = Page(first.GetProperty("alarmPage").GetProperty("nextOffset").GetInt32());
        Assert.Equal(32, first.GetProperty("alarmPage").GetProperty("total").GetInt32());
        Assert.Equal(17, first.GetProperty("discreteAlarmSuggestions").GetArrayLength());
        Assert.Equal(18, last.GetProperty("discreteAlarmSuggestions")[0].GetProperty("alarmId").GetInt32());
        Assert.Equal(15, last.GetProperty("discreteAlarmSuggestions").GetArrayLength());
        Assert.False(last.GetProperty("alarmPage").GetProperty("hasMore").GetBoolean());
        Assert.Equal(first.GetProperty("sha256").GetString(), last.GetProperty("sha256").GetString());
    }

    [Fact] public void StandaloneWatchTablesSupportChunksAndRejectDiscardedOrInvalidValues()
    {
        const string op = "build_watch_table_v16";
        string tableName = "Bench";
        var entries = Enumerable.Range(0, 512).Select(i => new { name = "\"Signal" + i + "\"", comment = new string('测', 512) }).ToArray();
        var chunk = Run(op, new { tableName, entries, xmlChunkIndex = 0 });
        Assert.True(chunk.GetProperty("xmlChunk").GetProperty("count").GetInt32() > 1);
        Assert.False(chunk.TryGetProperty("xml", out _));
        Assert.Throws<ArgumentException>(() => Run(op, new { tableName, entries = new[] { new { address = "%M1.8" } } }));
        Assert.Throws<ArgumentException>(() => Run(op, new { tableName, entries = new[] { new { name = "Motor", kind = "comment" } } }));
    }

    [Fact] public void DeviceResponsesFitOfflineTransportAndRegenerateTheSameWatchTable()
    {
        const string op = "expand_plc_template_v16", pattern = "device_array";
        var devices = Enumerable.Range(0, 256).Select(i => new { name = "D" + i, diRun = $"M{i}.0", diFault = $"M{i}.1", doCmd = $"M{i}.2" }).ToArray();
        JsonElement Part(string outputPart, int watchPageIndex = 0) => SiemensMCPServer.Offline.OfflineOperations.Execute(op,
            ExtensionWire.Json(new { pattern, devices, outputPart, watchPageIndex }));
        Assert.Contains("outputPart", Assert.Throws<ArgumentException>(() => Part("all")).Message);
        var sources = Part("sources");
        Assert.False(sources.TryGetProperty("xml", out _));
        Assert.False(sources.TryGetProperty("watchTableXml", out _));
        Assert.Contains("D255", sources.GetProperty("sources")[3].GetProperty("code").GetString());
        foreach (var name in new[] { "watchTableXml", "tagTableXml" })
        {
            var fields = new { pattern, devices, outputPart = name, xmlChunkIndex = 0, targetCpu = "OrderNumber:6ES7 214-1AG40-0XB0/V4.4" };
            var page = SiemensMCPServer.Offline.OfflineOperations.Execute(op, ExtensionWire.Json(fields));
            Assert.False(page.TryGetProperty("sources", out _));
            Assert.True(page.TryGetProperty("cpuReview", out _));
            Assert.True(page.GetProperty("xmlChunk").GetProperty("count").GetInt32() > 1);
            Assert.False(page.TryGetProperty("xml", out _));
        }
        var watch = Part("watchEntries", 1);
        var rows = watch.GetProperty("watchEntries");
        Assert.Equal(512, rows.GetArrayLength());
        var xml = Run("build_watch_table_v16", new { tableName = watch.GetProperty("watchTableName"), entries = rows });
        Assert.Equal(xml.GetProperty("sha256").GetString(), Run(op, new { pattern, devices, outputPart = "watchTableXml",
            watchPageIndex = 1, xmlChunkIndex = 0 }).GetProperty("sha256").GetString());
        Assert.Throws<ArgumentException>(() => Run(op, new { pattern, devices, outputPart = "sources", xmlChunkIndex = 0 }));
        Assert.Contains("marker_out_of_range", Assert.Throws<ArgumentException>(() => Run(op, new {
            pattern = "io_mapping", ioCsv = "Name,Address,Type,Kind\nBad,MW4095,Int,AI", outputPart = "sources",
            targetCpu = "OrderNumber:6ES7 211-1AE40-0XB0/V4.4"
        })).Message);
    }
}
