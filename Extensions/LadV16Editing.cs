using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    internal sealed partial class LadV16Document
    {
        // 覆盖工业实测高频标准指令（含 FBD 逻辑门、边沿触发、模拟量缩放、块传送、移位/序列化、跳转、字符串/类型转换、数学及时间/系统诊断）；高级端口仍由 V16 编译核验。
        private static readonly string[] AdditionalParts = {
            "A", "X", "Not", "PContact", "NContact", "PBox", "NBox", "P_TRIG", "N_TRIG", "ReturnValue",
            "Eq", "Ne", "Gt", "Ge", "Lt", "Le",
            "Move", "S_Move", "MOVE_BLK", "FILL_BLK", "Serialize", "Deserialize", "SCATTER", "GATHER",
            "Convert", "Normalize", "NORM_X", "SCALE_X", "CALCULATE",
            "Add", "Sub", "Mul", "Div", "Mod", "Trunc", "Round", "Ceil", "Floor",
            "SHL", "SHR", "ROL", "ROR", "JMP", "LBL",
            "Sr", "Rs", "SR", "RS",
            "Min", "Max", "Limit", "Sel", "Mux",
            "Exp", "Sqr", "Sqrt", "SQR", "SQRT", "Sin", "Cos", "Tan", "Abs", "ABS", "Neg",
            "T_CONV", "T_DIFF", "T_ADD", "T_SUB", "RD_LOC_T", "RD_SINFO", "RT_INFO", "TIME_TCK"
        };
        private static readonly string[] ScalarDataTypes = {
            "Bool", "Byte", "Word", "DWord", "LWord",
            "SInt", "USInt", "Int", "UInt", "DInt", "UDInt", "LInt", "ULInt",
            "Real", "LReal", "Time", "LTime", "Date", "Time_Of_Day", "Date_And_Time", "DTL", "LDT",
            "Char", "WChar", "String", "WString", "Variant"
        };
        private static readonly Regex SizedStringType = new Regex(@"\A(W?String)\[([1-9][0-9]{0,4})\]\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex QuotedUdtType = new Regex(@"\A""[\p{L}\p{Nd}_][\p{L}\p{Nd}_\-. ]{0,127}""\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex OneDimArrayType = new Regex(@"\AArray\[(-?[0-9]{1,6})\.\.(-?[0-9]{1,6})\]\s+of\s+(.+)\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static readonly Regex ValidMemberName = new Regex(@"\A[\p{L}_][\p{L}\p{Nd}_]{0,127}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
        private static bool IsScalarOrStringOrUdt(string? dataType)
        {
            if (string.IsNullOrWhiteSpace(dataType) || dataType.Length > 256 || dataType.Any(char.IsControl)) return false;
            if (ScalarDataTypes.Contains(dataType, StringComparer.Ordinal)) return true;
            var str = SizedStringType.Match(dataType);
            if (str.Success)
            {
                int len = int.Parse(str.Groups[2].Value, CultureInfo.InvariantCulture);
                return str.Groups[1].Value == "String" ? len <= 254 : len <= 16382;
            }
            return QuotedUdtType.IsMatch(dataType);
        }
        private static bool IsSupportedDeclarationType(string? dataType)
        {
            if (IsScalarOrStringOrUdt(dataType)) return true;
            if (string.IsNullOrWhiteSpace(dataType) || dataType.Length > 256) return false;
            var arr = OneDimArrayType.Match(dataType);
            if (!arr.Success) return false;
            if (!int.TryParse(arr.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int lo) ||
                !int.TryParse(arr.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int hi) ||
                lo > hi || (long)hi - lo > 65535) return false;
            return IsScalarOrStringOrUdt(arr.Groups[3].Value.Trim());
        }
        private XNamespace ResolveInterfaceNs()
        {
            var sections = block.Elements("AttributeList").Elements("Interface").Elements().FirstOrDefault(e => e.Name.LocalName == "Sections");
            return sections != null ? sections.Name.Namespace : InterfaceNs;
        }
        private static readonly XNamespace InterfaceNs = "http://www.siemens.com/automation/Openness/SW/Interface/v4";
        private IEnumerable<XElement> Sections()
        {
            var ns = ResolveInterfaceNs();
            return block.Elements("AttributeList").Elements("Interface").Elements(ns + "Sections").Elements(ns + "Section");
        }
        private object[] InspectDeclarations()
        {
            var ns = ResolveInterfaceNs();
            return Sections().SelectMany(s => s.Elements(ns + "Member")
                .Select(m => (object)new { section = (string?)s.Attribute("Name"), name = (string?)m.Attribute("Name"),
                    dataType = (string?)m.Attribute("Datatype") })).ToArray();
        }

        private void EditDeclarations(LadDeclaration[] changes)
        {
            if (changes == null || changes.Length > 128) throw new ArgumentException("Invalid interface edit list.");
            var ns = ResolveInterfaceNs();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var edit in changes)
            {
                if (edit == null || edit.Name == null || !ValidMemberName.IsMatch(edit.Name) ||
                    !seen.Add(edit.Name) || !new[]{"Input","Output","InOut","Static","Temp"}.Contains(edit.Section) ||
                    edit.Section == "Static" && block.Name != "SW.Blocks.FB")
                    throw new ArgumentException("Invalid or duplicate interface selector.");
                var section = Sections().SingleOrDefault(s => (string?)s.Attribute("Name")==edit.Section)
                    ?? throw new ArgumentException("Select an existing V16 interface section.");
                var member = Sections().Elements(ns+"Member").SingleOrDefault(m =>
                    string.Equals((string?)m.Attribute("Name"),edit.Name,StringComparison.OrdinalIgnoreCase));
                if (edit.Action != "remove" && !IsSupportedDeclarationType(edit.DataType))
                    throw new NotSupportedException("Use a supported scalar, String[n], quoted UDT, or bounded 1D Array data type.");
                if (edit.Action=="add")
                {
                    if (member != null || edit.ExpectedDataType != "") throw new InvalidOperationException("New member already exists or has an old type.");
                    section.Add(new XElement(ns+"Member",new XAttribute("Name",edit.Name),new XAttribute("Datatype",edit.DataType)));
                    continue;
                }
                if (member == null || member.Parent!=section || (string?)member.Attribute("Name")!=edit.Name ||
                    (string?)member.Attribute("Datatype")!=edit.ExpectedDataType)
                    throw new InvalidOperationException("Member or old type changed.");
                if (member.Elements().Any(e=>e.Name!=ns+"AttributeList" && e.Name!=ns+"Comment") ||
                    member.Attribute("Version")!=null || member.Attribute("MultiInstance")!=null)
                    throw new NotSupportedException("Complex or initialized declarations must be preserved.");
                if (edit.Action=="setType") member.SetAttributeValue("Datatype",edit.DataType);
                else if (edit.Action=="remove")
                {
                    // 同时拦截 <Access Scope="LocalVariable"> 与 <Instance Scope="LocalVariable">（多重背景 TON/CTU/子 FB 实例）首段引用，
                    // 防止误删仍在使用的本地静态实例，且不因全局 DB/变量表同名字段误阻断删除。
                    bool referencedLocally = block.Descendants()
                        .Where(el => (el.Name == Flg + "Access" || el.Name == Flg + "Instance")
                            && string.Equals((string?)el.Attribute("Scope"), "LocalVariable", StringComparison.OrdinalIgnoreCase))
                        .Select(el => el.Element(Flg + "Symbol")?.Elements(Flg + "Component").FirstOrDefault()
                                   ?? el.Elements(Flg + "Component").FirstOrDefault())
                        .Any(c => c != null && string.Equals((string?)c.Attribute("Name"), edit.Name, StringComparison.OrdinalIgnoreCase));
                    if (referencedLocally)
                        throw new InvalidOperationException("A referenced member cannot be removed.");
                    member.Remove();
                }
                else throw new ArgumentException("Unknown declaration edit.");
            }
        }

        private static IEnumerable<XElement> TextNodes(XElement unit) => unit.Elements("ObjectList").Elements("MultilingualText")
            .Where(t=>new[]{"Title","Comment"}.Contains((string?)t.Attribute("CompositionName")))
            .Elements("ObjectList").Elements("MultilingualTextItem").Elements("AttributeList");
        private static object[] InspectTexts(XElement unit) => TextNodes(unit).Select(x=>(object)new {
            field=(string?)x.Ancestors("MultilingualText").First().Attribute("CompositionName"),
            culture=x.Element("Culture")?.Value,text=x.Element("Text")?.Value,editable=x.Element("Text")?.HasElements==false }).ToArray();

        private void EditTexts(XElement unit,LadText[] edits)
        {
            if (edits.Length==0) return;
            uint id=document.Descendants().Attributes("ID").Select(a=>ObjectId(a.Value)).DefaultIfEmpty().Max();
            string Next() => checked(++id).ToString("X",CultureInfo.InvariantCulture);
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var edit in edits)
            {
                if (edit==null || (edit.Field!="Title" && edit.Field!="Comment") || string.IsNullOrWhiteSpace(edit.Culture) ||
                    edit.Culture.Length>32 || edit.ExpectedText==null || edit.Text==null || edit.Text.Length>4096 ||
                    !seen.Add(edit.Field+":"+edit.Culture)) throw new ArgumentException("Invalid or duplicate network text selector.");
                CultureInfo.GetCultureInfo(edit.Culture);
                XElement List(XElement parent)
                {
                    var list=parent.Elements("ObjectList").SingleOrDefault();
                    if (list==null) parent.Add(list=new XElement("ObjectList"));
                    return list;
                }
                var group=List(unit).Elements("MultilingualText").SingleOrDefault(t=>(string?)t.Attribute("CompositionName")==edit.Field);
                if (group==null) List(unit).Add(group=new XElement("MultilingualText",new XAttribute("ID",Next()),new XAttribute("CompositionName",edit.Field)));
                var row=List(group).Elements("MultilingualTextItem").SingleOrDefault(t=>
                    string.Equals(t.Element("AttributeList")?.Element("Culture")?.Value,edit.Culture,StringComparison.OrdinalIgnoreCase));
                if (row==null) List(group).Add(row=new XElement("MultilingualTextItem",new XAttribute("ID",Next()),new XAttribute("CompositionName","Items"),
                    new XElement("AttributeList",new XElement("Culture",edit.Culture),new XElement("Text"))));
                var text=row.Elements("AttributeList").Elements("Text").Single();
                if (text.HasElements || text.HasAttributes || text.Value!=edit.ExpectedText) throw new InvalidOperationException("Network text changed or contains rich content.");
                text.Value=edit.Text;
            }
        }

        private static IEnumerable<(string uid,int component,int dimension,XElement value)> LiteralIndices(XElement parts)
        {
            foreach (var a in parts.Elements(Flg+"Access").Where(VariableScope))
            {
                int component=0;
                foreach (var c in a.Elements(Flg+"Symbol").Elements(Flg+"Component"))
                {
                    int dimension=0;
                    if ((string?)c.Attribute("AccessModifier")=="Array")
                    foreach (var index in c.Elements(Flg+"Access"))
                    {
                        var value=ConstantValue(index);
                        if (value!=null && index.Elements().Count()==1 && index.Element(Flg+"Constant")!.Elements(Flg+"ConstantValue").Count()==1 &&
                            int.TryParse(value.Value, NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out _))
                            yield return (a.Attribute("UId")!.Value,component,dimension,value);
                        dimension++;
                    }
                    component++;
                }
            }
        }
        private static object[] InspectIndices(XElement parts) => LiteralIndices(parts).Select(i=>(object)new {
            accessUid=i.uid, i.component, i.dimension,value=int.Parse(i.value.Value,CultureInfo.InvariantCulture) }).ToArray();
        private static void EditIndices(XElement parts,LadIndex[] edits)
        {
            if (edits.Length==0) return;
            var fields=LiteralIndices(parts).ToDictionary(i=>(i.uid,i.component,i.dimension),i=>i.value);
            foreach(var e in edits)
            {
                if(e==null || !fields.TryGetValue((e.AccessUid,e.Component,e.Dimension),out var value))
                    throw new ArgumentException("Expected one constant index selected by access UID, component and dimension.");
                if(int.Parse(value.Value,CultureInfo.InvariantCulture)!=e.ExpectedValue) throw new InvalidOperationException("Old array index changed.");
                fields.Remove((e.AccessUid,e.Component,e.Dimension));
                value.Value=e.Value.ToString(CultureInfo.InvariantCulture);
            }
        }
    }
}
