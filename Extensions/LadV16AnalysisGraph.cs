using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    internal sealed class LadV16Reference
    {
        public string BlockId { get; set; } = "";
        public string NetworkId { get; set; } = "";
        public string PartUid { get; set; } = "";
        public string AccessUid { get; set; } = "";
        public string Pin { get; set; } = "";
        public string Instruction { get; set; } = "";
        public string Role { get; set; } = "unknown";
        public LadV16Symbol Symbol { get; set; } = null!;
    }
    internal sealed class LadV16Writer
    {
        internal LadV16Network Network = null!;
        internal LadV16Reference Reference = null!;
        internal string Key => Reference.Symbol.Key(Reference.BlockId);
        internal string Signature => Reference.BlockId + ":" + Reference.Instruction + ":" + Network.Signature;
    }
    internal sealed class LadV16Network
    {
        internal string BlockId = "", Id = "";
        internal Func<string> ContentSignature = null!;
        private string? signatureCache;
        internal Func<string>? SignatureFactory;
        internal string Signature
        {
            get => signatureCache ??= (SignatureFactory != null ? SignatureFactory() : "");
            set { signatureCache = value; SignatureFactory = null; }
        }
        internal Dictionary<string, XElement> Parts = new Dictionary<string, XElement>(StringComparer.Ordinal);
        internal Dictionary<string, XElement> Accesses = new Dictionary<string, XElement>(StringComparer.Ordinal);
        internal Dictionary<string, XElement> Ports = new Dictionary<string, XElement>(StringComparer.Ordinal);
        internal List<LadV16Reference> References = new List<LadV16Reference>();
        internal List<string> Issues = new List<string>();
        internal static string Uid(XElement element) => int.Parse((string)element.Attribute("UId")!, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        internal static string Kind(XElement part) => part.Name.LocalName == "Call" ? "Call" : (string?)part.Attribute("Name") ?? "";
        internal XElement? Operand(string uid)
        {
            if (!Ports.TryGetValue(uid + ":operand", out var wire)) return null;
            if (wire.Elements().Any(e => e.Name != LadV16Document.Flg + "IdentCon" && (e.Name != LadV16Document.Flg + "NameCon" || (string?)e.Attribute("Name") != "operand"))) return null;
            var identifiers = wire.Elements(LadV16Document.Flg + "IdentCon").ToArray();
            return identifiers.Length == 1 && Accesses.TryGetValue(Uid(identifiers[0]), out var access) ? access : null;
        }
        internal static LadV16Symbol? Symbol(XElement? access)
        {
            if (access == null) return null;
            var symbol = access.Element(LadV16Document.Flg + "Symbol");
            string scope = (string?)access.Attribute("Scope") ?? "";
            if (symbol == null || !new[] { "GlobalVariable", "LocalVariable" }.Contains(scope)
                || access.Elements().Count() != 1 || access.Attributes().Any(a => a.Name != "UId" && a.Name != "Scope")) return null;
            if (symbol.Elements().Any(e => e.Name != LadV16Document.Flg + "Component" && !(e.Name == LadV16Document.Flg + "Address" && (string?)e.Attribute("Informative") == "true"))
                || symbol.Elements(LadV16Document.Flg + "Component").Any(e => e.HasElements || e.Attributes().Any(a => a.Name != "Name"))) return null;
            var result = new LadV16Symbol { Scope = scope, Components = symbol.Elements(LadV16Document.Flg + "Component").Select(e => (string?)e.Attribute("Name") ?? "").ToArray() };
            result.Validate(); return result;
        }
        internal static bool? BooleanLiteral(XElement? access)
        {
            var constant = access?.Element(LadV16Document.Flg + "Constant");
            if ((string?)access?.Attribute("Scope") != "LiteralConstant" || access!.Elements().Count() != 1 || constant == null || constant.Elements().Count() != 2
                || constant.Elements(LadV16Document.Flg + "ConstantType").Count() != 1 || constant.Elements(LadV16Document.Flg + "ConstantValue").Count() != 1
                || constant.Elements().Any(e => e.HasElements) || !string.Equals(constant.Element(LadV16Document.Flg + "ConstantType")!.Value, "Bool", StringComparison.OrdinalIgnoreCase)) return null;
            return bool.TryParse(constant.Element(LadV16Document.Flg + "ConstantValue")!.Value, out bool value) ? value : (bool?)null;
        }
        internal static bool Supported(XElement part)
        {
            string kind = Kind(part);
            if (!new[] { "Contact", "Coil", "SCoil", "RCoil", "O", "A", "X", "Not" }.Contains(kind)) return false;
            if (part.Attributes().Any(a => a.Name != "Name" && a.Name != "UId" && a.Name != "Version")) return false;
            if (part.Elements().Any(e => e.Name != LadV16Document.Flg + "Negated" && e.Name != LadV16Document.Flg + "TemplateValue")) return false;
            bool isMultiGate = kind == "O" || kind == "A" || kind == "X";
            if (isMultiGate)
            {
                if (part.Elements(LadV16Document.Flg + "TemplateValue").Any(e => (string?)e.Attribute("Name") != "Card")) return false;
                if (part.Elements(LadV16Document.Flg + "Negated").Any(e => !((string?)e.Attribute("Name") ?? "").StartsWith("in", StringComparison.Ordinal))) return false;
                return true;
            }
            if (kind == "Not")
            {
                return !part.Elements(LadV16Document.Flg + "TemplateValue").Any() && !part.Elements(LadV16Document.Flg + "Negated").Any();
            }
            if (part.Elements(LadV16Document.Flg + "Negated").Any(e => (string?)e.Attribute("Name") != "operand") || part.Elements(LadV16Document.Flg + "Negated").Count() > 1) return false;
            if (part.Elements(LadV16Document.Flg + "TemplateValue").Any(e => (string?)e.Attribute("Name") != "operand_type" || !string.Equals(e.Value, "Bool", StringComparison.OrdinalIgnoreCase))) return false;
            return true;
        }
        internal void ValidateFlow()
        {
            var edges = Parts.Keys.ToDictionary(k => k, k => new List<string>(), StringComparer.Ordinal);
            foreach (var part in Parts)
            {
                string kind = Kind(part.Value); if (!Supported(part.Value)) continue;
                bool isMultiGate = kind == "O" || kind == "A" || kind == "X";
                var pins = isMultiGate
                    ? Enumerable.Range(1, int.Parse(part.Value.Elements(LadV16Document.Flg + "TemplateValue").Single(e => (string?)e.Attribute("Name") == "Card").Value)).Select(i => "in" + i)
                    : new[] { "in" };
                foreach (string pin in pins)
                {
                    if (!Ports.TryGetValue(part.Key + ":" + pin, out var wire)) { Issues.Add("缺少能流端口: " + part.Key + ":" + pin); continue; }
                    var sources = wire.Elements().Where(e => e.Name == LadV16Document.Flg + "Powerrail" || e.Name == LadV16Document.Flg + "IdentCon" || e.Name == LadV16Document.Flg + "NameCon" && (string?)e.Attribute("Name") == "out").ToArray();
                    if (sources.Length != 1 || wire.Elements().Any(e => e.Name != LadV16Document.Flg + "NameCon" && e.Name != LadV16Document.Flg + "Powerrail" && e.Name != LadV16Document.Flg + "IdentCon")) Issues.Add("能流来源不唯一或未解析: " + part.Key);
                    foreach (var source in sources.Where(e => e.Name == LadV16Document.Flg + "NameCon")) edges[part.Key].Add(Uid(source));
                }
            }
            var visited = new HashSet<string>(StringComparer.Ordinal); var active = new HashSet<string>(StringComparer.Ordinal);
            void Visit(string key, int depth)
            {
                if (active.Contains(key)) { Issues.Add("能流存在循环引用: " + key); return; }
                if (visited.Contains(key)) return;
                if (depth > 64) { Issues.Add("能流深度超过 64 层"); return; }
                active.Add(key); foreach (string next in edges[key]) Visit(next, depth + 1); active.Remove(key); visited.Add(key);
            }
            foreach (string key in edges.Keys) Visit(key, 0);
        }
    }
    internal sealed class LadV16Graph
    {
        internal string BlockId = "", SourceSha256 = "";
        private string? headerSignatureCache;
        internal Func<string>? HeaderSignatureFactory;
        internal string HeaderSignature
        {
            get => headerSignatureCache ??= (HeaderSignatureFactory != null ? HeaderSignatureFactory() : "");
            set { headerSignatureCache = value; HeaderSignatureFactory = null; }
        }
        internal List<LadV16Network> Networks = new List<LadV16Network>();
        internal IEnumerable<LadV16Reference> References => Networks.SelectMany(n => n.References);
        internal IEnumerable<string> Issues => Networks.SelectMany(n => n.Issues.Select(i => n.Id + ": " + i));
        internal IEnumerable<LadV16Writer> Writers => Networks.SelectMany(n => n.References.Where(r => r.Role == "write").Select(r => new LadV16Writer { Network = n, Reference = r }));
        internal IEnumerable<LadV16Reference> Reads(LadV16Writer writer) => writer.Network.References.Where(r => r.Role != "write");
    }
    internal sealed partial class LadV16Document
    {
        internal LadV16Graph AnalysisGraph(string? owner = null)
        {
            var headerAttr = block.Element("AttributeList")!;
            var blockName = block.Name;
            var graph = new LadV16Graph
            {
                BlockId = owner ?? headerAttr.Element("Name")!.Value,
                SourceSha256 = SourceSha256,
                HeaderSignatureFactory = () => blockName + ":" + NetworkSignature(headerAttr)
            };
            foreach (var unit in networks.Where(n => !IsEmpty(n)))
            {
                var net = Network(unit);
                int netIndex = graph.Networks.Count;
                var model = new LadV16Network
                {
                    BlockId = graph.BlockId,
                    Id = (string)unit.Attribute("ID")!,
                    ContentSignature = () => NetworkSignature(net),
                    SignatureFactory = () => graph.HeaderSignature + ":" + netIndex + ":" + NetworkSignature(net)
                };
                foreach (var node in net.Element(Flg + "Parts")!.Elements())
                {
                    if (node.Name == Flg + "Access") model.Accesses.Add(LadV16Network.Uid(node), node);
                    else
                    {
                        model.Parts.Add(LadV16Network.Uid(node), node);
                        if (!LadV16Network.Supported(node)) model.Issues.Add("未解释指令或修饰: " + LadV16Network.Kind(node));
                    }
                }
                foreach (var wire in net.Element(Flg + "Wires")!.Elements())
                {
                    foreach (var pin in wire.Elements(Flg + "NameCon")) model.Ports.Add(LadV16Network.Uid(pin) + ":" + (string)pin.Attribute("Name")!, wire);
                    foreach (var ident in wire.Elements(Flg + "IdentCon"))
                    {
                        if (!model.Accesses.TryGetValue(LadV16Network.Uid(ident), out var access)) { model.Issues.Add("嵌套访问尚未解析: " + LadV16Network.Uid(ident)); continue; }
                        var symbol = LadV16Network.Symbol(access);
                        if (symbol == null) { if (access.Element(Flg + "Symbol") != null) model.Issues.Add("未解析符号/寻址: " + LadV16Network.Uid(access)); continue; }
                        foreach (var endpoint in wire.Elements(Flg + "NameCon"))
                        {
                            string uid = LadV16Network.Uid(endpoint), pin = (string)endpoint.Attribute("Name")!, kind = LadV16Network.Kind(model.Parts[uid]);
                            bool isFbdGateRead = (new[] { "A", "O", "X" }.Contains(kind) && pin.StartsWith("in", StringComparison.Ordinal))
                                || (kind == "Not" && pin == "in");
                            string role = (pin == "operand" && kind == "Contact") || isFbdGateRead ? "read"
                                : pin == "operand" && new[] { "Coil", "SCoil", "RCoil" }.Contains(kind) ? "write" : "unknown";
                            model.References.Add(new LadV16Reference { BlockId = graph.BlockId, NetworkId = model.Id, PartUid = uid, AccessUid = LadV16Network.Uid(access), Pin = pin, Instruction = kind, Role = role, Symbol = symbol });
                            if (role == "unknown") model.Issues.Add("引用读写方向未知: " + uid + ":" + pin);
                        }
                    }
                }
                foreach (var part in model.Parts)
                {
                    string kind = LadV16Network.Kind(part.Value);
                    if (kind == "Contact" && LadV16Network.Symbol(model.Operand(part.Key)) == null && !LadV16Network.BooleanLiteral(model.Operand(part.Key)).HasValue)
                        model.Issues.Add("触点操作数或类型未解析: " + part.Key);
                    if (new[] { "Coil", "SCoil", "RCoil" }.Contains(kind) && LadV16Network.Symbol(model.Operand(part.Key)) == null) model.Issues.Add("线圈写入目标不明确: " + part.Key);
                    if (!new[] { "Contact", "O", "A", "X", "Not" }.Contains(kind) && model.Ports.ContainsKey(part.Key + ":out")) model.Issues.Add("线圈/调用的后续能流尚未解释: " + part.Key);
                }
                model.ValidateFlow(); graph.Networks.Add(model);
            }
            if (graph.References.Count() > 8192) throw new ArgumentException("引用数超过 8192，请缩小块范围。");
            return graph;
        }
        private static string NetworkSignature(XElement net)
        {
            var copy = new XElement(net);
            var definitions = copy.Descendants().Where(e => e.Attribute("UId") != null && e.Name != Flg + "NameCon" && e.Name != Flg + "IdentCon").ToArray();
            var ids = definitions.Select((e, i) => new { key = LadV16Network.Uid(e), value = i.ToString(CultureInfo.InvariantCulture) }).ToDictionary(x => x.key, x => x.value);
            foreach (var e in copy.Descendants().Where(e => e.Attribute("UId") != null)) e.Attribute("UId")!.Value = ids[LadV16Network.Uid(e)];
            foreach (var e in copy.DescendantsAndSelf())
            {
                if (e.HasElements) e.Nodes().OfType<XText>().Where(t => string.IsNullOrWhiteSpace(t.Value)).Remove();
                var attrs = e.Attributes().OrderBy(a => a.Name.ToString(), StringComparer.Ordinal).Select(a => new XAttribute(a)).ToArray();
                e.ReplaceAttributes(attrs);
            }
            return TextListDocument.Hash(copy.ToString(SaveOptions.DisableFormatting));
        }
    }
}
