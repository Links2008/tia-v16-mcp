using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    internal sealed class TransferFile
    {
        public string Path { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Bytes { get; set; }
    }
    internal static class TransferFiles
    {
        private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(i =>
        {
            uint crc = (uint)i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xedb88320 ^ (crc >> 1) : crc >> 1;
            return crc;
        }).ToArray();

        internal static uint UpdateCrc32(uint crc, byte[] bytes, int offset, int length)
        {
            for (int i = offset; i < offset + length; i++)
                crc = CrcTable[(crc ^ bytes[i]) & 255] ^ (crc >> 8);
            return crc;
        }

        internal static void ValidateRelativePath(string relative)
        {
            if (string.IsNullOrEmpty(relative) || System.IO.Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Split('/').Any(p => p == "" || p == "." || p == ".." || p.Contains(':')))
                throw new ArgumentException("Bundle contains an unsafe relative path.");
            foreach (string part in relative.Split('/'))
            {
                string stem = part.Split('.')[0].ToUpperInvariant();
                if (part.Any(c => c < 32 || "<>\"|?*".IndexOf(c) >= 0) || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal)
                    || new[] { "CON", "PRN", "AUX", "NUL" }.Contains(stem) || System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(COM|LPT)[1-9]$"))
                    throw new ArgumentException("Bundle path has an ambiguous or reserved Windows member name.");
            }
        }

        internal static TransferFile[] Inventory(string directory, bool validateXml = true)
        {
            directory = System.IO.Path.GetFullPath(directory);
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
            var files = new List<TransferFile>(); long total = 0;
            Visit(directory, directory, files, ref total, 0, validateXml);
            if (files.Count == 0) throw new ArgumentException("No files to transfer.");
            return files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
        }
        private static void Visit(string root, string directory, List<TransferFile> result, ref long total, int depth, bool validateXml)
        {
            if (depth > 32 || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Linked directories or excessive nesting are not supported.");
            var entries = new DirectoryInfo(directory).GetFileSystemInfos();
            foreach (var file in entries.OfType<FileInfo>().OrderBy(f => f.FullName, StringComparer.Ordinal))
            {
                file.Refresh();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Linked files are not supported.");
                long size = file.Length; total += size;
                if (size > 64 * 1024 * 1024 || total > 512 * 1024 * 1024 || result.Count >= 10000) throw new ArgumentException("Transfer exceeds file/count/size limits.");
                byte[] bytes = File.ReadAllBytes(file.FullName);
                if (bytes.LongLength != size) throw new IOException("Source file length changed during inventory.");
                // 编码、DTD 和 XML 结构校验与哈希使用同一份字节。
                if (validateXml && file.Extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)) NativeXmlValidation.Analyze(bytes).RequirePassed();
                result.Add(new TransferFile { Path = file.FullName.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/'), Bytes = size, Sha256 = TextListDocument.Hash(bytes) });
            }
            foreach (var child in entries.OfType<DirectoryInfo>().OrderBy(f => f.FullName, StringComparer.Ordinal)) Visit(root, child.FullName, result, ref total, depth + 1, validateXml);
        }
        internal static void Copy(string source, string destination)
        {
            var files = Inventory(source);
            Directory.CreateDirectory(destination);
            void CopyFile(TransferFile file)
            {
                string target = System.IO.Path.Combine(destination, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
                File.Copy(System.IO.Path.Combine(source, file.Path), target, false);
            }
            if (files.Length < 64) foreach (var file in files) CopyFile(file);
            else
            {
                // 只并行独立的文件复制；所有复制结束并核对整包后才能进入工程写入。
                var failures = new Exception?[files.Length];
                Parallel.For(0, files.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index => {
                    try { CopyFile(files[index]); } catch (Exception error) { failures[index] = error; }
                });
                var failure = failures.FirstOrDefault(error => error != null);
                if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
            }
            if (Hash(files) != Hash(Inventory(destination))) throw new InvalidOperationException("Source files changed while staging the preview.");
        }
        internal static string Hash(TransferFile[] files) => TextListDocument.Hash(JsonSerializer.Serialize(files, JsonDefaults.Options));
        internal static XDocument Xml(string text)
        {
            using (var reader = XmlReader.Create(new StringReader(text.TrimStart('\uFEFF')), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 * 1024 })) return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        internal static string XmlObjectName(string text)
        {
            var doc = Xml(text);
            return doc.Root?.Elements().Select(e => e.Element("AttributeList")?.Element("Name")?.Value).SingleOrDefault(n => n != null)
                ?? throw new ArgumentException("Expected one native resource with an AttributeList/Name.");
        }
        internal static void ValidateXmlCompanions(string directory)
        {
            // Native classic graphics use external="path" with Windows-relative
            // companion names. Every referenced file must be inside this staged set.
            var files = Inventory(directory);
            var known = new HashSet<string>(files.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var file in files.Where(f => f.Path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
            {
                var document = Xml(NativeXmlValidation.Read(File.ReadAllBytes(System.IO.Path.Combine(directory, file.Path))));
                foreach (var node in document.Descendants().Where(e => string.Equals((string?)e.Attribute("external"), "path", StringComparison.OrdinalIgnoreCase)))
                {
                    string relative = node.Value.Replace('\\', '/');
                    if (node.HasElements || string.IsNullOrEmpty(relative) || System.IO.Path.IsPathRooted(relative)
                        || relative.Contains(':') || relative.Split('/').Any(p => p == "" || p == "." || p == ".."))
                        throw new ArgumentException("Native XML companion must use a safe relative file path inside the staged resource.");
                    string parent = file.Path.Contains('/') ? file.Path.Substring(0, file.Path.LastIndexOf('/') + 1) : "";
                    if (!known.Contains(parent + relative)) throw new FileNotFoundException("Native XML companion is missing from the staged resource: " + relative);
                }
            }
        }
        // Exclude volatile export headers/IDs; retain authored values, open links, sidecars, and file names.
        // 单趟读盘 + 单次 XML 解析 + O(N) 递归空白裁剪，消除原实现的 2 次读盘、3 次 SHA256 与 3 次 XDocument.Load。
        internal static string SemanticHash(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) throw new DirectoryNotFoundException("Transfer directory does not exist.");
            var entries = new List<(string RelPath, string FullPath)>();
            long total = 0;
            CollectFiles(directory, directory, entries, ref total, 0);
            if (entries.Count == 0) throw new ArgumentException("No files to transfer.");
            entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelPath, b.RelPath));

            var parts = new string[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                var fileInfo = new FileInfo(item.FullPath);
                fileInfo.Refresh();
                if ((fileInfo.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Linked files are not supported.");
                long size = fileInfo.Length;
                byte[] bytes = File.ReadAllBytes(item.FullPath);
                if (bytes.LongLength != size) throw new IOException("Source file length changed during semantic hash.");
                if (!item.RelPath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    parts[i] = item.RelPath + ":" + TextListDocument.Hash(bytes);
                    continue;
                }
                var doc = NativeXmlValidation.ReadDocument(bytes);
                if (doc.Root?.Name.LocalName == "Document")
                    foreach (var header in doc.Root.Elements().Where(e => e.Name.LocalName == "DocumentInfo").ToArray()) header.Remove();
                NativeXmlIds.Normalize(doc);
                if (doc.Root != null) StripFormattingWhitespace(doc.Root, false);
                parts[i] = item.RelPath + ":" + doc.ToString(SaveOptions.DisableFormatting);
            }
            return TextListDocument.Hash(string.Join("\n", parts));
        }
        private static void CollectFiles(string root, string directory, List<(string RelPath, string FullPath)> result, ref long total, int depth)
        {
            if (depth > 32 || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Linked directories or excessive nesting are not supported.");
            var entries = new DirectoryInfo(directory).GetFileSystemInfos();
            foreach (var file in entries.OfType<FileInfo>().OrderBy(f => f.FullName, StringComparer.Ordinal))
            {
                file.Refresh();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new ArgumentException("Linked files are not supported.");
                long size = file.Length; total += size;
                if (size > 64 * 1024 * 1024 || total > 512 * 1024 * 1024 || result.Count >= 10000) throw new ArgumentException("Transfer exceeds file/count/size limits.");
                string rel = file.FullName.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                result.Add((rel, file.FullName));
            }
            foreach (var child in entries.OfType<DirectoryInfo>().OrderBy(f => f.FullName, StringComparer.Ordinal))
                CollectFiles(root, child.FullName, result, ref total, depth + 1);
        }
        private static void StripFormattingWhitespace(XElement element, bool insideText)
        {
            bool inText = insideText || element.Name.LocalName == "Text";
            if (!inText && element.HasElements)
            {
                XNode? cur = element.FirstNode;
                while (cur != null)
                {
                    XNode? next = cur.NextNode;
                    if (cur is XText textNode && string.IsNullOrWhiteSpace(textNode.Value)) textNode.Remove();
                    cur = next;
                }
            }
            foreach (var child in element.Elements()) StripFormattingWhitespace(child, inText);
        }
    }
}
