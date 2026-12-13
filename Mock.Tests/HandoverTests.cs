using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Mcp;
using SiemensMCPServer.Mock;
using SiemensMCPServer.Extensions;
using Xunit;

public sealed class HandoverTests : IDisposable
{
    private readonly string root=Path.Combine(Path.GetTempPath(),"handover-test-"+Guid.NewGuid().ToString("N"));
    private string Project => Path.Combine(root,"project.mock-tia.json");
    private static JsonElement Json(object v)=>JsonSerializer.SerializeToElement(v,JsonDefaults.Options);
    private MockSession Open(){var s=new MockSession(root);s.Attach(-16,Project);return s;}
    public void Dispose(){if(Directory.Exists(root))Directory.Delete(root,true);}
    internal string Rewrite(string original,Action<System.Collections.Generic.Dictionary<string,byte[]>> change)
    {
        Directory.CreateDirectory(root);
        var files=new System.Collections.Generic.Dictionary<string,byte[]>();
        using(var archive=System.IO.Compression.ZipFile.OpenRead(original))foreach(var entry in archive.Entries){using var input=entry.Open();using var output=new MemoryStream();input.CopyTo(output);files.Add(entry.FullName,output.ToArray());}
        change(files);
        var manifest=System.Text.Json.Nodes.JsonNode.Parse(files["handover-manifest.json"])!;
        manifest["files"]=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(files.Where(p=>p.Key!="handover-manifest.json").Select(p=>new TransferFile{Path=p.Key,Bytes=p.Value.Length,Sha256=SiemensMCPServer.TextListDocument.Hash(p.Value)}).ToArray(),JsonDefaults.Options));
        files["handover-manifest.json"]=System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString(JsonDefaults.Options));
        string target=Path.Combine(root,Guid.NewGuid().ToString("N")+".zip");
        using(var output=File.Create(target))using(var archive=new System.IO.Compression.ZipArchive(output,System.IO.Compression.ZipArchiveMode.Create))
            foreach(var file in files){using var entry=archive.CreateEntry(file.Key).Open();entry.Write(file.Value,0,file.Value.Length);}
        return target;
    }
    private void Prepare(MockSession s){s.CompilePlc("PLC_1");s.Compile("HMI_1");s.Save(Project);}
    private static void Edit(MockSession s)
    {
        const string path="p:BlockGroup/p:Blocks/n:FC_Main";var read=Json(s.ReadPlcObject("PLC_1",path));
        string old=read.GetProperty("state").GetProperty("attributes").EnumerateArray().Single(a=>a.GetProperty("name").GetString()=="SourceCode").GetProperty("value").GetString()!;
        var p=Json(s.PreviewPlc("edit","PLC_1",path,read.GetProperty("fingerprint").GetString()!,new[]{new EngineeringEdit{Attribute="SourceCode",ExpectedValue=old,NewValue=old+"\n// changed"}},"",null,"",false));
        s.ApplyEngineeringPlan(p.GetProperty("planId").GetString()!,p.GetProperty("candidateSha256").GetString()!);
    }
    [Fact] public void MissingValidationCannotProduceAValidatedPackage()
    {using var s=Open();s.Save(Project);Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));}
    [Fact] public void PackageAndCurrentProjectMatchWithoutChangingState()
    {
        using var s=Open();Prepare(s);string before=Json(s.Status()).GetRawText();
        var p=Json(s.ExportHandover(Project));var v=Json(s.VerifyHandover(p.GetProperty("archivePath").GetString()!,p.GetProperty("sha256").GetString()!,true));
        Assert.True(v.GetProperty("integrityVerified").GetBoolean());Assert.True(v.GetProperty("workspaceMatch").GetBoolean());
        Assert.False(v.GetProperty("nativeCompileVerified").GetBoolean());Assert.Equal(before,Json(s.Status()).GetRawText());
    }
    [Fact] public void ChangedContentRejectsOldEvidenceAndOldPackageWorkspaceMatch()
    {
        using var s=Open();Prepare(s);var p=Json(s.ExportHandover(Project));Edit(s);s.Save(Project);
        Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
        var v=Json(s.VerifyHandover(p.GetProperty("archivePath").GetString()!,p.GetProperty("sha256").GetString()!,true));
        Assert.True(v.GetProperty("integrityVerified").GetBoolean());Assert.False(v.GetProperty("workspaceMatch").GetBoolean());Assert.False(v.GetProperty("ok").GetBoolean());
        Prepare(s);Assert.NotEqual(p.GetProperty("contentVersion").GetString(),Json(s.ExportHandover(Project)).GetProperty("contentVersion").GetString());
    }
    [Fact] public void WrongArchiveHashIsRejected()
    {using var s=Open();Prepare(s);var p=Json(s.ExportHandover(Project));Assert.Throws<InvalidDataException>(()=>s.VerifyHandover(p.GetProperty("archivePath").GetString()!,new string('0',64),false));}
    [Fact] public void OfflineVerificationAfterRestartDoesNotNeedOldSessionEvidence()
    {
        JsonElement p;using(var s=Open()){Prepare(s);p=Json(s.ExportHandover(Project));}
        using var next=Open();var v=Json(next.VerifyHandover(p.GetProperty("archivePath").GetString()!,p.GetProperty("sha256").GetString()!,true));
        Assert.True(v.GetProperty("workspaceMatch").GetBoolean());Assert.Throws<InvalidOperationException>(()=>next.ExportHandover(Project));
    }
    [Theory][InlineData("io.json")][InlineData("hmi-bindings.json")][InlineData("program")][InlineData("validation.json")]
    public void RehashedManifestCannotHideMismatchedMaterials(string member)
    {
        using var s=Open();Prepare(s);var p=Json(s.ExportHandover(Project));
        string changed=Rewrite(p.GetProperty("archivePath").GetString()!,files=>{
            string key=member=="program"?files.Keys.First(k=>k.StartsWith("plc/programs/")):member;
            if(member=="program")files[key]=files[key].Concat(new byte[]{32}).ToArray();
            else {var data=System.Text.Json.Nodes.JsonNode.Parse(files[key])!;if(member=="validation.json")data[0]!["contentVersion"]=new string('0',64);else data["contentVersion"]=new string('0',64);files[key]=System.Text.Encoding.UTF8.GetBytes(data.ToJsonString(JsonDefaults.Options));}
        });
        Assert.Throws<InvalidDataException>(()=>s.VerifyHandover(changed,SiemensMCPServer.TextListDocument.Hash(File.ReadAllBytes(changed)),false));
    }
    [Theory][InlineData("extra.txt")][InlineData("../escape.txt")]
    public void ExtraOrUnsafeMembersAreRejectedWithoutExtraction(string member)
    {
        using var s=Open();Prepare(s);var p=Json(s.ExportHandover(Project));
        string changed=Rewrite(p.GetProperty("archivePath").GetString()!,files=>files.Add(member,new byte[]{1}));
        Assert.ThrowsAny<Exception>(()=>s.VerifyHandover(changed,SiemensMCPServer.TextListDocument.Hash(File.ReadAllBytes(changed)),false));
        Assert.False(File.Exists(Path.Combine(root,"escape.txt")));
    }
    [Fact] public void ExternalDiskChangeBlocksExportWithoutOverwriting()
    {
        using var s=Open();Prepare(s);File.AppendAllText(Project," ");byte[] changed=File.ReadAllBytes(Project);
        Assert.Throws<IOException>(()=>s.ExportHandover(Project));Assert.Equal(changed,File.ReadAllBytes(Project));
    }
    [Fact] public void ArchiveOnlyVerificationDoesNotClaimWorkspaceMatchOrSignature()
    {
        using var s=Open();Prepare(s);var first=Json(s.ExportHandover(Project));var second=Json(s.ExportHandover(Project));
        Assert.NotEqual(first.GetProperty("archivePath").GetString(),second.GetProperty("archivePath").GetString());
        var v=Json(s.VerifyHandover(first.GetProperty("archivePath").GetString()!,first.GetProperty("sha256").GetString()!,false));
        Assert.Equal(JsonValueKind.Null,v.GetProperty("workspaceMatch").ValueKind);Assert.False(v.GetProperty("signatureVerified").GetBoolean());
    }
    [Theory][InlineData("io")][InlineData("hmi")]
    public void IoAndHmiChangesAlsoInvalidateValidation(string family)
    {
        using var s=Open();Prepare(s);
        if(family=="io"){
            string collection=MockSamples.PlcTags;var group=Json(s.ReadPlcObject("PLC_1",collection));
            string path=group.GetProperty("state").GetProperty("children")[0].GetProperty("path").GetString()!;
            var doc=System.Xml.Linq.XDocument.Parse(Json(s.ReadPlcResource("PLC_1",path)).GetProperty("xml").GetString()!);
            doc.Descendants("SW.Tags.PlcTag").First().Element("AttributeList")!.Element("LogicalAddress")!.Value="%I1.0";
            var p=Json(s.PreviewPlcXmlImport("PLC_1",collection,group.GetProperty("fingerprint").GetString()!,doc.ToString(),true));
            s.ApplyEngineeringPlan(p.GetProperty("planId").GetString()!,p.GetProperty("candidateSha256").GetString()!);
        } else {
            string path="p:ScreenFolder/p:Screens/n:Main";var read=Json(s.ReadEngineeringObject("HMI_1",path));
            string old=read.GetProperty("state").GetProperty("attributes").EnumerateArray().Single(a=>a.GetProperty("name").GetString()=="BackColor").GetProperty("value").GetString()!;
            var p=Json(s.PreviewEngineering("edit","HMI_1",path,read.GetProperty("fingerprint").GetString()!,new[]{new EngineeringEdit{Attribute="BackColor",ExpectedValue=old,NewValue=(int.Parse(old)+1).ToString()}},"",null,"",false));
            s.ApplyEngineeringPlan(p.GetProperty("planId").GetString()!,p.GetProperty("candidateSha256").GetString()!);
        }
        s.Save(Project);Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
    [Fact] public void FailedCompileRecordCannotBeExported()
    {
        Directory.CreateDirectory(root);var state=MockSamples.CreateProject();
        var block=state.Resources.First(r=>r.TargetId=="PLC_1"&&r.Format=="xml"&&r.NativeType.StartsWith("Siemens.Engineering.SW.Blocks."));
        var xml=System.Xml.Linq.XDocument.Parse(block.Content);
        xml.Descendants(LadV16Document.Flg+"Access").First(a=>(string?)a.Attribute("Scope")=="GlobalVariable").Descendants(LadV16Document.Flg+"Component").First().SetAttributeValue("Name","MissingInput");
        block.Content=xml.ToString();
        File.WriteAllText(Project,JsonSerializer.Serialize(state,JsonDefaults.Options));
        using var s=Open();var result=Json(s.CompilePlc("PLC_1"));
        Assert.True(result.GetProperty("errors").GetInt32()>0);s.Compile("HMI_1");s.Save(Project);
        Assert.Throws<InvalidOperationException>(()=>s.ExportHandover(Project));
    }
}
