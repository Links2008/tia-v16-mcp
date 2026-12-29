using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Extensions;
using Xunit;

namespace SiemensMCPServer.Tests
{
    /// <summary>
    /// Phase E1 专项单元测试：
    /// 1. 4 项实锤缺陷修复验证（FBD 原生 A/O/X/Not 逻辑门编译 + 工业盒、嵌套 IF 内 CASE...ELSE 零误报）；
    /// 2. decompile_lad_to_scl_v16 转换 LAD/FBD 为紧凑 SCL（含压缩率与 lint 验证）；
    /// 3. build_hmi_from_plc_v16 从 PLC 声明自动生成 V16 Hmi.Tag.TagTable XML 并通过 HmiReferenceAnalyzer 校验；
    /// 4. generate_plc_docs_v16 生成含 Mermaid 调用图、I/O 表、DB 字典与 HTML 的工程技术说明书；
    /// 5. plan_symbol_refactor_v16 跨块符号重命名规划、局部变量隔离、安全块与命名冲突阻断。
    /// </summary>
    public sealed class LadV16PhaseETests
    {
        private static JsonElement Exec(string op, object args)
            => FeatureOperations.Execute("plc", op, ExtensionWire.Json(args));

        // ==================== 1. FBD 逻辑门编译 + 高频工业盒 ====================
        [Fact]
        public void FbdDslCompilerEmitsNativeLogicGatesWithoutPowerrailOrContacts()
        {
            var res = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FB",
                name = "FB_AnalogAndFbd",
                number = 150,
                programmingLanguage = "FBD",
                @interface = new
                {
                    input = new object[]
                    {
                        new { name = "Enable", dataType = "Bool" },
                        new { name = "InterlockOk", dataType = "Bool" },
                        new { name = "Fault", dataType = "Bool" },
                        new { name = "RawAi", dataType = "Int" }
                    },
                    output = new object[]
                    {
                        new { name = "CmdOut", dataType = "Bool" },
                        new { name = "NormVal", dataType = "Real" },
                        new { name = "EngVal", dataType = "Real" },
                        new { name = "ClampedVal", dataType = "Real" },
                        new { name = "StartPulse", dataType = "Bool" }
                    },
                    @static = new object[]
                    {
                        new { name = "TrigInst", dataType = "\"R_TRIG\"" }
                    }
                },
                networks = new object[]
                {
                    new
                    {
                        title = "FBD 与门互锁与边沿",
                        condition = new
                        {
                            op = "and",
                            items = new object[]
                            {
                                new { op = "contact", symbol = "#Enable" },
                                new { op = "contact", symbol = "#InterlockOk" },
                                new { op = "contact", symbol = "#Fault", negated = true }
                            }
                        },
                        actions = new object[]
                        {
                            new { op = "coil", symbol = "#CmdOut" },
                            new { op = "r_trig", instance = "#TrigInst", clk = "#Enable", q = "#StartPulse" }
                        }
                    },
                    new
                    {
                        title = "模拟量归一化缩放与限幅",
                        actions = new object[]
                        {
                            new { op = "norm_x", min = 0, value = "#RawAi", max = 27648, @out = "#NormVal", srcType = "Int", destType = "Real" },
                            new { op = "scale_x", min = 0.0, value = "#NormVal", max = 100.0, @out = "#EngVal", srcType = "Real", destType = "Real" },
                            new { op = "limit", mn = 0.0, @in = "#EngVal", mx = 100.0, @out = "#ClampedVal", srcType = "Real" }
                        }
                    }
                }
            });

            Assert.True(res.GetProperty("selfCheckedByLadV16Document").GetBoolean());
            string xml = res.GetProperty("xml").GetString()!;
            Assert.DoesNotContain("<Powerrail", xml);
            Assert.DoesNotContain("Name=\"Contact\"", xml);
            Assert.Contains("Name=\"A\"", xml);
            Assert.Contains("Name=\"Normalize\"", xml);
            Assert.Contains("Name=\"SCALE_X\"", xml);
            Assert.Contains("Name=\"Limit\"", xml);
            Assert.Contains("Name=\"value_type\"", xml);
            Assert.Contains("Name=\"R_TRIG\"", xml);
        }

        // ==================== 2. 嵌套 IF 内 CASE...ELSE 不再误报 ====================
        [Fact]
        public void NestedCaseWithElseInsideIfProducesZeroFalsePositives()
        {
            string scl = string.Join("\n", new[]
            {
                "FUNCTION_BLOCK \"FB_CleanNestedCase\"",
                "{ S7_Optimized_Access := 'TRUE' }",
                "VAR_INPUT",
                "   iEn : Bool;",
                "   iMode : Int;",
                "END_VAR",
                "VAR_OUTPUT",
                "   qOut : Int;",
                "END_VAR",
                "BEGIN",
                "   IF #iEn THEN",
                "      CASE #iMode OF",
                "         1: #qOut := 10;",
                "         2: #qOut := 20;",
                "      ELSE",
                "         #qOut := 0;",
                "      END_CASE;",
                "   END_IF;",
                "END_FUNCTION_BLOCK"
            });

            var audit = Exec("production_safety_audit_v16", new
            {
                resources = new[] { new { deviceId = "PLC_1", path = "FB_CleanNestedCase.scl", xml = scl } }
            });
            Assert.Equal(0, audit.GetProperty("checks").GetProperty("runtime").GetProperty("caseMissingElse").GetInt32());
        }

        // ==================== 3. decompile_lad_to_scl_v16 ====================
        [Fact]
        public void DecompilerTranslatesCompiledLadAndFbdIntoCompactReadableScl()
        {
            string ladXml = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FB",
                name = "FB_Pump",
                number = 30,
                @interface = new
                {
                    input = new object[]
                    {
                        new { name = "Start", dataType = "Bool" },
                        new { name = "Stop", dataType = "Bool" },
                        new { name = "SpeedSp", dataType = "Int" }
                    },
                    output = new object[]
                    {
                        new { name = "Running", dataType = "Bool" },
                        new { name = "SpeedOut", dataType = "Int" }
                    },
                    @static = new object[]
                    {
                        new { name = "RunTimer", dataType = "\"TON_TIME\"" }
                    }
                },
                networks = new object[]
                {
                    new
                    {
                        title = "水泵启停自锁",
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
                                        new { op = "contact", symbol = "#Start" },
                                        new { op = "contact", symbol = "#Running" }
                                    }
                                },
                                new { op = "contact", symbol = "#Stop", negated = true }
                            }
                        },
                        actions = new object[]
                        {
                            new { op = "coil", symbol = "#Running" },
                            new { op = "move", @in = "#SpeedSp", @out = "#SpeedOut" },
                            new { op = "ton", instance = "#RunTimer", pt = "T#5s" }
                        }
                    }
                }
            }).GetProperty("xml").GetString()!;

            var dec = Exec("decompile_lad_to_scl_v16", new { xml = ladXml });
            string scl = dec.GetProperty("scl").GetString()!;
            Assert.Equal("FB_Pump", dec.GetProperty("blockName").GetString());
            Assert.True(dec.GetProperty("compressionRatio").GetDouble() > 0.7);
            Assert.Contains("水泵启停自锁", scl);
            Assert.Contains("#Running := (#Start OR #Running) AND NOT #Stop;", scl);
            Assert.Contains("#SpeedOut := #SpeedSp;", scl);
            Assert.Contains("#RunTimer(IN := (#Start OR #Running) AND NOT #Stop, PT := T#5s);", scl);

            // 反编译出的 SCL 也能通过离线 Linter 零错误校验！
            var lint = Exec("lint_scl_v16", new { code = scl });
            Assert.True(lint.GetProperty("ok").GetBoolean(), lint.GetRawText());
        }

        // ==================== 4. build_hmi_from_plc_v16 ====================
        [Fact]
        public void BuildHmiFromPlcGeneratesValidHmiTagTableAndSkipsSafetyTags()
        {
            string plcTagsXml = Exec("build_tag_table_v16", new
            {
                tableName = "Tags_Line",
                tags = new[]
                {
                    new { name = "MotorRun", dataType = "Bool", address = "%Q0.0" },
                    new { name = "AlarmWord_0", dataType = "Word", address = "%MW40" }
                }
            }).GetProperty("xml").GetString()!;

            string globalDbXml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><Document><Engineering version=\"V16\"/>" +
                "<SW.Blocks.GlobalDB ID=\"0\"><AttributeList><Name>DB_Line1</Name><MemoryLayout>Optimized</MemoryLayout>" +
                "<Interface><Sections xmlns=\"http://www.siemens.com/automation/Openness/SW/Interface/v4\">" +
                "<Section Name=\"Static\"><Member Name=\"Speed\" Datatype=\"Real\"/><Member Name=\"BatchName\" Datatype=\"String[32]\"/></Section>" +
                "</Sections></Interface></AttributeList></SW.Blocks.GlobalDB></Document>";

            var hmiRes = Exec("build_hmi_from_plc_v16", new
            {
                hmiTableName = "HMI_Line1",
                connectionName = "HMI_Conn_1",
                acquisitionCycle = "500 ms",
                resources = new[]
                {
                    new { deviceId = "PLC_1", path = "Tags_Line.xml", xml = plcTagsXml },
                    new { deviceId = "PLC_1", path = "DB_Line1.xml", xml = globalDbXml }
                }
            });

            Assert.Equal(4, hmiRes.GetProperty("tagCount").GetInt32());
            Assert.Equal(16, hmiRes.GetProperty("discreteAlarmSuggestions").GetArrayLength());
            string hmiXml = hmiRes.GetProperty("xml").GetString()!;

            // 验证生成的 XML 可被仓库原生的 HmiReferenceAnalyzer 完整解析无报错
            var report = HmiReferenceAnalyzer.Analyze(new HmiAnalysisInput
            {
                Resources = new[] { new HmiResourceInput { HmiId = "HMI_1", Path = "HMI_Line1.xml", Xml = hmiXml } }
            });
            Assert.Equal(4, report.Tags.Length);
            Assert.Contains(report.Tags, t => t.Name == "DB_Line1_Speed" && t.ControllerSymbol == "\"DB_Line1\".Speed" && t.HmiDataType == "Real");
        }

        // ==================== 5. generate_plc_docs_v16 & plan_symbol_refactor_v16 ====================
        [Fact]
        public void DocGeneratorAndSymbolRefactorWorkOverSessionAndGuardSafetyAndCollisions()
        {
            string tagsXml = Exec("build_tag_table_v16", new
            {
                tableName = "DefaultTags",
                tags = new[]
                {
                    new { name = "StartBtn", dataType = "Bool", address = "%I0.0" },
                    new { name = "MotorRun", dataType = "Bool", address = "%Q0.0" },
                    new { name = "ExistingName", dataType = "Bool", address = "%Q0.1" }
                }
            }).GetProperty("xml").GetString()!;

            string mainXml = Exec("compile_lad_dsl_v16", new
            {
                blockType = "OB",
                name = "Main",
                number = 1,
                networks = new object[]
                {
                    new
                    {
                        title = "主循环调用",
                        condition = new { op = "contact", symbol = "StartBtn" },
                        actions = new object[]
                        {
                            new { op = "call", blockName = "FC_Drive", blockType = "FC", parameters = new object[] { new { name = "En", section = "Input", type = "Bool", value = "StartBtn" } } }
                        }
                    }
                }
            }).GetProperty("xml").GetString()!;

            string fcXml = Exec("compile_lad_dsl_v16", new
            {
                blockType = "FC",
                name = "FC_Drive",
                number = 10,
                @interface = new { input = new object[] { new { name = "En", dataType = "Bool" } } },
                networks = new object[]
                {
                    new
                    {
                        title = "电机输出",
                        condition = new { op = "contact", symbol = "#En" },
                        actions = new object[] { new { op = "coil", symbol = "MotorRun" } }
                    }
                }
            }).GetProperty("xml").GetString()!;

            string sid = Exec("xref_session_v16", new { action = "create" }).GetProperty("sessionId").GetString()!;
            try
            {
                Exec("xref_session_v16", new
                {
                    action = "ingest",
                    sessionId = sid,
                    resources = new[]
                    {
                        new { deviceId = "PLC_1", path = "DefaultTags.xml", xml = tagsXml },
                        new { deviceId = "PLC_1", path = "Main.xml", xml = mainXml },
                        new { deviceId = "PLC_1", path = "FC_Drive.xml", xml = fcXml }
                    }
                });

                // 1) 一键生成技术文档（含 Mermaid + HTML）
                var docs = Exec("generate_plc_docs_v16", new { projectName = "Line1Project", sessionId = sid, includeHtml = true });
                string md = docs.GetProperty("markdown").GetString()!;
                Assert.Contains("```mermaid", md);
                Assert.Contains("Main", md);
                Assert.Contains("FC_Drive", md);
                Assert.Contains("MotorRun", md);
                Assert.Contains("<!DOCTYPE html>", docs.GetProperty("html").GetString());

                // 2) 安全重命名规划（正常无冲突）
                var planOk = Exec("plan_symbol_refactor_v16", new { sessionId = sid, oldSymbol = "MotorRun", newSymbol = "PumpRun" });
                Assert.True(planOk.GetProperty("safeToProceed").GetBoolean());
                Assert.False(planOk.GetProperty("nameCollision").GetBoolean());
                Assert.Equal(2, planOk.GetProperty("plcEditCount").GetInt32()); // TagTable decl + FC_Drive Coil

                // 3) 命名冲突阻断
                var planCollide = Exec("plan_symbol_refactor_v16", new { sessionId = sid, oldSymbol = "MotorRun", newSymbol = "ExistingName" });
                Assert.False(planCollide.GetProperty("safeToProceed").GetBoolean());
                Assert.True(planCollide.GetProperty("nameCollision").GetBoolean());

                // 4) 安全符号前缀阻断
                Assert.Throws<ArgumentException>(() => Exec("plan_symbol_refactor_v16", new { sessionId = sid, oldSymbol = "MotorRun", newSymbol = "F_MotorRun" }));
            }
            finally
            {
                Exec("xref_session_v16", new { action = "close", sessionId = sid });
            }
        }

        [Theory]
        [InlineData("IF #X THEN #Y := 1 ELSE #Y := 0; END_IF;", false)]
        [InlineData("#X := 1\n#Y := 2;", false)]
        [InlineData("#X := 1 // no terminator", false)]
        [InlineData("#X := 1\n + 2;", true)]
        [InlineData("FOR #i := 1 TO 10 DO #a[#i] := #i; END_FOR;", true)]
        [InlineData("#Q := LIMIT(MN := 0, IN := #Input, MX := 100);", true)]
        [InlineData("IF #X THEN CASE #i OF 1: #Q := TRUE; ELSE #Q := FALSE; END_CASE; END_IF;", true)]
        public void AssignmentChecksUseStatementBoundaries(string code, bool valid)
        {
            var diags = LadV16SclLinter.LintCode(code);
            Assert.Equal(valid, !diags.Any(d => d.Severity == "error"));
        }

        [Theory]
        [InlineData("MW10", 'M', 80, 95)]
        [InlineData("%M11.7", 'M', 95, 95)]
        [InlineData("%ML0", 'M', 0, 63)]
        [InlineData("EW2", 'I', 16, 31)]
        [InlineData("%AX0.7", 'Q', 7, 7)]
        public void AddressAliasesHaveOnePhysicalRange(string address, char expected, long start, long end)
        {
            Assert.True(LadV16ProductionAudit.TryParseMemoryBitRange(address, out char area, out long lo, out long hi));
            Assert.Equal((expected, start, end), (area, lo, hi));
            Assert.False(LadV16ProductionAudit.TryParseMemoryBitRange("%MD9223372036854775807", out _, out _, out _));
        }

        private static string GatedXml() => Exec("compile_lad_dsl_v16", new
        {
            name = "Converted", blockType = "FB", number = 71, programmingLanguage = "FBD",
            networks = new[] { new {
                condition = new { op = "and", items = new[] { new { op = "contact", symbol = "#Run" }, new { op = "contact", symbol = "#Ok" } } },
                actions = new object[] {
                    new { op = "convert", @in = "#Raw", @out = "#Scaled", srcType = "Int", destType = "Real" },
                    new { op = "r_trig", instance = "#EdgeInst", clk = "#Run", q = "#Pulse" }
                }
            } }
        }).GetProperty("xml").GetString()!;

        [Fact] public void ConvertAndTriggerRetainEnableAndExplicitTypes()
        {
            var result = Exec("decompile_lad_to_scl_v16", new { xml = GatedXml() });
            string code = result.GetProperty("scl").GetString()!;
            Assert.Contains("IF (#Run AND #Ok) THEN #Scaled := INT_TO_REAL(#Raw); END_IF;", code);
            Assert.Contains("IF (#Run AND #Ok) THEN #EdgeInst(CLK := #Run, Q => #Pulse); END_IF;", code);
            Assert.False(result.GetProperty("hasTranslationGaps").GetBoolean());
            Assert.False(result.GetProperty("semanticEquivalenceVerified").GetBoolean());
            Assert.Equal("UTF-16 code units", result.GetProperty("compressionMetric").GetString());
        }

        [Theory]
        [InlineData("Name=\"Convert\"", "Name=\"CustomBox\"")]
        [InlineData("Name=\"in2\"", "Name=\"absent\"")]
        [InlineData(">2</TemplateValue>", ">2147483647</TemplateValue>")]
        public void IncompleteNetworksDoNotBecomeUnconditionalAssignments(string before, string after)
        {
            string xml = GatedXml().Replace(before, after);
            var result = Exec("decompile_lad_to_scl_v16", new { xml });
            Assert.True(result.GetProperty("hasTranslationGaps").GetBoolean());
            Assert.DoesNotContain("#Scaled :=", result.GetProperty("scl").GetString());
            Assert.Equal(0, result.GetProperty("translatedStatements").GetInt32());
        }

        private const string TestDb = "<Document><Engineering version=\"V16\"/><SW.Blocks.GlobalDB ID=\"0\"><AttributeList><Name>LineData</Name>" +
            "<Interface><Sections xmlns=\"http://www.siemens.com/automation/Openness/SW/Interface/v4\"><Section Name=\"Static\">" +
            "<Member Name=\"Speed\" Datatype=\"Real\"/><Member Name=\"F_Stop\" Datatype=\"Bool\"/>" +
            "<Member Name=\"Hidden\" Datatype=\"Bool\"><AttributeList><BooleanAttribute Name=\"ExternalAccessible\">false</BooleanAttribute></AttributeList></Member>" +
            "</Section></Sections></Interface></AttributeList></SW.Blocks.GlobalDB></Document>";

        [Fact] public void HmiBridgeExcludesHiddenAndSafetyMembersAndRejectsMixedControllers()
        {
            var r = new { deviceId = "P1", path = "data.xml", xml = TestDb };
            var result = Exec("build_hmi_from_plc_v16", new { resources = new[] { r }, connectionName = "Line", hmiTableName = "Tags" });
            Assert.Equal(1, result.GetProperty("tagCount").GetInt32());
            Assert.Equal(1, result.GetProperty("skippedSafetyCount").GetInt32());
            Assert.Equal(1, result.GetProperty("skippedInaccessibleCount").GetInt32());
            Assert.Throws<ArgumentException>(() => Exec("build_hmi_from_plc_v16", new { resources = new[] { r }, connectionName = "Line", hmiTableName = "Tags", addressAccessMode = "Absolute" }));
            Assert.Throws<ArgumentException>(() => Exec("build_hmi_from_plc_v16", new { resources = new[] { r, new { deviceId = "P2", path = "data.xml", xml = TestDb } }, connectionName = "Line", hmiTableName = "Tags" }));
        }

        [Fact] public void AmbiguousRenameAndIncompleteInputRequireReview()
        {
            var resources = new[] { new { deviceId = "P1", path = "a.xml", xml = TestDb }, new { deviceId = "P2", path = "b.xml", xml = TestDb } };
            var plan = Exec("plan_symbol_refactor_v16", new { resources, oldSymbol = "LineData.Speed", newSymbol = "LineData.Velocity" });
            Assert.False(plan.GetProperty("safeToProceed").GetBoolean());
            var selected = Exec("plan_symbol_refactor_v16", new { resources, deviceId = "P1", oldSymbol = "LineData.Speed", newSymbol = "LineData.Velocity" });
            Assert.True(selected.GetProperty("safeToProceed").GetBoolean());
            Assert.Throws<ArgumentException>(() => Exec("plan_symbol_refactor_v16", new { resources, oldSymbol = "LineData.Speed", newSymbol = "LineData.F_Stop" }));
            var docs = Exec("generate_plc_docs_v16", new { resources, projectName = "Line\n<test>", includeHtml = true });
            Assert.DoesNotContain("<test>", docs.GetProperty("markdown").GetString());
            Assert.DoesNotContain("<test>", docs.GetProperty("html").GetString());
        }

        [Theory]
        [InlineData("Word", "UInt", "%MW10", "2")]
        [InlineData("Byte", "USInt", "%MB10", "1")]
        [InlineData("DWord", "UDInt", "%MD10", "4")]
        [InlineData("Time", "DInt", "%MD10", "4")]
        [InlineData("Date", "UInt", "%MW10", "2")]
        [InlineData("Real", "Real", "%MD10", "4")]
        public void WinCcUsesNativeV16DataTypeAndCoding(string type, string hmiType, string address, string bytes)
        {
            string xml = Exec("build_tag_table_v16", new {
                tableName = "Test", tags = new[] { new { name = "Alarm", address, dataType = type } }
            }).GetProperty("xml").GetString()!;
            var result = Exec("build_hmi_from_plc_v16", new {
                hmiTableName = "External", connectionName = "BenchLink", addressAccessMode = "Absolute",
                resources = new[] { new { deviceId = "P1", path = "Tags.xml", xml } }
            });
            var tag = XDocument.Parse(result.GetProperty("xml").GetString()!).Descendants("Hmi.Tag.Tag").Single();
            Assert.Equal(type, tag.Element("LinkList")!.Element("DataType")!.Element("Name")!.Value);
            Assert.Equal(hmiType, tag.Element("LinkList")!.Element("HmiDataType")!.Element("Name")!.Value);
            Assert.Equal(address, tag.Element("AttributeList")!.Element("LogicalAddress")!.Value);
            Assert.Equal(bytes, tag.Element("AttributeList")!.Element("Length")!.Value);
            Assert.Equal(type == "Real" ? "IEEE754Float" : "Binary", tag.Element("AttributeList")!.Element("Coding")!.Value);
        }

        [Theory]
        [InlineData("LReal", "%ML10")]
        [InlineData("String[32]", "%MB10")]
        [InlineData("Real", "%MW10")]
        public void RejectWinCcAbsoluteAddressesThatCannotBeCompiled(string type, string address)
        {
            // An externally supplied export can be inconsistent even though our own builder now rejects it.
            string xml = $"<Document><Engineering version='V16'/><SW.Tags.PlcTagTable ID='0'><AttributeList><Name>Test</Name></AttributeList>" +
                $"<ObjectList><SW.Tags.PlcTag ID='1'><AttributeList><Name>Value</Name><LogicalAddress>{address}</LogicalAddress>" +
                $"<DataTypeName>{type}</DataTypeName></AttributeList></SW.Tags.PlcTag></ObjectList></SW.Tags.PlcTagTable></Document>";
            var ex = Assert.Throws<ArgumentException>(() => Exec("build_hmi_from_plc_v16", new {
                hmiTableName = "External", connectionName = "BenchLink", addressAccessMode = "Absolute",
                resources = new[] { new { deviceId = "P1", path = "Tags.xml", xml } }
            }));
            Assert.Contains("absolute address", ex.Message);
        }
    }
}
