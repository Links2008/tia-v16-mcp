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
    /// 纯内存 TIA Portal V16 变量表（SW.Tags.PlcTagTable）SimaticML XML 构造器（build_tag_table_v16）：
    /// 支持从 CSV 点表或 JSON 变量/常量清单直接生成标准 V16 变量表与用户常量 XML，
    /// 并自动复用位级地址解析器拦截重复符号与跨位宽物理地址重叠（如 %MW10 与 %M10.0）。
    /// </summary>
    internal static class LadV16TagTableBuilder
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class TagEntry
        {
            [JsonRequired] public string Name { get; set; } = "";
            public string DataType { get; set; } = "Bool";
            [JsonRequired] public string Address { get; set; } = "";
            public string Comment { get; set; } = "";
            public bool ExternalAccessible { get; set; } = true;
            public bool ExternalVisible { get; set; } = true;
            public bool ExternalWritable { get; set; } = true;
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class ConstantEntry
        {
            [JsonRequired] public string Name { get; set; } = "";
            public string DataType { get; set; } = "Int";
            [JsonRequired] public string Value { get; set; } = "";
            public string Comment { get; set; } = "";
        }

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public string TableName { get; set; } = "";
            public string Culture { get; set; } = "zh-CN";
            public string Csv { get; set; } = "";
            public TagEntry[] Tags { get; set; } = Array.Empty<TagEntry>();
            public ConstantEntry[] Constants { get; set; } = Array.Empty<ConstantEntry>();
            public bool StrictOverlapCheck { get; set; } = true;
        }

        internal sealed class OverlapConflict
        {
            public string Kind { get; set; } = "";
            public string TagA { get; set; } = "";
            public string AddressA { get; set; } = "";
            public string TagB { get; set; } = "";
            public string AddressB { get; set; } = "";
            public string Message { get; set; } = "";
        }

        public static object Schema()
        {
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "tableName" },
                properties = new
                {
                    tableName = new { type = "string", minLength = 1, maxLength = 128, description = "PLC 变量表名称（如 IO_Line1；严禁创建安全 F 变量表）。" },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN", description = "多语言注释区域代码（如 zh-CN / en-US）。" },
                    csv = new { type = "string", maxLength = 2 * 1024 * 1024, description = "可选 CSV 变量清单（支持逗号/分号/制表符及中英文表头：符号/变量名、地址、数据类型、注释）。" },
                    tags = new
                    {
                        type = "array",
                        maxItems = 2048,
                        description = "可选 JSON 变量条目列表（可与 csv 或 constants 配合使用）。",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "name", "address" },
                            properties = new
                            {
                                name = new { type = "string", minLength = 1, maxLength = 128 },
                                dataType = new { type = "string", maxLength = 128, @default = "Bool" },
                                address = new { type = "string", minLength = 1, maxLength = 64 },
                                comment = new { type = "string", maxLength = 512 },
                                externalAccessible = new { type = "boolean", @default = true },
                                externalVisible = new { type = "boolean", @default = true },
                                externalWritable = new { type = "boolean", @default = true }
                            }
                        }
                    },
                    constants = new
                    {
                        type = "array",
                        maxItems = 512,
                        description = "可选用户常量列表（SW.Tags.PlcUserConstant）。",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "name", "value" },
                            properties = new
                            {
                                name = new { type = "string", minLength = 1, maxLength = 128 },
                                dataType = new { type = "string", maxLength = 64, @default = "Int" },
                                value = new { type = "string", minLength = 1, maxLength = 256 },
                                comment = new { type = "string", maxLength = 512 }
                            }
                        }
                    },
                    strictOverlapCheck = new { type = "boolean", @default = true, description = "默认 true：检测到重复符号名或跨位宽物理地址重叠时直接阻断生成。" }
                }
            };
        }

        private static string InferDataTypeFromAddress(string address)
        {
            string a = (address ?? "").Trim().ToUpperInvariant();
            if (a.StartsWith("%", StringComparison.Ordinal)) a = a.Substring(1);
            if (a.Length >= 2)
            {
                char size = a[1];
                if (size == 'B') return "Byte";
                if (size == 'W') return "Int";
                if (size == 'D') return "DInt";
                if (size == 'L') return "LInt";
            }
            return "Bool";
        }

        private static string NormalizeAddress(string raw)
        {
            string trimmed = (raw ?? "").Trim();
            if (trimmed.Length == 0 || trimmed.Length > 64 || trimmed.Any(char.IsControl))
                throw new ArgumentException("变量逻辑地址不能为空、超过 64 字符或包含控制字符。");
            if (!trimmed.StartsWith("%", StringComparison.Ordinal))
            {
                char first = char.ToUpperInvariant(trimmed[0]);
                if (first == 'I' || first == 'Q' || first == 'M')
                    trimmed = "%" + trimmed;
            }
            return trimmed;
        }

        private static List<TagEntry> ParseTagsFromCsv(string csv)
        {
            var result = new List<TagEntry>();
            if (string.IsNullOrWhiteSpace(csv)) return result;
            string clean = csv.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = clean.Split('\n');
            if (lines.Length == 0) return result;

            // 自动识别分隔符
            string firstNonEmpty = lines.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
            int commas = firstNonEmpty.Count(c => c == ',');
            int semis = firstNonEmpty.Count(c => c == ';');
            int tabs = firstNonEmpty.Count(c => c == '\t');
            char delim = semis > commas && semis >= tabs && semis > 0 ? ';'
                : tabs > commas && tabs > semis && tabs > 0 ? '\t' : ',';

            int nameCol = 0, addrCol = 1, typeCol = 2, commentCol = 3;
            int startRow = 0;

            var firstCols = SplitCsvLine(firstNonEmpty, delim);
            bool looksLikeHeader = firstCols.Any(c =>
            {
                string k = c.Trim().ToLowerInvariant();
                return k.Contains("name") || k.Contains("symbol") || k.Contains("tag") || k.Contains("符号") || k.Contains("变量") || k.Contains("名称")
                    || k.Contains("addr") || k.Contains("地址");
            });

            if (looksLikeHeader)
            {
                nameCol = -1; addrCol = -1; typeCol = -1; commentCol = -1;
                for (int i = 0; i < firstCols.Count; i++)
                {
                    string k = firstCols[i].Trim().ToLowerInvariant();
                    if (nameCol < 0 && (k.Contains("name") || k.Contains("symbol") || k.Contains("tag") || k.Contains("符号") || k.Contains("变量") || k.Contains("名称"))) nameCol = i;
                    else if (addrCol < 0 && (k.Contains("addr") || k.Contains("地址") || k.Contains("点位") || k.Contains("通道"))) addrCol = i;
                    else if (typeCol < 0 && (k.Contains("type") || k.Contains("类型"))) typeCol = i;
                    else if (commentCol < 0 && (k.Contains("comment") || k.Contains("desc") || k.Contains("note") || k.Contains("注释") || k.Contains("说明") || k.Contains("描述"))) commentCol = i;
                }
                if (nameCol < 0 || addrCol < 0)
                    throw new ArgumentException("CSV 表头缺少必需的符号名（Name/符号）或地址（Address/地址）列。");
                startRow = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l)) + 1;
            }

            for (int r = startRow; r < lines.Length; r++)
            {
                if (string.IsNullOrWhiteSpace(lines[r])) continue;
                var cols = SplitCsvLine(lines[r], delim);
                string name = nameCol < cols.Count ? cols[nameCol].Trim() : "";
                string addr = addrCol < cols.Count ? cols[addrCol].Trim() : "";
                if (name.Length == 0 && addr.Length == 0) continue;
                if (name.Length == 0 || addr.Length == 0)
                    throw new ArgumentException("CSV 第 " + (r + 1) + " 行缺少变量名或地址。");
                string dt = typeCol >= 0 && typeCol < cols.Count && !string.IsNullOrWhiteSpace(cols[typeCol])
                    ? cols[typeCol].Trim()
                    : InferDataTypeFromAddress(addr);
                string comment = commentCol >= 0 && commentCol < cols.Count ? cols[commentCol].Trim() : "";
                result.Add(new TagEntry
                {
                    Name = name,
                    Address = addr,
                    DataType = dt,
                    Comment = comment
                });
            }

            return result;
        }

        private static List<string> SplitCsvLine(string line, char delim)
        {
            var cols = new List<string>();
            var cell = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"') { cell.Append('"'); i++; }
                        else inQuotes = false;
                    }
                    else cell.Append(ch);
                }
                else
                {
                    if (ch == '"' && cell.Length == 0) inQuotes = true;
                    else if (ch == delim) { cols.Add(cell.ToString()); cell.Clear(); }
                    else cell.Append(ch);
                }
            }
            cols.Add(cell.ToString());
            return cols;
        }

        internal static (string xml, string sha256, int tagCount, int constantCount, List<OverlapConflict> conflicts) BuildXml(
            string tableName,
            IList<TagEntry> tags,
            IList<ConstantEntry>? constants = null,
            string culture = "zh-CN",
            bool strictOverlapCheck = true)
        {
            if (string.IsNullOrWhiteSpace(tableName) || tableName.Length > 128 || tableName.Any(c => char.IsControl(c) || "\\/:*?\"<>|".IndexOf(c) >= 0))
                throw new ArgumentException("变量表名称不合法（1..128 字符，不含路径非法字符）。");
            string cleanName = tableName.Trim();
            if (cleanName.StartsWith("F_", StringComparison.OrdinalIgnoreCase) || cleanName.IndexOf("Safety", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new ArgumentException("安全护栏拦截：禁止通过离线构造器生成安全（F-CPU/Safety）变量表。");

            var tagList = tags ?? new List<TagEntry>();
            var constList = constants ?? new List<ConstantEntry>();
            if (tagList.Count == 0 && constList.Count == 0)
                throw new ArgumentException("变量表至少需要提供 1 个变量或 1 个用户常量。");
            if (tagList.Count > 2048 || constList.Count > 512)
                throw new ArgumentException("单张变量表最多支持 2048 个变量和 512 个用户常量。");

            string resolvedCulture = string.IsNullOrWhiteSpace(culture) ? "zh-CN" : culture.Trim();
            CultureInfo.GetCultureInfo(resolvedCulture);

            // 1. 重复符号名检测 + 物理地址跨位宽重叠检测
            var conflicts = new List<OverlapConflict>();
            var seenNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var bitRanges = new List<(string Name, string Address, char Area, long StartBit, long EndBit)>();

            foreach (var t in tagList)
            {
                if (t == null) throw new ArgumentException("变量条目不能为 null。");
                string nm = (t.Name ?? "").Trim();
                if (nm.Length == 0 || nm.Length > 128 || nm.Any(char.IsControl))
                    throw new ArgumentException("变量名称不能为空、超过 128 字符或包含控制字符。");
                string addr = NormalizeAddress(t.Address);
                string dt = string.IsNullOrWhiteSpace(t.DataType) ? InferDataTypeFromAddress(addr) : t.DataType.Trim();
                if (dt.Length > 128 || dt.Any(char.IsControl))
                    throw new ArgumentException("变量数据类型不合法: " + dt);

                if (seenNames.TryGetValue(nm, out string? existingAddr))
                {
                    conflicts.Add(new OverlapConflict
                    {
                        Kind = "duplicate_symbol",
                        TagA = nm,
                        AddressA = existingAddr,
                        TagB = nm,
                        AddressB = addr,
                        Message = "变量符号名重复: " + nm
                    });
                }
                else
                {
                    seenNames[nm] = addr;
                }

                if (LadV16ProductionAudit.TryParseMemoryBitRange(addr, out char area, out long sBit, out long eBit))
                {
                    foreach (var prev in bitRanges)
                    {
                        if (prev.Area == area && sBit <= prev.EndBit && prev.StartBit <= eBit)
                        {
                            conflicts.Add(new OverlapConflict
                            {
                                Kind = "memory_address_overlap",
                                TagA = prev.Name,
                                AddressA = prev.Address,
                                TagB = nm,
                                AddressB = addr,
                                Message = "物理地址区间重叠: " + prev.Name + "(" + prev.Address + ") 与 " + nm + "(" + addr + ")"
                            });
                        }
                    }
                    bitRanges.Add((nm, addr, area, sBit, eBit));
                }
            }

            foreach (var c in constList)
            {
                if (c == null) throw new ArgumentException("常量条目不能为 null。");
                string nm = (c.Name ?? "").Trim();
                if (nm.Length == 0 || nm.Length > 128 || nm.Any(char.IsControl))
                    throw new ArgumentException("用户常量名称不合法。");
                if (string.IsNullOrWhiteSpace(c.Value) || c.Value.Length > 256 || c.Value.Any(char.IsControl))
                    throw new ArgumentException("用户常量值不能为空、超过 256 字符或包含控制字符: " + nm);
                if (seenNames.TryGetValue(nm, out string? prevVal))
                {
                    conflicts.Add(new OverlapConflict
                    {
                        Kind = "duplicate_symbol",
                        TagA = nm,
                        AddressA = prevVal,
                        TagB = nm,
                        AddressB = "CONST=" + c.Value.Trim(),
                        Message = "符号名与已有变量/常量冲突: " + nm
                    });
                }
                else
                {
                    seenNames[nm] = "CONST=" + c.Value.Trim();
                }
            }

            if (strictOverlapCheck && conflicts.Count > 0)
            {
                throw new ArgumentException("变量表存在 " + conflicts.Count + " 处符号或物理地址重叠冲突，首条: " + conflicts[0].Message);
            }

            // 2. 构造与 TIA Portal V16 Openness 100% 对齐的 SW.Tags.PlcTagTable XML
            int nextId = 0;
            string NextId() => (nextId++).ToString("X", CultureInfo.InvariantCulture);

            string rootId = NextId();
            var objectList = new XElement("ObjectList");

            foreach (var t in tagList)
            {
                string nm = t.Name.Trim();
                string addr = NormalizeAddress(t.Address);
                string dt = string.IsNullOrWhiteSpace(t.DataType) ? InferDataTypeFromAddress(addr) : t.DataType.Trim();
                string comment = t.Comment ?? "";
                if (comment.Length > 512) throw new ArgumentException("变量注释超过 512 字符: " + nm);

                var tagEl = new XElement(
                    "SW.Tags.PlcTag",
                    new XAttribute("ID", NextId()),
                    new XAttribute("CompositionName", "Tags"),
                    new XElement("AttributeList",
                        new XElement("DataTypeName", dt),
                        new XElement("ExternalAccessible", t.ExternalAccessible ? "true" : "false"),
                        new XElement("ExternalVisible", t.ExternalVisible ? "true" : "false"),
                        new XElement("ExternalWritable", t.ExternalWritable ? "true" : "false"),
                        new XElement("LogicalAddress", addr),
                        new XElement("Name", nm)),
                    new XElement("ObjectList",
                        new XElement("MultilingualText",
                            new XAttribute("ID", NextId()),
                            new XAttribute("CompositionName", "Comment"),
                            new XElement("ObjectList",
                                new XElement("MultilingualTextItem",
                                    new XAttribute("ID", NextId()),
                                    new XAttribute("CompositionName", "Items"),
                                    new XElement("AttributeList",
                                        new XElement("Culture", resolvedCulture),
                                        new XElement("Text", comment)))))));
                objectList.Add(tagEl);
            }

            foreach (var c in constList)
            {
                string nm = c.Name.Trim();
                string dt = string.IsNullOrWhiteSpace(c.DataType) ? "Int" : c.DataType.Trim();
                string val = c.Value.Trim();
                string comment = c.Comment ?? "";
                if (comment.Length > 512) throw new ArgumentException("常量注释超过 512 字符: " + nm);

                var constEl = new XElement(
                    "SW.Tags.PlcUserConstant",
                    new XAttribute("ID", NextId()),
                    new XAttribute("CompositionName", "UserConstants"),
                    new XElement("AttributeList",
                        new XElement("DataTypeName", dt),
                        new XElement("Name", nm),
                        new XElement("Value", val)),
                    new XElement("ObjectList",
                        new XElement("MultilingualText",
                            new XAttribute("ID", NextId()),
                            new XAttribute("CompositionName", "Comment"),
                            new XElement("ObjectList",
                                new XElement("MultilingualTextItem",
                                    new XAttribute("ID", NextId()),
                                    new XAttribute("CompositionName", "Items"),
                                    new XElement("AttributeList",
                                        new XElement("Culture", resolvedCulture),
                                        new XElement("Text", comment)))))));
                objectList.Add(constEl);
            }

            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("Document",
                    new XElement("Engineering", new XAttribute("version", "V16")),
                    new XElement("SW.Tags.PlcTagTable",
                        new XAttribute("ID", rootId),
                        new XElement("AttributeList", new XElement("Name", cleanName)),
                        objectList)));

            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + doc.Root!.ToString(SaveOptions.None);
            string sha = TextListDocument.Hash(xml);
            return (xml, sha, tagList.Count, constList.Count, conflicts);
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            var combinedTags = new List<TagEntry>();
            if (!string.IsNullOrWhiteSpace(input.Csv))
                combinedTags.AddRange(ParseTagsFromCsv(input.Csv));
            if (input.Tags != null && input.Tags.Length > 0)
                combinedTags.AddRange(input.Tags);

            var built = BuildXml(input.TableName, combinedTags, input.Constants, input.Culture, input.StrictOverlapCheck);
            return ExtensionWire.Json(new
            {
                format = "tia-tag-table-v16-candidate-v1",
                engineeringVersion = "V16",
                tableName = input.TableName.Trim(),
                tagCount = built.tagCount,
                constantCount = built.constantCount,
                conflictCount = built.conflicts.Count,
                conflicts = built.conflicts.Select(c => new
                {
                    kind = c.Kind,
                    tagA = c.TagA,
                    addressA = c.AddressA,
                    tagB = c.TagB,
                    addressB = c.AddressB,
                    message = c.Message
                }).ToArray(),
                sha256 = built.sha256,
                xml = built.xml,
                nativeCompileVerified = false,
                nextStep = "可通过 plc_apply_engineering 导入至 p:TagTableGroup/p:TagTables（或在博途 V16 中导入核验），导入前已执行位级地址重叠预检。"
            });
        }
    }
}
