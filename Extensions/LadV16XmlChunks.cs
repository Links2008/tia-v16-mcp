using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    // Always generate and validate the complete table first. Chunking is a transport option only.
    internal static class LadV16XmlChunks
    {
        public static object IndexSchema => new {
            type = "integer", minimum = 0,
            description = "大表从 xmlChunkIndex=0 开始，按 xmlChunk.nextIndex 继续。分段响应不含可单独导入的 xml。"
        };
        public static object HashSchema => new {
            type = "string", pattern = "^[0-9a-fA-F]{64}$",
            description = "后续分段必须携带首段返回的整表 sha256，防止拼接不同版本。"
        };

        public static JsonElement Generate(JsonElement args, Func<JsonElement, JsonElement> build)
        {
            bool chunked = args.TryGetProperty("xmlChunkIndex", out var requested);
            bool pinned = args.TryGetProperty("expectedXmlSha256", out var expected);
            if (!chunked && !pinned) return build(args);
            int index = 0;
            if (chunked && (requested.ValueKind != JsonValueKind.Number || !requested.TryGetInt32(out index) || index < 0))
                throw new ArgumentException("xmlChunkIndex 必须是从 0 开始的非负整数。");
            if (index > 0 && !pinned)
                throw new ArgumentException("请先获取 xmlChunkIndex=0，再将整表 sha256 作为 expectedXmlSha256 传回。");
            if (pinned && (expected.ValueKind != JsonValueKind.String || expected.GetString()!.Length != 64 ||
                !expected.GetString()!.All(Uri.IsHexDigit)))
                throw new ArgumentException("expectedXmlSha256 应为 64 位十六进制整表指纹。");
            var clean = args.EnumerateObject().Where(p => p.Name != "xmlChunkIndex" && p.Name != "expectedXmlSha256")
                .ToDictionary(p => p.Name, p => p.Value);
            if (clean.Count + (chunked ? 1 : 0) + (pinned ? 1 : 0) != args.EnumerateObject().Count())
                throw new ArgumentException("Duplicate XML chunk parameter.");
            var result = build(ExtensionWire.Json(clean));
            if (!result.TryGetProperty("xml", out var content) || content.ValueKind != JsonValueKind.String)
            {
                if (pinned) throw new ArgumentException("当前选择已无 XML 候选，请重新检查输入并从第 0 段开始。");
                return result; // Preserve the explanations for inaccessible or unsupported declarations.
            }
            if (pinned && !string.Equals(result.GetProperty("sha256").GetString(), expected.GetString(), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("XML 已变化，expectedXmlSha256 不匹配。请丢弃旧分段并从 xmlChunkIndex=0 重新开始。");
            if (!chunked) return result;

            string xml = content.GetString()!;
            var boundaries = Boundaries(xml);
            int count = boundaries.Count - 1;
            if (index >= count) throw new ArgumentException("xmlChunkIndex 超出范围。当前整表有效范围为 0.." + (count - 1) + "。");
            string text = xml.Substring(boundaries[index], boundaries[index + 1] - boundaries[index]);
            var output = result.EnumerateObject().Where(p => p.Name != "xml").ToDictionary(p => p.Name, p => p.Value);
            output.Add("xmlChunk", ExtensionWire.Json(new {
                index, count, nextIndex = index + 1 < count ? (int?)(index + 1) : null,
                text, chunkSha256 = TextListDocument.Hash(text), totalUtf8Bytes = Encoding.UTF8.GetByteCount(xml)
            }));
            output["nextStep"] = ExtensionWire.Json("请按 index 顺序原样拼接 xmlChunk.text，使用 UTF-8（无 BOM）校验整表 sha256。禁止单独导入分段。" +
                result.GetProperty("nextStep").GetString());
            return ExtensionWire.Json(output);
        }

        private static List<int> Boundaries(string xml)
        {
            // Account for JSON escaping rather than slicing a UTF-8 stream. Keep surrogate pairs and CRLF intact.
            const int budget = 448 * 1024;
            var starts = new List<int> { 0 };
            int used = 0;
            for (int i = 0; i < xml.Length; i++)
            {
                char c = xml[i];
                bool pair = char.IsSurrogatePair(xml, i) || (c == '\r' && i + 1 < xml.Length && xml[i + 1] == '\n');
                int cost = pair ? 12 : c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9'
                    || " =/,._:-".IndexOf(c) >= 0 ? 1 : 6;
                if (used + cost > budget) { starts.Add(i); used = 0; }
                used += cost;
                if (pair) i++;
            }
            starts.Add(xml.Length);
            return starts;
        }
    }
}
