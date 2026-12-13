using System;
using System.IO;
using System.Linq;
using System.Text;
using SiemensMCPServer;
using SiemensMCPServer.Mcp;
using Xunit;

public sealed class TransferBatchRegressionTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "transfer-batch-" + Guid.NewGuid().ToString("N"));
    public TransferBatchRegressionTests() { Directory.CreateDirectory(root); }
    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
    private string Batch()
    {
        string source = Path.Combine(root, "source"); Directory.CreateDirectory(source);
        for (int i = 0; i < 160; i++)
        {
            string directory = Path.Combine(source, "objects", i.ToString("D5"), "native"); Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "resource.scl"), "FUNCTION \"FC_" + i + "\" : Void\nBEGIN\n// 中文\nEND_FUNCTION", new UTF8Encoding(false));
        }
        File.WriteAllText(Path.Combine(source, "resource.xml"), "<Document><Name>中文</Name></Document>", new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(source, "payload.bin"), new byte[] { 0, 255, 10, 17 });
        return source;
    }
    [Fact] public void BatchCopyPreservesEveryByteAndDeterministicInventory()
    {
        string source = Batch(), target = Path.Combine(root, "copy");
        var before = TransferFiles.Inventory(source); TransferFiles.Copy(source, target);
        Assert.Equal(162, before.Length);
        Assert.Equal(TransferFiles.Hash(before), TransferFiles.Hash(TransferFiles.Inventory(target)));
        Assert.All(before, file => Assert.Equal(file.Sha256, TextListDocument.Hash(File.ReadAllBytes(Path.Combine(target, file.Path)))));
    }
    [Fact] public void EveryInventoryObservesChangedAddedAndDeletedFiles()
    {
        string source = Batch(); string before = TransferFiles.Hash(TransferFiles.Inventory(source));
        File.AppendAllText(Path.Combine(source, "objects", "00159", "native", "resource.scl"), "\n// changed");
        Assert.NotEqual(before, TransferFiles.Hash(TransferFiles.Inventory(source)));
        File.Delete(Path.Combine(source, "payload.bin")); File.WriteAllText(Path.Combine(source, "new.bin"), "new");
        var files = TransferFiles.Inventory(source);
        Assert.DoesNotContain(files, f => f.Path == "payload.bin"); Assert.Contains(files, f => f.Path == "new.bin");
    }
    [Fact] public void BatchCopyNeverOverwritesAnExistingDestination()
    {
        string source = Batch(), target = Path.Combine(root, "copy");
        string occupied = Path.Combine(target, "objects", "00080", "native", "resource.scl");
        Directory.CreateDirectory(Path.GetDirectoryName(occupied)!); File.WriteAllText(occupied, "keep-existing");
        Assert.Throws<IOException>(() => TransferFiles.Copy(source, target));
        Assert.Equal("keep-existing", File.ReadAllText(occupied));
    }
    [Theory]
    [InlineData("<!DOCTYPE a [<!ENTITY x SYSTEM 'file:///outside'>]><a>&x;</a>")]
    [InlineData("<?xml version='1.0' encoding='utf8'?><Document/>")]
    [InlineData("<Document>")]
    public void BatchStillRejectsUnsafeOrMalformedXml(string xml)
    {
        string source = Batch(); File.WriteAllText(Path.Combine(source, "resource.xml"), xml, new UTF8Encoding(false));
        Assert.Throws<InvalidDataException>(() => TransferFiles.Inventory(source));
    }
    [Fact] public void SingleFileSizeLimitIsCheckedBeforeReadingPayload()
    {
        string path = Path.Combine(root, "oversized.bin");
        using (var file = File.Create(path)) file.SetLength(64L * 1024 * 1024 + 1);
        Assert.Throws<ArgumentException>(() => TransferFiles.Inventory(root));
    }
    [Fact] public void EmptyAndTooDeepDirectoriesStillFail()
    {
        Assert.Throws<ArgumentException>(() => TransferFiles.Inventory(root));
        string nested = root;
        for (int i = 0; i < 33; i++) { nested = Path.Combine(nested, "d"); Directory.CreateDirectory(nested); }
        File.WriteAllText(Path.Combine(nested, "file.txt"), "bounded");
        Assert.Contains("nesting", Assert.Throws<ArgumentException>(() => TransferFiles.Inventory(root)).Message);
    }
    [Fact] public void JunctionDirectoryIsRejectedBeforeTransfer()
    {
        string outside = Path.Combine(root, "outside"), source = Path.Combine(root, "source");
        Directory.CreateDirectory(outside); Directory.CreateDirectory(source); File.WriteAllText(Path.Combine(outside, "private.txt"), "keep");
        string link = Path.Combine(source, "linked");
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            "/c mklink /J \"" + link + "\" \"" + outside + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = System.Diagnostics.Process.Start(start)!; process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        try { Assert.Throws<ArgumentException>(() => TransferFiles.Inventory(source)); Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "private.txt"))); }
        finally { Directory.Delete(link); }
    }
}
