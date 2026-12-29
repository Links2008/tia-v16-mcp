using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 零模板高层结构化 JSON DSL → TIA Portal V16 FlgNet/v4 SimaticML XML 编译器（compile_lad_dsl_v16）：
    /// 无需预先导出模板块即可从结构化逻辑描述直接编译出 100% 合法的 FC/FB/OB LAD/FBD XML，
    /// 并在返回前强制经由 LadV16Document 执行完整 UID/Wire/Pin 离线结构自检。
    /// </summary>
    internal static class LadV16DslCompiler
    {
        private static readonly XNamespace Flg = LadV16Document.Flg;
        private static readonly XNamespace InterfaceNs = "http://www.siemens.com/automation/Openness/SW/Interface/v4";

        private static readonly Regex IntLiteralPattern = new Regex(@"^[+-]?\d+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex RealLiteralPattern = new Regex(@"^[+-]?\d+\.\d+(?:[eE][+-]?\d+)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly Regex TimeLiteralPattern = new Regex(@"^(?:T|TIME|LT|LTIME|S5T|S5TIME)#[0-9A-Za-z_\.]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex TypedLiteralPattern = new Regex(@"^(?:BOOL|BYTE|WORD|DWORD|LWORD|SINT|USINT|INT|UINT|DINT|UDINT|LINT|ULINT|REAL|LREAL|CHAR|WCHAR|DATE|TOD|DT)#.+$", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private sealed class CompileContext
        {
            private int nextUid = 21;
            public XElement Parts { get; } = new XElement(Flg + "Parts");
            public List<(string SourceKey, XElement SourceEl, List<XElement> Targets)> WireGroups { get; } = new List<(string, XElement, List<XElement>)>();
            private readonly Dictionary<string, int> groupIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            public List<(XElement A, XElement B)> DirectWires { get; } = new List<(XElement, XElement)>();

            public int AllocUid() => nextUid++;

            public void Connect(Endpoint source, int targetUid, string targetPin)
            {
                if (source.IsIdent)
                {
                    ConnectIdent(source.Uid, targetUid, targetPin);
                    return;
                }
                string key = source.IsPowerrail ? "POWERRAIL" : (source.Uid + ":" + source.Pin);
                var targetEl = new XElement(Flg + "NameCon", new XAttribute("UId", targetUid.ToString(CultureInfo.InvariantCulture)), new XAttribute("Name", targetPin));
                if (!groupIndex.TryGetValue(key, out int idx))
                {
                    var srcEl = source.IsPowerrail
                        ? new XElement(Flg + "Powerrail")
                        : new XElement(Flg + "NameCon", new XAttribute("UId", source.Uid.ToString(CultureInfo.InvariantCulture)), new XAttribute("Name", source.Pin));
                    idx = WireGroups.Count;
                    groupIndex[key] = idx;
                    WireGroups.Add((key, srcEl, new List<XElement> { targetEl }));
                }
                else
                {
                    WireGroups[idx].Targets.Add(targetEl);
                }
            }

            public void ConnectIdent(int accessUid, int targetUid, string targetPin)
            {
                DirectWires.Add((
                    new XElement(Flg + "IdentCon", new XAttribute("UId", accessUid.ToString(CultureInfo.InvariantCulture))),
                    new XElement(Flg + "NameCon", new XAttribute("UId", targetUid.ToString(CultureInfo.InvariantCulture)), new XAttribute("Name", targetPin))));
            }

            public XElement BuildWires()
            {
                var wires = new XElement(Flg + "Wires");
                foreach (var g in WireGroups)
                {
                    var w = new XElement(Flg + "Wire", new XAttribute("UId", AllocUid().ToString(CultureInfo.InvariantCulture)), g.SourceEl);
                    foreach (var t in g.Targets) w.Add(t);
                    wires.Add(w);
                }
                foreach (var pair in DirectWires)
                {
                    wires.Add(new XElement(Flg + "Wire", new XAttribute("UId", AllocUid().ToString(CultureInfo.InvariantCulture)), pair.A, pair.B));
                }
                return wires;
            }
        }

        private readonly struct Endpoint
        {
            public bool IsPowerrail { get; }
            public bool IsIdent { get; }
            public int Uid { get; }
            public string Pin { get; }

            private Endpoint(bool powerrail, bool isIdent, int uid, string pin)
            {
                IsPowerrail = powerrail;
                IsIdent = isIdent;
                Uid = uid;
                Pin = pin;
            }

            public static Endpoint Powerrail => new Endpoint(true, false, 0, "");
            public static Endpoint From(int uid, string pin) => new Endpoint(false, false, uid, pin);
            public static Endpoint FromIdent(int accessUid) => new Endpoint(false, true, accessUid, "");
        }

        public static object Schema()
        {
            var memberSchema = new
            {
                type = "array",
                maxItems = 128,
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "name", "dataType" },
                    properties = new
                    {
                        name = new { type = "string", minLength = 1, maxLength = 128 },
                        dataType = new { type = "string", minLength = 1, maxLength = 256 },
                        comment = new { type = "string", maxLength = 512 },
                        retain = new { type = "string", @enum = new[] { "NonRetain", "Retain", "SetInIDB" } },
                        initialValue = new { type = "string", maxLength = 256 }
                    }
                }
            };

            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "name", "networks" },
                properties = new
                {
                    blockType = new { type = "string", @enum = new[] { "FC", "FB", "OB" }, @default = "FC", description = "目标块类型（仅标准 FC/FB/OB，严禁安全块）。" },
                    name = new { type = "string", minLength = 1, maxLength = 128, description = "块名称（如 FC_ConveyorControl）。" },
                    number = new { type = "integer", minimum = 1, maximum = 65535, @default = 1, description = "块号（1..65535）。" },
                    autoNumber = new { type = "boolean", @default = false },
                    programmingLanguage = new { type = "string", @enum = new[] { "LAD", "FBD" }, @default = "LAD" },
                    memoryLayout = new { type = "string", @enum = new[] { "Optimized", "Standard" }, @default = "Optimized" },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN" },
                    blockComment = new { type = "string", maxLength = 1024 },
                    @interface = new
                    {
                        type = "object",
                        additionalProperties = false,
                        properties = new
                        {
                            input = memberSchema,
                            output = memberSchema,
                            inOut = memberSchema,
                            @static = memberSchema,
                            temp = memberSchema,
                            constant = memberSchema,
                            returnType = new { type = "string", maxLength = 128, @default = "Void" }
                        }
                    },
                    networks = new
                    {
                        type = "array",
                        minItems = 1,
                        maxItems = 128,
                        description = "LAD/FBD 网络数组。每个网络含 title、可选 comment、可选递归 condition（contact/and/or/not/p_trig/n_trig/eq/ne/gt/ge/lt/le）以及 actions 数组（coil/s_coil/r_coil/sr/rs/move/add/sub/mul/div/ton/tof/tp/tonr/ctu/ctd/call）。",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "actions" },
                            properties = new
                            {
                                title = new { type = "string", maxLength = 256 },
                                comment = new { type = "string", maxLength = 1024 },
                                condition = new { type = "object", description = "递归逻辑条件节点（省略则直接接 Powerrail）。" },
                                actions = new
                                {
                                    type = "array",
                                    minItems = 1,
                                    maxItems = 16,
                                    items = new { type = "object", description = "输出动作指令节点（op 必填）。" }
                                }
                            }
                        }
                    },
                    includeInspection = new { type = "boolean", @default = false, description = "是否附带完整的 LadV16Document.Inspect() 摘要。" }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("compile_lad_dsl_v16 需要一个 JSON 对象参数。");

            string blockType = GetString(args, "blockType", "FC").ToUpperInvariant();
            if (blockType != "FC" && blockType != "FB" && blockType != "OB")
                throw new ArgumentException("blockType 仅支持 FC、FB 或 OB（严禁安全块）。");

            string name = GetString(args, "name", "");
            LadV16Document.Name(name);
            if (name.StartsWith("F_", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("安全护栏拦截：禁止通过离线 DSL 编译器生成 F-CPU 安全块。");

            int number = GetInt(args, "number", 1);
            if (number < 1 || number > 65535)
                throw new ArgumentException("块号 number 必须在 1..65535 之间。");

            bool autoNumber = GetBool(args, "autoNumber", false);
            string lang = GetString(args, "programmingLanguage", "LAD").ToUpperInvariant();
            if (lang != "LAD" && lang != "FBD")
                throw new ArgumentException("programmingLanguage 仅支持 LAD 或 FBD。");

            string layout = GetString(args, "memoryLayout", "Optimized");
            if (layout != "Optimized" && layout != "Standard")
                throw new ArgumentException("memoryLayout 仅支持 Optimized 或 Standard。");

            string culture = GetString(args, "culture", "zh-CN");
            CultureInfo.GetCultureInfo(culture);
            string blockComment = GetString(args, "blockComment", "");
            bool includeInspection = GetBool(args, "includeInspection", false);

            if (!args.TryGetProperty("networks", out var networksEl) || networksEl.ValueKind != JsonValueKind.Array || networksEl.GetArrayLength() == 0)
                throw new ArgumentException("networks 必须为包含 1..128 个网络的非空数组。");
            if (networksEl.GetArrayLength() > 128)
                throw new ArgumentException("单块最多支持编译 128 个网络。");

            // 1. 构造块接口 <Sections>
            var sectionsEl = BuildInterface(blockType, args.TryGetProperty("interface", out var ifaceEl) ? ifaceEl : (JsonElement?)null);

            // 2. 分配文档对象 ID（全块唯一十六进制）
            int nextObjId = 0;
            string NextObjId() => (nextObjId++).ToString("X", CultureInfo.InvariantCulture);

            string blockObjId = NextObjId();
            var blockObjList = new XElement("ObjectList");
            if (!string.IsNullOrEmpty(blockComment))
            {
                blockObjList.Add(BuildMultilingualText(NextObjId, "Comment", culture, blockComment));
            }

            // 3. 逐网络编译 FlgNet/v4
            int netIdx = 0;
            foreach (var netEl in networksEl.EnumerateArray())
            {
                netIdx++;
                if (netEl.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("第 " + netIdx + " 个网络必须是 JSON 对象。");
                string title = GetString(netEl, "title", "Network " + netIdx);
                string comment = GetString(netEl, "comment", "");
                if (!netEl.TryGetProperty("actions", out var actionsEl) || actionsEl.ValueKind != JsonValueKind.Array || actionsEl.GetArrayLength() == 0)
                    throw new ArgumentException("第 " + netIdx + " 个网络必须包含至少 1 个输出动作（actions）。");
                if (actionsEl.GetArrayLength() > 16)
                    throw new ArgumentException("第 " + netIdx + " 个网络输出动作不能超过 16 个。");

                var ctx = new CompileContext();
                bool isFbd = lang == "FBD";
                Endpoint drive = Endpoint.Powerrail;
                if (netEl.TryGetProperty("condition", out var condEl) && condEl.ValueKind != JsonValueKind.Null && condEl.ValueKind != JsonValueKind.Undefined)
                {
                    if (condEl.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("第 " + netIdx + " 个网络的 condition 必须是 JSON 对象。");
                    drive = isFbd
                        ? CompileFbdCondition(ctx, condEl, 0)
                        : CompileCondition(ctx, condEl, Endpoint.Powerrail, 0);
                }
                else if (isFbd)
                {
                    // FBD 无显式条件时用常量 TRUE 驱动使能端，避免产出非法 LAD Powerrail
                    int trueUid = ctx.AllocUid();
                    ctx.Parts.Add(MakeLiteralAccess(trueUid, "Bool", "true", false));
                    drive = Endpoint.FromIdent(trueUid);
                }

                foreach (var actEl in actionsEl.EnumerateArray())
                {
                    if (actEl.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("第 " + netIdx + " 个网络中的动作项必须是 JSON 对象。");
                    CompileAction(ctx, actEl, drive);
                }

                var flgNet = new XElement(Flg + "FlgNet", ctx.Parts, ctx.BuildWires());
                var unitObjList = new XElement("ObjectList",
                    BuildMultilingualText(NextObjId, "Comment", culture, comment),
                    BuildMultilingualText(NextObjId, "Title", culture, title));

                var unitEl = new XElement("SW.Blocks.CompileUnit",
                    new XAttribute("ID", NextObjId()),
                    new XAttribute("CompositionName", "CompileUnits"),
                    new XElement("AttributeList",
                        new XElement("NetworkSource", flgNet),
                        new XElement("ProgrammingLanguage", lang)),
                    unitObjList);

                blockObjList.Add(unitEl);
            }

            // 4. 组装完整 V16 Document XML
            var attrList = new XElement("AttributeList",
                new XElement("AutoNumber", autoNumber ? "true" : "false"),
                new XElement("Interface", sectionsEl),
                new XElement("MemoryLayout", layout),
                new XElement("Name", name.Trim()),
                new XElement("Number", number.ToString(CultureInfo.InvariantCulture)),
                new XElement("ProgrammingLanguage", lang));
            if (blockType == "OB")
            {
                attrList.Add(new XElement("SecondaryType", "ProgramCycle"));
            }

            var doc = new XDocument(
                new XDeclaration("1.0", "utf-8", null),
                new XElement("Document",
                    new XElement("Engineering", new XAttribute("version", "V16")),
                    new XElement("SW.Blocks." + blockType,
                        new XAttribute("ID", blockObjId),
                        attrList,
                        blockObjList)));

            string xml = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + doc.Root!.ToString(SaveOptions.None);

            // 5. 强制经由仓库核心校验器 LadV16Document 自检（保证 0 悬空接线、0 重复 ID/UId、0 非法端口）
            var verified = new LadV16Document(xml);

            if (!includeInspection)
            {
                return ExtensionWire.Json(new
                {
                    format = "tia-lad-dsl-v16-candidate-v1",
                    engineeringVersion = "V16",
                    blockType,
                    name = name.Trim(),
                    number,
                    programmingLanguage = lang,
                    memoryLayout = layout,
                    networkCount = netIdx,
                    sha256 = verified.SourceSha256,
                    xml,
                    selfCheckedByLadV16Document = true,
                    nativeCompileVerified = false,
                    nextStep = "已通过离线 V16 FlgNet/v4 拓扑与端口自检；原生模式用 plc_read_object 获取目标集合指纹，plc_preview_xml_import 预览差异。获授权后再用 plc_apply_object_plan 应用，并在 V16 副本中编译和回读。"
                });
            }

            return ExtensionWire.Json(new
            {
                format = "tia-lad-dsl-v16-candidate-v1",
                engineeringVersion = "V16",
                blockType,
                name = name.Trim(),
                number,
                programmingLanguage = lang,
                memoryLayout = layout,
                networkCount = netIdx,
                sha256 = verified.SourceSha256,
                xml,
                inspection = verified.Inspect(),
                selfCheckedByLadV16Document = true,
                nativeCompileVerified = false,
                nextStep = "已通过离线 V16 FlgNet/v4 拓扑与端口自检；原生模式用 plc_read_object 获取目标集合指纹，plc_preview_xml_import 预览差异。获授权后再用 plc_apply_object_plan 应用，并在 V16 副本中编译和回读。"
            });
        }

        private static XElement BuildMultilingualText(Func<string> nextId, string compositionName, string culture, string text)
        {
            return new XElement("MultilingualText",
                new XAttribute("ID", nextId()),
                new XAttribute("CompositionName", compositionName),
                new XElement("ObjectList",
                    new XElement("MultilingualTextItem",
                        new XAttribute("ID", nextId()),
                        new XAttribute("CompositionName", "Items"),
                        new XElement("AttributeList",
                            new XElement("Culture", culture),
                            new XElement("Text", text ?? "")))));
        }

        private static XElement BuildInterface(string blockType, JsonElement? ifaceEl)
        {
            var sections = new XElement(InterfaceNs + "Sections");

            void AddSection(string sectionName, string jsonProp, bool allowForBlock)
            {
                if (!allowForBlock) return;
                var sec = new XElement(InterfaceNs + "Section", new XAttribute("Name", sectionName));
                if (ifaceEl.HasValue && ifaceEl.Value.ValueKind == JsonValueKind.Object &&
                    ifaceEl.Value.TryGetProperty(jsonProp, out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        string mName = GetString(m, "name", "");
                        string mType = GetString(m, "dataType", "");
                        LadV16Document.Name(mName);
                        if (string.IsNullOrWhiteSpace(mType) || mType.Length > 256 || mType.Any(char.IsControl))
                            throw new ArgumentException("接口成员数据类型不合法: " + mName);
                        var mEl = new XElement(InterfaceNs + "Member",
                            new XAttribute("Name", mName.Trim()),
                            new XAttribute("Datatype", mType.Trim()));
                        string retain = GetString(m, "retain", "");
                        if (retain == "NonRetain" || retain == "Retain" || retain == "SetInIDB")
                            mEl.SetAttributeValue("Remanence", retain);
                        string initVal = GetString(m, "initialValue", "");
                        if (!string.IsNullOrEmpty(initVal))
                            mEl.Add(new XElement(InterfaceNs + "StartValue", initVal));
                        string comment = GetString(m, "comment", "");
                        if (!string.IsNullOrEmpty(comment))
                            mEl.Add(new XElement(InterfaceNs + "Comment",
                                new XElement(InterfaceNs + "MultiLanguageText", new XAttribute("Lang", "zh-CN"), comment)));
                        sec.Add(mEl);
                    }
                }
                sections.Add(sec);
            }

            AddSection("Input", "input", true);
            AddSection("Output", "output", blockType != "OB");
            AddSection("InOut", "inOut", blockType != "OB");
            AddSection("Static", "static", blockType == "FB");
            AddSection("Temp", "temp", true);
            AddSection("Constant", "constant", true);

            if (blockType == "FC")
            {
                string retType = ifaceEl.HasValue && ifaceEl.Value.ValueKind == JsonValueKind.Object
                    ? GetString(ifaceEl.Value, "returnType", "Void") : "Void";
                if (string.IsNullOrWhiteSpace(retType)) retType = "Void";
                sections.Add(new XElement(InterfaceNs + "Section", new XAttribute("Name", "Return"),
                    new XElement(InterfaceNs + "Member", new XAttribute("Name", "Ret_Val"), new XAttribute("Datatype", retType.Trim()))));
            }

            return sections;
        }

        private static Endpoint CompileCondition(CompileContext ctx, JsonElement node, Endpoint input, int depth)
        {
            if (depth > 24) throw new ArgumentException("逻辑条件树嵌套深度超过 24 层限制。");
            string op = GetString(node, "op", "").ToLowerInvariant();
            if (op.Length == 0) throw new ArgumentException("condition 节点必须包含 op 字段。");

            switch (op)
            {
                case "contact":
                {
                    if (!node.TryGetProperty("symbol", out var symEl))
                        throw new ArgumentException("contact 节点缺少 symbol。");
                    bool negated = GetBool(node, "negated", false);
                    int accessUid = EmitOperandAccess(ctx, symEl, GetString(node, "scope", ""));
                    int partUid = ctx.AllocUid();
                    var part = new XElement(Flg + "Part", new XAttribute("Name", "Contact"), new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)));
                    if (negated) part.Add(new XElement(Flg + "Negated", new XAttribute("Name", "operand")));
                    ctx.Parts.Add(part);
                    ctx.Connect(input, partUid, "in");
                    ctx.ConnectIdent(accessUid, partUid, "operand");
                    return Endpoint.From(partUid, "out");
                }

                case "not":
                {
                    if (!node.TryGetProperty("item", out var itemEl) || itemEl.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("not 节点需要包含子对象 item。");
                    if (string.Equals(GetString(itemEl, "op", ""), "contact", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!itemEl.TryGetProperty("symbol", out var symEl))
                            throw new ArgumentException("not.item(contact) 缺少 symbol。");
                        bool negated = !GetBool(itemEl, "negated", false);
                        int accessUid = EmitOperandAccess(ctx, symEl, GetString(itemEl, "scope", ""));
                        int partUid = ctx.AllocUid();
                        var part = new XElement(Flg + "Part", new XAttribute("Name", "Contact"), new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)));
                        if (negated) part.Add(new XElement(Flg + "Negated", new XAttribute("Name", "operand")));
                        ctx.Parts.Add(part);
                        ctx.Connect(input, partUid, "in");
                        ctx.ConnectIdent(accessUid, partUid, "operand");
                        return Endpoint.From(partUid, "out");
                    }
                    Endpoint innerOut = CompileCondition(ctx, itemEl, input, depth + 1);
                    int notUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", "Not"), new XAttribute("UId", notUid.ToString(CultureInfo.InvariantCulture))));
                    ctx.Connect(innerOut, notUid, "in");
                    return Endpoint.From(notUid, "out");
                }

                case "and":
                {
                    if (!node.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array || itemsEl.GetArrayLength() == 0)
                        throw new ArgumentException("and 节点需要非空 items 数组。");
                    Endpoint current = input;
                    foreach (var child in itemsEl.EnumerateArray())
                    {
                        if (child.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("and.items 中的每一项必须是 JSON 对象。");
                        current = CompileCondition(ctx, child, current, depth + 1);
                    }
                    return current;
                }

                case "or":
                {
                    if (!node.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array || itemsEl.GetArrayLength() == 0)
                        throw new ArgumentException("or 节点需要非空 items 数组。");
                    int count = itemsEl.GetArrayLength();
                    if (count == 1)
                        return CompileCondition(ctx, itemsEl[0], input, depth + 1);
                    if (count > 128)
                        throw new ArgumentException("or 并联分支不能超过 128 路。");

                    int oUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", "O"),
                        new XAttribute("UId", oUid.ToString(CultureInfo.InvariantCulture)),
                        new XElement(Flg + "TemplateValue",
                            new XAttribute("Name", "Card"),
                            new XAttribute("Type", "Cardinality"),
                            count.ToString(CultureInfo.InvariantCulture))));

                    int branchIdx = 0;
                    foreach (var child in itemsEl.EnumerateArray())
                    {
                        branchIdx++;
                        if (child.ValueKind != JsonValueKind.Object)
                            throw new ArgumentException("or.items 中的每一项必须是 JSON 对象。");
                        Endpoint branchOut = CompileCondition(ctx, child, input, depth + 1);
                        ctx.Connect(branchOut, oUid, "in" + branchIdx.ToString(CultureInfo.InvariantCulture));
                    }
                    return Endpoint.From(oUid, "out");
                }

                case "p_trig":
                case "n_trig":
                {
                    if (!node.TryGetProperty("symbol", out var symEl) || !node.TryGetProperty("bit", out var bitEl))
                        throw new ArgumentException(op + " 节点必须提供 symbol 与存储边沿状态的 bit。");
                    int symUid = EmitOperandAccess(ctx, symEl, GetString(node, "scope", ""));
                    int bitUid = EmitOperandAccess(ctx, bitEl, GetString(node, "bitScope", ""));
                    int partUid = ctx.AllocUid();
                    string partName = op == "p_trig" ? "PContact" : "NContact";
                    ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", partName), new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture))));
                    ctx.Connect(input, partUid, "pre");
                    ctx.ConnectIdent(symUid, partUid, "operand");
                    ctx.ConnectIdent(bitUid, partUid, "bit");
                    return Endpoint.From(partUid, "out");
                }

                case "eq":
                case "ne":
                case "gt":
                case "ge":
                case "lt":
                case "le":
                {
                    if (!node.TryGetProperty("left", out var leftEl) || !node.TryGetProperty("right", out var rightEl))
                        throw new ArgumentException("比较节点 " + op + " 必须提供 left 和 right。");
                    string srcType = GetString(node, "srcType", "Int");
                    int leftUid = EmitOperandAccess(ctx, leftEl, "");
                    int rightUid = EmitOperandAccess(ctx, rightEl, "");
                    int partUid = ctx.AllocUid();
                    string partName = char.ToUpperInvariant(op[0]) + op.Substring(1);
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XElement(Flg + "TemplateValue",
                            new XAttribute("Name", "SrcType"),
                            new XAttribute("Type", "Type"),
                            srcType)));
                    ctx.Connect(input, partUid, "pre");
                    ctx.ConnectIdent(leftUid, partUid, "in1");
                    ctx.ConnectIdent(rightUid, partUid, "in2");
                    return Endpoint.From(partUid, "out");
                }

                default:
                    throw new ArgumentException("不支持的 condition 节点类型 op: " + op);
            }
        }

        /// <summary>
        /// FBD 专用逻辑门树编译器：产出标准 V16 A / O / X / Not 逻辑门盒，禁止在 FBD 中混入 LAD 专用的 Powerrail 或 Contact。
        /// </summary>
        private static Endpoint CompileFbdCondition(CompileContext ctx, JsonElement node, int depth)
        {
            if (depth > 24) throw new ArgumentException("FBD 逻辑条件树嵌套深度超过 24 层限制。");
            string op = GetString(node, "op", "").ToLowerInvariant();
            if (op.Length == 0) throw new ArgumentException("FBD condition 节点必须包含 op 字段。");

            switch (op)
            {
                case "contact":
                {
                    if (!node.TryGetProperty("symbol", out var symEl))
                        throw new ArgumentException("FBD contact 节点缺少 symbol。");
                    int accessUid = EmitOperandAccess(ctx, symEl, GetString(node, "scope", ""));
                    if (!GetBool(node, "negated", false))
                        return Endpoint.FromIdent(accessUid);
                    int notUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", "Not"), new XAttribute("UId", notUid.ToString(CultureInfo.InvariantCulture))));
                    ctx.ConnectIdent(accessUid, notUid, "in");
                    return Endpoint.From(notUid, "out");
                }

                case "not":
                {
                    if (!node.TryGetProperty("item", out var itemEl) || itemEl.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("FBD not 节点需要子对象 item。");
                    Endpoint inner = CompileFbdCondition(ctx, itemEl, depth + 1);
                    int notUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", "Not"), new XAttribute("UId", notUid.ToString(CultureInfo.InvariantCulture))));
                    ctx.Connect(inner, notUid, "in");
                    return Endpoint.From(notUid, "out");
                }

                case "and":
                case "or":
                case "xor":
                {
                    if (!node.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array || itemsEl.GetArrayLength() == 0)
                        throw new ArgumentException("FBD " + op + " 节点需要非空 items 数组。");
                    int count = itemsEl.GetArrayLength();
                    if (count == 1) return CompileFbdCondition(ctx, itemsEl[0], depth + 1);
                    if (count > 128) throw new ArgumentException("FBD 逻辑门输入不能超过 128 路。");

                    string gateName = op == "and" ? "A" : op == "or" ? "O" : "X";
                    int gateUid = ctx.AllocUid();
                    var gate = new XElement(Flg + "Part",
                        new XAttribute("Name", gateName),
                        new XAttribute("UId", gateUid.ToString(CultureInfo.InvariantCulture)),
                        new XElement(Flg + "TemplateValue",
                            new XAttribute("Name", "Card"),
                            new XAttribute("Type", "Cardinality"),
                            count.ToString(CultureInfo.InvariantCulture)));
                    ctx.Parts.Add(gate);

                    int idx = 0;
                    foreach (var child in itemsEl.EnumerateArray())
                    {
                        idx++;
                        string pinName = "in" + idx.ToString(CultureInfo.InvariantCulture);
                        if (child.ValueKind == JsonValueKind.Object &&
                            string.Equals(GetString(child, "op", ""), "contact", StringComparison.OrdinalIgnoreCase) &&
                            child.TryGetProperty("symbol", out var cSym))
                        {
                            // 在 FBD 中对直接接触逻辑门输入的取反触点，采用标准门输入口 <Negated Name="inK" />
                            int aUid = EmitOperandAccess(ctx, cSym, GetString(child, "scope", ""));
                            if (GetBool(child, "negated", false))
                                gate.Add(new XElement(Flg + "Negated", new XAttribute("Name", pinName)));
                            ctx.ConnectIdent(aUid, gateUid, pinName);
                        }
                        else
                        {
                            Endpoint sub = CompileFbdCondition(ctx, child, depth + 1);
                            ctx.Connect(sub, gateUid, pinName);
                        }
                    }
                    return Endpoint.From(gateUid, "out");
                }

                case "eq":
                case "ne":
                case "gt":
                case "ge":
                case "lt":
                case "le":
                {
                    if (!node.TryGetProperty("left", out var leftEl) || !node.TryGetProperty("right", out var rightEl))
                        throw new ArgumentException("FBD 比较节点 " + op + " 必须提供 left 和 right。");
                    string srcType = GetString(node, "srcType", "Int");
                    int leftUid = EmitOperandAccess(ctx, leftEl, "");
                    int rightUid = EmitOperandAccess(ctx, rightEl, "");
                    int partUid = ctx.AllocUid();
                    string partName = char.ToUpperInvariant(op[0]) + op.Substring(1);
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "SrcType"), new XAttribute("Type", "Type"), srcType)));
                    ctx.ConnectIdent(leftUid, partUid, "in1");
                    ctx.ConnectIdent(rightUid, partUid, "in2");
                    return Endpoint.From(partUid, "out");
                }

                default:
                    throw new ArgumentException("FBD 模式不支持的 condition 节点类型 op: " + op);
            }
        }

        private static void CompileAction(CompileContext ctx, JsonElement act, Endpoint drive)
        {
            string op = GetString(act, "op", "").ToLowerInvariant();
            if (op.Length == 0) throw new ArgumentException("action 节点必须包含 op 字段。");

            switch (op)
            {
                case "coil":
                case "s_coil":
                case "r_coil":
                {
                    if (!act.TryGetProperty("symbol", out var symEl))
                        throw new ArgumentException(op + " 动作缺少 symbol。");
                    bool negated = GetBool(act, "negated", false);
                    int accessUid = EmitOperandAccess(ctx, symEl, GetString(act, "scope", ""));
                    int partUid = ctx.AllocUid();
                    string partName = op == "coil" ? "Coil" : op == "s_coil" ? "SCoil" : "RCoil";
                    var part = new XElement(Flg + "Part", new XAttribute("Name", partName), new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)));
                    if (negated && op == "coil") part.Add(new XElement(Flg + "Negated", new XAttribute("Name", "operand")));
                    ctx.Parts.Add(part);
                    ctx.Connect(drive, partUid, "in");
                    ctx.ConnectIdent(accessUid, partUid, "operand");
                    return;
                }

                case "sr":
                case "rs":
                {
                    if (!act.TryGetProperty("operand", out var opEl))
                        throw new ArgumentException(op + " 触发器缺少 operand。");
                    string partName = op.ToUpperInvariant();
                    int operandUid = EmitOperandAccess(ctx, opEl, GetString(act, "scope", ""));
                    int partUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", partName), new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture))));
                    ctx.ConnectIdent(operandUid, partUid, "operand");
                    if (op == "sr")
                    {
                        ctx.Connect(drive, partUid, "s");
                        if (!act.TryGetProperty("reset", out var resetEl))
                            throw new ArgumentException("sr 触发器必须提供 reset 输入。");
                        int rUid = EmitOperandAccess(ctx, resetEl, "");
                        ctx.ConnectIdent(rUid, partUid, "r1");
                    }
                    else
                    {
                        ctx.Connect(drive, partUid, "r");
                        if (!act.TryGetProperty("set", out var setEl))
                            throw new ArgumentException("rs 触发器必须提供 set 输入。");
                        int sUid = EmitOperandAccess(ctx, setEl, "");
                        ctx.ConnectIdent(sUid, partUid, "s1");
                    }
                    if (act.TryGetProperty("q", out var qEl) && qEl.ValueKind != JsonValueKind.Null)
                    {
                        int qAccessUid = EmitOperandAccess(ctx, qEl, "");
                        int coilUid = ctx.AllocUid();
                        ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", "Coil"), new XAttribute("UId", coilUid.ToString(CultureInfo.InvariantCulture))));
                        ctx.Connect(Endpoint.From(partUid, "q"), coilUid, "in");
                        ctx.ConnectIdent(qAccessUid, coilUid, "operand");
                    }
                    return;
                }

                case "move":
                {
                    if (!act.TryGetProperty("in", out var inEl) || !act.TryGetProperty("out", out var outEl))
                        throw new ArgumentException("move 动作必须提供 in 和 out。");
                    int inUid = EmitOperandAccess(ctx, inEl, "");
                    int outUid = EmitOperandAccess(ctx, outEl, "");
                    int partUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", "Move"),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("DisabledENO", "true"),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "Card"), new XAttribute("Type", "Cardinality"), "1")));
                    ctx.Connect(drive, partUid, "en");
                    ctx.ConnectIdent(inUid, partUid, "in");
                    ctx.ConnectIdent(outUid, partUid, "out1");
                    return;
                }

                case "add":
                case "sub":
                case "mul":
                case "div":
                {
                    if (!act.TryGetProperty("in1", out var in1El) || !act.TryGetProperty("in2", out var in2El) || !act.TryGetProperty("out", out var outEl))
                        throw new ArgumentException(op + " 算术动作必须提供 in1、in2 与 out。");
                    string srcType = GetString(act, "srcType", "Int");
                    int in1Uid = EmitOperandAccess(ctx, in1El, "");
                    int in2Uid = EmitOperandAccess(ctx, in2El, "");
                    int outUid = EmitOperandAccess(ctx, outEl, "");
                    int partUid = ctx.AllocUid();
                    string partName = char.ToUpperInvariant(op[0]) + op.Substring(1);
                    var part = new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("DisabledENO", "true"));
                    if (op == "add" || op == "mul")
                        part.Add(new XElement(Flg + "TemplateValue", new XAttribute("Name", "Card"), new XAttribute("Type", "Cardinality"), "2"));
                    part.Add(new XElement(Flg + "TemplateValue", new XAttribute("Name", "SrcType"), new XAttribute("Type", "Type"), srcType));
                    ctx.Parts.Add(part);
                    ctx.Connect(drive, partUid, "en");
                    ctx.ConnectIdent(in1Uid, partUid, "in1");
                    ctx.ConnectIdent(in2Uid, partUid, "in2");
                    ctx.ConnectIdent(outUid, partUid, "out");
                    return;
                }

                case "ton":
                case "tof":
                case "tp":
                case "tonr":
                {
                    if (!act.TryGetProperty("instance", out var instEl) || !act.TryGetProperty("pt", out var ptEl))
                        throw new ArgumentException(op + " 定时器动作必须提供 instance 与 pt。");
                    string partName = op.ToUpperInvariant();
                    int partUid = ctx.AllocUid();
                    var instanceEl = BuildInstanceElement(ctx, instEl, GetString(act, "instanceScope", ""));
                    var part = new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("Version", "1.0"),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        instanceEl,
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "time_type"), new XAttribute("Type", "Type"), "Time"));
                    ctx.Parts.Add(part);

                    ctx.Connect(drive, partUid, "IN");
                    int ptUid = EmitOperandAccess(ctx, ptEl, "");
                    ctx.ConnectIdent(ptUid, partUid, "PT");

                    if (op == "tonr" && act.TryGetProperty("reset", out var resetEl) && resetEl.ValueKind != JsonValueKind.Null)
                    {
                        int rUid = EmitOperandAccess(ctx, resetEl, "");
                        ctx.ConnectIdent(rUid, partUid, "R");
                    }
                    if (act.TryGetProperty("et", out var etEl) && etEl.ValueKind != JsonValueKind.Null)
                    {
                        int etUid = EmitOperandAccess(ctx, etEl, "");
                        ctx.ConnectIdent(etUid, partUid, "ET");
                    }
                    if (act.TryGetProperty("q", out var qEl) && qEl.ValueKind != JsonValueKind.Null)
                    {
                        int qAccessUid = EmitOperandAccess(ctx, qEl, "");
                        int coilUid = ctx.AllocUid();
                        ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", "Coil"), new XAttribute("UId", coilUid.ToString(CultureInfo.InvariantCulture))));
                        ctx.Connect(Endpoint.From(partUid, "Q"), coilUid, "in");
                        ctx.ConnectIdent(qAccessUid, coilUid, "operand");
                    }
                    return;
                }

                case "ctu":
                case "ctd":
                {
                    if (!act.TryGetProperty("instance", out var instEl) || !act.TryGetProperty("pv", out var pvEl))
                        throw new ArgumentException(op + " 计数器动作必须提供 instance 与 pv。");
                    string partName = op.ToUpperInvariant();
                    string valueType = GetString(act, "valueType", "Int");
                    int partUid = ctx.AllocUid();
                    var instanceEl = BuildInstanceElement(ctx, instEl, GetString(act, "instanceScope", ""));
                    var part = new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("Version", "1.0"),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        instanceEl,
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "value_type"), new XAttribute("Type", "Type"), valueType));
                    ctx.Parts.Add(part);

                    ctx.Connect(drive, partUid, op == "ctu" ? "CU" : "CD");
                    int pvUid = EmitOperandAccess(ctx, pvEl, "");
                    ctx.ConnectIdent(pvUid, partUid, "PV");

                    if (op == "ctu" && act.TryGetProperty("reset", out var resetEl) && resetEl.ValueKind != JsonValueKind.Null)
                    {
                        int rUid = EmitOperandAccess(ctx, resetEl, "");
                        ctx.ConnectIdent(rUid, partUid, "R");
                    }
                    if (op == "ctd" && act.TryGetProperty("load", out var loadEl) && loadEl.ValueKind != JsonValueKind.Null)
                    {
                        int ldUid = EmitOperandAccess(ctx, loadEl, "");
                        ctx.ConnectIdent(ldUid, partUid, "LD");
                    }
                    if (act.TryGetProperty("cv", out var cvEl) && cvEl.ValueKind != JsonValueKind.Null)
                    {
                        int cvUid = EmitOperandAccess(ctx, cvEl, "");
                        ctx.ConnectIdent(cvUid, partUid, "CV");
                    }
                    if (act.TryGetProperty("q", out var qEl) && qEl.ValueKind != JsonValueKind.Null)
                    {
                        int qAccessUid = EmitOperandAccess(ctx, qEl, "");
                        int coilUid = ctx.AllocUid();
                        ctx.Parts.Add(new XElement(Flg + "Part", new XAttribute("Name", "Coil"), new XAttribute("UId", coilUid.ToString(CultureInfo.InvariantCulture))));
                        ctx.Connect(Endpoint.From(partUid, "Q"), coilUid, "in");
                        ctx.ConnectIdent(qAccessUid, coilUid, "operand");
                    }
                    return;
                }

                case "call":
                {
                    string blockName = GetString(act, "blockName", "");
                    LadV16Document.Name(blockName);
                    string bType = GetString(act, "blockType", "FC").ToUpperInvariant();
                    if (bType != "FC" && bType != "FB")
                        throw new ArgumentException("call.blockType 仅支持 FC 或 FB。");

                    int callUid = ctx.AllocUid();
                    var callInfo = new XElement(Flg + "CallInfo",
                        new XAttribute("Name", blockName.Trim()),
                        new XAttribute("BlockType", bType));

                    if (bType == "FB")
                    {
                        if (!act.TryGetProperty("instance", out var instEl))
                            throw new ArgumentException("调用 FB 时必须提供背景实例 instance。");
                        callInfo.Add(BuildInstanceElement(ctx, instEl, GetString(act, "instanceScope", "")));
                    }

                    var paramBindings = new List<(string Name, int AccessUid)>();
                    if (act.TryGetProperty("parameters", out var paramsEl) && paramsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in paramsEl.EnumerateArray())
                        {
                            string pName = GetString(p, "name", "");
                            LadV16Document.Name(pName);
                            string pSection = GetString(p, "section", "Input");
                            if (pSection != "Input" && pSection != "Output" && pSection != "InOut" && pSection != "Return")
                                throw new ArgumentException("call 参数 section 必须为 Input/Output/InOut/Return。");
                            string pType = GetString(p, "type", "Bool");
                            callInfo.Add(new XElement(Flg + "Parameter",
                                new XAttribute("Name", pName.Trim()),
                                new XAttribute("Section", pSection),
                                new XAttribute("Type", pType.Trim())));
                            if (p.TryGetProperty("value", out var valEl) && valEl.ValueKind != JsonValueKind.Null)
                            {
                                int valUid = EmitOperandAccess(ctx, valEl, GetString(p, "scope", ""));
                                paramBindings.Add((pName.Trim(), valUid));
                            }
                        }
                    }

                    ctx.Parts.Add(new XElement(Flg + "Call", new XAttribute("UId", callUid.ToString(CultureInfo.InvariantCulture)), callInfo));
                    ctx.Connect(drive, callUid, "en");
                    foreach (var binding in paramBindings)
                    {
                        ctx.ConnectIdent(binding.AccessUid, callUid, binding.Name);
                    }
                    return;
                }

                case "norm_x":
                case "scale_x":
                {
                    if (!act.TryGetProperty("min", out var minEl) || !act.TryGetProperty("value", out var valEl) ||
                        !act.TryGetProperty("max", out var maxEl) || !act.TryGetProperty("out", out var outEl))
                        throw new ArgumentException(op + " 动作必须提供 min、value、max 和 out。");
                    string srcType = GetString(act, "srcType", op == "norm_x" ? "Int" : "Real");
                    string destType = GetString(act, "destType", "Real");
                    int minUid = EmitOperandAccess(ctx, minEl, "");
                    int valUid = EmitOperandAccess(ctx, valEl, "");
                    int maxUid = EmitOperandAccess(ctx, maxEl, "");
                    int outUid = EmitOperandAccess(ctx, outEl, "");
                    int partUid = ctx.AllocUid();
                    string partName = op == "norm_x" ? "Normalize" : "SCALE_X";
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("DisabledENO", "true"),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "SrcType"), new XAttribute("Type", "Type"), srcType),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "DestType"), new XAttribute("Type", "Type"), destType)));
                    ctx.Connect(drive, partUid, "en");
                    ctx.ConnectIdent(minUid, partUid, "min");
                    ctx.ConnectIdent(valUid, partUid, "value");
                    ctx.ConnectIdent(maxUid, partUid, "max");
                    ctx.ConnectIdent(outUid, partUid, "out");
                    return;
                }

                case "limit":
                {
                    if (!act.TryGetProperty("mn", out var mnEl) || !act.TryGetProperty("in", out var inEl) ||
                        !act.TryGetProperty("mx", out var mxEl) || !act.TryGetProperty("out", out var outEl))
                        throw new ArgumentException("limit 动作必须提供 mn、in、mx 和 out。");
                    string srcType = GetString(act, "srcType", "Real");
                    int mnUid = EmitOperandAccess(ctx, mnEl, "");
                    int inUid = EmitOperandAccess(ctx, inEl, "");
                    int mxUid = EmitOperandAccess(ctx, mxEl, "");
                    int outUid = EmitOperandAccess(ctx, outEl, "");
                    int partUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", "Limit"),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("DisabledENO", "true"),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "value_type"), new XAttribute("Type", "Type"), srcType)));
                    ctx.Connect(drive, partUid, "en");
                    ctx.ConnectIdent(mnUid, partUid, "mn");
                    ctx.ConnectIdent(inUid, partUid, "in");
                    ctx.ConnectIdent(mxUid, partUid, "mx");
                    ctx.ConnectIdent(outUid, partUid, "out");
                    return;
                }

                case "convert":
                {
                    if (!act.TryGetProperty("in", out var inEl) || !act.TryGetProperty("out", out var outEl))
                        throw new ArgumentException("convert 动作必须提供 in 和 out。");
                    string srcType = GetString(act, "srcType", "Int");
                    string destType = GetString(act, "destType", "Real");
                    int inUid = EmitOperandAccess(ctx, inEl, "");
                    int outUid = EmitOperandAccess(ctx, outEl, "");
                    int partUid = ctx.AllocUid();
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", "Convert"),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        new XAttribute("DisabledENO", "true"),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "SrcType"), new XAttribute("Type", "Type"), srcType),
                        new XElement(Flg + "TemplateValue", new XAttribute("Name", "DestType"), new XAttribute("Type", "Type"), destType)));
                    ctx.Connect(drive, partUid, "en");
                    ctx.ConnectIdent(inUid, partUid, "in");
                    ctx.ConnectIdent(outUid, partUid, "out");
                    return;
                }

                case "r_trig":
                case "f_trig":
                {
                    if (!act.TryGetProperty("instance", out var instEl))
                        throw new ArgumentException(op + " 边沿检测块必须提供 instance。");
                    string partName = op.ToUpperInvariant();
                    int partUid = ctx.AllocUid();
                    var inst = BuildInstanceElement(ctx, instEl, GetString(act, "instanceScope", ""));
                    ctx.Parts.Add(new XElement(Flg + "Part",
                        new XAttribute("Name", partName),
                        new XAttribute("Version", "1.0"),
                        new XAttribute("UId", partUid.ToString(CultureInfo.InvariantCulture)),
                        inst));
                    ctx.Connect(drive, partUid, "en");
                    if (act.TryGetProperty("clk", out var clkEl) && clkEl.ValueKind != JsonValueKind.Null)
                    {
                        int clkUid = EmitOperandAccess(ctx, clkEl, "");
                        ctx.ConnectIdent(clkUid, partUid, "CLK");
                    }
                    if (act.TryGetProperty("q", out var qEl) && qEl.ValueKind != JsonValueKind.Null)
                    {
                        int qUid = EmitOperandAccess(ctx, qEl, "");
                        ctx.ConnectIdent(qUid, partUid, "Q");
                    }
                    return;
                }

                default:
                    throw new ArgumentException("不支持的 action 指令类型 op: " + op);
            }
        }

        private static XElement BuildInstanceElement(CompileContext ctx, JsonElement instEl, string explicitScope)
        {
            string raw;
            string scopeHint = explicitScope;
            if (instEl.ValueKind == JsonValueKind.String)
            {
                raw = (instEl.GetString() ?? "").Trim();
            }
            else if (instEl.ValueKind == JsonValueKind.Object)
            {
                raw = GetString(instEl, "symbol", "");
                if (string.IsNullOrEmpty(scopeHint)) scopeHint = GetString(instEl, "scope", "");
            }
            else
            {
                throw new ArgumentException("instance 必须是字符串或包含 symbol 的对象。");
            }

            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("instance 符号名不能为空。");

            bool isLocal = raw.StartsWith("#", StringComparison.Ordinal) ||
                           string.Equals(scopeHint, "local", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(scopeHint, "LocalVariable", StringComparison.OrdinalIgnoreCase);
            if (raw.StartsWith("#", StringComparison.Ordinal)) raw = raw.Substring(1);
            string[] comps = SplitSymbolComponents(raw);
            int instUid = ctx.AllocUid();
            var inst = new XElement(Flg + "Instance",
                new XAttribute("Scope", isLocal ? "LocalVariable" : "GlobalVariable"),
                new XAttribute("UId", instUid.ToString(CultureInfo.InvariantCulture)));
            foreach (string c in comps)
            {
                LadV16Document.Name(c);
                inst.Add(new XElement(Flg + "Component", new XAttribute("Name", c)));
            }
            return inst;
        }

        private static int EmitOperandAccess(CompileContext ctx, JsonElement el, string explicitScope)
        {
            int uid = ctx.AllocUid();
            if (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
            {
                ctx.Parts.Add(MakeLiteralAccess(uid, "Bool", el.GetBoolean() ? "true" : "false", false));
                return uid;
            }
            if (el.ValueKind == JsonValueKind.Number)
            {
                string rawNum = el.GetRawText();
                string dt = rawNum.IndexOf('.') >= 0 || rawNum.IndexOf('e') >= 0 || rawNum.IndexOf('E') >= 0 ? "Real" : "Int";
                ctx.Parts.Add(MakeLiteralAccess(uid, dt, rawNum, false));
                return uid;
            }
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("value", out var valProp))
                {
                    string val = valProp.ValueKind == JsonValueKind.String ? (valProp.GetString() ?? "") : valProp.GetRawText();
                    string type = GetString(el, "type", "Int");
                    bool typed = GetBool(el, "typed", false);
                    ctx.Parts.Add(MakeLiteralAccess(uid, type, val, typed));
                    return uid;
                }
                string sym = GetString(el, "symbol", "");
                string sc = GetString(el, "scope", explicitScope);
                ctx.Parts.Add(MakeSymbolAccess(uid, sym, sc));
                return uid;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string raw = (el.GetString() ?? "").Trim();
                if (raw.Length == 0) throw new ArgumentException("操作数不能为空字符串。");

                if (string.IsNullOrEmpty(explicitScope))
                {
                    if (string.Equals(raw, "TRUE", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "FALSE", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Parts.Add(MakeLiteralAccess(uid, "Bool", raw.ToLowerInvariant(), false));
                        return uid;
                    }
                    if (IntLiteralPattern.IsMatch(raw))
                    {
                        ctx.Parts.Add(MakeLiteralAccess(uid, "Int", raw, false));
                        return uid;
                    }
                    if (RealLiteralPattern.IsMatch(raw))
                    {
                        ctx.Parts.Add(MakeLiteralAccess(uid, "Real", raw, false));
                        return uid;
                    }
                    if (TimeLiteralPattern.IsMatch(raw))
                    {
                        ctx.Parts.Add(MakeLiteralAccess(uid, "Time", raw, false));
                        return uid;
                    }
                    if (TypedLiteralPattern.IsMatch(raw))
                    {
                        ctx.Parts.Add(MakeLiteralAccess(uid, "", raw, true));
                        return uid;
                    }
                    if (raw.Length >= 2 && raw[0] == '\'' && raw[raw.Length - 1] == '\'')
                    {
                        ctx.Parts.Add(MakeLiteralAccess(uid, "String", raw, false));
                        return uid;
                    }
                }

                ctx.Parts.Add(MakeSymbolAccess(uid, raw, explicitScope));
                return uid;
            }
            throw new ArgumentException("不支持的操作数 JSON 类型。");
        }

        private static XElement MakeLiteralAccess(int uid, string constantType, string value, bool typed)
        {
            var constant = new XElement(Flg + "Constant");
            if (!typed && !string.IsNullOrEmpty(constantType))
                constant.Add(new XElement(Flg + "ConstantType", constantType));
            constant.Add(new XElement(Flg + "ConstantValue", value));
            return new XElement(Flg + "Access",
                new XAttribute("Scope", typed ? "TypedConstant" : "LiteralConstant"),
                new XAttribute("UId", uid.ToString(CultureInfo.InvariantCulture)),
                constant);
        }

        private static XElement MakeSymbolAccess(int uid, string raw, string explicitScope)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("符号操作数不能为空。");
            string s = raw.Trim();
            bool isLocal = s.StartsWith("#", StringComparison.Ordinal) ||
                           string.Equals(explicitScope, "local", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(explicitScope, "LocalVariable", StringComparison.OrdinalIgnoreCase);
            if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
            string[] comps = SplitSymbolComponents(s);
            var symEl = new XElement(Flg + "Symbol");
            foreach (string c in comps)
            {
                LadV16Document.Name(c);
                symEl.Add(new XElement(Flg + "Component", new XAttribute("Name", c)));
            }
            return new XElement(Flg + "Access",
                new XAttribute("Scope", isLocal ? "LocalVariable" : "GlobalVariable"),
                new XAttribute("UId", uid.ToString(CultureInfo.InvariantCulture)),
                symEl);
        }

        private static string[] SplitSymbolComponents(string raw)
        {
            string s = raw.Trim();
            if (s.StartsWith("%", StringComparison.Ordinal))
                return new[] { s };
            var parts = new List<string>();
            var cur = new System.Text.StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '"') { inQuotes = !inQuotes; continue; }
                if (ch == '.' && !inQuotes)
                {
                    if (cur.Length > 0) { parts.Add(cur.ToString().Trim()); cur.Clear(); }
                    continue;
                }
                cur.Append(ch);
            }
            if (cur.Length > 0) parts.Add(cur.ToString().Trim());
            if (parts.Count == 0 || parts.Count > 32)
                throw new ArgumentException("符号组件分段数量不合法（需要 1..32 段）: " + raw);
            return parts.ToArray();
        }

        private static string GetString(JsonElement obj, string prop, string fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? fallback;
            return fallback;
        }

        private static int GetInt(JsonElement obj, string prop, int fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v))
                return v;
            return fallback;
        }

        private static bool GetBool(JsonElement obj, string prop, bool fallback)
        {
            if (obj.TryGetProperty(prop, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
                return el.GetBoolean();
            return fallback;
        }
    }
}
