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
    /// 离线 V16 LAD / FBD (FlgNet/v4) → 紧凑可读 SCL 语义反编译器（decompile_lad_to_scl_v16）：
    /// 输出供审阅的 SCL 草稿。压缩率按 UTF-16 长度计算，不能推断 Token 数或语义等价。
    /// </summary>
    internal static class LadV16Decompiler
    {
        private static readonly XNamespace Flg = LadV16Document.Flg;

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public string Xml { get; set; } = "";
            public bool IncludeInterface { get; set; } = true;
            public bool IncludeNetworkRegions { get; set; } = true;
            public string Culture { get; set; } = "zh-CN";
        }

        public static object Schema()
        {
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "xml" },
                properties = new
                {
                    xml = new { type = "string", minLength = 1, maxLength = 4 * 1024 * 1024, description = "V16 LAD/FBD SimaticML 块 XML（FC/FB/OB）。" },
                    includeInterface = new { type = "boolean", @default = true, description = "是否在输出 SCL 顶部生成完整块头与 VAR_* 接口声明。" },
                    includeNetworkRegions = new { type = "boolean", @default = true, description = "是否为每个网络包裹 REGION Network_N 与中文标题注释。" },
                    culture = new { type = "string", maxLength = 32, @default = "zh-CN", description = "优先提取的网络标题语言代码。" }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            if (string.IsNullOrWhiteSpace(input.Xml) || input.Xml.Length > 4 * 1024 * 1024)
                throw new ArgumentException("xml 不能为空且不能超过 4 MiB。");

            var doc = TransferFiles.Xml(input.Xml);
            if (doc.Root?.Name != "Document" || (string?)doc.Root.Elements("Engineering").SingleOrDefault()?.Attribute("version") != "V16")
                throw new ArgumentException("需要完整的 V16 SimaticML Document XML。");

            var block = doc.Root.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal))
                ?? throw new ArgumentException("XML 中未找到 SW.Blocks.* 块元素。");

            string blockKind = block.Name.LocalName.Substring("SW.Blocks.".Length);
            if (blockKind != "FC" && blockKind != "FB" && blockKind != "OB")
                throw new ArgumentException("decompile_lad_to_scl_v16 仅支持 FC、FB 或 OB 逻辑块。");

            var attr = block.Element("AttributeList");
            string blockName = attr?.Element("Name")?.Value ?? "UnnamedBlock";
            string lang = attr?.Element("ProgrammingLanguage")?.Value ?? "LAD";
            if (lang != "LAD" && lang != "FBD") throw new ArgumentException("Only standard LAD and FBD blocks can be decompiled.");
            string layout = attr?.Element("MemoryLayout")?.Value ?? "Optimized";
            bool isSafety = SafetyGuard.IsSafetyXml(doc, out _);

            var sb = new StringBuilder();
            var incompleteNetworks = new List<string>();
            var unsupportedParts = new HashSet<string>(StringComparer.Ordinal);
            int networkCount = 0;
            int translatedStatements = 0;

            if (input.IncludeInterface)
            {
                EmitBlockHeaderAndInterface(blockKind, blockName, layout, attr, sb);
                sb.AppendLine("BEGIN");
            }

            var units = block.Elements("ObjectList").Elements("SW.Blocks.CompileUnit").ToArray();
            if (units.Length == 0) throw new ArgumentException("未找到可反编译的网络。");
            foreach (var unit in units)
            {
                networkCount++;
                string netId = (string?)unit.Attribute("ID") ?? networkCount.ToString(CultureInfo.InvariantCulture);
                string title = ExtractNetworkText(unit, "Title", input.Culture);
                string comment = ExtractNetworkText(unit, "Comment", input.Culture);

                var netSource = unit.Element("AttributeList")?.Element("NetworkSource");
                var flgNet = netSource?.Element(Flg + "FlgNet");

                if (input.IncludeNetworkRegions)
                {
                    string safeTitle = string.IsNullOrWhiteSpace(title) ? ("Network_" + networkCount) : title.Replace("\r", " ").Replace("\n", " ").Trim();
                    sb.AppendLine("   REGION Network_" + networkCount + " // " + safeTitle);
                    if (!string.IsNullOrWhiteSpace(comment))
                        sb.AppendLine("      // " + comment.Replace("\r", " ").Replace("\n", " ").Trim());
                }

                if (flgNet == null)
                {
                    incompleteNetworks.Add(netId);
                    sb.AppendLine("      // (空网络或非 FlgNet/v4 网络，ID=" + netId + ")");
                }
                else
                {
                    var localUnsupported = new HashSet<string>(StringComparer.Ordinal);
                    List<string> stmts;
                    try { stmts = DecompileNetwork(flgNet, localUnsupported); }
                    catch (NotSupportedException ex)
                    {
                        localUnsupported.Add(ex.Message);
                        stmts = new List<string>();
                    }
                    if (localUnsupported.Count != 0 || stmts.Count == 0)
                    {
                        unsupportedParts.UnionWith(localUnsupported);
                        incompleteNetworks.Add(netId);
                        stmts.Clear(); // Never emit a partial network with changed execution conditions.
                    }
                    translatedStatements += stmts.Count;
                    if (stmts.Count == 0)
                        sb.AppendLine("      // [Incomplete network] 无输出或存在不支持的指令，请核对原图。");
                    else
                    {
                        foreach (string line in stmts)
                            sb.AppendLine("      " + line);
                    }
                }

                if (input.IncludeNetworkRegions)
                {
                    sb.AppendLine("   END_REGION");
                    sb.AppendLine();
                }
            }

            if (input.IncludeInterface)
            {
                string endKw = blockKind == "FC" ? "END_FUNCTION" : blockKind == "FB" ? "END_FUNCTION_BLOCK" : "END_ORGANIZATION_BLOCK";
                sb.AppendLine(endKw);
            }

            string scl = sb.ToString();
            double ratio = input.Xml.Length > 0 ? Math.Round(1.0 - (double)scl.Length / input.Xml.Length, 4) : 0.0;

            return ExtensionWire.Json(new
            {
                format = "tia-lad-decompiled-scl-v16-v1",
                blockType = blockKind,
                blockName,
                sourceLanguage = lang,
                isSafety,
                networkCount,
                translatedStatements,
                unsupportedParts = unsupportedParts.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                originalXmlChars = input.Xml.Length,
                decompiledSclChars = scl.Length,
                compressionRatio = ratio,
                compressionMetric = "UTF-16 code units",
                incompleteNetworks,
                hasTranslationGaps = incompleteNetworks.Count > 0,
                semanticEquivalenceVerified = false,
                reviewOnly = true,
                scl,
                nativeCompileVerified = false,
                note = "反编译结果旨在极大降低 AI 理解老 LAD/FBD 逻辑的上下文成本并辅助迁移重构；实际改写为 SCL 块仍需在博途 V16 中编译与功能复核。"
            });
        }

        private static void EmitBlockHeaderAndInterface(string blockKind, string blockName, string layout, XElement? attr, StringBuilder sb)
        {
            string returnType = "Void";
            var sections = attr?.Element("Interface")?.Elements().FirstOrDefault(e => e.Name.LocalName == "Sections");
            if (blockKind == "FC" && sections != null)
            {
                var retSec = sections.Elements().FirstOrDefault(s => (string?)s.Attribute("Name") == "Return");
                var retMem = retSec?.Elements().FirstOrDefault(m => m.Name.LocalName == "Member");
                string? rt = (string?)retMem?.Attribute("Datatype");
                if (!string.IsNullOrWhiteSpace(rt)) returnType = rt!;
            }

            if (blockKind == "FC") sb.AppendLine("FUNCTION \"" + blockName + "\" : " + returnType);
            else if (blockKind == "FB") sb.AppendLine("FUNCTION_BLOCK \"" + blockName + "\"");
            else sb.AppendLine("ORGANIZATION_BLOCK \"" + blockName + "\"");

            sb.AppendLine("{ S7_Optimized_Access := '" + (string.Equals(layout, "Standard", StringComparison.OrdinalIgnoreCase) ? "FALSE" : "TRUE") + "' }");
            sb.AppendLine("VERSION : 0.1");

            if (sections == null) return;
            var sectionOrder = new[]
            {
                ("Input", "VAR_INPUT"),
                ("Output", "VAR_OUTPUT"),
                ("InOut", "VAR_IN_OUT"),
                ("Static", "VAR"),
                ("Temp", "VAR_TEMP"),
                ("Constant", "VAR_CONSTANT")
            };
            foreach (var (xmlSec, sclSec) in sectionOrder)
            {
                var sec = sections.Elements().FirstOrDefault(s => string.Equals((string?)s.Attribute("Name"), xmlSec, StringComparison.OrdinalIgnoreCase));
                var members = sec?.Elements().Where(e => e.Name.LocalName == "Member").ToArray();
                if (members == null || members.Length == 0) continue;
                sb.AppendLine("   " + sclSec);
                foreach (var m in members)
                {
                    string mName = (string?)m.Attribute("Name") ?? "";
                    string mType = (string?)m.Attribute("Datatype") ?? "Bool";
                    string? startVal = m.Elements().FirstOrDefault(e => e.Name.LocalName == "StartValue")?.Value;
                    string init = !string.IsNullOrWhiteSpace(startVal) ? " := " + startVal : "";
                    sb.AppendLine("      " + mName + " : " + mType + init + ";");
                }
                sb.AppendLine("   END_VAR");
            }
        }

        private static string ExtractNetworkText(XElement unit, string compositionName, string preferredCulture)
        {
            var ml = unit.Elements("ObjectList").Elements("MultilingualText")
                .FirstOrDefault(m => string.Equals((string?)m.Attribute("CompositionName"), compositionName, StringComparison.OrdinalIgnoreCase));
            if (ml == null) return "";
            var items = ml.Descendants("MultilingualTextItem").Select(it => new
            {
                Culture = it.Element("AttributeList")?.Element("Culture")?.Value ?? "",
                Text = it.Element("AttributeList")?.Element("Text")?.Value ?? ""
            }).Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToArray();
            if (items.Length == 0) return "";
            var exact = items.FirstOrDefault(x => string.Equals(x.Culture, preferredCulture, StringComparison.OrdinalIgnoreCase));
            return exact != null ? exact.Text : items[0].Text;
        }

        private sealed class WireNet
        {
            public Dictionary<string, XElement> Accesses { get; } = new Dictionary<string, XElement>(StringComparer.Ordinal);
            public Dictionary<string, XElement> Parts { get; } = new Dictionary<string, XElement>(StringComparer.Ordinal);
            // key = "targetUid:targetPin" -> source descriptor ("POWERRAIL" | "IDENT:uid" | "PIN:uid:pin")
            public Dictionary<string, string> InputDriver { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
            public HashSet<string> UsedAsSource { get; } = new HashSet<string>(StringComparer.Ordinal);
        }

        private static List<string> DecompileNetwork(XElement flgNet, HashSet<string> unsupportedParts)
        {
            var net = new WireNet();
            var partsEl = flgNet.Element(Flg + "Parts");
            var wiresEl = flgNet.Element(Flg + "Wires");
            if (partsEl == null || wiresEl == null) return new List<string>();

            var partOrder = new List<XElement>();
            foreach (var el in partsEl.Elements())
            {
                string uid = (string?)el.Attribute("UId") ?? "";
                if (uid.Length == 0 || net.Accesses.ContainsKey(uid) || net.Parts.ContainsKey(uid)) throw new NotSupportedException("DuplicateOrMissingUId");
                if (el.Name == Flg + "Access") net.Accesses[uid] = el;
                else
                {
                    net.Parts[uid] = el;
                    partOrder.Add(el);
                }
            }

            foreach (var w in wiresEl.Elements(Flg + "Wire"))
            {
                var children = w.Elements().ToArray();
                if (children.Length < 2) continue;

                // 确定该条线的驱动源：Powerrail > IdentCon > 输出引脚 NameCon
                string source = "";
                XElement? srcNode = null;
                foreach (var c in children)
                {
                    if (c.Name == Flg + "Powerrail") { source = "POWERRAIL"; srcNode = c; break; }
                    if (c.Name == Flg + "IdentCon") { source = "IDENT:" + (string?)c.Attribute("UId"); srcNode = c; break; }
                }
                if (source.Length == 0)
                {
                    foreach (var c in children)
                    {
                        if (c.Name != Flg + "NameCon") continue;
                        string pin = (string?)c.Attribute("Name") ?? "";
                        if (IsOutputPin(pin))
                        {
                            string u = (string?)c.Attribute("UId") ?? "";
                            source = "PIN:" + u + ":" + pin;
                            srcNode = c;
                            net.UsedAsSource.Add(u);
                            break;
                        }
                    }
                }
                if (source.Length == 0)
                {
                    // 兜底：若都是 NameCon，取第一个为源
                    var first = children[0];
                    if (first.Name == Flg + "NameCon")
                    {
                        string u = (string?)first.Attribute("UId") ?? "";
                        source = "PIN:" + u + ":" + (string?)first.Attribute("Name");
                        srcNode = first;
                        net.UsedAsSource.Add(u);
                    }
                }

                foreach (var c in children)
                {
                    if (c == srcNode || c.Name != Flg + "NameCon") continue;
                    string key = (string?)c.Attribute("UId") + ":" + (string?)c.Attribute("Name");
                    if (net.InputDriver.ContainsKey(key)) throw new NotSupportedException("MultipleDrivers");
                    net.InputDriver[key] = source;
                }
            }

            var memo = new Dictionary<string, string>(StringComparer.Ordinal);
            var stmts = new List<string>();

            foreach (var part in partOrder)
            {
                string uid = (string?)part.Attribute("UId") ?? "";
                if (part.Name == Flg + "Call")
                {
                    EmitCallStatement(net, part, uid, memo, stmts);
                    continue;
                }

                string kind = (string?)part.Attribute("Name") ?? "";
                switch (kind)
                {
                    case "Coil":
                    {
                        string cond = ResolveInputExpr(net, uid, "in", memo, 0);
                        string target = ResolveOperand(net, uid, "operand");
                        bool neg = IsPinNegated(part, "operand");
                        stmts.Add(target + " := " + (neg ? NegateExpr(cond) : cond) + ";");
                        break;
                    }
                    case "SCoil":
                    {
                        string cond = ResolveInputExpr(net, uid, "in", memo, 0);
                        string target = ResolveOperand(net, uid, "operand");
                        stmts.Add(cond == "TRUE" ? (target + " := TRUE;") : ("IF " + cond + " THEN " + target + " := TRUE; END_IF;"));
                        break;
                    }
                    case "RCoil":
                    {
                        string cond = ResolveInputExpr(net, uid, "in", memo, 0);
                        string target = ResolveOperand(net, uid, "operand");
                        stmts.Add(cond == "TRUE" ? (target + " := FALSE;") : ("IF " + cond + " THEN " + target + " := FALSE; END_IF;"));
                        break;
                    }
                    case "SR":
                    case "Sr":
                    {
                        string target = ResolveOperand(net, uid, "operand");
                        string sExpr = ResolveInputExpr(net, uid, "s", memo, 0);
                        string rExpr = ResolveInputExpr(net, uid, "r1", memo, 0);
                        stmts.Add("IF " + rExpr + " THEN " + target + " := FALSE; ELSIF " + sExpr + " THEN " + target + " := TRUE; END_IF; // SR");
                        break;
                    }
                    case "RS":
                    case "Rs":
                    {
                        string target = ResolveOperand(net, uid, "operand");
                        string rExpr = ResolveInputExpr(net, uid, "r", memo, 0);
                        string sExpr = ResolveInputExpr(net, uid, "s1", memo, 0);
                        stmts.Add("IF " + sExpr + " THEN " + target + " := TRUE; ELSIF " + rExpr + " THEN " + target + " := FALSE; END_IF; // RS");
                        break;
                    }
                    case "Move":
                    case "S_Move":
                    {
                        string en = ResolveInputExpr(net, uid, "en", memo, 0);
                        string src = ResolveOperand(net, uid, "in");
                        string dst = ResolveOperand(net, uid, "out1");
                        string assign = dst + " := " + src + ";";
                        stmts.Add(en == "TRUE" ? assign : ("IF " + en + " THEN " + assign + " END_IF;"));
                        break;
                    }
                    case "Add":
                    case "Sub":
                    case "Mul":
                    case "Div":
                    case "Mod":
                    {
                        string opSym = kind == "Add" ? "+" : kind == "Sub" ? "-" : kind == "Mul" ? "*" : kind == "Div" ? "/" : "MOD";
                        string en = ResolveInputExpr(net, uid, "en", memo, 0);
                        string in1 = ResolveOperand(net, uid, "in1");
                        string in2 = ResolveOperand(net, uid, "in2");
                        string dst = ResolveOperand(net, uid, "out");
                        string assign = dst + " := " + in1 + " " + opSym + " " + in2 + ";";
                        stmts.Add(en == "TRUE" ? assign : ("IF " + en + " THEN " + assign + " END_IF;"));
                        break;
                    }
                    case "Normalize":
                    case "NORM_X":
                    case "SCALE_X":
                    {
                        string en = ResolveInputExpr(net, uid, "en", memo, 0);
                        string mn = ResolveOperand(net, uid, "min");
                        string vl = ResolveOperand(net, uid, "value");
                        string mx = ResolveOperand(net, uid, "max");
                        string dst = ResolveOperand(net, uid, "out");
                        string assign = dst + " := " + (kind == "Normalize" ? "NORM_X" : kind) + "(MIN := " + mn + ", VALUE := " + vl + ", MAX := " + mx + ");";
                        stmts.Add(en == "TRUE" ? assign : ("IF " + en + " THEN " + assign + " END_IF;"));
                        break;
                    }
                    case "Limit":
                    {
                        string en = ResolveInputExpr(net, uid, "en", memo, 0);
                        string mn = ResolveOperand(net, uid, "mn");
                        string vl = ResolveOperand(net, uid, "in");
                        string mx = ResolveOperand(net, uid, "mx");
                        string dst = ResolveOperand(net, uid, "out");
                        string assign = dst + " := LIMIT(MN := " + mn + ", IN := " + vl + ", MX := " + mx + ");";
                        stmts.Add(en == "TRUE" ? assign : ("IF " + en + " THEN " + assign + " END_IF;"));
                        break;
                    }
                    case "Convert":
                    {
                        string en = ResolveInputExpr(net, uid, "en", memo, 0);
                        string src = ResolveOperand(net, uid, "in");
                        string dst = ResolveOperand(net, uid, "out");
                        string ReadType(string key)
                        {
                            string t = part.Elements(Flg + "TemplateValue").SingleOrDefault(v => (string?)v.Attribute("Name") == key)?.Value.Trim().ToUpperInvariant() ?? "";
                            if (t.Length == 0 || t.Length > 32 || !t.All(c => char.IsLetterOrDigit(c) || c == '_'))
                                throw new NotSupportedException("Convert." + key);
                            return t;
                        }
                        string from = ReadType("SrcType"), to = ReadType("DestType");
                        string rhs = from == to ? src : from + "_TO_" + to + "(" + src + ")";
                        string assign = dst + " := " + rhs + ";";
                        stmts.Add(en == "TRUE" ? assign : ("IF " + en + " THEN " + assign + " END_IF;"));
                        break;
                    }
                    case "TON":
                    case "TOF":
                    case "TP":
                    case "TONR":
                    {
                        string inst = FormatInstance(part.Element(Flg + "Instance"));
                        string inExpr = ResolveInputExpr(net, uid, "IN", memo, 0);
                        string pt = ResolveOperand(net, uid, "PT");
                        var parms = new List<string> { "IN := " + inExpr, "PT := " + pt };
                        if (kind == "TONR" && net.InputDriver.ContainsKey(uid + ":R"))
                            parms.Add("R := " + ResolveOperand(net, uid, "R"));
                        if (net.InputDriver.ContainsKey(uid + ":Q")) parms.Add("Q => " + ResolveOperand(net, uid, "Q"));
                        if (net.InputDriver.ContainsKey(uid + ":ET"))
                            parms.Add("ET => " + ResolveOperand(net, uid, "ET"));
                        stmts.Add(inst + "(" + string.Join(", ", parms) + "); // " + kind);
                        break;
                    }
                    case "CTU":
                    case "CTD":
                    case "CTUD":
                    {
                        string inst = FormatInstance(part.Element(Flg + "Instance"));
                        var parms = new List<string>();
                        if (kind == "CTU" || kind == "CTUD") parms.Add("CU := " + ResolveInputExpr(net, uid, "CU", memo, 0));
                        if (kind == "CTD" || kind == "CTUD") parms.Add("CD := " + ResolveInputExpr(net, uid, "CD", memo, 0));
                        if (net.InputDriver.ContainsKey(uid + ":R")) parms.Add("R := " + ResolveOperand(net, uid, "R"));
                        if (net.InputDriver.ContainsKey(uid + ":LD")) parms.Add("LD := " + ResolveOperand(net, uid, "LD"));
                        if (net.InputDriver.ContainsKey(uid + ":PV")) parms.Add("PV := " + ResolveOperand(net, uid, "PV"));
                        foreach (string q in new[] { "Q", "QU", "QD" })
                            if (net.InputDriver.ContainsKey(uid + ":" + q)) parms.Add(q + " => " + ResolveOperand(net, uid, q));
                        if (net.InputDriver.ContainsKey(uid + ":CV")) parms.Add("CV => " + ResolveOperand(net, uid, "CV"));
                        stmts.Add(inst + "(" + string.Join(", ", parms) + "); // " + kind);
                        break;
                    }
                    case "R_TRIG":
                    case "F_TRIG":
                    {
                        string inst = FormatInstance(part.Element(Flg + "Instance"));
                        var parms = new List<string>();
                        string en = ResolveInputExpr(net, uid, "en", memo, 0);
                        parms.Add("CLK := " + ResolveInputExpr(net, uid, "CLK", memo, 0));
                        if (net.InputDriver.ContainsKey(uid + ":Q")) parms.Add("Q => " + ResolveOperand(net, uid, "Q"));
                        string call = inst + "(" + string.Join(", ", parms) + ");";
                        stmts.Add((en == "TRUE" ? call : "IF " + en + " THEN " + call + " END_IF;") + " // " + kind);
                        break;
                    }
                    case "Contact":
                    case "O":
                    case "A":
                    case "X":
                    case "Not":
                    case "PContact":
                    case "NContact":
                    case "Eq":
                    case "Ne":
                    case "Gt":
                    case "Ge":
                    case "Lt":
                    case "Le":
                        // 纯条件求值节点由下游动作递归消费
                        break;
                    default:
                        unsupportedParts.Add(kind);
                        stmts.Add("// [UnsupportedPart: " + kind + " UId=" + uid + "]");
                        break;
                }
            }

            return stmts;
        }

        private static void EmitCallStatement(WireNet net, XElement callEl, string uid, Dictionary<string, string> memo, List<string> stmts)
        {
            var info = callEl.Element(Flg + "CallInfo");
            if (info == null) throw new NotSupportedException("MissingCallInfo");
            string blockName = (string?)info.Attribute("Name") ?? "UnknownBlock";
            string blockType = (string?)info.Attribute("BlockType") ?? "FC";
            string target = blockType == "FB" && info.Element(Flg + "Instance") != null
                ? FormatInstance(info.Element(Flg + "Instance"))
                : "\"" + blockName + "\"";

            string en = net.InputDriver.ContainsKey(uid + ":en") ? ResolveInputExpr(net, uid, "en", memo, 0) : "TRUE";
            var parms = new List<string>();
            foreach (var p in info.Elements(Flg + "Parameter"))
            {
                string pName = (string?)p.Attribute("Name") ?? "";
                string sec = (string?)p.Attribute("Section") ?? "Input";
                if (pName.Length == 0 || !net.InputDriver.ContainsKey(uid + ":" + pName)) continue;
                string val = ResolveOperand(net, uid, pName);
                string arrow = sec == "Output" ? " => " : " := ";
                parms.Add(pName + arrow + val);
            }

            string callStmt = target + "(" + string.Join(", ", parms) + ");";
            stmts.Add(en == "TRUE" ? callStmt : ("IF " + en + " THEN " + callStmt + " END_IF;"));
        }

        private static string ResolveInputExpr(WireNet net, string targetUid, string pin, Dictionary<string, string> memo, int depth)
        {
            if (depth > 64) throw new NotSupportedException("DepthLimitOrCycle");
            string key = targetUid + ":" + pin;
            if (!net.InputDriver.TryGetValue(key, out string? src))
            {
                if (pin == "en") return "TRUE"; // Optional EN on an unconditionally enabled box.
                throw new NotSupportedException("MissingInput." + pin);
            }
            if (src == "POWERRAIL") return "TRUE";
            if (src.StartsWith("IDENT:", StringComparison.Ordinal))
            {
                string aUid = src.Substring("IDENT:".Length);
                return FormatAccess(net.Accesses.TryGetValue(aUid, out var acc) ? acc : null);
            }
            if (src.StartsWith("PIN:", StringComparison.Ordinal))
            {
                string rest = src.Substring("PIN:".Length);
                int colon = rest.IndexOf(':');
                string srcUid = colon > 0 ? rest.Substring(0, colon) : rest;
                string srcPin = colon > 0 ? rest.Substring(colon + 1) : "out";
                return EvalPartOutput(net, srcUid, srcPin, memo, depth + 1);
            }
            throw new NotSupportedException("UnresolvedDriver");
        }

        private static string EvalPartOutput(WireNet net, string uid, string outPin, Dictionary<string, string> memo, int depth)
        {
            string mKey = uid + ":" + outPin;
            if (memo.TryGetValue(mKey, out string? cached)) return cached;
            if (!net.Parts.TryGetValue(uid, out var part)) throw new NotSupportedException("MissingPart");

            string result;
            string kind = (string?)part.Attribute("Name") ?? "";
            switch (kind)
            {
                case "Contact":
                {
                    string pre = ResolveInputExpr(net, uid, "in", memo, depth + 1);
                    string sym = ResolveOperand(net, uid, "operand");
                    if (IsPinNegated(part, "operand")) sym = NegateExpr(sym);
                    result = CombineAnd(pre, sym);
                    break;
                }
                case "Not":
                {
                    string inner = ResolveInputExpr(net, uid, "in", memo, depth + 1);
                    result = NegateExpr(inner);
                    break;
                }
                case "O":
                case "A":
                case "X":
                {
                    string cardStr = part.Elements(Flg + "TemplateValue").FirstOrDefault(e => (string?)e.Attribute("Name") == "Card")?.Value ?? "2";
                    if (!int.TryParse(cardStr, out int card) || card < 2 || card > 128) throw new NotSupportedException("GateCardinality");
                    string opWord = kind == "O" ? " OR " : kind == "A" ? " AND " : " XOR ";
                    int size = 0;
                    var terms = new List<string>(card);
                    for (int i = 1; i <= card; i++)
                    {
                        string pinName = "in" + i.ToString(CultureInfo.InvariantCulture);
                        string branch = ResolveInputExpr(net, uid, pinName, memo, depth + 1);
                        if (IsPinNegated(part, pinName)) branch = NegateExpr(branch);
                        if ((size += branch.Length) > 131072) throw new NotSupportedException("ExpressionLimit");
                        terms.Add(branch);
                    }
                    result = "(" + string.Join(opWord, terms) + ")";
                    break;
                }
                case "PContact":
                case "NContact":
                {
                    throw new NotSupportedException(kind);
                }
                case "Eq":
                case "Ne":
                case "Gt":
                case "Ge":
                case "Lt":
                case "Le":
                {
                    string pre = net.InputDriver.ContainsKey(uid + ":pre") ? ResolveInputExpr(net, uid, "pre", memo, depth + 1) : "TRUE";
                    string op = kind == "Eq" ? "=" : kind == "Ne" ? "<>" : kind == "Gt" ? ">" : kind == "Ge" ? ">=" : kind == "Lt" ? "<" : "<=";
                    string cmp = "(" + ResolveOperand(net, uid, "in1") + " " + op + " " + ResolveOperand(net, uid, "in2") + ")";
                    result = CombineAnd(pre, cmp);
                    break;
                }
                case "TON":
                case "TOF":
                case "TP":
                case "TONR":
                case "CTU":
                case "CTD":
                case "CTUD":
                case "R_TRIG":
                case "F_TRIG":
                {
                    string inst = FormatInstance(part.Element(Flg + "Instance"));
                    result = inst + "." + outPin;
                    break;
                }
                case "SR":
                case "Sr":
                case "RS":
                case "Rs":
                    result = ResolveOperand(net, uid, "operand");
                    break;
                default:
                    throw new NotSupportedException(kind + "." + outPin);
            }

            memo[mKey] = result;
            return result;
        }

        private static string ResolveOperand(WireNet net, string targetUid, string pin)
        {
            string key = targetUid + ":" + pin;
            if (!net.InputDriver.TryGetValue(key, out string? src)) throw new NotSupportedException("UnresolvedOperand");
            if (src.StartsWith("IDENT:", StringComparison.Ordinal))
            {
                string aUid = src.Substring("IDENT:".Length);
                return FormatAccess(net.Accesses.TryGetValue(aUid, out var acc) ? acc : null);
            }
            throw new NotSupportedException("NonSymbolOperand." + pin);
        }

        private static string FormatAccess(XElement? acc)
        {
            if (acc == null) throw new NotSupportedException("UnresolvedOperand");
            string scope = (string?)acc.Attribute("Scope") ?? "";
            var symEl = acc.Element(Flg + "Symbol");
            if (symEl != null)
            {
                var comps = symEl.Elements(Flg + "Component").Select(c =>
                {
                    string n = (string?)c.Attribute("Name") ?? "";
                    if (c.HasElements || c.Attribute("AccessModifier") != null) throw new NotSupportedException("IndexedAccess");
                    string slice = (string?)c.Attribute("SliceAccessModifier") ?? "";
                    return slice.Length > 0 ? n + ".%" + slice : n;
                }).ToArray();
                if (comps.Length == 0) throw new NotSupportedException("UnresolvedOperand");
                if (scope == "LocalVariable") return "#" + string.Join(".", comps);
                if (comps[0].StartsWith("%", StringComparison.Ordinal)) return comps[0];
                return "\"" + comps[0] + "\"" + (comps.Length > 1 ? "." + string.Join(".", comps.Skip(1)) : "");
            }
            var constEl = acc.Element(Flg + "Constant");
            if (constEl != null)
            {
                string val = constEl.Element(Flg + "ConstantValue")?.Value ?? "";
                string declaredType = (constEl.Element(Flg + "ConstantType")?.Value ?? "").ToUpperInvariant();
                if ((declaredType == "REAL" || declaredType == "LREAL") && !val.Contains('#'))
                    return declaredType + "#" + val;
                if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)) return "TRUE";
                if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase)) return "FALSE";
                return val;
            }
            throw new NotSupportedException("UnresolvedOperand");
        }

        private static string FormatInstance(XElement? inst)
        {
            if (inst == null) throw new NotSupportedException("MissingInstance");
            string scope = (string?)inst.Attribute("Scope") ?? "";
            var comps = inst.Elements(Flg + "Component").Select(c => (string?)c.Attribute("Name") ?? "").Where(s => s.Length > 0).ToArray();
            if (comps.Length == 0) throw new NotSupportedException("MissingInstance");
            if (scope == "LocalVariable") return "#" + string.Join(".", comps);
            return "\"" + comps[0] + "\"" + (comps.Length > 1 ? "." + string.Join(".", comps.Skip(1)) : "");
        }

        private static bool IsPinNegated(XElement part, string pinName) =>
            part.Elements(Flg + "Negated").Any(n => string.Equals((string?)n.Attribute("Name"), pinName, StringComparison.OrdinalIgnoreCase));

        private static bool IsOutputPin(string pin) =>
            pin == "out" || pin == "eno" || pin == "Q" || pin == "q" || pin == "QU" || pin == "QD" || pin == "ET" || pin == "CV" || pin.StartsWith("out", StringComparison.Ordinal);

        private static string NegateExpr(string expr)
        {
            if (expr.StartsWith("NOT ", StringComparison.Ordinal) && !expr.Substring(4).Contains(' ')) return expr.Substring(4);
            return expr.Contains(' ') ? "NOT (" + expr + ")" : "NOT " + expr;
        }

        private static string CombineAnd(string left, string right)
        {
            if (left == "TRUE") return right;
            if (right == "TRUE") return left;
            return left + " AND " + right;
        }
    }
}
