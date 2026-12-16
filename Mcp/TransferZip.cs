using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SiemensMCPServer.Mcp
{
    // Verify the entire archive without recreating its filesystem hierarchy.
    // Callers read selected logical members; ZIP64/encryption remain unsupported.
    internal static class TransferZip
    {
        private sealed class Member { internal string Name = ""; internal uint Crc, Size, Compressed, Offset; internal ushort Flags, Method; internal byte[] RawName = Array.Empty<byte>(); }
        internal sealed class Reader : IDisposable
        {
            private readonly FileStream stream;
            private readonly ZipArchive zip;
            private readonly Member[] members;
            private readonly Dictionary<string, int> byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private readonly Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            internal TransferFile[] Inventory { get; }
            internal int MemberCount => members.Length;
            internal Reader(string archive, bool tiaArchive = false, long maxArchiveBytes = 0)
            {
                stream = File.OpenRead(archive);
                try
                {
                    members = Parse(stream, tiaArchive, maxArchiveBytes, out var entryNameEncoding);
                    stream.Position = 0; zip = new ZipArchive(stream, ZipArchiveMode.Read, true, entryNameEncoding);
                    if (zip.Entries.Count != members.Length) throw new InvalidDataException("ZIP reader member count mismatch.");
                    var files = new List<TransferFile>();
                    for (int i = 0; i < members.Length; i++)
                    {
                        var member = members[i]; var entry = zip.Entries[i];
                        string logicalName = tiaArchive ? entry.FullName.Replace('\\','/') : entry.FullName;
                        if (entry.Length != member.Size || entry.CompressedLength != member.Compressed || logicalName != member.Name) throw new InvalidDataException("ZIP member metadata mismatch.");
                        if (member.Name.EndsWith("/", StringComparison.Ordinal))
                        {
                            if (member.Size != 0 || member.Crc != 0) throw new InvalidDataException("ZIP directory contains data or an invalid empty CRC.");
                            continue;
                        }
                        byName.Add(member.Name, i);
                        string hash = Verify(i);
                        hashes.Add(member.Name, hash);
                        files.Add(new TransferFile { Path = member.Name, Bytes = member.Size, Sha256 = hash });
                    }
                    if (files.Count == 0) throw new InvalidDataException("ZIP contains no files.");
                    Inventory = files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
                }
                catch { zip?.Dispose(); stream.Dispose(); throw; }
            }
            private string Verify(int index, Stream? destination = null)
            {
                var member = members[index];
                using (var input = zip.Entries[index].Open())
                using (var sha = SHA256.Create())
                {
                    var buffer = new byte[81920]; long bytes = 0; uint crc = uint.MaxValue; int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        bytes += read;
                        if (bytes > member.Size) throw new InvalidDataException("ZIP member exceeds declared length.");
                        crc = TransferFiles.UpdateCrc32(crc, buffer, 0, read);
                        sha.TransformBlock(buffer, 0, read, buffer, 0);
                        destination?.Write(buffer, 0, read);
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    if (bytes != member.Size || (crc ^ uint.MaxValue) != member.Crc) throw new InvalidDataException("ZIP member CRC or length mismatch: " + member.Name);
                    return BitConverter.ToString(sha.Hash!).Replace("-", "").ToLowerInvariant();
                }
            }
            internal byte[] Read(string relative)
            {
                TransferBundle.ValidateRelativePath(relative);
                if (!byName.TryGetValue(relative, out int index)) throw new FileNotFoundException("Required archive member is missing: " + relative);
                using (var output = new MemoryStream((int)members[index].Size))
                {
                    if (Verify(index, output) != hashes[relative]) throw new InvalidDataException("Archive member changed after source inventory: " + relative);
                    return output.ToArray();
                }
            }
            public void Dispose() { zip.Dispose(); stream.Dispose(); }
        }
        internal static Reader Open(string archive) => new Reader(archive);
        internal static void Extract(string archive, string destination)
        {
            if (Directory.Exists(destination) || File.Exists(destination)) throw new IOException("Extraction destination must be new.");
            using (var source = Open(archive))
            {
                Directory.CreateDirectory(destination);
                foreach (var file in source.Inventory)
                {
                    string target = TransferBundle.SafePath(destination, file.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write))
                    {
                        byte[] bytes = source.Read(file.Path); output.Write(bytes, 0, bytes.Length);
                    }
                }
            }
        }
        private static Encoding? GetStrictLegacyEncoding()
        {
            if (Encoding.Default.CodePage == Encoding.UTF8.CodePage) return null;
            try { return Encoding.GetEncoding(Encoding.Default.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
            catch { return null; }
        }
        private static Member[] Parse(FileStream stream, bool tiaArchive, long maxArchiveBytes, out Encoding? entryNameEncoding)
        {
            entryNameEncoding = null;
            long archiveLimit = tiaArchive ? (maxArchiveBytes > 0 ? maxArchiveBytes : 2048L * 1024 * 1024) : 600L * 1024 * 1024;
            long totalLimit = tiaArchive ? archiveLimit : 512L * 1024 * 1024;
            long memberLimit = tiaArchive ? Math.Min(archiveLimit, 1024L * 1024 * 1024) : NativeXmlValidation.MaximumBytes;
            int maxMembers = tiaArchive ? 50000 : 10000;
            var strictUtf8 = new UTF8Encoding(false, true);

            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                if (stream.Length < 22 || stream.Length > archiveLimit) throw new InvalidDataException("ZIP size is outside the supported bound.");
                stream.Position = Math.Max(0, stream.Length - 65557); long tailOffset = stream.Position;
                byte[] tail = reader.ReadBytes((int)(stream.Length - stream.Position)); int end = -1;
                for (int i = tail.Length - 22; i >= 0; i--)
                    if (BitConverter.ToUInt32(tail, i) == 0x06054b50 && i + 22 + BitConverter.ToUInt16(tail, i + 20) == tail.Length) { end = i; break; }
                if (end < 0) throw new InvalidDataException("ZIP end record is missing or truncated.");
                ushort count = BitConverter.ToUInt16(tail, end + 10);
                uint centralSize = BitConverter.ToUInt32(tail, end + 12), centralOffset = BitConverter.ToUInt32(tail, end + 16);
                if (BitConverter.ToUInt16(tail, end + 4) != 0 || BitConverter.ToUInt16(tail, end + 6) != 0
                    || BitConverter.ToUInt16(tail, end + 8) != count || count == ushort.MaxValue || centralOffset == uint.MaxValue || centralSize == uint.MaxValue)
                    throw new NotSupportedException("ZIP64 and multi-disk archives are unsupported.");
                if (count == 0 || count > maxMembers || (long)centralOffset + centralSize != tailOffset + end) throw new InvalidDataException("ZIP directory bounds/count are inconsistent.");
                stream.Position = centralOffset; var members = new List<Member>(); long total = 0;
                bool hasUnflaggedNonAscii = false;
                for (int i = 0; i < count; i++)
                {
                    if (reader.ReadUInt32() != 0x02014b50) throw new InvalidDataException("Invalid ZIP central record.");
                    reader.ReadUInt16(); reader.ReadUInt16();
                    var m = new Member { Flags = reader.ReadUInt16(), Method = reader.ReadUInt16() };
                    reader.ReadUInt32(); m.Crc = reader.ReadUInt32(); m.Compressed = reader.ReadUInt32(); m.Size = reader.ReadUInt32();
                    ushort nameSize = reader.ReadUInt16(), extra = reader.ReadUInt16(), comment = reader.ReadUInt16(), disk = reader.ReadUInt16();
                    reader.ReadUInt16(); uint attributes = reader.ReadUInt32(); m.Offset = reader.ReadUInt32(); m.RawName = reader.ReadBytes(nameSize);
                    if (m.RawName.Length != nameSize || nameSize == 0 || disk != 0 || (m.Flags & 1) != 0 || (m.Method != 0 && m.Method != 8)
                        || m.Size == uint.MaxValue || m.Compressed == uint.MaxValue || (attributes >> 16 & 0xf000) == 0xa000)
                        throw new NotSupportedException("Unsupported ZIP encryption, compression, link or ZIP64 entry.");
                    if ((m.Flags & 0x800) == 0 && m.RawName.Any(b => b > 127))
                    {
                        if (!tiaArchive) throw new NotSupportedException("Non-ASCII ZIP names require the UTF-8 flag.");
                        hasUnflaggedNonAscii = true;
                    }
                    if (m.Size > memberLimit || (total += m.Size) > totalLimit)
                        throw new InvalidDataException("ZIP has duplicate names or exceeds transfer bounds.");
                    members.Add(m); stream.Position += extra + comment;
                    if (stream.Position > (long)centralOffset + centralSize) throw new InvalidDataException("Truncated ZIP directory.");
                }
                if (stream.Position != (long)centralOffset + centralSize) throw new InvalidDataException("ZIP directory member count mismatch.");

                // 针对 TIA .zap16 归档，若存在未置 0x800 标志的非 ASCII 条目名，优先尝试严格 UTF-8，
                // 失败时回退到系统本地 ANSI 代码页（例如中文 Windows 的 GBK/CP936），再统一执行严格相对路径穿越校验。
                Encoding? unflaggedDecoder = null;
                if (hasUnflaggedNonAscii)
                {
                    bool allStrictUtf8 = true;
                    foreach (var m in members)
                    {
                        if ((m.Flags & 0x800) == 0 && m.RawName.Any(b => b > 127))
                        {
                            try { _ = strictUtf8.GetString(m.RawName); }
                            catch (DecoderFallbackException) { allStrictUtf8 = false; break; }
                        }
                    }
                    if (allStrictUtf8)
                    {
                        unflaggedDecoder = strictUtf8;
                        entryNameEncoding = strictUtf8;
                    }
                    else
                    {
                        unflaggedDecoder = GetStrictLegacyEncoding()
                            ?? throw new NotSupportedException("Non-ASCII ZIP names require the UTF-8 flag or a matching local code page.");
                        // net48 上 ZipArchive 传 null 时对 0x800 条目用 UTF-8、对非 0x800 条目用 Encoding.Default，恰好一致。
                        entryNameEncoding = null;
                    }
                }

                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in members)
                {
                    if ((m.Flags & 0x800) != 0) m.Name = strictUtf8.GetString(m.RawName);
                    else if (m.RawName.Any(b => b > 127)) m.Name = unflaggedDecoder!.GetString(m.RawName);
                    else m.Name = Encoding.ASCII.GetString(m.RawName);
                    // Siemens V16 writes Windows separators. Normalize before path and duplicate checks,
                    // but still compare the local and central names byte for byte below.
                    if (tiaArchive) m.Name = m.Name.Replace('\\', '/');
                    string relative = m.Name.EndsWith("/", StringComparison.Ordinal) ? m.Name.Substring(0, m.Name.Length - 1) : m.Name;
                    TransferBundle.ValidateRelativePath(relative);
                    if (relative.Split('/').Length > 32 || !names.Add(relative))
                        throw new InvalidDataException("ZIP has duplicate names or exceeds transfer bounds.");
                }
                foreach (var m in members)
                {
                    stream.Position = m.Offset;
                    if (reader.ReadUInt32() != 0x04034b50) throw new InvalidDataException("Missing local ZIP header.");
                    reader.ReadUInt16(); ushort flags = reader.ReadUInt16(), method = reader.ReadUInt16(); reader.ReadUInt32();
                    uint crc = reader.ReadUInt32(), compressed = reader.ReadUInt32(), size = reader.ReadUInt32();
                    ushort nameSize = reader.ReadUInt16(), extra = reader.ReadUInt16(); byte[] name = reader.ReadBytes(nameSize);
                    if (!name.SequenceEqual(m.RawName) || flags != m.Flags || method != m.Method || ((flags & 8) == 0 && (crc != m.Crc || compressed != m.Compressed || size != m.Size))
                        || stream.Position + extra + m.Compressed > centralOffset) throw new InvalidDataException("ZIP local/central member metadata mismatch.");
                }
                return members.ToArray();
            }
        }
    }
}
