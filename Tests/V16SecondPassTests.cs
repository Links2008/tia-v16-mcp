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
}
