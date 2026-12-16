using System;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class LadV16Tests
{
    private const string Ns = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
    // 合成结构夹具仅验证转换规则，不作为西门子原生导入通过的证据。
    internal static string Sample(string output = "Coil") => "<Document><Engineering version='V16'/><DocumentInfo><Note>保留</Note></DocumentInfo><SW.Blocks.FC ID='0'><AttributeList><Name>Template</Name><Number>10</Number><ProgrammingLanguage>LAD</ProgrammingLanguage><Interface><Sections/></Interface></AttributeList><ObjectList>" +
        "<SW.Blocks.CompileUnit ID='A' CompositionName='CompileUnits'><AttributeList><NetworkSource><FlgNet xmlns='" + Ns + "'><Parts>" +
        "<Access Scope='GlobalVariable' UId='21'><Symbol><Component Name='Start'/></Symbol></Access><Access Scope='GlobalVariable' UId='22'><Symbol><Component Name='Motor'/></Symbol></Access>" +
        "<Part Name='Contact' UId='23'/><Part Name='" + output + "' UId='24'/></Parts><Wires>" +
        "<Wire UId='25'><Powerrail/><NameCon UId='23' Name='in'/></Wire><Wire UId='26'><IdentCon UId='21'/><NameCon UId='23' Name='operand'/></Wire>" +
        "<Wire UId='27'><NameCon UId='23' Name='out'/><NameCon UId='24' Name='in'/></Wire><Wire UId='28'><IdentCon UId='22'/><NameCon UId='24' Name='operand'/></Wire>" +
        "</Wires></FlgNet></NetworkSource><ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList><MultilingualText ID='B' CompositionName='Title'><ObjectList><MultilingualTextItem ID='C'><AttributeList><Culture>zh-CN</Culture><Text>模板网络</Text></AttributeList></MultilingualTextItem></ObjectList></MultilingualText></ObjectList></SW.Blocks.CompileUnit>" +
        "</ObjectList></SW.Blocks.FC></Document>";
    private static JsonElement Invoke(string operation, object input) => LadV16Operations.Run(operation, ExtensionWire.Json(input));
    private static object Symbol(string uid = "21", string before = "Start", string after = "启动") => new { accessUid = uid, expectedComponents = new[] { before }, components = new[] { after } };
    private static JsonElement Build(string xml, params object[] networks) => Invoke("build_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), name = "MotorControl", number = 11, networks });

    [Fact] public void InspectExposesExactSelectorsAndExplicitNativeValidationBoundary()
    {
        var result = Invoke("inspect_lad_v16", new { xml = Sample() });
        Assert.Equal("V16", result.GetProperty("engineeringVersion").GetString());
        Assert.False(result.GetProperty("nativeCompileVerified").GetBoolean());
        Assert.Equal("A", result.GetProperty("networks")[0].GetProperty("networkId").GetString());
        Assert.Equal("Start", result.GetProperty("networks")[0].GetProperty("symbols")[0].GetProperty("components")[0].GetString());
    }
    [Fact] public void PublicV16Update1ExportNamespaceIsAccepted()
    {
        // 依据公开 V16 Update 1 导出中的 v4 URI；仍使用自写的最小结构夹具。
        var info = Invoke("inspect_lad_v16", new { xml = Sample() });
        Assert.Equal("V16", info.GetProperty("engineeringVersion").GetString());
    }
    [Theory][InlineData("Coil")][InlineData("SCoil")][InlineData("RCoil")]
    public void BuildClonesSelectedNetworksAndPreservesTopologyAndMetadata(string output)
    {
        string xml = Sample(output);
        var result = Build(xml, new { networkId = "A", symbols = new[] { Symbol() } }, new { networkId = "A", symbols = new[] { Symbol(after: "Stop") } });
        var doc = XDocument.Parse(result.GetProperty("xml").GetString()!);
        var units = doc.Descendants("SW.Blocks.CompileUnit").ToArray();
        Assert.Equal(2, units.Length); Assert.Equal("保留", doc.Descendants("Note").Single().Value);
        Assert.Equal("MotorControl", doc.Root!.Element("SW.Blocks.FC")!.Element("AttributeList")!.Element("Name")!.Value);
        Assert.Equal(2, doc.Descendants(XName.Get("Part", Ns)).Count(p => (string?)p.Attribute("Name") == output));
        Assert.Equal(doc.Descendants().Attributes("ID").Count(), doc.Descendants().Attributes("ID").Select(a => a.Value).Distinct().Count());
        Assert.False(result.GetProperty("nativeCompileVerified").GetBoolean());
    }
    [Fact] public void EditRejectsStaleHashAndOldSymbolAndLeavesInputUntouched()
    {
        string xml = Sample();
        Assert.Throws<InvalidOperationException>(() => Invoke("edit_lad_v16", new { xml, expectedSha256 = new string('0', 64), networks = new[] { new { networkId = "A", symbols = new[] { Symbol() } } } }));
        Assert.Throws<InvalidOperationException>(() => Invoke("edit_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), networks = new[] { new { networkId = "A", symbols = new[] { Symbol(before: "stale") } } } }));
        Assert.Equal(Sample(), xml);
    }
    [Theory]
    [InlineData("version='V16'", "version='V17'")]
    [InlineData("FlgNet/v4", "FlgNet/v3")]
    [InlineData("UId='24'", "UId='23'")]
    [InlineData("IdentCon UId='21'", "IdentCon UId='999'")]
    [InlineData("NameCon UId='23' Name='in'", "NameCon UId='23' Name='typo'")]
    [InlineData("ID='B'", "ID='A'")]
    public void RejectsWrongVersionDuplicateIdentitiesAndInvalidWires(string before, string after)
        => Assert.ThrowsAny<Exception>(() => Invoke("inspect_lad_v16", new { xml = Sample().Replace(before, after) }));
    [Fact] public void UnknownInstructionIsVisibleButCannotBeRegenerated()
    {
        string xml = Sample("FutureInstruction");
        var info = Invoke("inspect_lad_v16", new { xml });
        Assert.False(info.GetProperty("networks")[0].GetProperty("templateEditable").GetBoolean());
        Assert.Throws<NotSupportedException>(() => Build(xml, new { networkId = "A" }));
    }
    [Fact] public void SymbolsUseComponentArraysAndEscapeXmlWithoutRewritingWires()
    {
        string xml = Sample();
        var result = Invoke("edit_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), networks = new[] { new { networkId = "A", symbols = new[] { new { accessUid = "21", expectedComponents = new[] { "Start" }, components = new[] { "设备 DB", "开关&状态" } } } } } });
        var changed = XDocument.Parse(result.GetProperty("xml").GetString()!);
        Assert.Equal(new[] { "设备 DB", "开关&状态" }, changed.Descendants(XName.Get("Access", Ns)).First().Descendants(XName.Get("Component", Ns)).Select(x => (string?)x.Attribute("Name")));
        Assert.True(XNode.DeepEquals(XDocument.Parse(xml).Descendants(XName.Get("Wires", Ns)).Single(), changed.Descendants(XName.Get("Wires", Ns)).Single()));
    }
    [Fact] public void TimerInstanceAndLiteralAreChangedWithoutInventingPortsOrDeclarations()
    {
        string xml = Sample().Replace("<Part Name='Contact' UId='23'/>", "<Part Name='TON' Version='1.0' UId='23'><Instance Scope='GlobalVariable' UId='29'><Component Name='TimerDB'/></Instance></Part>")
            .Replace("<Access Scope='GlobalVariable' UId='21'><Symbol><Component Name='Start'/></Symbol></Access>", "<Access Scope='LiteralConstant' UId='21'><Constant><ConstantType>Time</ConstantType><ConstantValue>T#1s</ConstantValue></Constant></Access>")
            .Replace("Name='operand'/></Wire><Wire UId='27'", "Name='pt'/></Wire><Wire UId='27'");
        var result = Build(xml, new { networkId = "A", constants = new[] { new { accessUid = "21", expectedValue = "T#1s", value = "T#2s" } }, instances = new[] { new { partUid = "23", expectedComponents = new[] { "TimerDB" }, components = new[] { "SecondTimerDB" } } } });
        string changed = result.GetProperty("xml").GetString()!;
        Assert.Contains("SecondTimerDB", changed); Assert.Contains("T#2s", changed); Assert.Contains("Version=\"1.0\"", changed);
        Assert.True(result.GetProperty("inspection").GetProperty("networks")[0].GetProperty("requiresNativePortValidation").GetBoolean());
    }
    [Fact] public void DuplicateEditsUnknownJsonAndDoctypeAreRejected()
    {
        string xml = Sample();
        Assert.Throws<ArgumentException>(() => Build(xml, new { networkId = "A", symbols = new[] { Symbol(), Symbol() } }));
        Assert.Throws<JsonException>(() => Invoke("inspect_lad_v16", new { xml, guessedOption = true }));
        Assert.ThrowsAny<Exception>(() => Invoke("inspect_lad_v16", new { xml = "<!DOCTYPE Document [<!ENTITY e SYSTEM 'file:///C:/secret'>]>" + xml }));
    }
    [Theory][InlineData(false)][InlineData(true)]
    public void SeriesAndParallelNetworkTopologyIsPreserved(bool parallel)
    {
        var doc = XDocument.Parse(Sample()); XNamespace ns = Ns;
        var parts = doc.Descendants(ns + "Parts").Single(); var wires = doc.Descendants(ns + "Wires").Single();
        parts.Add(new XElement(ns + "Access", new XAttribute("UId", "30"), new XAttribute("Scope", "GlobalVariable"), new XElement(ns + "Symbol", new XElement(ns + "Component", new XAttribute("Name", "Permit")))));
        parts.Add(new XElement(ns + "Part", new XAttribute("UId", "31"), new XAttribute("Name", "Contact")));
        XElement Con(string uid, string pin) => new XElement(ns + "NameCon", new XAttribute("UId", uid), new XAttribute("Name", pin));
        wires.Add(new XElement(ns + "Wire", new XAttribute("UId", "33"), new XElement(ns + "IdentCon", new XAttribute("UId", "30")), Con("31", "operand")));
        var old = wires.Elements().Single(w => (string?)w.Attribute("UId") == "27");
        if (parallel)
        {
            parts.Add(new XElement(ns + "Part", new XAttribute("UId", "32"), new XAttribute("Name", "O"), new XElement(ns + "TemplateValue", new XAttribute("Name", "Card"), new XAttribute("Type", "Cardinality"), "2")));
            wires.Elements().First().Add(Con("31", "in")); old.ReplaceNodes(Con("23", "out"), Con("32", "in1"));
            wires.Add(new XElement(ns + "Wire", new XAttribute("UId", "34"), Con("31", "out"), Con("32", "in2")));
            wires.Add(new XElement(ns + "Wire", new XAttribute("UId", "35"), Con("32", "out"), Con("24", "in")));
        }
        else
        {
            old.ReplaceNodes(Con("23", "out"), Con("31", "in"));
            wires.Add(new XElement(ns + "Wire", new XAttribute("UId", "34"), Con("31", "out"), Con("24", "in")));
        }
        string xml = doc.ToString(SaveOptions.DisableFormatting);
        var candidate = Build(xml, new { networkId = "A", symbols = new[] { Symbol(uid: "30", before: "Permit", after: "SafePermit") } });
        Assert.True(XNode.DeepEquals(wires, XDocument.Parse(candidate.GetProperty("xml").GetString()!).Descendants(ns + "Wires").Single()));
    }
    [Theory][InlineData("FC")][InlineData("FB")]
    public void CallsPreserveDeclaredParametersAndRequireNativeValidation(string kind)
    {
        string instance = kind == "FB" ? "<Instance Scope='GlobalVariable' UId='29'><Component Name='MotorInstance'/></Instance>" : "";
        string xml = Sample().Replace("<Part Name='Contact' UId='23'/>", "<Call UId='23'><CallInfo Name='MotorBlock' BlockType='" + kind + "'>" + instance + "<Parameter Name='Enable' Section='Input' Type='Bool'/></CallInfo></Call>")
            .Replace("NameCon UId='23' Name='in'", "NameCon UId='23' Name='en'").Replace("NameCon UId='23' Name='operand'", "NameCon UId='23' Name='Enable'").Replace("NameCon UId='23' Name='out'", "NameCon UId='23' Name='eno'");
        var candidate = Build(xml, new { networkId = "A", symbols = new[] { Symbol() } });
        Assert.Contains("MotorBlock", candidate.GetProperty("xml").GetString());
        Assert.True(candidate.GetProperty("inspection").GetProperty("networks")[0].GetProperty("requiresNativePortValidation").GetBoolean());
        Assert.Throws<ArgumentException>(() => Invoke("inspect_lad_v16", new { xml = xml.Replace("NameCon UId='23' Name='Enable'", "NameCon UId='23' Name='UnknownPin'") }));
    }
    [Fact] public void EmptyNativeNetworkIsPreservedWhenAnotherNetworkIsEdited()
    {
        var document = XDocument.Parse(Sample());
        var empty = new XElement("SW.Blocks.CompileUnit", new XAttribute("ID", "D"), new XAttribute("CompositionName", "CompileUnits"), new XElement("AttributeList", new XElement("NetworkSource"), new XElement("ProgrammingLanguage", "LAD")));
        document.Root!.Element("SW.Blocks.FC")!.Element("ObjectList")!.Add(empty);
        string xml = document.ToString(SaveOptions.DisableFormatting);
        var result = Invoke("edit_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), networks = new[] { new { networkId = "A", symbols = new[] { Symbol() } } } });
        Assert.True(XNode.DeepEquals(empty, XDocument.Parse(result.GetProperty("xml").GetString()!).Descendants("SW.Blocks.CompileUnit").Last()));
        Assert.True(result.GetProperty("inspection").GetProperty("networks")[1].GetProperty("empty").GetBoolean());
        Assert.Throws<NotSupportedException>(() => Build(xml, new { networkId = "D" }));
    }

    [Fact]
    public void CompactOutputOmitsRepeatedInspectionWhileStillValidating()
    {
        string xml = Sample();
        var edited = Invoke("edit_lad_v16", new {
            xml,
            expectedSha256 = TextListDocument.Hash(xml),
            includeInspection = false,
            networks = new[] { new { networkId = "A", symbols = new[] { Symbol() } } }
        });
        Assert.True(edited.GetProperty("inspectionOmitted").GetBoolean());
        Assert.Equal(1, edited.GetProperty("networkCount").GetInt32());
        Assert.False(edited.TryGetProperty("inspection", out _));
        Assert.Contains("启动", edited.GetProperty("xml").GetString());
        Assert.Equal(TextListDocument.Hash(edited.GetProperty("xml").GetString()!), edited.GetProperty("sha256").GetString());
    }

    [Fact]
    public void FbdFlgNetV4IsSupportedWhileSafetyBlocksAreRejected()
    {
        string fbd = Sample("Coil")
            .Replace("<ProgrammingLanguage>LAD</ProgrammingLanguage>", "<ProgrammingLanguage>FBD</ProgrammingLanguage>")
            .Replace("<Part Name='Contact' UId='23'/>", "<Part Name='A' UId='23'/>")
            .Replace("Name='in'/></Wire><Wire UId='26'><IdentCon UId='21'/><NameCon UId='23' Name='operand'", "Name='in1'/></Wire><Wire UId='26'><IdentCon UId='21'/><NameCon UId='23' Name='in2'");
        var info = Invoke("inspect_lad_v16", new { xml = fbd });
        Assert.Equal("FBD", info.GetProperty("programmingLanguage").GetString());
        Assert.True(info.GetProperty("networks")[0].GetProperty("templateEditable").GetBoolean());
        Assert.True(info.GetProperty("networks")[0].GetProperty("requiresNativePortValidation").GetBoolean());

        var edited = Invoke("edit_lad_v16", new {
            xml = fbd,
            expectedSha256 = TextListDocument.Hash(fbd),
            networks = new[] { new { networkId = "A", symbols = new[] { Symbol(after: "FbdStart") } } }
        });
        Assert.Contains("FbdStart", edited.GetProperty("xml").GetString());
        Assert.Equal("FBD", edited.GetProperty("inspection").GetProperty("programmingLanguage").GetString());

        Assert.Throws<ArgumentException>(() => Invoke("inspect_lad_v16", new {
            xml = Sample().Replace("<ProgrammingLanguage>LAD</ProgrammingLanguage>", "<ProgrammingLanguage>F_LAD</ProgrammingLanguage>")
        }));
        Assert.Throws<ArgumentException>(() => Invoke("inspect_lad_v16", new {
            xml = fbd.Replace("<ProgrammingLanguage>FBD</ProgrammingLanguage>", "<ProgrammingLanguage>F_FBD</ProgrammingLanguage>")
        }));
    }

    [Fact]
    public void TypedConstantAndSliceAccessModifierAreInspectedAndEditable()
    {
        string xml = Sample()
            .Replace("<Part Name='Contact' UId='23'/>", "<Part Name='TON' Version='1.0' UId='23'><Instance Scope='GlobalVariable' UId='29'><Component Name='TimerDB'/></Instance></Part>")
            .Replace("<Access Scope='GlobalVariable' UId='21'><Symbol><Component Name='Start'/></Symbol></Access>", "<Access Scope='TypedConstant' UId='21'><Constant><ConstantType>Time</ConstantType><ConstantValue>T#5s</ConstantValue></Constant></Access>")
            .Replace("<Component Name='Motor'/>", "<Component Name='StatusWord' SliceAccessModifier='X0'/>")
            .Replace("Name='operand'/></Wire><Wire UId='27'", "Name='pt'/></Wire><Wire UId='27'");

        var info = Invoke("inspect_lad_v16", new { xml });
        var net = info.GetProperty("networks")[0];
        Assert.Equal("TypedConstant", net.GetProperty("constants")[0].GetProperty("scope").GetString());
        Assert.Equal("T#5s", net.GetProperty("constants")[0].GetProperty("value").GetString());
        Assert.Equal("X0", net.GetProperty("symbols")[0].GetProperty("sliceAccessModifiers")[0].GetString());

        var edited = Invoke("edit_lad_v16", new {
            xml,
            expectedSha256 = TextListDocument.Hash(xml),
            networks = new[] {
                new {
                    networkId = "A",
                    constants = new[] { new { accessUid = "21", expectedValue = "T#5s", value = "T#10s" } },
                    symbols = new[] { new { accessUid = "22", expectedComponents = new[] { "StatusWord" }, components = new[] { "AlarmWord" } } }
                }
            }
        });
        string outXml = edited.GetProperty("xml").GetString()!;
        Assert.Contains("Scope=\"TypedConstant\"", outXml);
        Assert.Contains("<ConstantValue>T#10s</ConstantValue>", outXml);
        Assert.Contains("Name=\"AlarmWord\"", outXml);
        Assert.Contains("SliceAccessModifier=\"X0\"", outXml);

        // 改变带位片修饰符符号的分段数必须拒绝，防止静默丢失位片访问
        Assert.Throws<ArgumentException>(() => Invoke("edit_lad_v16", new {
            xml,
            expectedSha256 = TextListDocument.Hash(xml),
            networks = new[] {
                new {
                    networkId = "A",
                    symbols = new[] { new { accessUid = "22", expectedComponents = new[] { "StatusWord" }, components = new[] { "DB1", "AlarmWord" } } }
                }
            }
        }));
    }

    [Theory]
    [InlineData("S_Move")]
    [InlineData("Convert")]
    [InlineData("PBox")]
    [InlineData("Not")]
    [InlineData("Min")]
    [InlineData("T_CONV")]
    public void HighFrequencyAdditionalPartsAreTemplateEditableWithNativeValidation(string partName)
    {
        string xml = Sample().Replace("<Part Name='Contact' UId='23'/>", "<Part Name='" + partName + "' UId='23'/>");
        var info = Invoke("inspect_lad_v16", new { xml });
        var net = info.GetProperty("networks")[0];
        Assert.True(net.GetProperty("templateEditable").GetBoolean());
        Assert.True(net.GetProperty("requiresNativePortValidation").GetBoolean());

        var built = Build(xml, new { networkId = "A", symbols = new[] { Symbol(after: "TagA") } });
        Assert.Contains("TagA", built.GetProperty("xml").GetString());
    }

    [Fact]
    public void ExtendedInterfaceDataTypesAreSupportedAndInvalidArrayBoundsRejected()
    {
        string xml = Sample()
            .Replace("<SW.Blocks.FC ID='0'>", "<SW.Blocks.FB ID='0'>")
            .Replace("</SW.Blocks.FC>", "</SW.Blocks.FB>")
            .Replace("<Sections/>", "<Sections xmlns='http://www.siemens.com/automation/Openness/SW/Interface/v4'><Section Name='Input'/><Section Name='Static'/><Section Name='Temp'/></Sections>");

        var decls = new object[] {
            new { action = "add", section = "Input", name = "Msg", dataType = "String[32]" },
            new { action = "add", section = "Input", name = "WideMsg", dataType = "WString[64]" },
            new { action = "add", section = "Input", name = "Stamp", dataType = "DTL" },
            new { action = "add", section = "Input", name = "AnyVal", dataType = "Variant" },
            new { action = "add", section = "Static", name = "MotorCfg", dataType = "\"UDT_Motor\"" },
            new { action = "add", section = "Static", name = "Samples", dataType = "Array[0..9] of Int" },
            new { action = "add", section = "Temp", name = "Units", dataType = "Array[-2..4] of \"UDT_Motor\"" }
        };
        var edited = Invoke("edit_lad_v16", new { xml, expectedSha256 = TextListDocument.Hash(xml), networks = Array.Empty<object>(), declarations = decls });
        var resultDecls = edited.GetProperty("inspection").GetProperty("declarations").EnumerateArray().ToArray();
        Assert.Equal(7, resultDecls.Length);
        Assert.Contains(resultDecls, d => d.GetProperty("name").GetString() == "Samples" && d.GetProperty("dataType").GetString() == "Array[0..9] of Int");
        Assert.Contains(resultDecls, d => d.GetProperty("name").GetString() == "MotorCfg" && d.GetProperty("dataType").GetString() == "\"UDT_Motor\"");

        foreach (string badType in new[] { "String[255]", "WString[16383]", "Array[10..2] of Int", "Array[0..100000] of Bool", "Array[0..3] of Array[0..3] of Int", "UnknownType" })
        {
            Assert.Throws<NotSupportedException>(() => Invoke("edit_lad_v16", new {
                xml,
                expectedSha256 = TextListDocument.Hash(xml),
                networks = Array.Empty<object>(),
                declarations = new object[] { new { action = "add", section = "Input", name = "BadVar", dataType = badType } }
            }));
        }
    }
}
