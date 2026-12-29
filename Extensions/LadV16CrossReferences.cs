using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16CrossReferences
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Resource
        {
            [JsonRequired] public string DeviceId { get; set; } = "";
            [JsonRequired] public string Path { get; set; } = "";
            [JsonRequired] public string Xml { get; set; } = "";
        }
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Mapping
        {
            [JsonRequired] public string HmiId { get; set; } = "";
            [JsonRequired] public string Connection { get; set; } = "";
            [JsonRequired] public string PlcId { get; set; } = "";
        }
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public Resource[] Resources { get; set; } = Array.Empty<Resource>();
            public Mapping[] Mappings { get; set; } = Array.Empty<Mapping>();
            public string[] SkippedProtected { get; set; } = Array.Empty<string>();
            public string Symbol { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 100;
        }

        /// <summary>
        /// 统一交叉引用行模型，兼顾一次性 static_cross_references_v16 与分片增量索引会话 xref_session_v16。
        /// </summary>
        internal sealed class XrefRow
        {
            public bool IsHmi { get; set; }
            public string PlcId { get; set; } = "";
            public string HmiId { get; set; } = "";
            public string Path { get; set; } = "";
            public string Block { get; set; } = "";
            public string Network { get; set; } = "";
            public string Uid { get; set; } = "";
            public string Language { get; set; } = "";
            public string Scope { get; set; } = "";
            public string Symbol { get; set; } = "";
            public string Access { get; set; } = "";
            public string Detail { get; set; } = "";
            public string Address { get; set; } = "";
            // HMI 绑定扩展字段
            public string Screen { get; set; } = "";
            public string Control { get; set; } = "";
            public string Tag { get; set; } = "";
            public string Connection { get; set; } = "";
            public string ControllerSymbol { get; set; } = "";
            public string Status { get; set; } = "";
            public string XPath { get; set; } = "";

            public object ToWireObject() => IsHmi
                ? (object)new { plcId = PlcId, hmiId = HmiId, path = Path, screen = Screen, control = Control,
                    language = Language, access = Access, symbol = Symbol, tag = Tag, connection = Connection,
                    controllerSymbol = ControllerSymbol, status = Status, xPath = XPath }
                : new { plcId = PlcId, path = Path, block = Block, network = Network, uid = Uid,
                    language = Language, scope = Scope, symbol = Symbol, access = Access, detail = Detail, address = Address };
        }

        internal sealed class InterfaceMemberInfo
        {
            public string Section { get; set; } = "";
            public string Name { get; set; } = "";
            public string DataType { get; set; } = "";
            public string Remanence { get; set; } = "";
        }

        /// <summary>
        /// 单个 SimaticML V16 导出资源的完整解析产物，用于无重复解析地增量建索引与生产级运行期审计。
        /// </summary>
        internal sealed class ParsedResource
        {
            public string DeviceId { get; set; } = "";
            public string Path { get; set; } = "";
            public string Sha256 { get; set; } = "";
            public string Kind { get; set; } = "";
            public bool HasProgramBody { get; set; }
            public string BlockName { get; set; } = "";
            public string BlockNumber { get; set; } = "";
            public string MemoryLayout { get; set; } = "";
            public string SecondaryType { get; set; } = "";
            public string InstanceOfName { get; set; } = "";
            public int MemoryReserve { get; set; } = -1;
            public int XmlChars { get; set; }
            public bool IsHmi { get; set; }
            public bool IsSafety { get; set; }
            public HmiResourceInput? HmiInput { get; set; }
            public List<XrefRow> PlcRows { get; } = new List<XrefRow>();
            public List<(string plc, string name, string address, string dataType)> Declarations { get; } = new List<(string, string, string, string)>();
            public List<(string plc, string name, string address, string dataType)> TagDeclarations { get; } = new List<(string, string, string, string)>();
            public List<InterfaceMemberInfo> InterfaceMembers { get; } = new List<InterfaceMemberInfo>();
            public List<string> EdgeBitLocalSymbols { get; } = new List<string>();
            public List<string> RealEqLocations { get; } = new List<string>();
            public List<string> SclBodies { get; } = new List<string>();
            public List<string> UntitledNetworkIds { get; } = new List<string>();
            public List<string> AbsoluteAddresses { get; } = new List<string>();
            public List<string> GraphDeadSteps { get; } = new List<string>();
            public HashSet<string> HmiExcluded { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> Limitations { get; } = new List<string>();
        }

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            return new { type = "object", additionalProperties = false, required = new[] { "resources" }, properties = new {
                resources = new { type = "array", minItems = 1, maxItems = 512, items = new { type = "object", additionalProperties = false,
                    required = new[] { "deviceId", "path", "xml" }, properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } } } },
                mappings = new { type = "array", maxItems = 256, items = new { type = "object", additionalProperties = false,
                    required = new[] { "hmiId", "connection", "plcId" }, properties = new { hmiId = name, connection = name, plcId = name } } },
                symbol = new { type = "string", maxLength = 512 }, skippedProtected = new { type = "array", items = name, maxItems = 512 },
                offset = new { type = "integer", minimum = 0 }, maxItems = new { type = "integer", minimum = 1, maximum = 200 } } };
        }

        internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        internal static Dictionary<string, string> MergeMappings(Mapping[]? mappings, IDictionary<string, string>? existing = null)
        {
            var result = existing == null ? new Dictionary<string, string>(Names) : new Dictionary<string, string>(existing, Names);
            if (mappings == null || mappings.Length > 256) throw new ArgumentException("Supply up to 256 connection mappings.");
            foreach (var m in mappings)
            {
                if (m == null || !Valid(m.Connection) || !Valid(m.PlcId) || !Valid(m.HmiId))
                    throw new ArgumentException("Each mapping needs hmiId, connection and plcId.");
                string key = m.HmiId + "\n" + m.Connection;
                if (result.TryGetValue(key, out string plc) && !Names.Equals(plc, m.PlcId))
                    throw new ArgumentException($"Conflicting PLC mappings for {m.HmiId}/{m.Connection}. Supply exactly one PLC per connection.");
                result[key] = m.PlcId;
            }
            return result;
        }

        internal static bool Valid(string? s) => !string.IsNullOrWhiteSpace(s) && s!.Length <= 512 && !s.Any(char.IsControl);
        private static string Attr(XElement? n, string key) => (string?)n?.Attribute(key) ?? "";
        private static string Symbol(XElement? symbol) => string.Join(".", symbol?.Elements().Where(x => x.Name.LocalName == "Component")
            .Select(x => Attr(x, "Name") + string.Concat(x.Elements().Where(i => i.Name.LocalName == "Access")
                .Select(i => "[" + (i.Descendants().FirstOrDefault(v => v.Name.LocalName == "ConstantValue")?.Value ?? "*") + "]"))) ?? Array.Empty<string>());

        internal static bool MatchesSymbol(string filter, string symbol, bool exact = false)
        {
            if (string.IsNullOrEmpty(filter)) return true;
            if (string.IsNullOrEmpty(symbol)) return false;
            if (Names.Equals(filter, symbol)) return true;
            if (exact) return false;
            return symbol.StartsWith(filter + ".", StringComparison.OrdinalIgnoreCase)
                || symbol.StartsWith(filter + "[", StringComparison.OrdinalIgnoreCase);
        }

        private static string LadAccess(string instruction, string pin)
        {
            if (pin == "en") return "read";
            if (pin == "eno") return "write";
            if (pin == "operand" && new[] { "Contact", "PContact", "NContact", "ReturnValue" }.Contains(instruction)) return "read";
            if (pin == "operand" && new[] { "Coil", "SCoil", "RCoil" }.Contains(instruction)) return "write";
            if (pin == "in" && new[] { "Contact", "Coil", "SCoil", "RCoil", "PContact", "NContact" }.Contains(instruction)) return "read";
            if (pin == "out" && new[] { "Contact", "Coil", "SCoil", "RCoil", "PContact", "NContact" }.Contains(instruction)) return "write";
            if (pin == "bit" && (instruction == "PContact" || instruction == "NContact" || instruction == "PBox" || instruction == "NBox" || instruction == "P_TRIG" || instruction == "N_TRIG")) return "readWrite";
            if (pin == "operand" && new[] { "Sr", "Rs", "SR", "RS" }.Contains(instruction)) return "readWrite";
            if (instruction == "JMP" || instruction == "LBL") return pin == "in" || pin == "pre" ? "read" : "unknown";
            if (new[] { "TON", "TOF", "TP", "TONR" }.Contains(instruction))
                return pin == "IN" || pin == "PT" || pin == "R" ? "read" : pin == "Q" || pin == "ET" ? "write" : "unknown";
            if (new[] { "CTU", "CTD", "CTUD" }.Contains(instruction))
                return pin == "CU" || pin == "CD" || pin == "R" || pin == "LD" || pin == "PV" ? "read" : pin == "Q" || pin == "QU" || pin == "QD" || pin == "CV" ? "write" : "unknown";
            if (new[] { "A", "O", "X", "Not", "PBox", "NBox", "P_TRIG", "N_TRIG" }.Contains(instruction))
                return pin == "out" || pin == "Q" ? "write" : pin == "in" || pin == "CLK" || pin.StartsWith("in", StringComparison.Ordinal) ? "read" : "unknown";
            if (new[] { "RD_LOC_T", "RD_SINFO", "RT_INFO", "TIME_TCK" }.Contains(instruction))
                return pin == "MODE" || pin == "OB" ? "read" : pin == "OUT" || pin == "TOP_SI" || pin == "START_UP_SI" || pin == "INFO" || pin == "RET_VAL" || pin == "Ret_Val" || pin == "out" ? "write" : "unknown";
            if (new[] { "Normalize", "NORM_X", "SCALE_X" }.Contains(instruction))
                return pin == "MIN" || pin == "MAX" || pin == "VALUE" || pin == "min" || pin == "max" || pin == "value" ? "read" : pin == "OUT" || pin == "out" ? "write" : "unknown";
            if (new[] { "MOVE_BLK", "FILL_BLK", "SCATTER", "GATHER", "Serialize", "Deserialize" }.Contains(instruction))
            {
                if (pin == "POS" || pin == "DEST_ARRAY" || pin == "SRC_VARIABLE") return instruction == "Deserialize" && pin == "DEST_ARRAY" ? "read" : pin == "POS" ? "readWrite" : "read";
                if (pin == "OUT" || pin == "out" || pin == "DEST_VARIABLE" || pin == "RET_VAL" || pin == "Ret_Val") return "write";
                if (pin == "IN" || pin == "in" || pin == "COUNT" || pin == "SRC_ARRAY") return "read";
                return "unknown";
            }
            if (!new[] { "Move", "S_Move", "Convert", "Add", "Mul", "Div", "Sub", "Mod", "Trunc", "Round", "Ceil", "Floor",
                "SHL", "SHR", "ROL", "ROR", "CALCULATE", "Gt", "Ge", "Lt", "Le", "Eq", "Ne", "R_TRIG", "F_TRIG", "Sr", "Rs", "SR", "RS",
                "T_CONV", "T_DIFF", "T_ADD", "T_SUB", "Exp", "Sqr", "Sqrt", "SQR", "SQRT", "Sin", "Cos", "Tan", "Abs", "ABS", "Neg", "Min", "Max", "Limit", "Sel", "Mux" }.Contains(instruction)) return "unknown";
            if (pin == "Q" || pin == "q" || pin == "OUT" || pin == "RET_VAL" || pin == "Ret_Val" || pin.StartsWith("out", StringComparison.Ordinal)) return "write";
            if (pin == "CLK" || pin == "N" || pin == "n" || pin == "r" || pin == "s" || pin == "r1" || pin == "s1" || pin == "IN" || pin.StartsWith("IN", StringComparison.Ordinal) || pin.StartsWith("in", StringComparison.Ordinal) || pin == "G" || pin == "K" || pin == "MN" || pin == "MX" || pin == "mn" || pin == "mx") return "read";
            return "unknown";
        }

        private static string CallSectionAccess(string section) => section switch
        {
            "Input" => "read",
            "Output" => "write",
            "Return" => "write",
            "InOut" => "readWrite",
            _ => "unknown"
        };

        private static string ResourceKind(string localName) => localName switch
        {
            "SW.Blocks.FC" => "FC",
            "SW.Blocks.FB" => "FB",
            "SW.Blocks.OB" => "OB",
            "SW.Blocks.GlobalDB" => "GlobalDB",
            "SW.Blocks.InstanceDB" => "InstanceDB",
            "SW.Types.PlcStruct" => "PlcStruct",
            "SW.Tags.PlcTagTable" => "PlcTagTable",
            "SW.WatchAndForceTables.PlcWatchTable" => "PlcWatchTable",
            _ => localName.StartsWith("Hmi.", StringComparison.Ordinal) ? "Hmi" : "Other"
        };

        /// <summary>
        /// 严格 O(N) 迭代栈 DFS 校验元素总数与嵌套深度，彻底取代 O(N×Depth) 的 Ancestors().Take(65).Count()。
        /// </summary>
        internal static void ValidateTreeBounds(XElement root, int maxNodes, int maxDepth, ref int nodeCounter, string errorMessage)
        {
            int rootDepth = 0;
            for (var p = root.Parent; p != null; p = p.Parent) rootDepth++;
            var stack = new Stack<(XElement El, int Depth)>();
            stack.Push((root, rootDepth));
            while (stack.Count > 0)
            {
                var (el, depth) = stack.Pop();
                if (++nodeCounter > maxNodes || depth > maxDepth)
                    throw new ArgumentException(errorMessage);
                foreach (var child in el.Elements())
                    stack.Push((child, depth + 1));
            }
        }

        private static bool IsSignificantStElement(XElement x)
        {
            string local = x.Name.LocalName;
            return local != "Blank" && local != "NewLine" && local != "Comment";
        }

        private static string NextSignificantSiblingText(XElement el)
        {
            for (XNode? cur = el.NextNode; cur != null; cur = cur.NextNode)
            {
                if (cur is XElement sibling && IsSignificantStElement(sibling))
                    return Attr(sibling, "Text");
            }
            return "";
        }

        private static string PrevSignificantSiblingText(XElement el)
        {
            for (XNode? cur = el.PreviousNode; cur != null; cur = cur.PreviousNode)
            {
                if (cur is XElement sibling && IsSignificantStElement(sibling))
                    return Attr(sibling, "Text");
            }
            return "";
        }

        internal static string AbsoluteAddress(XElement? address)
        {
            if (address == null || Names.Equals(Attr(address, "Informative"), "true")) return "";
            string raw = address.Value.Trim();
            if (raw.Length > 0 && LadV16ProductionAudit.AbsoluteOutputOrMemory.IsMatch(raw))
                return LadV16Io.NormalizeAddress(raw);
            string area = Attr(address, "Area");
            string prefix = Names.Equals(area, "Output") ? "%Q" : Names.Equals(area, "Memory") ? "%M" : "";
            if (prefix.Length == 0 || !int.TryParse(Attr(address, "BitOffset"), out int bit) || bit < 0) return "";
            string index = (bit / 8).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return LadV16Io.ScalarBits(Attr(address, "Type")) switch
            {
                1 => prefix + index + "." + (bit % 8).ToString(System.Globalization.CultureInfo.InvariantCulture),
                8 => prefix + "B" + index, 16 => prefix + "W" + index,
                32 => prefix + "D" + index, 64 => prefix + "L" + index,
                _ => prefix + index
            };
        }

        internal static string StructuredTextBody(XElement node)
        {
            var text = new System.Text.StringBuilder();
            AppendStructuredText(node, text);
            return text.ToString();
        }

        private static void AppendStructuredText(XElement node, System.Text.StringBuilder sb)
        {
            string local = node.Name.LocalName;
            if (local == "Token") { sb.Append(Attr(node, "Text")); return; }
            if (local == "Blank") { sb.Append(' '); return; }
            if (local == "NewLine") { sb.Append('\n'); return; }
            if (local == "Comment") { sb.Append(' '); return; }
            if (local == "ConstantValue") { sb.Append(node.Value); return; }
            if (local == "Address")
            {
                if (!Names.Equals(Attr(node, "Informative"), "true"))
                    sb.Append(string.IsNullOrWhiteSpace(node.Value) ? AbsoluteAddress(node) : node.Value.Trim());
                return;
            }
            if (local == "Access")
            {
                string scope = Attr(node, "Scope");
                var symEl = node.Elements().FirstOrDefault(e => e.Name.LocalName == "Symbol");
                if (symEl != null)
                {
                    if (scope == "LocalVariable") sb.Append('#');
                    sb.Append(Symbol(symEl));
                    return;
                }
                if (scope == "Call")
                {
                    var ci = node.Elements().FirstOrDefault(e => e.Name.LocalName == "CallInfo");
                    if (ci != null)
                    {
                        var inst = ci.Elements().FirstOrDefault(e => e.Name.LocalName == "Instance");
                        string instName = Symbol(inst);
                        if (instName.Length > 0)
                        {
                            if (Attr(inst, "Scope") == "LocalVariable") sb.Append('#');
                            sb.Append(instName);
                        }
                        else
                        {
                            string cn = Attr(ci, "Name");
                            if (cn.Length > 0) sb.Append('"').Append(cn).Append('"');
                        }
                        foreach (var child in ci.Elements())
                        {
                            if (child.Name.LocalName == "Instance") continue;
                            AppendStructuredText(child, sb);
                        }
                        return;
                    }
                }
            }
            if (local == "Parameter")
            {
                string pName = Attr(node, "Name");
                if (pName.Length > 0) sb.Append(pName);
            }
            foreach (var child in node.Elements())
                AppendStructuredText(child, sb);
        }

        /// <summary>
        /// 解析单个 V16 SimaticML 资源并提取全部结构化声明、PLC 读写/调用行与受限项。
        /// </summary>
        internal static ParsedResource ParseResource(Resource r, int maxXmlChars, int maxNodes, ref int nodeCounter, string? precomputedSha256 = null)
        {
            if (r == null || !Valid(r.DeviceId) || !Valid(r.Path) || r.Xml == null || r.Xml.Length > maxXmlChars)
                throw new ArgumentException("Supply valid device/path and bounded XML.");
            var doc = TransferFiles.Xml(r.Xml);
            if (doc.Root?.Name != "Document" || (string?)doc.Root.Elements("Engineering").SingleOrDefault()?.Attribute("version") != "V16")
                throw new ArgumentException("Expected V16 SimaticML.");
            var obj = doc.Root.Elements().Single(x => x.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal) || x.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal));
            ValidateTreeBounds(obj, maxNodes, 64, ref nodeCounter, "Reference analysis XML limits exceeded.");

            var a = obj.Element("AttributeList");
            string block = a?.Element("Name")?.Value ?? "";
            int memReserve = -1;
            string? memReserveRaw = a?.Element("MemoryReserve")?.Value;
            if (!string.IsNullOrWhiteSpace(memReserveRaw) && int.TryParse(memReserveRaw!.Trim(), out int mr) && mr >= 0)
                memReserve = mr;
            var parsed = new ParsedResource
            {
                DeviceId = r.DeviceId,
                Path = r.Path,
                Sha256 = precomputedSha256 ?? TextListDocument.Hash(r.Xml),
                Kind = ResourceKind(obj.Name.LocalName),
                BlockName = block,
                BlockNumber = a?.Element("Number")?.Value?.Trim() ?? "",
                MemoryLayout = a?.Element("MemoryLayout")?.Value?.Trim() ?? "",
                SecondaryType = a?.Element("SecondaryType")?.Value?.Trim() ?? "",
                InstanceOfName = a?.Element("InstanceOfName")?.Value?.Trim() ?? "",
                MemoryReserve = memReserve,
                XmlChars = r.Xml.Length,
                IsSafety = SafetyGuard.IsSafetyXml(doc, out _)
            };
            var localGaps = new HashSet<string>(Names);

            if (obj.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal))
            {
                parsed.IsHmi = true;
                parsed.HmiInput = new HmiResourceInput { HmiId = r.DeviceId, Path = r.Path, Xml = r.Xml };
                return parsed;
            }
            if (a?.Element("IsKnowHowProtected")?.Value == "true")
            {
                parsed.Limitations.Add(r.Path + ":protected");
                return parsed;
            }

            void Plc(string symbol, string access, string language, string scope, string network = "", string uid = "", string detail = "", string address = "")
            {
                if (symbol.Length == 0 || symbol.Length > 1024) { localGaps.Add(r.Path + ":unresolved"); return; }
                if (access == "unknown" || symbol.IndexOf("[*]", StringComparison.Ordinal) >= 0) localGaps.Add(r.Path + ":indirect-or-unknown");
                parsed.PlcRows.Add(new XrefRow
                {
                    PlcId = r.DeviceId, Path = r.Path, Block = block, Network = network, Uid = uid,
                    Language = language, Scope = scope, Symbol = symbol, Access = access, Detail = detail, Address = address
                });
            }

            if (parsed.Kind == "PlcWatchTable")
            {
                // V16 may resolve an absolute address to a quoted name when the table is reopened.
                // Watching a signal does not make it a program reader or writer.
                foreach (var entry in obj.Elements("ObjectList").Elements())
                {
                    if (entry.Name == "SW.WatchAndForceTables.PlcTableCommentEntry") continue;
                    string id = Attr(entry, "ID");
                    if (entry.Name != "SW.WatchAndForceTables.PlcWatchTableEntry")
                    {
                        localGaps.Add(r.Path + ":unsupported-watch-entry:" + id);
                        continue;
                    }
                    var props = entry.Element("AttributeList");
                    string name = props?.Element("Name")?.Value.Trim() ?? "";
                    string address = props?.Element("Address")?.Value.Trim() ?? "";
                    if (name.StartsWith("%", StringComparison.Ordinal) && address.Length == 0)
                    {
                        address = name;
                        name = "";
                    }
                    if (address.Length > 0) address = LadV16Io.NormalizeAddress(address);
                    string reference = name.Length == 0 ? address : ControllerField(name);
                    if (!Valid(reference) || reference.IndexOf('"') >= 0 ||
                        (address.Length > 0 && !LadV16ProductionAudit.TryParseMemoryBitRange(address, out _, out _, out _)))
                        localGaps.Add(r.Path + ":unresolved-watch:" + id);
                    if (reference.Length != 0)
                        Plc(reference, "watch", "WATCH", "GlobalVariable", uid: id, detail: name, address: address);
                }
                parsed.Limitations.AddRange(localGaps);
                return parsed;
            }
            if (obj.Name.LocalName == "SW.Tags.PlcTagTable")
            {
                foreach (var t in obj.Descendants("SW.Tags.PlcTag").Elements("AttributeList"))
                {
                    string name = t.Element("Name")?.Value ?? "", addr = t.Element("LogicalAddress")?.Value ?? "";
                    string dataType = t.Element("DataTypeName")?.Value ?? "";
                    parsed.Declarations.Add((r.DeviceId, name, addr, dataType));
                    parsed.TagDeclarations.Add((r.DeviceId, name, addr, dataType));
                    if (new[] { "ExternalAccessible", "ExternalVisible" }.Any(k => string.Equals(t.Element(k)?.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase)))
                        parsed.HmiExcluded.Add(name);
                    Plc(name, "declaration", "TAG", "GlobalVariable", detail: dataType, address: addr);
                }
                parsed.Limitations.AddRange(localGaps);
                return parsed;
            }
            if (!obj.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal) && obj.Name.LocalName != "SW.Types.PlcStruct")
            {
                parsed.Limitations.Add(r.Path + ":unsupported");
                return parsed;
            }

            bool globalDb = obj.Name.LocalName == "SW.Blocks.GlobalDB";
            bool instDb = obj.Name.LocalName == "SW.Blocks.InstanceDB";
            bool db = globalDb || instDb;
            bool udt = obj.Name.LocalName == "SW.Types.PlcStruct";
            string blockLang = a?.Element("ProgrammingLanguage")?.Value ?? "LAD";
            Plc(block, "declaration", "Interface", udt ? "type" : "block");

            // 遍历接口成员：代码块（FB/FC/OB）和背景 DB 跳过嵌套多重背景 <Sections> 拷贝，防止单个大型 FB 撑爆行数上限；
            // GlobalDB 与 UDT 仅保留 <Section Name="None"> 的用户字段以维持深层成员 HMI 绑定。
            void VisitMembers(XElement container, string parentKey, bool inMember, string currentSection)
            {
                foreach (var child in container.Elements())
                {
                    string local = child.Name.LocalName;
                    if (local == "Sections")
                    {
                        if (inMember && !(globalDb || udt)) continue;
                        VisitMembers(child, parentKey, inMember, currentSection);
                    }
                    else if (local == "Section")
                    {
                        string secName = Attr(child, "Name");
                        if (inMember && secName != "None") continue;
                        VisitMembers(child, parentKey, inMember, inMember ? currentSection : secName);
                    }
                    else if (local == "Member")
                    {
                        string memberName = Attr(child, "Name");
                        string key = parentKey.Length == 0 ? memberName : parentKey + "." + memberName;
                        string type = Attr(child, "Datatype");
                        string qualified = (db || udt ? block + "." : "") + key;
                        if (globalDb && (parsed.HmiExcluded.Contains(block + "." + parentKey) ||
                            child.Elements().Where(e => e.Name.LocalName == "AttributeList").Elements().Any(e =>
                                (Attr(e, "Name") == "ExternalAccessible" || Attr(e, "Name") == "ExternalVisible") &&
                                string.Equals(e.Value.Trim(), "false", StringComparison.OrdinalIgnoreCase))))
                            parsed.HmiExcluded.Add(qualified);
                        Plc(qualified, "declaration", "Interface", db ? "GlobalVariable" : udt ? "typeMember" : "LocalVariable", detail: type);
                        if (!inMember && currentSection.Length > 0)
                        {
                            parsed.InterfaceMembers.Add(new InterfaceMemberInfo
                            {
                                Section = currentSection,
                                Name = memberName,
                                DataType = type,
                                Remanence = Attr(child, "Remanence")
                            });
                        }
                        if (globalDb) parsed.Declarations.Add((r.DeviceId, qualified, "", type));
                        if (type.StartsWith("\"", StringComparison.Ordinal) && type.EndsWith("\"", StringComparison.Ordinal))
                            Plc(type.Trim('"'), "typeUse", "Interface", "type", detail: qualified);
                        // 带 Version 属性的系统功能块实例（如 TON_TIME/Program_Alarm）不再展开其内部成员。
                        if (child.Attribute("Version") == null) VisitMembers(child, key, true, currentSection);
                    }
                }
            }
            foreach (var iface in a?.Elements("Interface") ?? Array.Empty<XElement>()) VisitMembers(iface, "", false, "");

            var units = obj.Elements("ObjectList").Elements("SW.Blocks.CompileUnit").ToArray();
            foreach (var unit in units)
            {
                string id = Attr(unit, "ID");
                string unitLang = unit.Element("AttributeList")?.Element("ProgrammingLanguage")?.Value ?? blockLang;
                string flgLang = unitLang == "FBD" ? "FBD" : "LAD";
                var netSource = unit.Element("AttributeList")?.Element("NetworkSource");
                // A single SCL compile unit wraps the whole external source. Its blank XML
                // Title is not evidence of a missing graphical network title.
                if (netSource != null && netSource.HasElements && !netSource.Elements().Any(n => n.Name.LocalName == "StructuredText"))
                {
                    bool hasTitle = unit.Elements("ObjectList")
                        .Elements("MultilingualText")
                        .Where(m => (string?)m.Attribute("CompositionName") == "Title")
                        .Descendants("Text")
                        .Any(t => !string.IsNullOrWhiteSpace(t.Value));
                    if (!hasTitle) parsed.UntitledNetworkIds.Add(id.Length > 0 ? id : "?");
                }
                var n = netSource?.Elements().SingleOrDefault();
                if (n == null) continue;
                XNamespace ns = n.Name.Namespace;
                if (n.Name == LadV16Document.Flg + "FlgNet")
                {
                    var partsEl = n.Element(ns + "Parts");
                    var wiresEl = n.Element(ns + "Wires");
                    if (partsEl?.Elements().Any(part => part.Name == ns + "Part" || part.Name == ns + "Call") == true)
                        parsed.HasProgramBody = true;
                    var parts = new Dictionary<string, XElement>(StringComparer.Ordinal);
                    if (partsEl != null)
                    {
                        foreach (var el in partsEl.Elements())
                        {
                            string pUid = Attr(el, "UId");
                            if (pUid.Length > 0 && !parts.ContainsKey(pUid)) parts[pUid] = el;
                            // 检出 LAD/FBD 中 Real/LReal 精确相等比较 Eq
                            if (el.Name == ns + "Part" && string.Equals(Attr(el, "Name"), "Eq", StringComparison.Ordinal))
                            {
                                string srcType = el.Elements(ns + "TemplateValue")
                                    .FirstOrDefault(tv => Attr(tv, "Name") == "SrcType")?.Value ?? "";
                                if (string.Equals(srcType, "Real", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(srcType, "LReal", StringComparison.OrdinalIgnoreCase))
                                {
                                    parsed.RealEqLocations.Add(block + "#" + id + " (" + srcType + ")");
                                }
                            }
                            // 仅记录逻辑代码区中显式硬编码的绝对地址（跳过 Informative="true" 的符号附带地址）
                            if (el.Name == ns + "Access" && Attr(el, "Scope") == "GlobalVariable" && el.Element(ns + "Symbol") == null)
                            {
                                string formatted = AbsoluteAddress(el.Element(ns + "Address"));
                                if (formatted.Length > 0) parsed.AbsoluteAddresses.Add(formatted);
                            }
                        }
                    }
                    if (wiresEl != null)
                    {
                        foreach (var wire in wiresEl.Elements(ns + "Wire"))
                        {
                            foreach (var con in wire.Elements(ns + "IdentCon"))
                            {
                                string uid = Attr(con, "UId");
                                if (!parts.TryGetValue(uid, out var part)) { localGaps.Add(r.Path + ":dangling"); continue; }
                                var sym = part.Element(ns + "Symbol");
                                if (sym == null) continue;
                                foreach (var pin in wire.Elements(ns + "NameCon"))
                                {
                                    if (!parts.TryGetValue(Attr(pin, "UId"), out var inst)) { localGaps.Add(r.Path + ":dangling"); continue; }
                                    string port = Attr(pin, "Name");
                                    string op, access;
                                    if (inst.Name == ns + "Call")
                                    {
                                        var callInfo = inst.Element(ns + "CallInfo");
                                        op = Attr(callInfo, "Name");
                                        if (op.Length == 0) op = Attr(callInfo, "BlockType");
                                        var param = callInfo?.Elements(ns + "Parameter").FirstOrDefault(p => Attr(p, "Name") == port);
                                        access = param != null ? CallSectionAccess(Attr(param, "Section")) : port == "en" ? "read" : port == "eno" ? "write" : "unknown";
                                    }
                                    else
                                    {
                                        op = Attr(inst, "Name");
                                        access = LadAccess(op, port);
                                        if (port == "bit" && string.Equals(Attr(part, "Scope"), "LocalVariable", StringComparison.OrdinalIgnoreCase) &&
                                            (op == "PContact" || op == "NContact" || op == "PBox" || op == "NBox" || op == "P_TRIG" || op == "N_TRIG"))
                                        {
                                            parsed.EdgeBitLocalSymbols.Add(Symbol(sym) + "@" + id);
                                        }
                                    }
                                    Plc(Symbol(sym), access, flgLang, Attr(part, "Scope"), id, uid, op + "." + port);
                                }
                            }
                        }
                    }
                    foreach (var call in n.Descendants(ns + "CallInfo"))
                    {
                        string callName = Attr(call, "Name");
                        string instSym = Symbol(call.Element(ns + "Instance"));
                        if (callName.Length != 0) Plc(callName, "call", flgLang, "block", id, Attr(call.Parent, "UId"), detail: instSym);
                        if (instSym.Length != 0 && !Names.Equals(instSym, callName))
                            Plc(instSym, "call", flgLang, "instance", id, Attr(call.Parent, "UId"), detail: callName);
                    }
                }
                else if (n.Name.LocalName == "StructuredText" && ns.NamespaceName.EndsWith("/StructuredText/v3", StringComparison.Ordinal))
                {
                    foreach (var acc in n.Descendants(ns + "Access"))
                    {
                        string scope = Attr(acc, "Scope"), uid = Attr(acc, "UId");
                        if (scope == "Call")
                        {
                            var ci = acc.Element(ns + "CallInfo");
                            if (ci != null)
                            {
                                string callName = Attr(ci, "Name");
                                string instSym = Symbol(ci.Element(ns + "Instance"));
                                if (callName.Length != 0) Plc(callName, "call", "SCL", "block", id, uid, detail: instSym);
                                if (instSym.Length != 0 && !Names.Equals(instSym, callName)) Plc(instSym, "call", "SCL", "instance", id, uid, detail: callName);
                                if (callName.Length == 0 && instSym.Length == 0) localGaps.Add(r.Path + ":unresolved");
                            }
                            else if (acc.Element(ns + "Instruction") is XElement instr)
                            {
                                string instrName = Attr(instr, "Name");
                                if (instrName.Length != 0) Plc(instrName, "call", "SCL", "instruction", id, uid);
                                // 匿名内置指令包装（如成员定时器调用）不视为未解析符号，其内部参数会由外层遍历处理。
                            }
                            else localGaps.Add(r.Path + ":unresolved");
                            continue;
                        }
                        if (scope == "GlobalVariable" && acc.Element(ns + "Symbol") == null)
                        {
                            string absText = AbsoluteAddress(acc.Element(ns + "Address"));
                            if (absText.Length > 0) parsed.AbsoluteAddresses.Add(absText);
                        }
                        if (acc.Element(ns + "Symbol") is not XElement symbol) continue;
                        string next = NextSignificantSiblingText(acc);
                        string prev = PrevSignificantSiblingText(acc);
                        string paramSection = acc.Parent?.Name == ns + "Parameter" ? Attr(acc.Parent, "Section") : "";
                        string access = paramSection == "InOut" ? "readWrite"
                            : paramSection == "Output" || next == ":=" || prev == "=>" ? "write" : "read";
                        Plc(Symbol(symbol), access, "SCL", scope, id, uid);
                    }
                    if (n.Descendants(ns + "Access").Any() || n.Descendants(ns + "Token").Any(t => Names.Equals(Attr(t, "Text"), "RETURN")))
                        parsed.HasProgramBody = true;
                    string body = StructuredTextBody(n);
                    if (body.Length > 0) parsed.SclBodies.Add(body);
                    // 检查 StructuredText/v3 Token 中的裸绝对输出/位存储地址
                    foreach (var tok in n.Descendants(ns + "Token"))
                    {
                        string tVal = Attr(tok, "Text");
                        if (tVal.StartsWith("%Q", StringComparison.OrdinalIgnoreCase) || tVal.StartsWith("%M", StringComparison.OrdinalIgnoreCase))
                            parsed.AbsoluteAddresses.Add(tVal);
                    }
                }
                else if (n.Name.LocalName == "Graph")
                {
                    if (n.Descendants().Any(x => x.Name.LocalName == "Step" || x.Name.LocalName == "Transition"))
                        parsed.HasProgramBody = true;
                    // 解析 S7-GRAPH（顺控流程图）步、动作、转换条件与连接拓扑（兼容 Graph/v3..v5）
                    var stepNamesByNum = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var step in n.Descendants().Where(e => e.Name.LocalName == "Step"))
                    {
                        string num = Attr(step, "Number");
                        string sName = Attr(step, "Name");
                        string stepTag = "Step" + (num.Length > 0 ? num : "?") + (sName.Length > 0 ? "(" + sName + ")" : "");
                        if (num.Length > 0) stepNamesByNum[num] = stepTag;
                        foreach (var action in step.Descendants().Where(e => e.Name.LocalName == "Action"))
                        {
                            string qual = Attr(action, "Qualifier");
                            if (qual.Length == 0) qual = "N";
                            foreach (var call in action.Descendants().Where(e => e.Name.LocalName == "CallInfo"))
                            {
                                string cName = Attr(call, "Name");
                                if (cName.Length > 0) Plc(cName, "call", "GRAPH", "block", stepTag, Attr(call.Parent, "UId"), detail: "GraphAction." + qual);
                            }
                            foreach (var acc in action.Descendants().Where(e => e.Name.LocalName == "Access"))
                            {
                                string scope = Attr(acc, "Scope");
                                var symEl = acc.Elements().FirstOrDefault(e => e.Name.LocalName == "Symbol");
                                if (symEl != null)
                                {
                                    string sym = Symbol(symEl);
                                    string access = qual.Equals("S", StringComparison.OrdinalIgnoreCase) || qual.Equals("R", StringComparison.OrdinalIgnoreCase)
                                        || qual.Equals("N", StringComparison.OrdinalIgnoreCase) || qual.Equals("D", StringComparison.OrdinalIgnoreCase)
                                        || qual.Equals("L", StringComparison.OrdinalIgnoreCase) || qual.Equals("P", StringComparison.OrdinalIgnoreCase)
                                        || qual.Equals("C", StringComparison.OrdinalIgnoreCase)
                                        ? "write" : "readWrite";
                                    Plc(sym, access, "GRAPH", scope.Length > 0 ? scope : "GlobalVariable", stepTag, Attr(acc, "UId"), detail: "GraphAction." + qual);
                                }
                            }
                            foreach (var tok in action.Descendants().Where(e => e.Name.LocalName == "Token"))
                            {
                                string tVal = Attr(tok, "Text");
                                if (tVal.StartsWith("%Q", StringComparison.OrdinalIgnoreCase) || tVal.StartsWith("%M", StringComparison.OrdinalIgnoreCase))
                                    parsed.AbsoluteAddresses.Add(tVal);
                            }
                        }
                    }

                    foreach (var trans in n.Descendants().Where(e => e.Name.LocalName == "Transition"))
                    {
                        string tNum = Attr(trans, "Number");
                        string tName = Attr(trans, "Name");
                        string transTag = "Trans" + (tNum.Length > 0 ? tNum : "?") + (tName.Length > 0 ? "(" + tName + ")" : "");
                        foreach (var acc in trans.Descendants().Where(e => e.Name.LocalName == "Access"))
                        {
                            var symEl = acc.Elements().FirstOrDefault(e => e.Name.LocalName == "Symbol");
                            if (symEl != null)
                                Plc(Symbol(symEl), "read", "GRAPH", Attr(acc, "Scope").Length > 0 ? Attr(acc, "Scope") : "GlobalVariable", transTag, Attr(acc, "UId"), detail: "GraphTransition");
                        }
                    }

                    var connections = n.Descendants().Where(e => e.Name.LocalName == "Connection").ToArray();
                    if (connections.Length > 0 && stepNamesByNum.Count > 0)
                    {
                        var stepsWithOutgoing = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var conn in connections)
                        {
                            var from = conn.Elements().FirstOrDefault(e => e.Name.LocalName == "NodeFrom");
                            if (from == null) continue;
                            foreach (var sr in from.Descendants().Where(e => e.Name.LocalName == "StepRef"))
                            {
                                string num = Attr(sr, "Number");
                                if (num.Length > 0) stepsWithOutgoing.Add(num);
                            }
                        }
                        foreach (var kv in stepNamesByNum)
                        {
                            if (!stepsWithOutgoing.Contains(kv.Key))
                                parsed.GraphDeadSteps.Add(kv.Value);
                        }
                    }
                }
                else localGaps.Add(r.Path + ":unsupported-network");
            }

            if (!parsed.HasProgramBody && !db && !udt) localGaps.Add(r.Path + ":no-code");
            parsed.Limitations.AddRange(localGaps);
            return parsed;
        }

        // Match the declared bounds without materializing every element of a large DB array.
        internal static bool TryArrayType(string dataType, out int low, out int high, out string element)
        {
            var match = Regex.Match(dataType, @"\AArray\s*\[\s*(-?[0-9]+)\s*\.\.\s*(-?[0-9]+)\s*\]\s+of\s+([A-Za-z]+)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
            low = high = 0;
            element = match.Groups[3].Value;
            return match.Success &&
                int.TryParse(match.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out low) &&
                int.TryParse(match.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out high) && low <= high;
        }

        internal static string ControllerField(string key)
        {
            // Preserve ambiguous quoted names containing dots. Flatten only unambiguous path segments.
            if (key.IndexOf('"') >= 0)
            {
                var segments = LadV16Impact.AddressParts(key);
                if (segments != null && segments.All(x => x.IndexOf('.') < 0 && x.IndexOf('"') < 0))
                    return string.Join(".", segments);
            }
            // The generated link uses "DB".Field, while V16 can export DB.Field after import.
            if (key.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = key.IndexOf("\".", StringComparison.Ordinal);
                if (end > 1 && key.IndexOf('"', 1) == end && key.IndexOf('"', end + 1) < 0 &&
                    key.Substring(1, end - 1).IndexOf('.') < 0)
                    return key.Substring(1, end - 1) + key.Substring(end + 1);
            }
            var parts = key.IndexOf("\".\"", StringComparison.Ordinal) >= 0 ? LadV16Impact.AddressParts("\"" + key + "\"") : null;
            return parts == null ? key : string.Join(".", parts);
        }

        /// <summary>
        /// 将全量 HMI 导出资源与 PLC 变量/DB 声明按显式连接映射联结为结构化绑定行。
        /// </summary>
        internal static List<XrefRow> ResolveHmiBindings(
            IEnumerable<HmiResourceInput> hmiResources,
            IEnumerable<(string plc, string name, string address, string dataType)> declarations,
            IDictionary<string, string> mappings,
            ISet<string> gaps, bool controllerTargets = false)
        {
            var hmiArray = hmiResources.ToArray();
            if (hmiArray.Length == 0) return new List<XrefRow>();
            var report = HmiReferenceAnalyzer.Analyze(new HmiAnalysisInput { Resources = hmiArray });
            return ResolveHmiBindingsFromReport(report, declarations, mappings, gaps, controllerTargets);
        }

        /// <summary>
        /// 基于已缓存的 HmiAnalysisReport 执行 O(HmiRefs) 轻量联结，供会话增量更新单块 PLC 时零重复解析 HMI XML。
        /// </summary>
        internal static List<XrefRow> ResolveHmiBindingsFromReport(
            HmiAnalysisReport? report,
            IEnumerable<(string plc, string name, string address, string dataType)> declarations,
            IDictionary<string, string> mappings,
            ISet<string> gaps, bool controllerTargets = false)
        {
            var result = new List<XrefRow>();
            if (report == null) return result;
            var tags = report.Tags.ToDictionary(t => t.Id);
            var index = new Dictionary<string, List<(string name, string dataType)>>(Names);
            foreach (var d in declarations)
            {
                foreach (string value in new[] { d.name, LadV16Io.NormalizeAddress(d.address) }.Distinct(Names))
                {
                    if (!Valid(value) || !Valid(d.name)) continue;
                    string id = d.plc + "\n" + value;
                    if (!index.TryGetValue(id, out var hits)) index.Add(id, hits = new List<(string, string)>());
                    if (hits.Count < 2) hits.Add((d.name, d.dataType));
                }
            }
            foreach (var d in report.Diagnostics) gaps.Add(d.ResourcePath + ":" + d.Code);
            // A screen points to an HMI tag. The PLC symbol itself lives in the tag table's
            // ControllerTag link, even when the tag is used by many screens or none at all.
            var used = new HashSet<string>(report.References.Where(x => x.LinkType == "Tag").Select(x => x.TagId));
            foreach (var link in report.References.Where(x => x.LinkType == "Tag" || x.LinkType == "ControllerTag"))
            {
                if (!tags.TryGetValue(link.TagId, out var t)) { gaps.Add(link.ResourcePath + ":" + link.Status); continue; }
                bool controller = link.LinkType == "ControllerTag";
                if (controller && !controllerTargets && used.Contains(link.TagId)) continue;
                string key = controller && link.ReferenceText.Length != 0 ? link.ReferenceText :
                    t.ControllerSymbol.Length == 0 ? t.LogicalAddress : t.ControllerSymbol;
                string plcId = "", symbol = t.Name, status = "internal";
                if (link.Status == "indirect" || t.Multiplexed || t.AliasTag.Length != 0 || t.Issues.Length != 0)
                { status = "indirect"; gaps.Add(link.ResourcePath + ":indirect"); }
                else if (t.Connection.Length != 0 || controller)
                {
                    status = "unmapped";
                    if (mappings.TryGetValue(t.HmiId + "\n" + t.Connection, out string mapped))
                    {
                        plcId = mapped;
                        string field = t.ControllerSymbol.Length == 0 ? LadV16Io.NormalizeAddress(key) : ControllerField(key);
                        status = "unresolved";
                        if (Valid(field) && index.TryGetValue(mapped + "\n" + field, out var hits))
                        {
                            status = hits.Count == 1 ? "mapped" : "ambiguous";
                            if (status == "mapped") symbol = hits[0].name;
                        }
                        else if (Valid(field) && field.EndsWith("]", StringComparison.Ordinal))
                        {
                            int open = field.LastIndexOf('[');
                            if (open > 0 && int.TryParse(field.Substring(open + 1, field.Length - open - 2),
                                NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int subscript) &&
                                index.TryGetValue(mapped + "\n" + field.Substring(0, open), out var arrays))
                            {
                                if (arrays.Count > 1) status = "ambiguous";
                                else if (TryArrayType(arrays[0].dataType, out int low, out int high, out _) &&
                                    subscript >= low && subscript <= high)
                                {
                                    status = "mapped";
                                    symbol = arrays[0].name + "[" + subscript.ToString(CultureInfo.InvariantCulture) + "]";
                                }
                            }
                        }
                    }
                    if (status != "mapped") gaps.Add(link.ResourcePath + ":" + status);
                }
                if (controllerTargets && !controller && t.ControllerSymbol.Length != 0) continue;
                result.Add(new XrefRow
                {
                    IsHmi = true, PlcId = plcId, HmiId = t.HmiId, Path = link.ResourcePath,
                    Screen = controller ? "" : link.ResourceName, Control = link.ControlName, Language = "HMI",
                    Access = "binding", Symbol = symbol, Tag = t.Name, Connection = t.Connection,
                    ControllerSymbol = key, Status = status, XPath = link.XPath
                });
            }
            return result;
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (input.Resources == null || input.Resources.Length < 1 || input.Resources.Length > 512 ||
               input.Mappings == null || input.Mappings.Length > 256 || input.SkippedProtected == null ||
               input.SkippedProtected.Length > 512 || input.SkippedProtected.Any(x => !Valid(x)) ||
               input.Symbol == null || input.Symbol.Length > 512) throw new ArgumentException("Invalid reference query.");
            var mappings = MergeMappings(input.Mappings);
            var sources = new HashSet<string>(Names);
            var hmi = new List<HmiResourceInput>();
            var declarations = new List<(string plc, string name, string address, string dataType)>();
            var rows = new List<object>();
            var gaps = new HashSet<string>(Names);
            int count = 0, total = 0;

            void Add(object row)
            {
                if (rows.Count >= 30000) throw new ArgumentException("Narrow the reference query or split the export.");
                rows.Add(row);
            }

            foreach (var r in input.Resources)
            {
                if (r == null || !Valid(r.DeviceId) || !Valid(r.Path) || r.Xml == null || (total += r.Xml.Length) > 4194304 ||
                    !sources.Add(r.DeviceId + "\n" + r.Path)) throw new ArgumentException("Supply unique device/path pairs and bounded XML.");
                var parsed = ParseResource(r, 4194304, 150000, ref count);
                foreach (var gap in parsed.Limitations) gaps.Add(gap);
                if (parsed.IsHmi && parsed.HmiInput != null)
                {
                    hmi.Add(parsed.HmiInput);
                    continue;
                }
                declarations.AddRange(parsed.Declarations);
                foreach (var row in parsed.PlcRows)
                {
                    if (MatchesSymbol(input.Symbol, row.Symbol) || (row.Address.Length != 0 && MatchesSymbol(input.Symbol, row.Address)))
                        Add(row.ToWireObject());
                }
            }

            foreach (var binding in ResolveHmiBindings(hmi, declarations, mappings, gaps))
            {
                if (MatchesSymbol(input.Symbol, binding.Symbol) || MatchesSymbol(input.Symbol, binding.Tag) ||
                    (binding.ControllerSymbol.Length != 0 && MatchesSymbol(input.Symbol, binding.ControllerSymbol)))
                    Add(binding.ToWireObject());
            }

            return ExtensionWire.Json(new
            {
                staticAnalysisOnly = true, nativeCrossReference = false, complete = false, projectChanged = false,
                inputSha256 = TextListDocument.Hash(args.GetRawText()), resources = input.Resources.Length, skippedProtected = input.SkippedProtected,
                limitations = gaps.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(), limitationCount = gaps.Count,
                page = HmiAnalysisOperations.Page(rows, input.Offset, input.MaxItems),
                scope = "Supplied XML only. Excludes protected code, scripts, indirect aliases and runtime state. HMI connections require explicit mapping."
            });
        }
    }
}
