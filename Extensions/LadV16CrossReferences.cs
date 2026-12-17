using System;
using System.Collections.Generic;
using System.Linq;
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

        /// <summary>
        /// 单个 SimaticML V16 导出资源的完整解析产物，用于无重复解析地增量建索引。
        /// </summary>
        internal sealed class ParsedResource
        {
            public string DeviceId { get; set; } = "";
            public string Path { get; set; } = "";
            public string Sha256 { get; set; } = "";
            public string Kind { get; set; } = "";
            public string BlockName { get; set; } = "";
            public int XmlChars { get; set; }
            public bool IsHmi { get; set; }
            public HmiResourceInput? HmiInput { get; set; }
            public List<XrefRow> PlcRows { get; } = new List<XrefRow>();
            public List<(string plc, string name, string address)> Declarations { get; } = new List<(string, string, string)>();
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
            if (pin == "bit" && (instruction == "PContact" || instruction == "NContact" || instruction == "PBox" || instruction == "NBox")) return "readWrite";
            if (pin == "operand" && new[] { "Sr", "Rs", "SR", "RS" }.Contains(instruction)) return "readWrite";
            if (new[] { "TON", "TOF", "TP", "TONR" }.Contains(instruction))
                return pin == "IN" || pin == "PT" || pin == "R" ? "read" : pin == "Q" || pin == "ET" ? "write" : "unknown";
            if (new[] { "CTU", "CTD", "CTUD" }.Contains(instruction))
                return pin == "CU" || pin == "CD" || pin == "R" || pin == "LD" || pin == "PV" ? "read" : pin == "Q" || pin == "QU" || pin == "QD" || pin == "CV" ? "write" : "unknown";
            if (new[] { "A", "O", "X", "Not", "PBox", "NBox" }.Contains(instruction))
                return pin == "out" ? "write" : pin == "in" || pin.StartsWith("in", StringComparison.Ordinal) ? "read" : "unknown";
            if (new[] { "RD_LOC_T", "RD_SINFO", "RT_INFO", "TIME_TCK" }.Contains(instruction))
                return pin == "MODE" || pin == "OB" ? "read" : pin == "OUT" || pin == "TOP_SI" || pin == "START_UP_SI" || pin == "INFO" || pin == "RET_VAL" || pin == "Ret_Val" || pin == "out" ? "write" : "unknown";
            if (!new[] { "Move", "S_Move", "Convert", "Add", "Mul", "Div", "Sub", "Gt", "Ge", "Lt", "Le", "Eq", "Ne", "R_TRIG", "F_TRIG", "Sr", "Rs", "SR", "RS",
                "T_CONV", "T_DIFF", "T_ADD", "T_SUB", "Exp", "Sqr", "Sqrt", "Sin", "Cos", "Tan", "Abs", "Neg", "Min", "Max", "Limit", "Sel", "Mux" }.Contains(instruction)) return "unknown";
            if (pin == "Q" || pin == "q" || pin == "OUT" || pin == "RET_VAL" || pin == "Ret_Val" || pin.StartsWith("out", StringComparison.Ordinal)) return "write";
            if (pin == "CLK" || pin == "r" || pin == "s" || pin == "r1" || pin == "s1" || pin == "IN" || pin.StartsWith("IN", StringComparison.Ordinal) || pin.StartsWith("in", StringComparison.Ordinal) || pin == "G" || pin == "K" || pin == "MN" || pin == "MX") return "read";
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
            _ => localName.StartsWith("Hmi.", StringComparison.Ordinal) ? "Hmi" : "Other"
        };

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
            foreach (var x in obj.DescendantsAndSelf())
            {
                if (++nodeCounter > maxNodes || x.Ancestors().Take(65).Count() > 64)
                    throw new ArgumentException("Reference analysis XML limits exceeded.");
            }

            var a = obj.Element("AttributeList");
            string block = a?.Element("Name")?.Value ?? "";
            var parsed = new ParsedResource
            {
                DeviceId = r.DeviceId,
                Path = r.Path,
                Sha256 = precomputedSha256 ?? TextListDocument.Hash(r.Xml),
                Kind = ResourceKind(obj.Name.LocalName),
                BlockName = block,
                XmlChars = r.Xml.Length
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

            if (obj.Name.LocalName == "SW.Tags.PlcTagTable")
            {
                foreach (var t in obj.Descendants("SW.Tags.PlcTag").Elements("AttributeList"))
                {
                    string name = t.Element("Name")?.Value ?? "", addr = t.Element("LogicalAddress")?.Value ?? "";
                    parsed.Declarations.Add((r.DeviceId, name, addr));
                    Plc(name, "declaration", "TAG", "GlobalVariable", address: addr);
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
            void VisitMembers(XElement container, string parentKey, bool inMember)
            {
                foreach (var child in container.Elements())
                {
                    string local = child.Name.LocalName;
                    if (local == "Sections")
                    {
                        if (inMember && !(globalDb || udt)) continue;
                        VisitMembers(child, parentKey, inMember);
                    }
                    else if (local == "Section")
                    {
                        if (inMember && Attr(child, "Name") != "None") continue;
                        VisitMembers(child, parentKey, inMember);
                    }
                    else if (local == "Member")
                    {
                        string memberName = Attr(child, "Name");
                        string key = parentKey.Length == 0 ? memberName : parentKey + "." + memberName;
                        string type = Attr(child, "Datatype");
                        string qualified = (db || udt ? block + "." : "") + key;
                        Plc(qualified, "declaration", "Interface", db ? "GlobalVariable" : udt ? "typeMember" : "LocalVariable", detail: type);
                        if (globalDb) parsed.Declarations.Add((r.DeviceId, qualified, ""));
                        if (type.StartsWith("\"", StringComparison.Ordinal) && type.EndsWith("\"", StringComparison.Ordinal))
                            Plc(type.Trim('"'), "typeUse", "Interface", "type", detail: qualified);
                        // 带 Version 属性的系统功能块实例（如 TON_TIME/Program_Alarm）不再展开其内部成员。
                        if (child.Attribute("Version") == null) VisitMembers(child, key, true);
                    }
                }
            }
            foreach (var iface in a?.Elements("Interface") ?? Array.Empty<XElement>()) VisitMembers(iface, "", false);

            var units = obj.Elements("ObjectList").Elements("SW.Blocks.CompileUnit").ToArray();
            if (units.Length == 0 && !db && !udt) localGaps.Add(r.Path + ":no-code");
            foreach (var unit in units)
            {
                string id = Attr(unit, "ID");
                string unitLang = unit.Element("AttributeList")?.Element("ProgrammingLanguage")?.Value ?? blockLang;
                string flgLang = unitLang == "FBD" ? "FBD" : "LAD";
                var n = unit.Element("AttributeList")?.Element("NetworkSource")?.Elements().SingleOrDefault();
                if (n == null) continue;
                XNamespace ns = n.Name.Namespace;
                if (n.Name == LadV16Document.Flg + "FlgNet")
                {
                    var parts = n.Element(ns + "Parts")!.Elements().ToDictionary(e => Attr(e, "UId"));
                    foreach (var wire in n.Element(ns + "Wires")!.Elements(ns + "Wire"))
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
                                }
                                Plc(Symbol(sym), access, flgLang, Attr(part, "Scope"), id, uid, op + "." + port);
                            }
                        }
                    }
                    foreach (var call in n.Descendants(ns + "CallInfo"))
                        Plc(Attr(call, "Name"), "call", flgLang, "block", id, Attr(call.Parent, "UId"));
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
                        if (acc.Element(ns + "Symbol") is not XElement symbol) continue;
                        bool Significant(XElement x) => x.Name.LocalName != "Blank" && x.Name.LocalName != "NewLine" && x.Name.LocalName != "Comment";
                        string next = Attr(acc.ElementsAfterSelf().FirstOrDefault(Significant), "Text");
                        string prev = Attr(acc.ElementsBeforeSelf().LastOrDefault(Significant), "Text");
                        string paramSection = acc.Parent?.Name == ns + "Parameter" ? Attr(acc.Parent, "Section") : "";
                        string access = paramSection == "InOut" ? "readWrite"
                            : paramSection == "Output" || next == ":=" || prev == "=>" ? "write" : "read";
                        Plc(Symbol(symbol), access, "SCL", scope, id, uid);
                    }
                }
                else localGaps.Add(r.Path + ":unsupported-network");
            }

            parsed.Limitations.AddRange(localGaps);
            return parsed;
        }

        /// <summary>
        /// 将全量 HMI 导出资源与 PLC 变量/DB 声明按显式连接映射联结为结构化绑定行。
        /// </summary>
        internal static List<XrefRow> ResolveHmiBindings(
            IEnumerable<HmiResourceInput> hmiResources,
            IEnumerable<(string plc, string name, string address)> declarations,
            IDictionary<string, string> mappings,
            ISet<string> gaps)
        {
            var result = new List<XrefRow>();
            var hmiArray = hmiResources.ToArray();
            if (hmiArray.Length == 0) return result;

            var report = HmiReferenceAnalyzer.Analyze(new HmiAnalysisInput { Resources = hmiArray });
            var tags = report.Tags.ToDictionary(t => t.Id);
            var index = new Dictionary<string, List<string>>(Names);
            foreach (var d in declarations)
            {
                foreach (string value in new[] { d.name, d.address }.Distinct(Names))
                {
                    if (!Valid(value) || !Valid(d.name)) continue;
                    string id = d.plc + "\n" + value;
                    if (!index.TryGetValue(id, out var hits)) index.Add(id, hits = new List<string>());
                    if (hits.Count < 2) hits.Add(d.name);
                }
            }
            foreach (var d in report.Diagnostics) gaps.Add(d.ResourcePath + ":" + d.Code);
            foreach (var link in report.References.Where(x => x.LinkType == "Tag"))
            {
                if (!tags.TryGetValue(link.TagId, out var t)) { gaps.Add(link.ResourcePath + ":" + link.Status); continue; }
                string key = t.ControllerSymbol.Length == 0 ? t.LogicalAddress : t.ControllerSymbol;
                string plcId = "", symbol = t.Name, status = "internal";
                if (link.Status == "indirect" || t.Multiplexed || t.AliasTag.Length != 0 || t.Issues.Length != 0)
                { status = "indirect"; gaps.Add(link.ResourcePath + ":indirect"); }
                else if (t.Connection.Length != 0)
                {
                    status = "unmapped";
                    if (mappings.TryGetValue(t.HmiId + "\n" + t.Connection, out string mapped))
                    {
                        plcId = mapped;
                        var parts = key.IndexOf("\".\"", StringComparison.Ordinal) >= 0 ? LadV16Impact.AddressParts("\"" + key + "\"") : null;
                        string field = parts == null ? key : string.Join(".", parts);
                        status = "unresolved";
                        if (Valid(field) && index.TryGetValue(mapped + "\n" + field, out var hits))
                        {
                            status = hits.Count == 1 ? "mapped" : "ambiguous";
                            if (status == "mapped") symbol = hits[0];
                        }
                    }
                    if (status != "mapped") gaps.Add(link.ResourcePath + ":" + status);
                }
                result.Add(new XrefRow
                {
                    IsHmi = true, PlcId = plcId, HmiId = t.HmiId, Path = link.ResourcePath,
                    Screen = link.ResourceName, Control = link.ControlName, Language = "HMI",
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
            var mappings = new Dictionary<string, string>(Names);
            foreach (var m in input.Mappings)
            {
                if (m == null || !Valid(m.Connection) || !Valid(m.PlcId) || !Valid(m.HmiId)) throw new ArgumentException("Invalid connection mapping.");
                mappings.Add(m.HmiId + "\n" + m.Connection, m.PlcId);
            }
            var sources = new HashSet<string>(Names);
            var hmi = new List<HmiResourceInput>();
            var declarations = new List<(string plc, string name, string address)>();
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
