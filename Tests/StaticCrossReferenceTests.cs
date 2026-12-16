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

    [Fact] public void InstanceDbDoesNotReportNoCodeLimitation()
    {
        string idb = Wrap("<SW.Blocks.InstanceDB ID='0'><AttributeList><Name>Timer_DB</Name><ProgrammingLanguage>DB</ProgrammingLanguage><Interface><Sections xmlns='http://www.siemens.com/automation/Openness/SW/Interface/v4'><Section Name='Static'><Member Name='Q' Datatype='Bool'/></Section></Sections></Interface></AttributeList></SW.Blocks.InstanceDB>");
        var result = OfflineOperations.Execute("static_cross_references_v16", ExtensionWire.Json(new { resources = new[] { Item("cpu", "Timer_DB.xml", idb) } }));
        Assert.Equal(0, result.GetProperty("limitationCount").GetInt32());
    }

    [Fact] public void TimersFbdGatesAndLadCallsResolveAccessDirections()
    {
        const string flg = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
        string fbd = Wrap($"<SW.Blocks.FC ID='0'><AttributeList><Name>FbdMain</Name><ProgrammingLanguage>FBD</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>FBD</ProgrammingLanguage><NetworkSource><FlgNet xmlns='{flg}'><Parts><Access Scope='GlobalVariable' UId='1'><Symbol><Component Name='InA'/></Symbol></Access><Access Scope='GlobalVariable' UId='2'><Symbol><Component Name='DelayT'/></Symbol></Access><Access Scope='GlobalVariable' UId='3'><Symbol><Component Name='OutQ'/></Symbol></Access><Access Scope='GlobalVariable' UId='4'><Symbol><Component Name='AxisIo'/></Symbol></Access><Part Name='A' UId='10'/><Part Name='TON' UId='11'/><Call UId='12'><CallInfo Name='FC_Valve' BlockType='FC'><Parameter Name='Cmd' Section='Input' Type='Bool'/><Parameter Name='State' Section='Output' Type='Bool'/><Parameter Name='Axis' Section='InOut' Type='Int'/></CallInfo></Call></Parts><Wires><Wire UId='20'><IdentCon UId='1'/><NameCon UId='10' Name='in1'/></Wire><Wire UId='21'><IdentCon UId='2'/><NameCon UId='11' Name='PT'/></Wire><Wire UId='22'><IdentCon UId='1'/><NameCon UId='12' Name='Cmd'/></Wire><Wire UId='23'><IdentCon UId='3'/><NameCon UId='12' Name='State'/></Wire><Wire UId='24'><IdentCon UId='4'/><NameCon UId='12' Name='Axis'/></Wire></Wires></FlgNet></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FC>");
        var result = OfflineOperations.Execute("static_cross_references_v16", ExtensionWire.Json(new { resources = new[] { Item("cpu", "FbdMain.xml", fbd) } }));
        Assert.Equal(0, result.GetProperty("limitationCount").GetInt32());
        var items = result.GetProperty("page").GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "InA" && r.GetProperty("language").GetString() == "FBD" && r.GetProperty("detail").GetString() == "A.in1" && r.GetProperty("access").GetString() == "read");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "DelayT" && r.GetProperty("detail").GetString() == "TON.PT" && r.GetProperty("access").GetString() == "read");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "InA" && r.GetProperty("detail").GetString() == "FC_Valve.Cmd" && r.GetProperty("access").GetString() == "read");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "OutQ" && r.GetProperty("detail").GetString() == "FC_Valve.State" && r.GetProperty("access").GetString() == "write");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "AxisIo" && r.GetProperty("detail").GetString() == "FC_Valve.Axis" && r.GetProperty("access").GetString() == "readWrite");
    }

    [Fact] public void SclCallsAndAnonymousInstructionsDoNotReportUnresolved()
    {
        const string st = "http://www.siemens.com/automation/Openness/SW/NetworkSource/StructuredText/v3";
        string scl = Wrap($"<SW.Blocks.FB ID='0'><AttributeList><Name>CtrlFB</Name><ProgrammingLanguage>SCL</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>SCL</ProgrammingLanguage><NetworkSource><StructuredText xmlns='{st}'><Access Scope='Call' UId='1'><CallInfo Name='CalcClamp' BlockType='FC'><Parameter Name='IoVal' Section='InOut'><Access Scope='LocalVariable' UId='2'><Symbol><Component Name='Speed'/></Symbol></Access></Parameter></CallInfo></Access><Access Scope='Call' UId='3'><CallInfo Name='SubFB' BlockType='FB'><Instance Scope='LocalVariable' UId='4'><Component Name='SubInst'/></Instance></CallInfo></Access><Access Scope='Call' UId='5'><Instruction UId='6'><Parameter Name='IN' UId='7'><Access Scope='LocalVariable' UId='8'><Symbol><Component Name='AutoMode'/></Symbol></Access></Parameter></Instruction></Access></StructuredText></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FB>");
        var result = OfflineOperations.Execute("static_cross_references_v16", ExtensionWire.Json(new { resources = new[] { Item("cpu", "CtrlFB.xml", scl) } }));
        Assert.Equal(0, result.GetProperty("limitationCount").GetInt32());
        var items = result.GetProperty("page").GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "CalcClamp" && r.GetProperty("access").GetString() == "call" && r.GetProperty("scope").GetString() == "block");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "SubFB" && r.GetProperty("access").GetString() == "call" && r.GetProperty("scope").GetString() == "block");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "SubInst" && r.GetProperty("access").GetString() == "call" && r.GetProperty("scope").GetString() == "instance");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "Speed" && r.GetProperty("access").GetString() == "readWrite");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "AutoMode" && r.GetProperty("access").GetString() == "read");
    }

    [Fact] public void MultiInstanceNestedSectionsAreFoldedWhileGlobalDbUdtFieldsRemain()
    {
        const string iface = "http://www.siemens.com/automation/Openness/SW/Interface/v4";
        string fb = Wrap($"<SW.Blocks.FB ID='0'><AttributeList><Name>BigFB</Name><ProgrammingLanguage>SCL</ProgrammingLanguage><Interface><Sections xmlns='{iface}'><Section Name='Static'><Member Name='Delay' Datatype='TON_TIME' Version='1.0'><Sections><Section Name='Input'><Member Name='IN' Datatype='Bool'/></Section><Section Name='Output'><Member Name='Q' Datatype='Bool'/></Section></Sections></Member><Member Name='Child' Datatype='&quot;ChildFB&quot;'><Sections><Section Name='Static'><Member Name='InternalSecret' Datatype='Int'/></Section></Sections></Member></Section></Sections></Interface></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>SCL</ProgrammingLanguage><NetworkSource><StructuredText xmlns='http://www.siemens.com/automation/Openness/SW/NetworkSource/StructuredText/v3'/></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FB>");
        string gdb = Wrap($"<SW.Blocks.GlobalDB ID='0'><AttributeList><Name>PlantDB</Name><ProgrammingLanguage>DB</ProgrammingLanguage><Interface><Sections xmlns='{iface}'><Section Name='Static'><Member Name='Motor' Datatype='&quot;UDT_Motor&quot;'><Sections><Section Name='None'><Member Name='Speed' Datatype='Real'/></Section></Sections></Member></Section></Sections></Interface></AttributeList></SW.Blocks.GlobalDB>");
        var result = OfflineOperations.Execute("static_cross_references_v16", ExtensionWire.Json(new { resources = new[] { Item("cpu", "BigFB.xml", fb), Item("cpu", "PlantDB.xml", gdb) } }));
        var items = result.GetProperty("page").GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "Delay" && r.GetProperty("access").GetString() == "declaration");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "ChildFB" && r.GetProperty("access").GetString() == "typeUse");
        Assert.DoesNotContain(items, r => r.GetProperty("symbol").GetString() == "Delay.IN" || r.GetProperty("symbol").GetString() == "Child.InternalSecret");
        Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "PlantDB.Motor.Speed" && r.GetProperty("access").GetString() == "declaration");
    }
}
