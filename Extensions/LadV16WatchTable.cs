using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 纯内存 TIA Portal V16 监控表（SW.WatchAndForceTables.PlcWatchTable）SimaticML XML 构造器。
    /// 离线与原生模式共用：严禁生成 ForceTable 强制表，仅生成安全的调试监控表候选 XML。
    /// </summary>
    internal static class LadV16WatchTable
    {
        /// <summary>
        /// TIA Portal V16 Openness 实测合法的 PlcWatchAndForceTableDisplayFormat 枚举集合。
        /// </summary>
        private static readonly HashSet<string> AllowedDisplayFormats = new HashSet<string>(StringComparer.Ordinal)
        {
            "Undef", "Any_pointer", "BCD", "Bin", "Bool", "Character", "Character_sequence",
            "Date", "DATE_AND_TIME", "DEC_sequence", "DEC_signed", "DEC_unsigned", "Hex",
            "Block_number", "Octal", "Pointer", "Float", "Counter", "SIMATIC_Time",
            "String", "Time", "TIME_OF_DAY", "Unicode_character", "Unicode_character_sequence", "Unicode_string"
        };

        private static readonly Dictionary<string, string> DisplayFormatAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["BOOL"] = "Bool",
            ["BIN"] = "Bin",
            ["BINARY"] = "Bin",
            ["HEX"] = "Hex",
            ["DEC"] = "DEC_signed",
            ["INT"] = "DEC_signed",
            ["DINT"] = "DEC_signed",
            ["DEC_SIGNED"] = "DEC_signed",
            ["UINT"] = "DEC_unsigned",
            ["UDINT"] = "DEC_unsigned",
            ["DEC_UNSIGNED"] = "DEC_unsigned",
            ["FLOAT"] = "Float",
            ["REAL"] = "Float",
            ["LREAL"] = "Float",
            ["FLOATING_POINT"] = "Float",
            ["TIME"] = "Time",
            ["STRING"] = "String",
            ["WSTRING"] = "Unicode_string",
            ["BCD"] = "BCD",
            ["OCTAL"] = "Octal",
            ["CHAR"] = "Character",
            ["DATE"] = "Date",
            ["UNDEF"] = "Undef"
        };

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class WatchEntry
        {
            public string Kind { get; set; } = "tag";
            public string Name { get; set; } = "";
            public string Address { get; set; } = "";
            public string DisplayFormat { get; set; } = "DEC_signed";
            public string Comment { get; set; } = "";
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public string TableName { get; set; } = "";
            [JsonRequired] public WatchEntry[] Entries { get; set; } = Array.Empty<WatchEntry>();
            public string Culture { get; set; } = "zh-CN";
        }

        public static object Schema()
        {
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "tableName", "entries" },
                properties = new
                {
                    xmlChunkIndex = LadV16XmlChunks.IndexSchema, expectedXmlSha256 = LadV16XmlChunks.HashSchema,
                    tableName = new { type = "string", minLength = 1, maxLength = 128, description = "监控表名称（例如 Commissioning_Line1）。" },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN", description = "注释文本语言代码（如 zh-CN 或 en-US）。" },
                    entries = new
                    {
                        type = "array",
                        minItems = 1,
                        maxItems = 512,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            properties = new
                            {
                                kind = new { type = "string", @enum = new[] { "tag", "comment" }, @default = "tag" },
                                name = new { type = "string", maxLength = 512, description = "PLC 变量符号名（如 \"MotorRun\" 或 \"DB1\".Speed）。" },
                                address = new { type = "string", maxLength = 64, description = "可选绝对地址（如 %Q0.0 或 %MW10，未填 name 时必填）。" },
                                displayFormat = new { type = "string", maxLength = 64, @default = "DEC_signed", description = "显示格式（Bool、DEC_signed、DEC_unsigned、Hex、Bin、Float、Time、String 等）。" },
                                comment = new { type = "string", maxLength = 512, description = "条目或分组标题注释。" }
                            }
                        }
                    }
                }
            };
        }

        internal static string NormalizeDisplayFormat(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "DEC_signed";
            string trimmed = raw!.Trim();
            if (AllowedDisplayFormats.Contains(trimmed)) return trimmed;
            if (DisplayFormatAliases.TryGetValue(trimmed, out string? mapped)) return mapped;
            throw new ArgumentException("Unsupported WatchTable displayFormat: " + trimmed);
        }

        internal static (string xml, string sha256, int tagCount, int commentCount) BuildXml(string tableName, WatchEntry[] entries, string culture = "zh-CN")
        {
            if (string.IsNullOrWhiteSpace(tableName) || tableName.Length > 128 || tableName.Any(c => char.IsControl(c) || "\\/:*?\"<>|".IndexOf(c) >= 0))
                throw new ArgumentException("监控表名称不合法（1..128 字符，不含路径非法字符）。");
            if (entries == null || entries.Length == 0 || entries.Length > 512)
                throw new ArgumentException("监控表需要 1..512 条监控或注释条目。");
            string resolvedCulture = string.IsNullOrWhiteSpace(culture) ? "zh-CN" : culture.Trim();
            CultureInfo.GetCultureInfo(resolvedCulture);

            int nextId = 0;
            string NextId() => (nextId++).ToString("X", CultureInfo.InvariantCulture);

            // V16 uses the same multilingual Comment composition on headings and tag rows.
            XElement CommentObject(string text) => new XElement("ObjectList",
                new XElement("MultilingualText",
                    new XAttribute("ID", NextId()),
                    new XAttribute("CompositionName", "Comment"),
                    new XElement("ObjectList",
                        new XElement("MultilingualTextItem",
                            new XAttribute("ID", NextId()),
                            new XAttribute("CompositionName", "Items"),
                            new XElement("AttributeList",
                                new XElement("Culture", resolvedCulture),
                                new XElement("Text", text))))));

            var objectList = new XElement("ObjectList");
            int tagCount = 0, commentCount = 0;

            string rootId = NextId();
            foreach (var entry in entries)
            {
                if (entry == null) throw new ArgumentException("监控表条目不能为 null。");
                string kind = string.IsNullOrWhiteSpace(entry.Kind) ? "tag" : entry.Kind.Trim().ToLowerInvariant();
                if (kind == "comment")
                {
                    if (!string.IsNullOrWhiteSpace(entry.Name) || !string.IsNullOrWhiteSpace(entry.Address))
                        throw new ArgumentException("监控表第 " + (tagCount + commentCount + 1) + " 项为注释行，不能同时指定 name 或 address。");
                    commentCount++;
                    string text = entry.Comment ?? "";
                    if (text.Length > 512) throw new ArgumentException("监控表注释行超过 512 字符。");
                    objectList.Add(new XElement(
                        "SW.WatchAndForceTables.PlcTableCommentEntry",
                        new XAttribute("ID", NextId()),
                        new XAttribute("CompositionName", "Entries"),
                        CommentObject(text)));
                    continue;
                }
                if (kind != "tag") throw new ArgumentException("监控表条目 kind 必须为 tag 或 comment。");

                string sym = (entry.Name ?? "").Trim();
                string addr = (entry.Address ?? "").Trim();
                if (sym.Length == 0 && addr.Length == 0)
                    throw new ArgumentException("监控表 tag 条目至少需要提供 name 或 address。");
                if (sym.Length > 512 || sym.Any(char.IsControl))
                    throw new ArgumentException("监控表符号名称不合法。");
                if (addr.Length > 64 || addr.Any(char.IsControl))
                    throw new ArgumentException("监控表地址不合法。");
                string absolute = addr.Length > 0 ? addr : sym.StartsWith("%", StringComparison.Ordinal) ? sym : "";
                if (absolute.Length > 0 && "IMQEA".IndexOf(char.ToUpperInvariant(absolute.TrimStart('%').FirstOrDefault())) >= 0)
                {
                    if (!LadV16ProductionAudit.TryParseMemoryBitRange(absolute, out _, out _, out _))
                        throw new ArgumentException("监控表第 " + (tagCount + commentCount + 1) + " 项地址不合法 " + absolute + "。请使用明确的位号或字宽，例如 %M0.0 或 %MW10。");
                    if (addr.Length > 0) addr = LadV16Io.NormalizeAddress(addr);
                    else sym = LadV16Io.NormalizeAddress(sym);
                }
                string format = NormalizeDisplayFormat(entry.DisplayFormat);

                var attrs = new XElement("AttributeList");
                if (addr.Length > 0) attrs.Add(new XElement("Address", addr));
                attrs.Add(new XElement("DisplayFormat", format));
                if (sym.Length > 0) attrs.Add(new XElement("Name", sym));

                var rowEl = new XElement(
                    "SW.WatchAndForceTables.PlcWatchTableEntry",
                    new XAttribute("ID", NextId()),
                    new XAttribute("CompositionName", "Entries"),
                    attrs);

                if (!string.IsNullOrWhiteSpace(entry.Comment))
                {
                    if (entry.Comment.Length > 512) throw new ArgumentException("监控表条目注释超过 512 字符。");
                    rowEl.Add(CommentObject(entry.Comment));
                }
                objectList.Add(rowEl);
                tagCount++;
            }

            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("Document",
                    new XElement("Engineering", new XAttribute("version", "V16")),
                    new XElement("SW.WatchAndForceTables.PlcWatchTable",
                        new XAttribute("ID", rootId),
                        new XElement("AttributeList", new XElement("Name", tableName.Trim())),
                        objectList)));

            var sb = new StringBuilder();
            using (var sw = new System.IO.StringWriter(sb))
            {
                doc.Save(sw, SaveOptions.None);
            }
            string xml = sb.ToString();
            if (xml.StartsWith("<?xml version=\"1.0\" encoding=\"utf-16\"?>", StringComparison.OrdinalIgnoreCase))
                xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + xml.Substring("<?xml version=\"1.0\" encoding=\"utf-16\"?>".Length);

            return (xml, TextListDocument.Hash(xml), tagCount, commentCount);
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            var (xml, sha, tagCount, commentCount) = BuildXml(input.TableName, input.Entries, input.Culture);
            return ExtensionWire.Json(new
            {
                ok = true,
                tableName = input.TableName.Trim(),
                tagEntries = tagCount,
                commentEntries = commentCount,
                sha256 = sha,
                xml,
                isForceTable = false,
                nativeCompileVerified = false,
                nextStep = "原生模式使用 plc_create_watch_table，传入完整 entriesJson 并先选择 dryRun=true 预览和核对目标站。",
                note = "已生成标准 V16 SimaticML 监控表候选 XML（仅监控表，不含强制表）。可通过原生 plc_create_watch_table 或博途 Openness 导入。"
            });
        }
    }
}
