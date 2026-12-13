using System;
using System.Linq;
using SiemensMCPServer.Offline;
using SiemensMCPServer.Extensions;
using Xunit;

public class StaticCrossReferenceTests
{
    private static string Wrap(string node) => "<Document><Engineering version='V16'/>"+node+"</Document>";
    private static object Item(string id,string path,string xml) => new {deviceId=id,path,xml};
    private static string Table => Wrap("<SW.Tags.PlcTagTable><AttributeList><Name>Tags</Name></AttributeList><ObjectList><SW.Tags.PlcTag><AttributeList><Name>Active</Name><LogicalAddress>%M10.0</LogicalAddress></AttributeList></SW.Tags.PlcTag></ObjectList></SW.Tags.PlcTagTable>");
    [Fact] public void ExplicitMappingLinksScreenAndTagWithoutMergingOtherControllers()
    {
        var resources = new[] {Item("cpu","tags",Table),Item("other","tags",Table),
            Item("panel","tags",HmiReferenceFixture.Table("%M10.0","Bool","Line","State").Replace("V15.1","V16")),
            Item("panel","screen",HmiReferenceFixture.Screen("State").Replace("<Document>","<Document><Engineering version='V16'/>"))};
        var result=OfflineOperations.Execute("static_cross_references_v16", ExtensionWire.Json(new {resources, symbol="Active",
            mappings=new[]{new{hmiId="panel",connection="Line",plcId="cpu"}}}));
        var linked=result.GetProperty("page").GetProperty("items").EnumerateArray().Single(r=>r.GetProperty("access").GetString()=="binding");
        Assert.Equal("cpu",linked.GetProperty("plcId").GetString());
        Assert.Equal("Start",linked.GetProperty("control").GetString());
        var isolated=OfflineOperations.Execute("static_cross_references_v16",ExtensionWire.Json(new{resources,symbol="Active"}));
        Assert.DoesNotContain(isolated.GetProperty("page").GetProperty("items").EnumerateArray(),r=>r.GetProperty("access").GetString()=="binding");
    }
    [Fact] public void ScopeAndOmissionsRemainExplicit()
    {
        var result=OfflineOperations.Execute("static_cross_references_v16",ExtensionWire.Json(new {
            resources=new[]{Item("cpu","lad",LadV16Tests.Sample())},symbol="Start",skippedProtected=new[]{"PrivateBlock"}}));
        Assert.False(result.GetProperty("complete").GetBoolean());
        Assert.True(result.GetProperty("staticAnalysisOnly").GetBoolean());
        Assert.Equal("PrivateBlock",result.GetProperty("skippedProtected")[0].GetString());
        var row=Assert.Single(result.GetProperty("page").GetProperty("items").EnumerateArray());
        Assert.Equal("read",row.GetProperty("access").GetString());
        Assert.Equal("GlobalVariable",row.GetProperty("scope").GetString());
    }
    [Fact] public void RejectsWrongVersionAndDuplicateResources()
    {
        var tag=Item("cpu","t",Table);
        foreach(var resources in new[]{new[]{tag,tag},new[]{Item("cpu","bad",Table.Replace("V16","V17"))}})
            Assert.ThrowsAny<Exception>(()=>OfflineOperations.Execute("static_cross_references_v16", ExtensionWire.Json(new {resources})));
    }
}
