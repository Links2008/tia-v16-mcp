using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using Xunit;

namespace SiemensMCPServer.Tests
{
    /// <summary>
    /// Phase D 专项单元测试：
    /// 1. xref_session_v16 倒排索引查询等价性、分页窗口延迟装箱与 HMI 缓存复用；
    /// 2. production_safety_audit_v16 与 io_table_audit_v16 通过 sessionId 零重复解析直通千块级会话；
    /// 3. hardware_network_audit_v16 的 includePlans / maxPlanItems 限流保护；
    /// 4. 全部 12 项 S7-1200/1500 运行期扫描周期性能与防停机审计规则精准检出与开关控制。
    /// </summary>
    public sealed class LadV16PhaseDTests
    {
        private const string FlgNs = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
        private const string StNs = "http://www.siemens.com/automation/Openness/SW/NetworkSource/StructuredText/v3";
        private const string IfNs = "http://www.siemens.com/automation/Openness/SW/Interface/v4";

        private static JsonElement Exec(string op, object args)
            => FeatureOperations.Execute("plc", op, ExtensionWire.Json(args));

        // ==================== 1. 倒排索引 + HMI 缓存 + sessionId 贯通安全审计与 I/O 核验 ====================
        [Fact]
        public void SessionInvertedIndexPaginationAndSessionIdAuditWorkEndToEnd()
        {
            // 构建 1 个变量表 + 2 个跨批入库的 LAD 块（同写 MotorRun 触发多写冲突）
            var tagRes = Exec("build_tag_table_v16", new
            {
                tableName = "Tags_Line",
                tags = new[]
                {
                    new { name = "StartCmd", dataType = "Bool", address = "%I0.0" },
                    new { name = "MotorRun", dataType = "Bool", address = "%Q0.0" }
                }
            });
            string tagXml = tagRes.GetProperty("xml").GetString()!;

            string fc1Xml = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FC",
                name = "FC_WriterA",
                number = 10,
                networks = new object[]
                {
                    new
                    {
                        title = "NetA",
                        condition = new { op = "contact", symbol = "StartCmd" },
                        actions = new object[] { new { op = "coil", symbol = "MotorRun" } }
                    }
                }
            }).GetProperty("xml").GetString()!;

            string fc2Xml = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FC",
                name = "FC_WriterB",
                number = 11,
                networks = new object[]
                {
                    new
                    {
                        title = "NetB",
                        condition = new { op = "contact", symbol = "StartCmd" },
                        actions = new object[] { new { op = "coil", symbol = "MotorRun" } }
                    }
                }
            }).GetProperty("xml").GetString()!;

            string sid = Exec("xref_session_v16", new { action = "create" }).GetProperty("sessionId").GetString()!;
            try
            {
                // 分批入库
                Exec("xref_session_v16", new
                {
                    action = "ingest",
                    sessionId = sid,
                    resources = new[]
                    {
                        new { deviceId = "PLC_1", path = "Tags_Line.xml", xml = tagXml },
                        new { deviceId = "PLC_1", path = "FC_WriterA.xml", xml = fc1Xml }
                    }
                });
                Exec("xref_session_v16", new
                {
                    action = "ingest",
                    sessionId = sid,
                    resources = new[]
                    {
                        new { deviceId = "PLC_1", path = "FC_WriterB.xml", xml = fc2Xml }
                    }
                });

                // 倒排索引按 symbol + 分页窗口查询验证
                var page1 = Exec("xref_session_v16", new { action = "query", sessionId = sid, symbol = "MotorRun", offset = 0, maxItems = 1 });
                Assert.Equal(3, page1.GetProperty("page").GetProperty("total").GetInt32()); // 1 declaration + 2 writes
                Assert.True(page1.GetProperty("page").GetProperty("hasMore").GetBoolean());
                Assert.Equal(1, page1.GetProperty("page").GetProperty("count").GetInt32());

                var byBlock = Exec("xref_session_v16", new { action = "query", sessionId = sid, symbol = "MotorRun", block = "FC_WriterB" });
                Assert.Equal(1, byBlock.GetProperty("page").GetProperty("total").GetInt32());

                // 仅传 sessionId（不重复传 XML）直接跑 production_safety_audit_v16 跨批检出多写冲突
                var audit = Exec("production_safety_audit_v16", new { sessionId = sid, projectName = "BigPlant" });
                Assert.False(audit.GetProperty("passed").GetBoolean());
                Assert.Equal(3, audit.GetProperty("resourceCount").GetInt32());
                Assert.True(audit.GetProperty("checks").GetProperty("multiWriterConflicts").GetInt32() >= 1);

                // 仅传 sessionId 直接跑 io_table_audit_v16 三方点表核验
                string ioCsv = "符号,地址,数据类型\nStartCmd,%I0.0,Bool\nMotorRun,%Q0.0,Bool\n";
                var ioRes = Exec("io_table_audit_v16", new { ioCsv, sessionId = sid });
                Assert.True(ioRes.GetProperty("consistent").GetBoolean());
                Assert.Equal(0, ioRes.GetProperty("counts").GetProperty("missingInPlcDeclarations").GetInt32());
            }
            finally
            {
                Exec("xref_session_v16", new { action = "close", sessionId = sid });
            }
        }

        // ==================== 2. 硬件审计 includePlans / maxPlanItems 限流 ====================
        [Fact]
        public void HardwareAuditSupportsPlanOmissionAndTruncation()
        {
            var devices = new object[]
            {
                new
                {
                    deviceName = "PLC_1",
                    items = new object[]
                    {
                        new
                        {
                            name = "CPU_1515",
                            typeIdentifier = "OrderNumber:6ES7 515-2AM02-0AB0/V2.8",
                            depth = 1,
                            positionNumber = 1,
                            addresses = new object[]
                            {
                                new { ioType = "Input", startAddress = 0, length = 4 },
                                new { ioType = "Output", startAddress = 0, length = 4 }
                            },
                            interfaces = new object[]
                            {
                                new { name = "X1", kind = "Ethernet", subnet = "PN/IE_1", ipAddress = "192.168.0.10", subnetMask = "255.255.255.0", pnDeviceName = "plc-1" },
                                new { name = "X2", kind = "Ethernet", subnet = "PN/IE_2", ipAddress = "192.168.1.10", subnetMask = "255.255.255.0", pnDeviceName = "plc-1-x2" }
                            }
                        }
                    }
                }
            };

            var omitted = Exec("hardware_network_audit_v16", new { devices, includePlans = false });
            Assert.Equal(0, omitted.GetProperty("ipPlan").GetArrayLength());
            Assert.Equal(0, omitted.GetProperty("ioAddressMap").GetArrayLength());
            Assert.Equal(2, omitted.GetProperty("summary").GetProperty("ipPlanTotal").GetInt32());
            Assert.True(omitted.GetProperty("summary").GetProperty("ipPlanTruncated").GetBoolean());

            var capped = Exec("hardware_network_audit_v16", new { devices, includePlans = true, maxPlanItems = 1 });
            Assert.Equal(1, capped.GetProperty("ipPlan").GetArrayLength());
            Assert.Equal(1, capped.GetProperty("ioAddressMap").GetArrayLength());
            Assert.True(capped.GetProperty("summary").GetProperty("ioAddressMapTruncated").GetBoolean());
        }

        // ==================== 3. 12 项 S7-1200/1500 运行期性能与防停机审计规则 ====================
        [Fact]
        public void RuntimeAuditRulesDetectAllTwelveS71200And1500PerformanceAndStopRisks()
        {
            // (A) LAD FB：非优化访问(Standard) + 大参数 Input(Array/UDT) + Retain大数组 + MemoryReserve=0
            //           + Temp 先读 + 边沿位放 Temp + Real 精确相等 Eq
            string riskyLadFb =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><Document><Engineering version=\"V16\"/>" +
                "<SW.Blocks.FB ID=\"0\"><AttributeList><Name>FB_RiskyLad</Name><Number>20</Number>" +
                "<MemoryLayout>Standard</MemoryLayout><MemoryReserve>0</MemoryReserve><ProgrammingLanguage>LAD</ProgrammingLanguage>" +
                "<Interface><Sections xmlns=\"" + IfNs + "\">" +
                "<Section Name=\"Input\"><Member Name=\"BigBatch\" Datatype=\"Array[0..63] of Int\"/><Member Name=\"RealA\" Datatype=\"Real\"/><Member Name=\"RealB\" Datatype=\"Real\"/><Member Name=\"TrigIn\" Datatype=\"Bool\"/></Section>" +
                "<Section Name=\"Output\"><Member Name=\"OutFlag\" Datatype=\"Bool\"/></Section>" +
                "<Section Name=\"Static\"><Member Name=\"RetainBuf\" Datatype=\"Array[0..63] of Real\" Remanence=\"Retain\"/></Section>" +
                "<Section Name=\"Temp\"><Member Name=\"TempReadFirst\" Datatype=\"Bool\"/><Member Name=\"TempEdgeBit\" Datatype=\"Bool\"/></Section>" +
                "</Sections></Interface></AttributeList><ObjectList>" +
                "<SW.Blocks.CompileUnit ID=\"1\" CompositionName=\"CompileUnits\"><AttributeList><NetworkSource><FlgNet xmlns=\"" + FlgNs + "\"><Parts>" +
                "<Access Scope=\"LocalVariable\" UId=\"21\"><Symbol><Component Name=\"TempReadFirst\"/></Symbol></Access>" +
                "<Access Scope=\"LocalVariable\" UId=\"22\"><Symbol><Component Name=\"TrigIn\"/></Symbol></Access>" +
                "<Access Scope=\"LocalVariable\" UId=\"23\"><Symbol><Component Name=\"TempEdgeBit\"/></Symbol></Access>" +
                "<Access Scope=\"LocalVariable\" UId=\"24\"><Symbol><Component Name=\"RealA\"/></Symbol></Access>" +
                "<Access Scope=\"LocalVariable\" UId=\"25\"><Symbol><Component Name=\"RealB\"/></Symbol></Access>" +
                "<Access Scope=\"LocalVariable\" UId=\"26\"><Symbol><Component Name=\"OutFlag\"/></Symbol></Access>" +
                "<Part Name=\"Contact\" UId=\"30\"/>" +
                "<Part Name=\"PContact\" UId=\"31\"/>" +
                "<Part Name=\"Eq\" UId=\"32\"><TemplateValue Name=\"SrcType\" Type=\"Type\">Real</TemplateValue></Part>" +
                "<Part Name=\"Coil\" UId=\"33\"/>" +
                "</Parts><Wires>" +
                "<Wire UId=\"40\"><Powerrail/><NameCon UId=\"30\" Name=\"in\"/></Wire>" +
                "<Wire UId=\"41\"><IdentCon UId=\"21\"/><NameCon UId=\"30\" Name=\"operand\"/></Wire>" +
                "<Wire UId=\"42\"><NameCon UId=\"30\" Name=\"out\"/><NameCon UId=\"31\" Name=\"pre\"/></Wire>" +
                "<Wire UId=\"43\"><IdentCon UId=\"22\"/><NameCon UId=\"31\" Name=\"operand\"/></Wire>" +
                "<Wire UId=\"44\"><IdentCon UId=\"23\"/><NameCon UId=\"31\" Name=\"bit\"/></Wire>" +
                "<Wire UId=\"45\"><NameCon UId=\"31\" Name=\"out\"/><NameCon UId=\"32\" Name=\"pre\"/></Wire>" +
                "<Wire UId=\"46\"><IdentCon UId=\"24\"/><NameCon UId=\"32\" Name=\"in1\"/></Wire>" +
                "<Wire UId=\"47\"><IdentCon UId=\"25\"/><NameCon UId=\"32\" Name=\"in2\"/></Wire>" +
                "<Wire UId=\"48\"><NameCon UId=\"32\" Name=\"out\"/><NameCon UId=\"33\" Name=\"in\"/></Wire>" +
                "<Wire UId=\"49\"><IdentCon UId=\"26\"/><NameCon UId=\"33\" Name=\"operand\"/></Wire>" +
                "</Wires></FlgNet></NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList>" +
                "<ObjectList><MultilingualText ID=\"2\" CompositionName=\"Title\"><ObjectList><MultilingualTextItem ID=\"3\" CompositionName=\"Items\"><AttributeList><Culture>zh-CN</Culture><Text>N1</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList>" +
                "</SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FB></Document>";

            // (B) 主循环 OB1（XML）仅调用 FB_RiskyLad，但不包含 OB82/86/121/122；且顺带测试跨块直写背景 DB
            string mainObXml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><Document><Engineering version=\"V16\"/>" +
                "<SW.Blocks.OB ID=\"0\"><AttributeList><Name>Main</Name><Number>1</Number><SecondaryType>ProgramCycle</SecondaryType>" +
                "<MemoryLayout>Optimized</MemoryLayout><ProgrammingLanguage>SCL</ProgrammingLanguage><Interface><Sections xmlns=\"" + IfNs + "\"/></Interface></AttributeList><ObjectList>" +
                "<SW.Blocks.CompileUnit ID=\"1\" CompositionName=\"CompileUnits\"><AttributeList><NetworkSource><StructuredText xmlns=\"" + StNs + "\">" +
                "<Access Scope=\"GlobalVariable\" UId=\"21\"><Symbol><Component Name=\"IDB_Motor\"/><Component Name=\"InternalState\"/></Symbol></Access>" +
                "<Token Text=\":=\" UId=\"22\"/><Access Scope=\"LiteralConstant\" UId=\"23\"><Constant><ConstantValue>1</ConstantValue></Constant></Access><Token Text=\";\" UId=\"24\"/><NewLine Num=\"1\" UId=\"25\"/>" +
                "<Access Scope=\"Call\" UId=\"26\"><CallInfo Name=\"FB_RiskyLad\" BlockType=\"FB\"><Instance Scope=\"GlobalVariable\" UId=\"27\"><Component Name=\"IDB_Risky\"/></Instance></CallInfo></Access><Token Text=\";\" UId=\"28\"/>" +
                "</StructuredText></NetworkSource><ProgrammingLanguage>SCL</ProgrammingLanguage></AttributeList>" +
                "<ObjectList><MultilingualText ID=\"2\" CompositionName=\"Title\"><ObjectList><MultilingualTextItem ID=\"3\" CompositionName=\"Items\"><AttributeList><Culture>zh-CN</Culture><Text>Main</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList>" +
                "</SW.Blocks.CompileUnit></ObjectList></SW.Blocks.OB></Document>";

            // (C) 未被任何块调用的孤立死块 FC_DeadCode
            string deadFcXml = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FC",
                name = "FC_DeadCode",
                number = 99,
                networks = new object[]
                {
                    new { title = "Unused", actions = new object[] { new { op = "coil", symbol = "UnusedOut" } } }
                }
            }).GetProperty("xml").GetString()!;

            // (D) 背景 DB + 5 个独立单实例定时器 DB
            string idbMotorXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><Document><Engineering version=\"V16\"/><SW.Blocks.InstanceDB ID=\"0\"><AttributeList><Name>IDB_Motor</Name><InstanceOfName>FB_Motor</InstanceOfName><MemoryLayout>Optimized</MemoryLayout><Interface><Sections xmlns=\"" + IfNs + "\"/></Interface></AttributeList></SW.Blocks.InstanceDB></Document>";

            var resources = new List<object>
            {
                new { deviceId = "PLC_1", path = "FB_RiskyLad.xml", xml = riskyLadFb },
                new { deviceId = "PLC_1", path = "Main.xml", xml = mainObXml },
                new { deviceId = "PLC_1", path = "FC_DeadCode.xml", xml = deadFcXml },
                new { deviceId = "PLC_1", path = "IDB_Motor.xml", xml = idbMotorXml }
            };
            for (int t = 1; t <= 5; t++)
            {
                string tdb = "<?xml version=\"1.0\" encoding=\"utf-8\"?><Document><Engineering version=\"V16\"/><SW.Blocks.InstanceDB ID=\"0\"><AttributeList><Name>TimerDB_" + t + "</Name><InstanceOfName>TON_TIME</InstanceOfName><MemoryLayout>Optimized</MemoryLayout><Interface><Sections xmlns=\"" + IfNs + "\"/></Interface></AttributeList></SW.Blocks.InstanceDB></Document>";
                resources.Add(new { deviceId = "PLC_1", path = "TimerDB_" + t + ".xml", xml = tdb });
            }

            // (E) 纯文本 SCL（热路径 OB30 + 条件分支内调 TON + 多次读 TON.Q + 无界 WHILE + CASE 缺 ELSE + :P 外设 + CONCAT + 嵌套 FOR + Real =）
            string badSclOb30 = string.Join("\n", new[]
            {
                "ORGANIZATION_BLOCK \"OB30\"",
                "{ S7_Optimized_Access := 'FALSE' }",
                "VAR_TEMP",
                "   i : Int;",
                "   j : Int;",
                "   s : String;",
                "   rVal : Real;",
                "   cond : Bool;",
                "END_VAR",
                "VAR",
                "   myTon : TON_TIME;",
                "END_VAR",
                "BEGIN",
                "   IF #cond THEN",
                "      #myTon(IN := TRUE, PT := T#1s);",
                "   END_IF;",
                "   IF #myTon.Q THEN #i := 1; END_IF;",
                "   IF #myTon.Q THEN #i := 2; END_IF;",
                "   CASE #i OF",
                "      1: #j := 10;",
                "   END_CASE;",
                "   WHILE #cond DO",
                "      #j := #j + 1;",
                "   END_WHILE;",
                "   FOR #i := 1 TO 10 DO",
                "      FOR #j := 1 TO 10 DO",
                "         #s := CONCAT(IN1 := 'A', IN2 := 'B');",
                "      END_FOR;",
                "   END_FOR;",
                "   IF #rVal = 1.5 THEN",
                "      %QW64:P := 100;",
                "   END_IF;",
                "END_ORGANIZATION_BLOCK"
            });
            resources.Add(new { deviceId = "PLC_1", path = "OB30.scl", xml = badSclOb30 });

            var audit = Exec("production_safety_audit_v16", new { resources = resources.ToArray(), includeRuntimeRules = true });
            Assert.False(audit.GetProperty("passed").GetBoolean());

            var rt = audit.GetProperty("checks").GetProperty("runtime");
            Assert.True(rt.GetProperty("tempReadBeforeWrite").GetInt32() >= 1, "tempReadBeforeWrite");
            Assert.True(rt.GetProperty("edgeBitInTemp").GetInt32() >= 1, "edgeBitInTemp");
            Assert.True(rt.GetProperty("conditionalTimerOrEdge").GetInt32() >= 1, "conditionalTimerOrEdge");
            Assert.True(rt.GetProperty("timerQMultipleReads").GetInt32() >= 1, "timerQMultipleReads");
            Assert.True(rt.GetProperty("unboundedLoops").GetInt32() >= 1, "unboundedLoops");
            Assert.True(rt.GetProperty("caseMissingElse").GetInt32() >= 1, "caseMissingElse");
            Assert.True(rt.GetProperty("missingErrorHandlingObs").GetInt32() >= 4, "missingErrorHandlingObs");
            Assert.True(rt.GetProperty("nonOptimizedBlocks").GetInt32() >= 2, "nonOptimizedBlocks");
            Assert.True(rt.GetProperty("largeValueParams").GetInt32() >= 1, "largeValueParams");
            Assert.True(rt.GetProperty("hotPathExpensiveOps").GetInt32() >= 3, "hotPathExpensiveOps");
            Assert.True(rt.GetProperty("retainOrReserveRisks").GetInt32() >= 2, "retainOrReserveRisks");
            Assert.True(rt.GetProperty("crossBlockIdbWrites").GetInt32() >= 1, "crossBlockIdbWrites");
            Assert.True(rt.GetProperty("realExactEqualities").GetInt32() >= 2, "realExactEqualities");
            Assert.True(rt.GetProperty("excessiveSingleTimerDbs").GetInt32() >= 1, "excessiveSingleTimerDbs");
            Assert.True(rt.GetProperty("unreachableBlocks").GetInt32() >= 1, "unreachableBlocks");

            // 验证关闭 includeRuntimeRules=false 后全部运行期项归零
            var disabled = Exec("production_safety_audit_v16", new { resources = resources.ToArray(), includeRuntimeRules = false });
            Assert.Equal(0, disabled.GetProperty("checks").GetProperty("runtimeFindingsTotal").GetInt32());
        }
    }
}
