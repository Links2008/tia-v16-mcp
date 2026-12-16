using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using SiemensMCPServer;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Tests;
using Xunit;

public sealed class V16SecondPassTests
{
    [Theory]
    [InlineData("SCL","FUNCTION \"Demo\" : Int\nBEGIN\n#Demo := 42;\nEND_FUNCTION","FC")]
    [InlineData("SCL","FUNCTION_BLOCK \"Demo\"\nBEGIN\nEND_FUNCTION_BLOCK","FB")]
    [InlineData("DB","DATA_BLOCK \"Demo\"\nVAR\nSample:Int;\nEND_VAR\nBEGIN\nEND_DATA_BLOCK","GlobalDB")]
    [InlineData("UDT","TYPE \"Demo\"\nSTRUCT\nValue : Int;\nEND_STRUCT;\nEND_TYPE","PlcStruct")]
    public void SourceOptionsBindOneDeclarationAndExactGroup(string lang,string code,string kind)
    {
        var placement=SourcePlacement.Create(lang,code,false,true,"Samples/Area1");
        Assert.Equal("Demo",placement.Name);
        Assert.Equal(kind,placement.Kind);
        Assert.True(placement.Matches(code.Replace("\n","\r\n   ")));
        Assert.False(placement.Matches(code.Replace("Demo","Other")));
        Assert.ThrowsAny<Exception>(()=>SourcePlacement.Create(lang,code+"\n"+code,false,true,"Group"));
        Assert.ThrowsAny<Exception>(()=>SourcePlacement.Create(lang,code,true,true,"Group"));
        foreach(var bad in new[]{"./Bad","Duplicate//Child","../Escape","A/B/","A\\B"})
            Assert.ThrowsAny<Exception>(()=>SourcePlacement.Create(lang,code,false,true,bad));
    }
    [Fact]
    public void ArchiveGuardRequiresOneTopLevelProjectAndIdentity()
    {
        var dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N")));
        try
        {
            string Create(params string[] names)
            {
                string path=Path.Combine(dir.FullName,Guid.NewGuid().ToString("N")+".zap16");
                using(var z=ZipFile.Open(path,ZipArchiveMode.Create))
                    foreach(string name in names) using(var s=z.CreateEntry(name).Open()) s.WriteByte(7);
                return path;
            }
            string ok=Create("test.ap16","System/PEData.plf");
            string hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(ok)));
            V16Archive.Verify(ok,hash);
            string native=Create("S71200.zap16.ap16","System\\PEData.plf","IM\\Test.bin");
            V16Archive.Verify(native,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(native))));
            Assert.ThrowsAny<Exception>(()=>{using var regular=TransferZip.Open(native);});
            Assert.ThrowsAny<Exception>(()=>V16Archive.Verify(ok,new string('0',64)));
            foreach(string path in new[]{Create("../test.ap16","System/PEData.plf"),Create("a.ap16","b.ap16","System/PEData.plf"),
                Create("project.ap17","System/PEData.plf"),Create("project.ap16"),Create("x.ap16","System/PEData.plf","../escape"),
                Create("x.ap16","System\\PEData.plf","..\\escape"),Create("x.ap16","System\\PEData.plf","system/PEData.plf")})
                Assert.ThrowsAny<Exception>(()=>V16Archive.Verify(path,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))));
        }
        finally { dir.Delete(true); }
    }
    [Fact]
    public void TextListAcceptsV16AndRequiresExactProfile()
    {
        var xml = NativeXmlValidationTests.NativeFixture().Replace("V15.1","V16");
        byte[] bytes = Encoding.UTF8.GetBytes(xml);
        Assert.True(NativeXmlValidation.Analyze(bytes,"V16",true).CanPublish);
        Assert.False(NativeXmlValidation.Analyze(bytes,"V15.1",true).CanPublish);
        Assert.False(NativeXmlValidation.Analyze(Encoding.UTF8.GetBytes(xml.Replace("<body>","<x>").Replace("</body>","</x>")),"V16",true).CanPublish);
        var input = new ClassicDeltaValidation { BeforeXml=xml, CandidateXml=xml, ExpectedBeforeFingerprint=new TextListDocument(xml).Fingerprint, TargetVersion="V16" };
        Assert.True(ClassicTextListValidation.Delta(input).GetProperty("validation").GetProperty("canPublish").GetBoolean());
        input.CandidateXml = xml.Replace("V16","V15.1");
        Assert.False(ClassicTextListValidation.Delta(input).GetProperty("validation").GetProperty("canPublish").GetBoolean());
        Assert.Throws<NotSupportedException>(() => TextListDocument.RequireNativeStructureSupport(new Version(16,0),new[]{new ClassicTextListChange { Action="removeTranslation" }}));
    }
    private static string Edit(string xml, object[] networks, object[]? declarations = null) =>
        LadV16Operations.Run("edit_lad_v16",ExtensionWire.Json(new { xml, expectedSha256=TextListDocument.Hash(xml),
            networks, declarations=declarations ?? Array.Empty<object>() })).GetProperty("xml").GetString()!;
    [Fact]
    public void NetworkTextAndInterfaceAreBoundToOldValues()
    {
        string xml=LadV16Tests.Sample().Replace("<Sections/>","<Sections xmlns='http://www.siemens.com/automation/Openness/SW/Interface/v4'><Section Name='Input'/><Section Name='Temp'/></Sections>");
        var changes=new object[]{new {networkId="A", texts=new[]{new {field="Title",culture="zh-CN",expectedText="模板网络",text="标题"},
            new {field="Comment",culture="zh-CN",expectedText="",text="A < B & 说明"}}}};
        var result=Edit(xml,changes,new object[]{new {action="add",section="Input",name="Permit",dataType="Bool"}});
        Assert.Contains("标题",result);
        Assert.Contains("A &lt; B &amp; 说明",result);
        Assert.Contains("Permit",result);
        Assert.Throws<InvalidOperationException>(()=>Edit(result,changes));
        Assert.Throws<InvalidOperationException>(()=>Edit(result,Array.Empty<object>(),new object[]{new {action="remove",section="Input",name="Permit",expectedDataType="Int"}}));
    }
    [Fact]
    public void OnlyLiteralArrayIndexCanChange()
    {
        var xml=LadV16Tests.Sample().Replace("<Component Name='Start'/>","<Component Name='Start' AccessModifier='Array'><Access Scope='LiteralConstant'><Constant><ConstantValue>1</ConstantValue></Constant></Access></Component>");
        var changes=new object[]{new {networkId="A",indices=new[]{new {accessUid="21",component=0,dimension=0,expectedValue=1,value=2}}}};
        string result=Edit(xml,changes);
        Assert.Contains(">2</ConstantValue>",result);
        Assert.Throws<InvalidOperationException>(()=>Edit(result,changes));
        Assert.ThrowsAny<Exception>(()=>Edit(xml.Replace("LiteralConstant","LocalVariable"),changes));
    }

    [Fact]
    public void SourcePlacementSupportsBlockCommentsRealWorldNamesAndV16HeaderAttributes()
    {
        string code = "(* 块头注释 *)\nFUNCTION_BLOCK \"1 - Outputs\"\nVAR_INPUT\n  Enable : Bool; (* 行内注释 *)\nEND_VAR\nBEGIN\n  // 字符串中的 (* 不应被误剥离 *)\n  #Enable := #Enable;\nEND_FUNCTION_BLOCK";
        var placement = SourcePlacement.Create("SCL", code, false, true, "Area 1/Sub-2");
        Assert.Equal("1 - Outputs", placement.Name);
        Assert.Equal("FB", placement.Kind);

        // 博途回读常自动补写 { S7_Optimized_Access := 'TRUE' } 与 VERSION : 0.1
        string readback = "FUNCTION_BLOCK \"1 - Outputs\"\n{ S7_Optimized_Access := 'TRUE' }\nVERSION : 0.1\nVAR_INPUT\n  Enable : Bool;\nEND_VAR\nBEGIN\n  #Enable := #Enable;\nEND_FUNCTION_BLOCK";
        Assert.True(placement.Matches(readback));
        // 实质属性变更（非优化访问或不同版本号）仍严格拒绝
        Assert.False(placement.Matches(readback.Replace("'TRUE'", "'FALSE'")));
        Assert.False(placement.Matches(readback.Replace("VERSION : 0.1", "VERSION : 1.0")));

        // 其他真实工业命名（数字开头、空格、点号、短横线）
        foreach (string realName in new[] { "01 MainRack", "3 - Prog. 1", "Z_100-Logic" })
        {
            var p = SourcePlacement.Create("SCL", "FUNCTION \"" + realName + "\" : Void\nBEGIN\nEND_FUNCTION", false, true, "");
            Assert.Equal(realName, p.Name);
        }

        // 未闭合或孤立块注释必须拒绝
        Assert.Throws<ArgumentException>(() => SourcePlacement.Create("SCL", "(* unclosed\nFUNCTION \"A\" : Void\nBEGIN\nEND_FUNCTION", false, true, ""));
        Assert.Throws<ArgumentException>(() => SourcePlacement.Create("SCL", "FUNCTION \"A\" : Void\n*) BEGIN\nEND_FUNCTION", false, true, ""));
        // 安全源属性硬拦截
        Assert.Throws<InvalidOperationException>(() => SourcePlacement.Create("SCL", "FUNCTION_BLOCK \"Safe\"\n{ S7_Failsafe := 'TRUE' }\nBEGIN\nEND_FUNCTION_BLOCK", false, true, ""));
    }

    [Fact]
    public void V16ArchiveAllowsLargeMemberAbove64MiBAndUnflaggedUtf8Names()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "v16-arc-" + Guid.NewGuid().ToString("N")));
        try
        {
            // 1. 构造含 66 MiB（超 64 MiB XML 上限）System/PEData.plf 的 .zap16（全零流压缩后 < 100 KiB）
            string largeZap = Path.Combine(dir.FullName, "large.zap16");
            using (var z = ZipFile.Open(largeZap, ZipArchiveMode.Create))
            {
                using (var s = z.CreateEntry("LargeProject.ap16").Open()) s.WriteByte(1);
                using (var s = z.CreateEntry("System\\PEData.plf", CompressionLevel.Fastest).Open())
                {
                    byte[] chunk = new byte[1024 * 1024];
                    for (int i = 0; i < 66; i++) s.Write(chunk, 0, chunk.Length);
                }
            }
            string largeHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(largeZap)));
            V16Archive.Verify(largeZap, largeHash);
            // 若调用方把上限设为 64 MiB，则按配置拦截
            Assert.Throws<InvalidDataException>(() => V16Archive.Verify(largeZap, largeHash, 64L * 1024 * 1024));
            // 普通传递包（tiaArchive=false）依然受 64 MiB 单成员墙限制
            Assert.ThrowsAny<Exception>(() => { using var _ = TransferZip.Open(largeZap); });

            // 2. 构造含未置 UTF-8 标志 (0x800) 的中文条目名归档，验证 V16Archive 可受控校验而 TransferZip.Open 拒绝
            string zhZap = Path.Combine(dir.FullName, "zh.zap16");
            using (var z = ZipFile.Open(zhZap, ZipArchiveMode.Create))
            {
                using (var s = z.CreateEntry("项目.ap16").Open()) s.WriteByte(1);
                using (var s = z.CreateEntry("System/PEData.plf").Open()) s.WriteByte(2);
            }
            // 手工清除所有条目的 0x800 通用位标志，模拟旧打包工具
            byte[] raw = File.ReadAllBytes(zhZap);
            for (int i = 0; i <= raw.Length - 10; i++)
            {
                uint sig = BitConverter.ToUInt32(raw, i);
                if (sig == 0x04034b50 && i + 8 <= raw.Length) { raw[i + 7] &= unchecked((byte)~0x08); }
                else if (sig == 0x02014b50 && i + 10 <= raw.Length) { raw[i + 9] &= unchecked((byte)~0x08); }
            }
            File.WriteAllBytes(zhZap, raw);
            string zhHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(raw));
            V16Archive.Verify(zhZap, zhHash);
            Assert.Throws<NotSupportedException>(() => { using var _ = TransferZip.Open(zhZap); });
        }
        finally { dir.Delete(true); }
    }
}
