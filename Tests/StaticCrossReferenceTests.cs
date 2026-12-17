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

    private static System.Text.Json.JsonElement Session(object payload) =>
        OfflineOperations.Execute("xref_session_v16", ExtensionWire.Json(payload));

    [Fact] public void ShardedSessionSupportsIncrementalIngestOrderIndependentHmiJoinAndDeduplication()
    {
        var created = Session(new
        {
            action = "create",
            mappings = new[] { new { hmiId = "panel", connection = "Line", plcId = "cpu" } },
            skippedProtected = new[] { "Locked_FB" }
        });
        string sid = created.GetProperty("sessionId").GetString()!;

        try
        {
            // 第 1 批刻意先投入 HMI 资源（此时 PLC TagTable 尚未投入）
            var b1 = Session(new
            {
                action = "ingest",
                sessionId = sid,
                resources = new[]
                {
                    Item("panel", "tags.xml", HmiReferenceFixture.Table("%M10.0", "Bool", "Line", "State").Replace("V15.1", "V16")),
                    Item("panel", "screen.xml", HmiReferenceFixture.Screen("State").Replace("<Document>", "<Document><Engineering version='V16'/>"))
                }
            });
            Assert.Equal(2, b1.GetProperty("added").GetInt32());
            Assert.Equal(2, b1.GetProperty("totalHmiResources").GetInt32());

            // 第 2 批投入 PLC TagTable 与 LAD 块，触发延迟 HMI 联结
            var b2 = Session(new
            {
                action = "ingest",
                sessionId = sid,
                resources = new[] { Item("cpu", "tags.xml", Table), Item("cpu", "lad.xml", LadV16Tests.Sample()) }
            });
            Assert.Equal(2, b2.GetProperty("added").GetInt32());
            long revAfterAdd = b2.GetProperty("revision").GetInt64();

            // 重复投递相同内容应 0 解析幂等跳过（unchanged）
            var b3 = Session(new { action = "ingest", sessionId = sid, resources = new[] { Item("cpu", "tags.xml", Table) } });
            Assert.Equal(1, b3.GetProperty("unchanged").GetInt32());
            Assert.Equal(revAfterAdd, b3.GetProperty("revision").GetInt64());

            // 跨批联合查询应精准找到 PLC 声明与 HMI 绑定
            var q = Session(new { action = "query", sessionId = sid, symbol = "Active" });
            var rows = q.GetProperty("page").GetProperty("items").EnumerateArray().ToArray();
            Assert.Contains(rows, r => r.GetProperty("access").GetString() == "declaration" && r.GetProperty("plcId").GetString() == "cpu");
            Assert.Contains(rows, r => r.GetProperty("access").GetString() == "binding" && r.GetProperty("control").GetString() == "Start" && r.GetProperty("plcId").GetString() == "cpu");

            // 按 access 与 language 过滤
            var qBind = Session(new { action = "query", sessionId = sid, symbol = "Active", access = "binding", language = "HMI" });
            Assert.Single(qBind.GetProperty("page").GetProperty("items").EnumerateArray());

            // 增量移除 PLC 标签表后，Active 的声明应立即消失
            var rem = Session(new { action = "remove", sessionId = sid, deviceId = "cpu", path = "tags.xml" });
            Assert.True(rem.GetProperty("removed").GetBoolean());
            var qAfterRem = Session(new { action = "query", sessionId = sid, symbol = "Active", access = "declaration" });
            Assert.Empty(qAfterRem.GetProperty("page").GetProperty("items").EnumerateArray());
        }
        finally
        {
            var closed = Session(new { action = "close", sessionId = sid });
            Assert.True(closed.GetProperty("closed").GetBoolean());
        }

        // 关闭后再查询必须报错
        Assert.Throws<InvalidOperationException>(() => Session(new { action = "query", sessionId = sid }));
    }

    [Fact] public void ShardedSessionIngestChunkReassemblesLargeXmlAndVerifiesSha256()
    {
        string sid = Session(new { action = "create" }).GetProperty("sessionId").GetString()!;
        try
        {
            string xml = LadV16Tests.Sample();
            string sha = SiemensMCPServer.TextListDocument.Hash(xml);
            int p1 = xml.Length / 3;
            int p2 = (xml.Length * 2) / 3;
            string[] chunks = { xml.Substring(0, p1), xml.Substring(p1, p2 - p1), xml.Substring(p2) };

            // 刻意乱序投递分片：2 -> 0 -> 1
            var r2 = Session(new { action = "ingest_chunk", sessionId = sid, deviceId = "cpu", path = "BigLad.xml", chunkIndex = 2, totalChunks = 3, data = chunks[2], expectedSha256 = sha });
            Assert.False(r2.GetProperty("completed").GetBoolean());
            Assert.Equal(1, r2.GetProperty("receivedChunks").GetInt32());

            // 重复片号拒绝
            Assert.Throws<ArgumentException>(() => Session(new { action = "ingest_chunk", sessionId = sid, deviceId = "cpu", path = "BigLad.xml", chunkIndex = 2, totalChunks = 3, data = chunks[2] }));

            var r0 = Session(new { action = "ingest_chunk", sessionId = sid, deviceId = "cpu", path = "BigLad.xml", chunkIndex = 0, totalChunks = 3, data = chunks[0] });
            Assert.False(r0.GetProperty("completed").GetBoolean());

            var r1 = Session(new { action = "ingest_chunk", sessionId = sid, deviceId = "cpu", path = "BigLad.xml", chunkIndex = 1, totalChunks = 3, data = chunks[1] });
            Assert.True(r1.GetProperty("completed").GetBoolean());
            Assert.Equal("added", r1.GetProperty("status").GetString());
            Assert.Equal(sha, r1.GetProperty("sha256").GetString());

            var q = Session(new { action = "query", sessionId = sid, symbol = "Motor", access = "write" });
            Assert.Single(q.GetProperty("page").GetProperty("items").EnumerateArray());

            // SHA-256 不匹配必须拦截
            Assert.Throws<InvalidOperationException>(() => Session(new
            {
                action = "ingest_chunk", sessionId = sid, deviceId = "cpu", path = "BadSha.xml",
                chunkIndex = 0, totalChunks = 1, data = xml, expectedSha256 = new string('0', 64)
            }));
        }
        finally { Session(new { action = "close", sessionId = sid }); }
    }

    [Fact] public void ShardedSessionImpactTracesBfsCallersCalleesHmiBindingsAndObReach()
    {
        const string flg = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
        const string st = "http://www.siemens.com/automation/Openness/SW/NetworkSource/StructuredText/v3";

        // OB1 -> FB_Area -> FC_Valve（写入 Active）+ FC_Helper
        string ob1 = Wrap($"<SW.Blocks.OB ID='0'><AttributeList><Name>OB1</Name><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>LAD</ProgrammingLanguage><NetworkSource><FlgNet xmlns='{flg}'><Parts><Call UId='10'><CallInfo Name='FB_Area' BlockType='FB'/></Call></Parts><Wires/></FlgNet></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.OB>");
        string fbArea = Wrap($"<SW.Blocks.FB ID='0'><AttributeList><Name>FB_Area</Name><ProgrammingLanguage>SCL</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>SCL</ProgrammingLanguage><NetworkSource><StructuredText xmlns='{st}'><Access Scope='Call' UId='1'><CallInfo Name='FC_Valve' BlockType='FC'/></Access><Access Scope='Call' UId='2'><CallInfo Name='FC_Helper' BlockType='FC'/></Access></StructuredText></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FB>");
        string fcValve = Wrap($"<SW.Blocks.FC ID='0'><AttributeList><Name>FC_Valve</Name><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>LAD</ProgrammingLanguage><NetworkSource><FlgNet xmlns='{flg}'><Parts><Access Scope='GlobalVariable' UId='1'><Symbol><Component Name='Active'/></Symbol></Access><Part Name='Coil' UId='2'/></Parts><Wires><Wire UId='3'><IdentCon UId='1'/><NameCon UId='2' Name='operand'/></Wire></Wires></FlgNet></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FC>");

        string sid = Session(new
        {
            action = "create",
            mappings = new[] { new { hmiId = "panel", connection = "Line", plcId = "cpu" } }
        }).GetProperty("sessionId").GetString()!;

        try
        {
            Session(new
            {
                action = "ingest",
                sessionId = sid,
                resources = new[]
                {
                    Item("cpu", "tags.xml", Table),
                    Item("cpu", "OB1.xml", ob1),
                    Item("cpu", "FB_Area.xml", fbArea),
                    Item("cpu", "FC_Valve.xml", fcValve),
                    Item("panel", "hmi_tags.xml", HmiReferenceFixture.Table("%M10.0", "Bool", "Line", "State").Replace("V15.1", "V16")),
                    Item("panel", "hmi_screen.xml", HmiReferenceFixture.Screen("State").Replace("<Document>", "<Document><Engineering version='V16'/>"))
                }
            });

            var impact = Session(new { action = "impact", sessionId = sid, symbol = "Active", maxDepth = 4 });
            Assert.True(impact.GetProperty("reachesOb").GetBoolean());
            Assert.Contains(impact.GetProperty("writers").EnumerateArray(), w => w.GetProperty("block").GetString() == "FC_Valve");
            Assert.Contains(impact.GetProperty("hmiBindings").EnumerateArray(), b => b.GetProperty("control").GetString() == "Start");
            var callers = impact.GetProperty("callers").EnumerateArray().ToArray();
            Assert.Contains(callers, c => c.GetProperty("depth").GetInt32() == 1 && c.GetProperty("caller").GetString() == "FB_Area" && c.GetProperty("callee").GetString() == "FC_Valve");
            Assert.Contains(callers, c => c.GetProperty("depth").GetInt32() == 2 && c.GetProperty("caller").GetString() == "OB1" && c.GetProperty("callee").GetString() == "FB_Area");

            var blockImpact = Session(new { action = "impact", sessionId = sid, symbol = "FB_Area", maxDepth = 2 });
            Assert.Contains(blockImpact.GetProperty("callees").EnumerateArray(), c => c.GetProperty("callee").GetString() == "FC_Helper");
            Assert.Contains(blockImpact.GetProperty("callers").EnumerateArray(), c => c.GetProperty("caller").GetString() == "OB1");
        }
        finally { Session(new { action = "close", sessionId = sid }); }
    }

    [Fact] public void ShardedSessionSummaryReportsMultiWritersAndUnresolvedCalls()
    {
        const string flg = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
        string fcAuto = Wrap($"<SW.Blocks.FC ID='0'><AttributeList><Name>FC_Auto</Name><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList><SW.Blocks.CompileUnit ID='1'><AttributeList><ProgrammingLanguage>LAD</ProgrammingLanguage><NetworkSource><FlgNet xmlns='{flg}'><Parts><Access Scope='GlobalVariable' UId='1'><Symbol><Component Name='MotorCmd'/></Symbol></Access><Part Name='Coil' UId='2'/><Call UId='3'><CallInfo Name='ExternalSysFC' BlockType='FC'/></Call></Parts><Wires><Wire UId='4'><IdentCon UId='1'/><NameCon UId='2' Name='operand'/></Wire></Wires></FlgNet></NetworkSource></AttributeList></SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FC>");
        string fcManual = fcAuto.Replace("FC_Auto", "FC_Manual");

        string sid = Session(new { action = "create" }).GetProperty("sessionId").GetString()!;
        try
        {
            Session(new { action = "ingest", sessionId = sid, resources = new[] { Item("cpu", "FC_Auto.xml", fcAuto), Item("cpu", "FC_Manual.xml", fcManual) } });
            var summary = Session(new { action = "summary", sessionId = sid, topN = 10 });
            Assert.Equal(2, summary.GetProperty("resourceCount").GetInt32());
            Assert.Contains(summary.GetProperty("multiWriters").EnumerateArray(), m => m.GetProperty("symbol").GetString() == "MotorCmd" && m.GetProperty("distinctWriteSites").GetInt32() == 2);
            Assert.Contains(summary.GetProperty("unresolvedCalls").EnumerateArray().Select(e => e.GetString()), n => n == "ExternalSysFC");
        }
        finally { Session(new { action = "close", sessionId = sid }); }
    }
}
