using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class HmiGenerationTests:IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"hmi-generation-"+Guid.NewGuid().ToString("N"));
    private string Project=>Path.Combine(root,"project.mock-tia.json");
    private const string Template="p:ScreenFolder/p:Screens/n:Main",Output="p:ScreenFolder/p:Screens/n:Operation";
    private static JsonElement Json(object value)=>JsonSerializer.SerializeToElement(value,JsonDefaults.Options);
    private MockSession Open(){var s=new MockSession(root);s.Attach(-16,Project);return s;}
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    private static object Edit(string path,string old,string next)=>new{xPath=path,expectedValue=old,newValue=next};
    internal static string Spec()=>JsonSerializer.Serialize(new{resources=new[]{new{templatePath=Template,name="Operation",keepTemplateMembers=false,
        edits=new[]{Edit("//Hmi.Screen.Screen/AttributeList/Number","1","2")},members=new[]{
            new{prototype="PrototypeField",name="CountValue",edits=new[]{Edit("//Left","10","200"),Edit("//Tag/Name","Count","Count")}},
            new{prototype="PrototypeButton",name="RunButton",edits=new[]{Edit("//Left","10","200"),Edit("//Text","启动","运行")}}
        }}}},JsonDefaults.Options);
    private static string Version(MockSession s)=>Json(s.Status()).GetProperty("contentVersion").GetString()!;
    private JsonElement Preview(MockSession s,string? spec=null)=>Json(s.PreviewHmiGeneration("HMI_1",Version(s),spec??Spec()));
    private static object Apply(MockSession s,JsonElement plan)=>s.ApplyEngineeringPlan(plan.GetProperty("planId").GetString()!,plan.GetProperty("candidateSha256").GetString()!);
    [Fact] public void GeneratesFromCurrentTemplatesAndExistingBindingsThenAppliesAtomically()
    {
        using var s=Open();string before=Json(s.Status()).GetRawText();var plan=Preview(s);
        Assert.Equal(before,Json(s.Status()).GetRawText());Assert.True(plan.GetProperty("validation").GetProperty("valid").GetBoolean());
        Assert.Equal(Version(s),plan.GetProperty("contentVersion").GetString());Assert.False(plan.GetProperty("nativeCompileVerified").GetBoolean());
        Assert.Equal("applied",Json(Apply(s,plan)).GetProperty("state").GetString());string xml=Json(s.ReadClassicXml("HMI_1",Output)).GetProperty("xml").GetString()!;
        Assert.Contains("CountValue",xml);Assert.Contains("RunButton",xml);Assert.DoesNotContain("PrototypeField",xml);Assert.Contains("<Number>2</Number>",xml);
        Assert.Equal("Success",Json(s.Compile("HMI_1")).GetProperty("state").GetString());s.Save(Project);s.Reopen(Project);
        Assert.Equal(xml,Json(s.ReadClassicXml("HMI_1",Output)).GetProperty("xml").GetString());Assert.Throws<InvalidOperationException>(()=>Apply(s,plan));
    }
    [Fact] public void PlcChangesInvalidateGeneratedPlanEvenWhenHmiIsUnchanged()
    {
        using var s=Open();var generated=Preview(s);const string plc="p:BlockGroup/p:Blocks/n:FC_Main";var read=Json(s.ReadPlcObject("PLC_1",plc));
        string old=read.GetProperty("state").GetProperty("attributes").EnumerateArray().Single(a=>a.GetProperty("name").GetString()=="SourceCode").GetProperty("value").GetString()!;
        var change=Json(s.PreviewPlc("edit","PLC_1",plc,read.GetProperty("fingerprint").GetString()!,new[]{new EngineeringEdit{Attribute="SourceCode",ExpectedValue=old,NewValue=old+"\n// 版本变更"}},"",null,"",false));
        Apply(s,change);Assert.Throws<InvalidOperationException>(()=>Apply(s,generated));
        Assert.ThrowsAny<Exception>(()=>s.ReadClassicXml("HMI_1",Output));
    }

    [Fact] public void GeneratedGridProvidesDrawingPreviewBeforeApplying()
    {
        using var session=Open();
        var specification=JsonNode.Parse(Spec())!;
        specification["resources"]![0]!["grids"]=JsonNode.Parse("[{\"names\":[\"CountValue\",\"RunButton\"],\"grid\":{\"region\":{\"left\":24,\"top\":100,\"width\":300,\"height\":80},\"columns\":2,\"gap\":12}}]");
        string before=Json(session.Status()).GetRawText();
        var preview=Preview(session,specification.ToJsonString());
        Assert.Equal(before,Json(session.Status()).GetRawText());
        var drawing=preview.GetProperty("drawingPreviews")[0];
        Assert.True(drawing.GetProperty("previewAvailable").GetBoolean());
        string path=drawing.GetProperty("svgPath").GetString()!;
        Assert.Equal(SiemensMCPServer.TextListDocument.Hash(File.ReadAllBytes(path)),drawing.GetProperty("svgSha256").GetString());
        Assert.DoesNotContain("script",File.ReadAllText(path),StringComparison.OrdinalIgnoreCase);
        Apply(session,preview);
        string xml=Json(session.ReadClassicXml("HMI_1",Output)).GetProperty("xml").GetString()!;
        Assert.Equal(SiemensMCPServer.TextListDocument.Hash(xml),drawing.GetProperty("sourceSha256").GetString());
    }
    [Theory][InlineData("name")][InlineData("number")][InlineData("bounds")][InlineData("prototype")][InlineData("binding")][InlineData("duplicate")][InlineData("staleEdit")][InlineData("unknown")]
    public void InvalidGenerationNeverChangesProject(string problem)
    {
        using var s=Open();var spec=JsonNode.Parse(Spec())!;var resource=spec["resources"]![0]!;var member=resource["members"]![0]!;
        if(problem=="name")resource["name"]="Main";if(problem=="number")resource["edits"]![0]!["newValue"]="1";
        if(problem=="bounds")member["edits"]![0]!["newValue"]="790";if(problem=="prototype")member["prototype"]="Missing";
        if(problem=="binding")member["edits"]![1]!["newValue"]="AbsentTag";if(problem=="duplicate")resource["members"]![1]!["name"]="CountValue";
        if(problem=="staleEdit")member["edits"]![0]!["expectedValue"]="99";if(problem=="unknown")resource["overwrite"]=true;
        string before=Json(s.Status()).GetRawText();Assert.ThrowsAny<Exception>(()=>Preview(s,spec.ToJsonString()));Assert.Equal(before,Json(s.Status()).GetRawText());
    }
    [Fact] public void NewTagsAndScreenAreGeneratedTogetherUsingLivePlcTypes()
    {
        using var s=Open();var spec=JsonNode.Parse(Spec())!;spec["resources"]![0]!["members"]![0]!["edits"]![1]!["newValue"]="NewCount";
        spec["resources"]!.AsArray().Add(JsonNode.Parse("{\"templatePath\":\"p:TagFolder/p:TagTables/n:DefaultTags\",\"name\":\"OperationTags\",\"keepTemplateMembers\":false,\"members\":[{\"prototype\":\"Count\",\"name\":\"NewCount\",\"edits\":[]}]}"));
        var plan=Preview(s,spec.ToJsonString());Apply(s,plan);Assert.Equal("Success",Json(s.Compile("HMI_1")).GetProperty("state").GetString());
        s.CompilePlc("PLC_1");s.Save(Project);Assert.Equal(7,Json(s.ExportHandover(Project)).GetProperty("resources").GetInt32());
    }
    [Fact] public void CompileReportsInvalidControlGeometryOnTheAffectedScreen()
    {
        using var s=Open();var read=Json(s.ReadClassicXml("HMI_1",Template));
        var plan=Json(s.PreviewClassicXml("HMI_1",Template,read.GetProperty("fingerprint").GetString()!,new[]{new ClassicXmlEdit{XPath="//Hmi.Screen.IOField/AttributeList/Left",ExpectedValue="10",NewValue="790"}}));
        s.ApplyClassicXml(plan.GetProperty("planId").GetString()!,plan.GetProperty("candidateSha256").GetString()!);
        var result=Json(s.Compile("HMI_1"));Assert.Equal("Error",result.GetProperty("state").GetString());
        Assert.Contains(result.GetProperty("messages").EnumerateArray(),m=>m.GetProperty("target").GetString()==Template);
    }
    [Fact] public void StaleVersionAndForgedCandidateAreRejectedWithoutLosingHashRetry()
    {
        using var s=Open();Assert.Throws<InvalidOperationException>(()=>s.PreviewHmiGeneration("HMI_1",new string('0',64),Spec()));
        var plan=Preview(s);Assert.Throws<InvalidOperationException>(()=>s.ApplyEngineeringPlan(plan.GetProperty("planId").GetString()!,new string('0',64)));
        string artifact=plan.GetProperty("nativePreview").GetProperty("artifactDirectory").GetString()!;
        string file=Directory.GetFiles(Path.Combine(artifact,"candidate-files"),"payload.xml",SearchOption.AllDirectories).Single();
        string original=File.ReadAllText(file);File.WriteAllText(file,original.Replace("CountValue","Forged"));string before=Json(s.Status()).GetRawText();
        Assert.Throws<InvalidOperationException>(()=>Apply(s,plan));Assert.Equal(before,Json(s.Status()).GetRawText());
        File.WriteAllText(file,original,new System.Text.UTF8Encoding(false));Assert.Equal("applied",Json(Apply(s,plan)).GetProperty("state").GetString());
    }
    [Theory][InlineData("type")][InlineData("plcSymbol")][InlineData("connection")][InlineData("duplicateTag")]
    public void LiveDeclarationsRejectInvalidNewBindings(string problem)
    {
        using var s=Open();var spec=JsonNode.Parse(Spec())!;
        var table=JsonNode.Parse("{\"templatePath\":\"p:TagFolder/p:TagTables/n:DefaultTags\",\"name\":\"OperationTags\",\"keepTemplateMembers\":false,\"members\":[{\"prototype\":\"Count\",\"name\":\"NewCount\",\"edits\":[]}]} ")!;
        var tag=table["members"]![0]!;
        if(problem=="type")tag["edits"]!.AsArray().Add(JsonSerializer.SerializeToNode(Edit("//DataType/Name","Int","Bool")));
        if(problem=="plcSymbol")tag["edits"]!.AsArray().Add(JsonSerializer.SerializeToNode(Edit("//ControllerTag/Name","Counter","Absent")));
        if(problem=="connection")tag["edits"]!.AsArray().Add(JsonSerializer.SerializeToNode(Edit("//Connection/Name","PLC_Connection","OtherPLC")));
        if(problem=="duplicateTag")tag["name"]="Count";
        spec["resources"]!.AsArray().Add(table);Assert.ThrowsAny<Exception>(()=>Preview(s,spec.ToJsonString()));
    }
    [Fact] public void DuplicateJsonKeysAreRejectedAndNoForgedPlcInventoryIsAccepted()
    {
        using var s=Open();Assert.ThrowsAny<Exception>(()=>Preview(s,Spec().Replace("\"resources\":","\"resources\":[],\"resources\":")));
        var node=JsonNode.Parse(Spec())!;node["plcSymbols"]=new JsonArray();Assert.ThrowsAny<Exception>(()=>Preview(s,node.ToJsonString()));
    }
}
