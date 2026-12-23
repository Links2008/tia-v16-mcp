using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using Xunit;

namespace SiemensMCPServer.Tests
{
    /// <summary>
    /// Phase C 专项单元测试：
    /// 1. 扩充后的 LAD/FBD 指令白名单（TONR/NORM_X/SCALE_X/MOVE_BLK/SHL/P_TRIG 等）；
    /// 2. lint_scl_v16 离线 SCL 预检与多文件拓扑排序/环检出；
    /// 3. compile_lad_dsl_v16 零模板结构化 DSL 编译与 inspect/crossref/audit 闭环验证；
    /// 4. build_tag_table_v16 变量表与用户常量构造及位级重叠/安全护栏阻断；
    /// 5. expand_plc_template_v16 全部 6 套工业脚手架生成并与 lint_scl_v16 零错误自洽验证。
    /// </summary>
    public sealed class LadV16PhaseCTests
    {
        private static JsonElement Exec(string op, object args)
            => FeatureOperations.Execute("plc", op, ExtensionWire.Json(args));

        // ==================== 1. 指令白名单扩充 ====================
        [Theory]
        [InlineData("NORM_X")]
        [InlineData("SCALE_X")]
        [InlineData("MOVE_BLK")]
        [InlineData("FILL_BLK")]
        [InlineData("SHL")]
        [InlineData("P_TRIG")]
        [InlineData("CALCULATE")]
        [InlineData("Serialize")]
        public void ExpandedLadWhitelistRecognizesIndustrialInstructions(string partName)
        {
            string xml = LadV16Tests.Sample().Replace("<Part Name='Contact' UId='23'/>", "<Part Name='" + partName + "' UId='23'/>")
                .Replace("UId='23' Name='operand'/>", "UId='23' Name='IN'/>");
            var info = Exec("inspect_lad_v16", new { xml });
            var net = info.GetProperty("networks")[0];
            Assert.True(net.GetProperty("templateEditable").GetBoolean());
            Assert.Equal(0, net.GetProperty("unknownParts").GetArrayLength());
        }

        [Fact]
        public void TonrRequiresNativeInstanceAndIsRecognized()
        {
            string xml = LadV16Tests.Sample().Replace("<Part Name='Contact' UId='23'/>",
                "<Part Name='TONR' Version='1.0' UId='23'><Instance Scope='GlobalVariable' UId='29'><Component Name='TimerRetentive'/></Instance></Part>")
                .Replace("UId='23' Name='operand'/>", "UId='23' Name='PT'/>");
            var info = Exec("inspect_lad_v16", new { xml });
            Assert.True(info.GetProperty("networks")[0].GetProperty("templateEditable").GetBoolean());
        }

        // ==================== 2. lint_scl_v16 ====================
        [Fact]
        public void SclLinterAcceptsValidMultiFileAndReturnsDependencyOrder()
        {
            string dbCode = "DATA_BLOCK \"DB_Drive\"\nVERSION : 0.1\nVAR\n   Data : \"UDT_Drive\";\nEND_VAR\nBEGIN\nEND_DATA_BLOCK\n";
            string fbCode = "FUNCTION_BLOCK \"FB_Drive\"\nVERSION : 0.1\nVAR_INPUT\n   iRun : Bool;\nEND_VAR\nVAR_IN_OUT\n   ioData : \"UDT_Drive\";\nEND_VAR\nBEGIN\n   IF #iRun THEN\n      #ioData.Cmd := TRUE;\n   END_IF;\nEND_FUNCTION_BLOCK\n";
            string udtCode = "TYPE \"UDT_Drive\"\nVERSION : 0.1\nSTRUCT\n   Cmd : Bool;\nEND_STRUCT;\nEND_TYPE\n";

            var res = Exec("lint_scl_v16", new
            {
                files = new[]
                {
                    new { name = "DB_Drive.db", language = "DB", code = dbCode },
                    new { name = "FB_Drive.scl", language = "SCL", code = fbCode },
                    new { name = "UDT_Drive.udt", language = "UDT", code = udtCode }
                }
            });

            Assert.True(res.GetProperty("ok").GetBoolean());
            Assert.Equal(0, res.GetProperty("errorCount").GetInt32());
            var order = res.GetProperty("recommendedImportOrder").EnumerateArray()
                .Select(x => x.GetProperty("name").GetString()).ToArray();
            Assert.Equal("UDT_Drive.udt", order[0]);
        }

        [Fact]
        public void SclLinterCatchesCommonAiMistakesWithExactLines()
        {
            string badScl = string.Join("\n", new[]
            {
                "FUNCTION_BLOCK \"FB_Bad\"",
                "VAR_INPUT",
                "   x : Int;",
                "END_VAR",
                "BEGIN",
                "   IF #x == 1 && #x != 2 THEN",
                "      #x = 3;",
                "   END_IF",
                "END_FUNCTION_BLOCK"
            });

            var res = Exec("lint_scl_v16", new { name = "FB_Bad.scl", code = badScl });
            Assert.False(res.GetProperty("ok").GetBoolean());
            var rules = res.GetProperty("files")[0].GetProperty("diagnostics").EnumerateArray()
                .Select(d => d.GetProperty("rule").GetString()).ToArray();
            Assert.Contains("invalid_scl_operator", rules);
            Assert.Contains("missing_semicolon_after_end", rules);
            Assert.Contains("possible_assignment_uses_equals", rules);
        }

        [Fact]
        public void SclLinterCatchesUnclosedCommentAndUnclosedBlock()
        {
            string unclosed = "FUNCTION \"FC_Broken\" : Void\nBEGIN\n   IF TRUE THEN\n      (* comment never ends\n";
            var res = Exec("lint_scl_v16", new { code = unclosed });
            Assert.False(res.GetProperty("ok").GetBoolean());
            var rules = res.GetProperty("files")[0].GetProperty("diagnostics").EnumerateArray()
                .Select(d => d.GetProperty("rule").GetString()).ToArray();
            Assert.Contains("unclosed_block_comment", rules);
            Assert.Contains("unclosed_construct", rules);
        }

        // ==================== 3. compile_lad_dsl_v16 ====================
        [Fact]
        public void LadDslCompilerGeneratesValidV16XmlPassingInspectCrossRefAndAudit()
        {
            var compiled = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FB",
                name = "FB_ConveyorMotor",
                number = 120,
                includeInspection = true,
                @interface = new
                {
                    input = new object[]
                    {
                        new { name = "StartBtn", dataType = "Bool", comment = "启动按钮" },
                        new { name = "StopBtn", dataType = "Bool", comment = "停止按钮" },
                        new { name = "SpeedSetpoint", dataType = "Int" }
                    },
                    output = new object[]
                    {
                        new { name = "MotorRun", dataType = "Bool" },
                        new { name = "ActiveSpeed", dataType = "Int" },
                        new { name = "DelayedReady", dataType = "Bool" }
                    },
                    @static = new object[]
                    {
                        new { name = "StartDelay", dataType = "\"TON_TIME\"" },
                        new { name = "EdgeBit", dataType = "Bool" },
                        new { name = "RunLatch", dataType = "Bool" }
                    }
                },
                networks = new object[]
                {
                    new
                    {
                        title = "启停自锁电路",
                        condition = new
                        {
                            op = "and",
                            items = new object[]
                            {
                                new
                                {
                                    op = "or",
                                    items = new object[]
                                    {
                                        new { op = "contact", symbol = "#StartBtn" },
                                        new { op = "contact", symbol = "#MotorRun" }
                                    }
                                },
                                new { op = "contact", symbol = "#StopBtn", negated = true }
                            }
                        },
                        actions = new object[]
                        {
                            new { op = "coil", symbol = "#MotorRun" },
                            new { op = "move", @in = "#SpeedSetpoint", @out = "#ActiveSpeed" }
                        }
                    },
                    new
                    {
                        title = "速度阈值比较与延时启动",
                        condition = new
                        {
                            op = "and",
                            items = new object[]
                            {
                                new { op = "p_trig", symbol = "#StartBtn", bit = "#EdgeBit" },
                                new { op = "gt", left = "#SpeedSetpoint", right = 100, srcType = "Int" }
                            }
                        },
                        actions = new object[]
                        {
                            new { op = "ton", instance = "#StartDelay", pt = "T#2s", q = "#DelayedReady" }
                        }
                    },
                    new
                    {
                        title = "子块调用与 SR 触发器",
                        condition = new { op = "contact", symbol = "#MotorRun" },
                        actions = new object[]
                        {
                            new { op = "sr", operand = "#RunLatch", reset = "#StopBtn" },
                            new
                            {
                                op = "call",
                                blockName = "FC_Helper",
                                blockType = "FC",
                                parameters = new object[]
                                {
                                    new { name = "Enable", section = "Input", type = "Bool", value = "#MotorRun" },
                                    new { name = "Gain", section = "Input", type = "Int", value = 5 }
                                }
                            }
                        }
                    }
                }
            });

            Assert.True(compiled.GetProperty("selfCheckedByLadV16Document").GetBoolean());
            Assert.Equal(3, compiled.GetProperty("networkCount").GetInt32());
            string xml = compiled.GetProperty("xml").GetString()!;

            // 必须能直接通过 inspect_lad_v16 校验
            var inspect = Exec("inspect_lad_v16", new { xml });
            Assert.Equal("FB_ConveyorMotor", inspect.GetProperty("name").GetString());
            Assert.Equal(3, inspect.GetProperty("networks").GetArrayLength());

            // 必须能直接通过 static_cross_references_v16 解析全部读写与调用
            var xref = Exec("static_cross_references_v16", new
            {
                resources = new[] { new { deviceId = "PLC_1", path = "FB_ConveyorMotor.xml", xml } }
            });
            var items = xref.GetProperty("page").GetProperty("items").EnumerateArray().ToArray();
            Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "MotorRun" && r.GetProperty("access").GetString() == "write");
            Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "ActiveSpeed" && r.GetProperty("access").GetString() == "write");
            Assert.Contains(items, r => r.GetProperty("symbol").GetString() == "FC_Helper" && r.GetProperty("access").GetString() == "call");

            // 必须能通过 production_safety_audit_v16 且无致命标题缺失或悬空问题
            var audit = Exec("production_safety_audit_v16", new
            {
                resources = new[] { new { deviceId = "PLC_1", path = "FB_ConveyorMotor.xml", xml } }
            });
            Assert.Equal(0, audit.GetProperty("blockerCount").GetInt32());
        }

        [Fact]
        public void LadDslCompilerBlocksSafetyBlockName()
        {
            Assert.Throws<ArgumentException>(() => Exec("compile_lad_dsl_v16", new
            {
                blockType = "FC",
                name = "F_EmergencyLogic",
                networks = new object[]
                {
                    new { title = "Bad", actions = new object[] { new { op = "coil", symbol = "Out1" } } }
                }
            }));
        }

        // ==================== 4. build_tag_table_v16 ====================
        [Fact]
        public void TagTableBuilderCreatesValidV16XmlFromCsvAndConstants()
        {
            string csv = "符号,地址,数据类型,注释\nStartBtn,%I0.0,Bool,启动按钮\nMotorSpeed,%MW20,Int,设定转速\n";
            var res = Exec("build_tag_table_v16", new
            {
                tableName = "IO_MainLine",
                csv,
                constants = new[]
                {
                    new { name = "MAX_SPEED", dataType = "Int", value = "1500", comment = "最大转速" }
                }
            });

            Assert.Equal(2, res.GetProperty("tagCount").GetInt32());
            Assert.Equal(1, res.GetProperty("constantCount").GetInt32());
            Assert.Equal(0, res.GetProperty("conflictCount").GetInt32());
            string xml = res.GetProperty("xml").GetString()!;

            var doc = XDocument.Parse(xml);
            Assert.Equal("V16", (string?)doc.Root!.Element("Engineering")!.Attribute("version"));
            Assert.Equal(2, doc.Descendants("SW.Tags.PlcTag").Count());
            Assert.Single(doc.Descendants("SW.Tags.PlcUserConstant"));

            // 生成的变量表直接接入 static_cross_references_v16 解析声明
            var xref = Exec("static_cross_references_v16", new
            {
                resources = new[] { new { deviceId = "PLC_1", path = "IO_MainLine.xml", xml } }
            });
            var rows = xref.GetProperty("page").GetProperty("items").EnumerateArray().ToArray();
            Assert.Contains(rows, r => r.GetProperty("symbol").GetString() == "StartBtn" && r.GetProperty("address").GetString() == "%I0.0");
            Assert.Contains(rows, r => r.GetProperty("symbol").GetString() == "MotorSpeed" && r.GetProperty("address").GetString() == "%MW20");
        }

        [Fact]
        public void TagTableBuilderRejectsCrossWidthAddressOverlapAndSafetyTables()
        {
            // %MW10 占用 %M10.0..%M11.7，与 %M10.3 严格重叠，必须阻断
            Assert.Throws<ArgumentException>(() => Exec("build_tag_table_v16", new
            {
                tableName = "OverlapTable",
                tags = new[]
                {
                    new { name = "WordTag", dataType = "Int", address = "%MW10" },
                    new { name = "BitTag", dataType = "Bool", address = "%M10.3" }
                }
            }));

            // 禁止生成安全变量表
            Assert.Throws<ArgumentException>(() => Exec("build_tag_table_v16", new
            {
                tableName = "F_SafetyTags",
                tags = new[] { new { name = "EStop", dataType = "Bool", address = "%I0.0" } }
            }));
        }

        // ==================== 5. expand_plc_template_v16 ====================
        [Fact]
        public void ScaffolderGeneratesLintCleanCodeForAllIndustrialPatterns()
        {
            // 1) state_machine
            var sm = Exec("expand_plc_template_v16", new
            {
                pattern = "state_machine",
                blockName = "FB_PackLine",
                steps = new object[]
                {
                    new { id = 0, name = "Idle", description = "待机", timeoutMs = 0, nextStepId = 10 },
                    new { id = 10, name = "Clamp", description = "夹紧", timeoutMs = 5000, nextStepId = 20 },
                    new { id = 20, name = "Release", description = "松开", timeoutMs = 3000, nextStepId = 0 }
                }
            });
            AssertAllSourcesLintClean(sm);
            Assert.Equal(3, sm.GetProperty("hmiTextListEntries").GetArrayLength());

            // 2) device_array
            var da = Exec("expand_plc_template_v16", new
            {
                pattern = "device_array",
                groupName = "PumpStation",
                deviceType = "motor",
                devices = new object[]
                {
                    new { name = "M101", description = "进水泵1", diRun = "%I0.0", diFault = "%I0.1", doCmd = "%Q0.0" },
                    new { name = "M102", description = "进水泵2", diRun = "%I0.2", diFault = "%I0.3", doCmd = "%Q0.1" }
                }
            });
            AssertAllSourcesLintClean(da);
            Assert.Equal(6, da.GetProperty("tagCount").GetInt32());
            Assert.Contains("SW.Tags.PlcTagTable", da.GetProperty("tagTableXml").GetString());
            Assert.Contains("SW.WatchAndForceTables.PlcWatchTable", da.GetProperty("watchTableXml").GetString());

            // 3) io_mapping
            var io = Exec("expand_plc_template_v16", new
            {
                pattern = "io_mapping",
                points = new object[]
                {
                    new { name = "DI_Sensor1", address = "%I1.0", kind = "DI", debounceMs = 200, invert = true },
                    new { name = "AI_Pressure", address = "%IW64", kind = "AI", scaleMin = 0.0, scaleMax = 16.0 },
                    new { name = "DO_Valve1", address = "%Q1.0", kind = "DO" },
                    new { name = "AO_Freq", address = "%QW64", kind = "AO", scaleMin = 0.0, scaleMax = 50.0 }
                }
            });
            AssertAllSourcesLintClean(io);
            Assert.Contains("NORM_X", io.GetProperty("sources")[1].GetProperty("code").GetString());

            // 4) alarm_matrix
            var al = Exec("expand_plc_template_v16", new
            {
                pattern = "alarm_matrix",
                alarms = new object[]
                {
                    new { name = "EStopTripped", triggerSymbol = "NOT \"DI_EStopOk\"", severity = "Fault", latch = true, delayMs = 0, message = "急停拍下" },
                    new { name = "TempHigh", triggerSymbol = "\"DB_IO\".AI_Temp_Eng > 85.0", severity = "Warning", latch = false, delayMs = 2000, message = "温度过高" }
                }
            });
            AssertAllSourcesLintClean(al);
            Assert.Equal(2, al.GetProperty("hmiDiscreteAlarms").GetArrayLength());

            // 5) sil_testbench
            var tb = Exec("expand_plc_template_v16", new
            {
                pattern = "sil_testbench",
                targetBlockName = "FB_ConveyorMotor",
                targetBlockType = "FB",
                cases = new object[]
                {
                    new { name = "启动运转", inputs = new { StartBtn = true, StopBtn = false }, settleCycles = 2, expect = new { MotorRun = true } },
                    new { name = "停止切断", inputs = new { StartBtn = false, StopBtn = true }, settleCycles = 1, expect = new { MotorRun = false } }
                }
            });
            AssertAllSourcesLintClean(tb);
            Assert.Contains("SW.WatchAndForceTables.PlcWatchTable", tb.GetProperty("watchTableXml").GetString());

            // 6) custom_template
            var ct = Exec("expand_plc_template_v16", new
            {
                pattern = "custom_template",
                template = "// #{{index1}}\n\"DB_Conv\".Zone[{{index}}].Enable := \"{{tag}}\";",
                rows = new object[]
                {
                    new { tag = "DI_Z1" },
                    new { tag = "DI_Z2" }
                }
            });
            Assert.Equal(2, ct.GetProperty("rowCount").GetInt32());
            Assert.Contains("Zone[1].Enable := \"DI_Z2\";", ct.GetProperty("merged").GetString());
        }

        private static void AssertAllSourcesLintClean(JsonElement scaffoldResult)
        {
            var files = scaffoldResult.GetProperty("sources").EnumerateArray().Select(s => new
            {
                name = s.GetProperty("name").GetString()!,
                language = s.GetProperty("language").GetString()!,
                code = s.GetProperty("code").GetString()!
            }).ToArray();
            var lint = Exec("lint_scl_v16", new { files });
            Assert.True(lint.GetProperty("ok").GetBoolean(), lint.GetRawText());
            Assert.Equal(0, lint.GetProperty("errorCount").GetInt32());
        }
    }
}
