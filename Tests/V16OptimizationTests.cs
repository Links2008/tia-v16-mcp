using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;
using Xunit;

public class V16OptimizationTests
{
    [Theory, InlineData(1), InlineData(150), InlineData(400)]
    public void ReadEachMemberOnceAndPreserveOrder(int n)
    {
        int reads = 0;
        var pass = new ExportPass();
        var items = pass.Capture(() => Enumerable.Range(0, n).Select(i =>
            new KeyValuePair<string, object>("n:" + i, ++reads)).ToList());
        Assert.Equal(1, pass.Enumerations);
        Assert.Equal(n, reads);
        Assert.Equal(Enumerable.Range(1,n), items.Select(x => (int)x.Value));
        Assert.Throws<InvalidOperationException>(() => pass.Capture(() => new List<KeyValuePair<string,object>> {items[0],items[0]}));
    }

    [Fact]
    public void HmiSnapshotIsBoundedPrivateAndOnlyValidForOnePass()
    {
        var pass = new ExportPass();
        var node = new object();
        byte[] input = {1,2,3};
        pass.Remember(node, input);
        input[0] = 9;
        Assert.True(pass.TryRead(node, out var data));
        Assert.Equal(1, data[0]);
        Assert.False(new ExportPass().TryRead(node, out _));
        Assert.Throws<InvalidOperationException>(() => pass.Remember(new object(), new byte[16*1024*1024]));
        Assert.False(pass.TryRead(new object(), out _));
    }

    private const string Simple = "FUNCTION \"LimitValue\" : Int\nVAR_INPUT\n Sample : Int;\nEND_VAR\nBEGIN\n #LimitValue := #Sample + 1;\nEND_FUNCTION";
    [Fact]
    public void NarrowOnlyWhenOneSelfContainedFunctionIsProven()
    {
        Assert.Equal("LimitValue", SourceScope.Parse("SCL", Simple)?.Name);
        Assert.Equal("LimitValue", SourceScope.Parse("SCL", Simple.Replace("\n","\r\n"))?.Name);
        foreach(string body in new[]{Simple+"\n"+Simple,Simple.Replace("#Sample + 1","\"Global\""),Simple.Replace("#Sample + 1","Other()"),
            Simple.Replace("Sample : Int","Sample : \"UDT\""),Simple.Replace("Sample : Int","Sample : ARRAY[0..1] OF INT"),
            Simple.Replace("#Sample + 1","#Foo"), Simple.Replace("BEGIN","// END_FUNCTION\nBEGIN"),Simple.Replace("#Sample + 1","DB1.DBW0"),
            Simple.Replace("END_FUNCTION","END_FUNCTION\nDATA_BLOCK X\nEND_DATA_BLOCK")})
            Assert.Null(SourceScope.Parse("SCL",body));
        Assert.Null(SourceScope.Parse("DB",Simple));
        Assert.Null(SourceScope.Parse("UDT",Simple));
    }
    [Fact]
    public void ProtectedTargetAndNestedNameCannotBeIgnored()
    {
        var scope = SourceScope.Parse("SCL",Simple)!;
        Assert.Throws<InvalidOperationException>(() => scope.CheckBlock("limitvalue",true,false));
        Assert.Throws<InvalidOperationException>(() => scope.CheckBlock("LimitValue",false,true));
        Assert.False(scope.CheckBlock("Unrelated",true,false));
        Assert.True(scope.CheckBlock("LimitValue",false,false));
    }
    [Fact]
    public void InterfaceAndOtherMembersMustRemainStable()
    {
        var scope = SourceScope.Parse("SCL",Simple)!;
        var xml = XDocument.Parse("<Document><SW.Blocks.FC><AttributeList><Name>LimitValue</Name><ProgrammingLanguage>SCL</ProgrammingLanguage><MemoryLayout>Optimized</MemoryLayout><Interface><Sections><Section Name='Input'><Member Name='Sample' Datatype='Int'/></Section><Section Name='Return'><Member Name='Ret_Val' Datatype='Int'/></Section></Sections></Interface></AttributeList></SW.Blocks.FC></Document>");
        Assert.True(scope.MatchesInterface(xml));
        xml.Descendants("Member").First().SetAttributeValue("Datatype","DInt");
        Assert.False(scope.MatchesInterface(xml));
        Assert.Equal(scope.Body,SourceScope.Parse("SCL",Simple.Replace(" + 1","+1"))!.Body);
        Assert.NotEqual(scope.Body,SourceScope.Parse("SCL",Simple.Replace(" + 1","+2"))!.Body);
        string Original() => SourceScope.InventoryHash(new[]{"b","a"},new[]{"old"});
        Assert.Equal(Original(),SourceScope.InventoryHash(new[]{"a","b"},new[]{"old"}));
        Assert.NotEqual(Original(),SourceScope.InventoryHash(new[]{"a","new"},new[]{"old"}));
        Assert.NotEqual(Original(),SourceScope.InventoryHash(new[]{"a","b"},new[]{"renamed"}));
    }
    [Fact]
    public void OrdinaryInspectionFailuresAreNotSkipped()
    {
        var pass = new ExportPass();
        Assert.Throws<IOException>(() => { pass.Capture(() => throw new IOException("fixture")); });
        Assert.Equal(1, pass.Enumerations);
    }
    [Fact]
    public void ImportantMessagesSurviveInfoLimit()
    {
        var rows = new CompileMessages();
        for(int i=0;i<6000;i++) rows.Add("Information", i);
        rows.Add("Warning","W");
        rows.Add("Error","E");
        Assert.Equal(6002,rows.Count);
        Assert.Equal(5000,rows.Ordered().Length);
        Assert.Equal(new object[]{"E","W"},rows.Ordered().Take(2));
    }
    [Fact]
    public void DiagnosticSummaryKeepsActualDetailsAheadOfParentContainers()
    {
        var rows = new CompileMessages();
        for(int i=0;i<45;i++) rows.Add("Error", "container", false);
        rows.Add("Warning","warning",true);
        rows.Add("Error","detail",true);
        Assert.Equal(new object[]{"detail","warning"},rows.Important().Take(2));
        Assert.Equal(47,rows.Count);
    }
    [Theory]
    [InlineData("No start screen defined or the start screen has been deleted.")]
    [InlineData("A start screen has not been configured.")]
    [InlineData("尚未组态起始画面。")]
    public void PanelCompileProvidesOneActionWithoutReplacingNativeDiagnostics(string description)
    {
        var rows = new CompileMessages();
        rows.Add("Information", description, true, description);
        rows.Add("Error", "Other", true, "Compiling aborted (errors: 1; warnings: 0)");
        Assert.Empty(rows.RecoveryActions());
        rows.Add("Error", description, true, description);
        rows.Add("Error", description, true, description);
        var action = System.Text.Json.JsonSerializer.SerializeToElement(Assert.Single(rows.RecoveryActions()));
        Assert.Equal("hmi_start_screen_missing", action.GetProperty("code").GetString());
        Assert.True(action.GetProperty("requiresManualSelection").GetBoolean());
        Assert.Equal(description, rows.Important()[1]);
    }
    [Fact]
    public async Task HeartbeatEndsWhenTheOperationReturns()
    {
        var hit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int n = 0;
        using (var beat = new ProgressHeartbeat(_ => { Interlocked.Increment(ref n); hit.TrySetResult(); }, 15))
            await hit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        int seen = Volatile.Read(ref n);
        await Task.Delay(60);
        Assert.Equal(seen, Volatile.Read(ref n));
    }
}
