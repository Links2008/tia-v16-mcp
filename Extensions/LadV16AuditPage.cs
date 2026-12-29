using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    // All lists share a cursor. The verdict and totals are derived from the complete selection.
    internal static class LadV16AuditPage
    {
        internal static object HashSchema => new {
            type = "string", pattern = "^[0-9a-fA-F]{64}$",
            description = "续页时传回首页 selectionSha256，确保点表、工程资料、映射和范围一致。"
        };

        internal static string Pin(JsonElement args, object selection,
            IEnumerable<LadV16CrossReferences.ParsedResource> indexed,
            IEnumerable<LadV16CrossReferences.Resource> supplied,
            IDictionary<string, string> mappings, string[] limitations)
        {
            // The audits traverse resources in canonical device/path order before calculating the pin.
            var pin = TextListDocument.Hash(JsonSerializer.Serialize(new {
                selection,
                indexed = indexed.Select(r => new { r.DeviceId, r.Path, r.Sha256 }),
                supplied = supplied.Select(r => new { r.DeviceId, r.Path, sha256 = TextListDocument.Hash(r.Xml) }),
                mappings = mappings.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => new { k.Key, k.Value }),
                limitations
            }, ExtensionWire.Options));
            return VerifyPin(args, pin);
        }

        internal static string VerifyPin(JsonElement args, string pin)
        {
            if (args.TryGetProperty("expectedSelectionSha256", out var expected) &&
                (expected.ValueKind != JsonValueKind.String || !string.Equals(expected.GetString(), pin, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("expectedSelectionSha256 不匹配。工程、点表、映射或核对范围已变化，请从 offset=0 重新读取。");
            return pin;
        }

        internal static JsonElement Render(int offset, int requested, int largest, Func<int, object, JsonElement> render)
        {
            int take = requested;
            while (true)
            {
                bool hasMore = (long)offset + take < largest;
                var result = render(take, new {
                    offset, maxItems = take, requestedMaxItems = requested, payloadLimited = take < requested,
                    hasMore, nextOffset = hasMore ? (int?)(offset + take) : null
                });
                if (Encoding.UTF8.GetByteCount(result.GetRawText()) <= 896 * 1024) return result;
                if (take == 1)
                    throw new ArgumentException("单条核对结果过大。请核对异常长字段、减小工程范围，或关闭 includeHtmlReport。");
                take = Math.Max(1, take / 2);
            }
        }
    }
}
