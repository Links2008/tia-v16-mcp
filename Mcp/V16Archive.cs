using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace SiemensMCPServer.Mcp
{
    internal static class V16Archive
    {
        internal static void Verify(string path, string expectedSha256, long maxArchiveBytes = 0)
        {
            long limit = maxArchiveBytes > 0 ? maxArchiveBytes : 2048L * 1024 * 1024;
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path) ||
                !string.Equals(Path.GetExtension(path),".zap16",StringComparison.OrdinalIgnoreCase) ||
                expectedSha256 == null || !Regex.IsMatch(expectedSha256,@"\A[0-9a-fA-F]{64}\z"))
                throw new ArgumentException("Supply an absolute .zap16 path and its SHA-256.");
            using var input = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if (input.Length > limit) throw new InvalidDataException("Archive exceeds the configured Safeguards MaxTiaArchiveMiB limit.");
            using var sha = SHA256.Create();
            if (!string.Equals(BitConverter.ToString(sha.ComputeHash(input)).Replace("-",""),expectedSha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive SHA-256 mismatch.");
            using var archive = new TransferZip.Reader(path, tiaArchive: true, maxArchiveBytes: limit);
            var projects = archive.Inventory.Where(f=>f.Path.EndsWith(".ap16",StringComparison.OrdinalIgnoreCase)).ToArray();
            if (projects.Length!=1 || projects[0].Path.Contains('/') || projects[0].Bytes==0 ||
                !archive.Inventory.Any(f=>f.Path.Equals("System/PEData.plf",StringComparison.OrdinalIgnoreCase) && f.Bytes>0))
                throw new InvalidDataException("Expected a single V16 project archive.");
        }
    }
}
