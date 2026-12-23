using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    internal sealed partial class LadV16Document
    {
        internal static readonly XNamespace Flg = "http://www.siemens.com/automation/Openness/SW/NetworkSource/FlgNet/v4";
        private static readonly string[] BasicParts = { "Contact", "Coil", "SCoil", "RCoil", "O" };
        private static readonly string[] TemplateParts = { "TON", "TOF", "TP", "TONR", "CTU", "CTD", "CTUD", "R_TRIG", "F_TRIG" };
        private readonly XDocument document;
        private readonly XElement block;
        private readonly XElement[] networks;
        private readonly string blockLanguage;
        internal string SourceSha256 { get; }
        private static bool IsFlgLanguage(string? language) => language == "LAD" || language == "FBD";
        internal LadV16Document(string xml)
        {
            if (xml == null || xml.Length == 0 || xml.Length > 4 * 1024 * 1024) throw new ArgumentException("LAD/FBD XML 必须为 1 字符至 4 MiB。");
            SourceSha256 = TextListDocument.Hash(xml);
            document = TransferFiles.Xml(xml);
            if (document.Root?.Name != "Document") throw new ArgumentException("需要完整原生 Document XML。");
            var ids = new HashSet<uint>();
            int nodeCount = 0;
            var stack = new Stack<(XElement El, int Depth)>();
            stack.Push((document.Root, 0));
            while (stack.Count > 0)
            {
                var (el, depth) = stack.Pop();
                if (depth > 0)
                {
                    if (++nodeCount > 50000 || depth > 64) throw new ArgumentException("LAD/FBD XML 超过元素数或嵌套限制。");
                    var idAttr = el.Attribute("ID");
                    if (idAttr != null && !ids.Add(ObjectId(idAttr.Value))) throw new ArgumentException("文档内存在重复对象 ID。");
                }
                foreach (var child in el.Elements()) stack.Push((child, depth + 1));
            }
            var engineering = document.Root.Elements("Engineering").ToArray();
            if (engineering.Length != 1 || (string?)engineering[0].Attribute("version") != "V16") throw new ArgumentException("模板必须来自 Engineering version=V16，不能修改版本号冒充兼容。");
            var blocks = document.Root.Elements().Where(e => e.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal)).ToArray();
            if (blocks.Length != 1 || !new[] { "SW.Blocks.FC", "SW.Blocks.FB", "SW.Blocks.OB" }.Contains(blocks[0].Name.ToString())) throw new ArgumentException("需要一个完整 LAD/FBD FC、FB 或 OB。");
            block = blocks[0];
            blockLanguage = block.Element("AttributeList")?.Element("ProgrammingLanguage")?.Value ?? "";
            // 明确仅放开标准 LAD 与 FBD（共用 FlgNet/v4）；安全块 F_LAD/F_FBD 仍严格拒绝。
            if (!IsFlgLanguage(blockLanguage)) throw new ArgumentException("块的 ProgrammingLanguage 必须是 LAD 或 FBD（安全块与非图形语言不支持）。");
            Name(block.Element("AttributeList")?.Element("Name")?.Value);
            networks = block.Elements("ObjectList").Elements("SW.Blocks.CompileUnit").ToArray();
            if (networks.Length == 0 || networks.Length > 256) throw new ArgumentException("模板需要 1 至 256 个 LAD/FBD 网络。");
            if (networks.Any(n => n.Attribute("ID") == null)) throw new ArgumentException("每个网络必须具有原生 ID。");
            foreach (var network in networks) ValidateNetwork(network);
        }
        internal static void Name(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl)) throw new ArgumentException("名称不能为空、超过 128 字符或包含控制字符。");
        }
        private static uint ObjectId(string value)
        {
            if (value.Length == 0 || !uint.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint result)) throw new ArgumentException("对象 ID 必须为十六进制数。");
            return result;
        }
        private static int Uid(string? value)
        {
            if (value == null || value.Length == 0 || value.Any(c => c < '0' || c > '9') || !int.TryParse(value, out int result)) throw new ArgumentException("网络 UID 必须为非负十进制整数。");
            return result;
        }
        private static XElement Network(XElement unit)
        {
            var attributes = unit.Element("AttributeList");
            var source = attributes?.Element("NetworkSource");
            if (!IsFlgLanguage(attributes?.Element("ProgrammingLanguage")?.Value) || source == null || source.Elements().Count() != 1 || source.Elements().Single().Name != Flg + "FlgNet") throw new ArgumentException("本版只处理已核对的 V16 LAD/FBD FlgNet/v4 模板；不改写其他命名空间或混合语言网络。");
            return source.Elements().Single();
        }
        private static void ValidateNetwork(XElement unit)
        {
            if (IsEmpty(unit)) return;
            var net = Network(unit);
            var parts = net.Elements(Flg + "Parts").SingleOrDefault() ?? throw new ArgumentException("网络缺少 Parts。");
            var wires = net.Elements(Flg + "Wires").SingleOrDefault() ?? throw new ArgumentException("网络缺少 Wires。");
            if (parts.Elements().Any(e => !new[] { Flg + "Access", Flg + "Part", Flg + "Call" }.Contains(e.Name))) throw new NotSupportedException("Parts 存在未知元素，不修改该文档。");
            var definitions = new Dictionary<int, XElement>();
            foreach (var element in net.Descendants().Where(e => e.Attribute("UId") != null && e.Name != Flg + "NameCon" && e.Name != Flg + "IdentCon"))
            {
                int uid = Uid((string?)element.Attribute("UId"));
                if (definitions.ContainsKey(uid)) throw new ArgumentException("网络内重复 UID: " + uid);
                definitions.Add(uid, element);
            }
            if (parts.Elements().Any(e => e.Attribute("UId") == null)) throw new ArgumentException("每个网络部件必须具有 UID。");
            var pins = new HashSet<string>(StringComparer.Ordinal);
            foreach (var wire in wires.Elements())
            {
                if (wire.Name != Flg + "Wire" || wire.Attribute("UId") == null || wire.Elements().Count() < 2) throw new ArgumentException("接线必须有 UID 和至少两个端点。");
                foreach (var endpoint in wire.Elements())
                {
                    if (endpoint.Name == Flg + "Powerrail" || endpoint.Name == Flg + "Openbranch" || endpoint.Name == Flg + "OpenCon") continue;
                    if (endpoint.Name != Flg + "NameCon" && endpoint.Name != Flg + "IdentCon") throw new NotSupportedException("未知接线端点，不修改该文档。");
                    int uid = Uid((string?)endpoint.Attribute("UId"));
                    if (!definitions.TryGetValue(uid, out var target)) throw new ArgumentException("悬空接线引用 UID: " + uid);
                    if (endpoint.Name == Flg + "IdentCon")
                    {
                        if (target.Name != Flg + "Access") throw new ArgumentException("IdentCon 必须引用 Access。");
                        continue;
                    }
                    if (target.Parent != parts || target.Name != Flg + "Part" && target.Name != Flg + "Call") throw new ArgumentException("NameCon 必须引用网络部件或调用。");
                    string pin = (string?)endpoint.Attribute("Name") ?? "";
                    Name(pin);
                    if (!pins.Add(uid + ":" + pin)) throw new ArgumentException("同一端口出现重复接线: " + uid + ":" + pin);
                    ValidatePin(target, pin);
                }
            }
            foreach (var part in parts.Elements(Flg + "Part"))
            {
                string kind = (string?)part.Attribute("Name") ?? "";
                string prefix = Uid((string?)part.Attribute("UId")) + ":";
                string[] required = kind == "Contact" ? new[] { "in", "out", "operand" }
                    : new[] { "Coil", "SCoil", "RCoil" }.Contains(kind) ? new[] { "in", "operand" } : Array.Empty<string>();
                if (required.Any(pin => !pins.Contains(prefix + pin))) throw new ArgumentException("基础指令缺少必要端口连接: " + kind);
                if (TemplateParts.Contains(kind) && part.Element(Flg + "Instance") == null) throw new ArgumentException("定时器/计数器模板缺少原生 Instance，不能推断实例。");
            }
        }
        private static void ValidatePin(XElement target, string pin)
        {
            string part = (string?)target.Attribute("Name") ?? "";
            if (target.Name == Flg + "Call")
            {
                var info = target.Element(Flg + "CallInfo") ?? throw new ArgumentException("调用缺少 CallInfo。");
                if (pin != "en" && pin != "eno" && !info.Elements(Flg + "Parameter").Any(p => (string?)p.Attribute("Name") == pin)) throw new ArgumentException("调用端口未在原有 CallInfo 中声明: " + pin);
            }
            else if (part == "O")
            {
                string card = target.Elements(Flg + "TemplateValue").SingleOrDefault(e => (string?)e.Attribute("Name") == "Card")?.Value ?? "";
                if (!int.TryParse(card, out int count) || count < 2 || count > 128) throw new ArgumentException("并联汇合 O 需要有效 Card=2..128。");
                if (pin != "out" && !Enumerable.Range(1, count).Any(i => pin == "in" + i)) throw new ArgumentException("并联汇合端口不在模板基数内: " + pin);
            }
            else if (BasicParts.Contains(part) && !new[] { "in", "out", "operand" }.Contains(pin)) throw new ArgumentException("基础指令端口无效: " + part + "." + pin);
        }
        private static string[] UnknownParts(XElement net) => net.Element(Flg + "Parts")!.Elements().Where(e =>
            e.Name == Flg + "Part" && !BasicParts.Concat(TemplateParts).Concat(AdditionalParts).Contains((string?)e.Attribute("Name") ?? "") ||
            e.Name == Flg + "Call" && !new[] { "FC", "FB" }.Contains((string?)e.Element(Flg + "CallInfo")?.Attribute("BlockType") ?? ""))
            .Select(e => (string?)e.Attribute("Name") ?? "Call:" + (string?)e.Element(Flg + "CallInfo")?.Attribute("BlockType")).Distinct().ToArray();
        internal object Inspect() => new {
            format = "tia-lad-v16-inspection-v1", engineeringVersion = "V16", programmingLanguage = blockLanguage, sha256 = SourceSha256,
            blockType = block.Name.LocalName, name = block.Element("AttributeList")!.Element("Name")!.Value,
            declarations = InspectDeclarations(), networks = networks.Select(InspectNetwork).ToArray(), nativeCompileVerified = false,
            validationScope = "离线结构及基础端口检查；不是完整 XSD、符号类型或 Siemens 编译验证。"
        };
        private static object InspectNetwork(XElement unit)
        {
            if (IsEmpty(unit)) return new {
                networkId = (string?)unit.Attribute("ID"), empty = true, templateEditable = false,
                unknownParts = Array.Empty<string>(), requiresNativePortValidation = false,
                symbols = Array.Empty<object>(), constants = Array.Empty<object>(), instances = Array.Empty<object>(), instructions = Array.Empty<object>(),
                indices = Array.Empty<object>(), texts = InspectTexts(unit)
            };
            var net = Network(unit); var parts = net.Element(Flg + "Parts")!; var unknown = UnknownParts(net);
            // 单趟预建每个 Part/Call UId 对应的端口清单，消除 O(Parts × Wires) 嵌套扫描
            var portsByUid = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var c in net.Element(Flg + "Wires")!.Descendants(Flg + "NameCon"))
            {
                string cUid = (string?)c.Attribute("UId") ?? "";
                if (cUid.Length == 0) continue;
                if (!portsByUid.TryGetValue(cUid, out var list)) portsByUid[cUid] = list = new List<string>();
                list.Add((string?)c.Attribute("Name") ?? "");
            }
            return new {
                networkId = (string?)unit.Attribute("ID"), empty = false, templateEditable = unknown.Length == 0, unknownParts = unknown,
                indices = InspectIndices(parts), texts = InspectTexts(unit),
                requiresNativePortValidation = parts.Elements().Any(p => p.Name == Flg + "Call" || p.Name == Flg + "Part" && !BasicParts.Contains((string?)p.Attribute("Name") ?? "")),
                symbols = parts.Elements(Flg + "Access").Where(a => a.Element(Flg + "Symbol") != null).Select(a => new {
                    accessUid = (string?)a.Attribute("UId"), scope = (string?)a.Attribute("Scope"),
                    components = Components(a.Element(Flg + "Symbol")!),
                    sliceAccessModifiers = SliceModifiers(a.Element(Flg + "Symbol")!),
                    editable = SimpleComponents(a.Element(Flg + "Symbol")!) && VariableScope(a)
                }).ToArray(),
                constants = parts.Elements(Flg + "Access").Where(a => a.Element(Flg + "Constant") != null).Select(a => new {
                    accessUid = (string?)a.Attribute("UId"), scope = (string?)a.Attribute("Scope"),
                    type = a.Element(Flg + "Constant")!.Element(Flg + "ConstantType")?.Value,
                    value = a.Element(Flg + "Constant")!.Element(Flg + "ConstantValue")?.Value, editable = ConstantValue(a) != null
                }).ToArray(),
                instances = parts.Elements().Where(p => Instance(p) != null).Select(p => new {
                    partUid = (string?)p.Attribute("UId"), scope = (string?)Instance(p)!.Attribute("Scope"),
                    components = Components(Instance(p)!), editable = SimpleComponents(Instance(p)!) && VariableScope(Instance(p)!)
                }).ToArray(),
                instructions = parts.Elements().Where(p => p.Name != Flg + "Access").Select(p => {
                    string pUid = (string?)p.Attribute("UId") ?? "";
                    return new {
                        uid = (string?)p.Attribute("UId"), instruction = (string?)p.Attribute("Name") ?? (string?)p.Element(Flg + "CallInfo")?.Attribute("Name"),
                        kind = p.Name.LocalName, declaredPorts = portsByUid.TryGetValue(pUid, out var pl) ? pl.ToArray() : Array.Empty<string>()
                    };
                }).ToArray()
            };
        }
        private static bool IsEmpty(XElement unit)
        {
            var attributes = unit.Element("AttributeList"); var source = attributes?.Element("NetworkSource");
            return IsFlgLanguage(attributes?.Element("ProgrammingLanguage")?.Value) && source != null && !source.HasElements && string.IsNullOrWhiteSpace(source.Value);
        }
        private static bool VariableScope(XElement e) => new[] { "GlobalVariable", "LocalVariable" }.Contains((string?)e.Attribute("Scope") ?? "");
        private static string[] Components(XElement e) => e.Elements(Flg + "Component").Select(c => (string?)c.Attribute("Name") ?? "").ToArray();
        private static string[] SliceModifiers(XElement e) => e.Elements(Flg + "Component").Select(c => (string?)c.Attribute("SliceAccessModifier") ?? "").ToArray();
        // 允许纯名称组件及带 SliceAccessModifier 的位片访问组件，拒绝数组/间接访问等复杂结构。
        private static bool SimpleComponents(XElement e) => e.Elements(Flg + "Component").Any()
            && e.Elements().All(c => c.Name == Flg + "Component" && !c.HasElements
                && c.Attributes().All(a => a.Name == "Name" || a.Name == "SliceAccessModifier")
                || c.Name == Flg + "Address" && (string?)c.Attribute("Informative") == "true");
        private static XElement? Instance(XElement p) => p.Name == Flg + "Call" ? p.Element(Flg + "CallInfo")?.Element(Flg + "Instance") : p.Element(Flg + "Instance");
        private static XElement? ConstantValue(XElement access)
        {
            string scope = (string?)access.Attribute("Scope") ?? "";
            var value = access.Element(Flg + "Constant")?.Element(Flg + "ConstantValue");
            // 同时支持字面常量（LiteralConstant）与带类型常量（TypedConstant，如 T#5s / INT#100），仅替换值并保留原类型和作用域。
            return (scope == "LiteralConstant" || scope == "TypedConstant") && value != null && !value.HasElements ? value : null;
        }
        private XElement FindNetwork(string id) => networks.SingleOrDefault(n => (string?)n.Attribute("ID") == id) ?? throw new ArgumentException("找不到网络 ID: " + id);
        internal void RequireHash(string expected)
        {
            if (!string.Equals(expected, SourceSha256, StringComparison.Ordinal)) throw new InvalidOperationException("输入 XML 已变化；请重新检查后使用返回的 SHA-256。");
        }
        internal object Build(string name, int number, LadV16NetworkChange[] changes, LadDeclaration[] declarations, bool includeInspection = true)
        {
            Name(name);
            if (number < 1 || number > 65535) throw new ArgumentException("块号必须在 1..65535；CPU 的实际限制仍由原生编译确认。");
            ValidateChanges(changes);
            var selected = changes.Select(c => FindNetwork(c.NetworkId)).ToArray();
            if (selected.Sum(n => (long)n.ToString(SaveOptions.DisableFormatting).Length) > 4 * 1024 * 1024) throw new ArgumentException("生成网络超过 4 MiB。");
            uint nextId = document.Descendants().Attributes("ID").Select(a => ObjectId(a.Value)).DefaultIfEmpty(0u).Max();
            var copies = selected.Select(n => new XElement(n)).ToArray();
            for (int i = 0; i < copies.Length; i++)
            {
                Apply(copies[i], changes[i]);
                var ids = new Dictionary<uint, string>();
                foreach (var attribute in copies[i].DescendantsAndSelf().Attributes("ID"))
                {
                    uint old = ObjectId(attribute.Value); nextId = checked(nextId + 1);
                    ids.Add(old, nextId.ToString("X", CultureInfo.InvariantCulture)); attribute.Value = ids[old];
                }
                foreach (var target in copies[i].DescendantsAndSelf().Attributes("TargetID"))
                {
                    if (target.Value == "@OpenLink") continue;
                    if (!ids.TryGetValue(ObjectId(target.Value), out string replacement)) throw new NotSupportedException("网络包含跨模板对象引用，不能安全复制。");
                    target.Value = replacement;
                }
            }
            networks[0].AddBeforeSelf(copies);
            foreach (var original in networks) original.Remove();
            var attributes = block.Element("AttributeList")!;
            var numberField = attributes.Element("Number") ?? throw new ArgumentException("原生模板缺少块号字段。");
            attributes.Element("Name")!.Value = name; numberField.Value = number.ToString(CultureInfo.InvariantCulture);
            EditDeclarations(declarations);
            return Result(includeInspection);
        }
        internal object Edit(LadV16NetworkChange[] changes, LadDeclaration[] declarations, bool includeInspection = true)
        {
            if (changes == null || changes.Length != 0 || declarations == null || declarations.Length == 0) ValidateChanges(changes!);
            if (changes.Select(c => c.NetworkId).Distinct(StringComparer.Ordinal).Count() != changes.Length) throw new ArgumentException("同一网络不能在一次修改中重复出现。");
            foreach (var change in changes) Apply(FindNetwork(change.NetworkId), change);
            EditDeclarations(declarations);
            return Result(includeInspection);
        }
        private static void ValidateChanges(LadV16NetworkChange[] changes)
        {
            if (changes == null || changes.Length == 0 || changes.Length > 128 || changes.Any(c => c == null)) throw new ArgumentException("一次需要 1 至 128 个明确网络。");
            foreach (var c in changes)
                if (c.Symbols == null || c.Constants == null || c.Instances == null || c.Texts == null || c.Indices == null ||
                    c.Symbols.Length + c.Constants.Length + c.Instances.Length + c.Texts.Length + c.Indices.Length > 512) throw new ArgumentException("网络参数不能为空数组值 null，或超过 512 项。");
        }
        private object Result(bool includeInspection = true)
        {
            string xml = document.ToString(SaveOptions.DisableFormatting);
            var validated = new LadV16Document(xml);
            if (!includeInspection)
            {
                return new { format = "tia-lad-v16-candidate-v1", xml, sha256 = TextListDocument.Hash(xml), sourceSha256 = SourceSha256,
                    inspectionOmitted = true, networkCount = validated.networks.Length, nativeCompileVerified = false,
                    nextStep = "候选需要在 V16 工程副本中导入、编译和读回。实例 DB、符号与类型仍须实际工程确认。" };
            }
            return new { format = "tia-lad-v16-candidate-v1", xml, sha256 = TextListDocument.Hash(xml), sourceSha256 = SourceSha256,
                inspection = validated.Inspect(), nativeCompileVerified = false,
                nextStep = "候选需要在 V16 工程副本中导入、编译和读回。实例 DB、符号与类型仍须实际工程确认。" };
        }
        private void Apply(XElement unit, LadV16NetworkChange change)
        {
            if (IsEmpty(unit)) throw new NotSupportedException("空 LAD 网络可以原样保留，但不能作为逻辑生成或参数编辑模板。");
            var net = Network(unit); var parts = net.Element(Flg + "Parts")!;
            string[] unknown = UnknownParts(net);
            if (unknown.Length != 0) throw new NotSupportedException("选中网络含未知指令，只支持原样保留: " + string.Join(", ", unknown));
            if (change.Symbols.Any(c => c == null) || change.Constants.Any(c => c == null) || change.Instances.Any(c => c == null)) throw new ArgumentException("替换项不能为 null。");
            var edits = new HashSet<string>(StringComparer.Ordinal);
            EditIndices(parts, change.Indices);
            EditTexts(unit, change.Texts);
            foreach (var symbol in change.Symbols)
            {
                var access = FindPart(parts, symbol.AccessUid, true);
                if (!edits.Add("access:" + Uid(symbol.AccessUid))) throw new ArgumentException("同一符号访问被重复修改。");
                var value = access.Element(Flg + "Symbol");
                if (!VariableScope(access) || value == null) throw new NotSupportedException("只允许现有 GlobalVariable/LocalVariable 符号访问。");
                ReplaceComponents(value, symbol.ExpectedComponents, symbol.Components);
            }
            foreach (var constant in change.Constants)
            {
                var access = FindPart(parts, constant.AccessUid, true);
                if (!edits.Add("access:" + Uid(constant.AccessUid))) throw new ArgumentException("同一常量访问被重复修改。");
                var value = ConstantValue(access) ?? throw new NotSupportedException("只允许现有 LiteralConstant/TypedConstant 的标量值。");
                if (value.Value != constant.ExpectedValue) throw new InvalidOperationException("常量旧值不匹配。");
                if (string.IsNullOrWhiteSpace(constant.Value) || constant.Value.Length > 4096 || constant.Value.Any(char.IsControl)) throw new ArgumentException("常量文本为空、过长或包含控制字符。");
                value.Value = constant.Value;
            }
            foreach (var instance in change.Instances)
            {
                var part = FindPart(parts, instance.PartUid, false);
                if (!edits.Add("instance:" + Uid(instance.PartUid))) throw new ArgumentException("同一实例被重复修改。");
                var value = Instance(part);
                if (value == null || !VariableScope(value)) throw new NotSupportedException("该指令没有可修改的原生实例符号。");
                ReplaceComponents(value, instance.ExpectedComponents, instance.Components);
            }
            ValidateNetwork(unit);
        }
        private static XElement FindPart(XElement parts, string uid, bool access)
        {
            int number = Uid(uid);
            var node = parts.Elements().SingleOrDefault(e => Uid((string?)e.Attribute("UId")) == number) ?? throw new ArgumentException("找不到部件 UID: " + uid);
            if ((node.Name == Flg + "Access") != access) throw new ArgumentException("UID 的部件类型不符合请求。");
            return node;
        }
        private static void ReplaceComponents(XElement value, string[] expected, string[] replacement)
        {
            if (!SimpleComponents(value)) throw new NotSupportedException("带数组、间接访问或额外组件属性的符号只能原样保留。");
            if (expected == null || !Components(value).SequenceEqual(expected, StringComparer.Ordinal)) throw new InvalidOperationException("符号组件旧值不匹配。");
            if (replacement == null || replacement.Length == 0 || replacement.Length > 32) throw new ArgumentException("符号需要 1 至 32 个明确组件名称。");
            foreach (string name in replacement) Name(name);
            var original = value.Elements(Flg + "Component").ToArray();
            bool hasSlice = original.Any(c => c.Attribute("SliceAccessModifier") != null);
            if (hasSlice && replacement.Length != original.Length)
                throw new ArgumentException("含位片访问（SliceAccessModifier）的符号替换须保持相同分段数量，以精确保留原位片修饰符。");
            // 保留 Informative 地址和原有位片修饰符等原生元数据；不将用户字符串解释成地址语法。
            original[0].AddBeforeSelf(replacement.Select((name, idx) => {
                var el = new XElement(Flg + "Component", new XAttribute("Name", name));
                if (hasSlice)
                {
                    var slice = original[idx].Attribute("SliceAccessModifier");
                    if (slice != null) el.SetAttributeValue("SliceAccessModifier", slice.Value);
                }
                return el;
            }));
            foreach (var component in original) component.Remove();
        }
    }
}
