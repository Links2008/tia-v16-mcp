using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    // A deliberately closed subset. Unknown syntax always keeps the complete baseline.
    internal sealed class SourceScope
    {
        private const string Identifier = @"[A-Za-z_][A-Za-z_0-9]{0,63}";
        private const string Scalar = @"(?:Bool|Int|DInt|Real|Word|UInt|UDInt|Byte)";
        private static readonly Regex Header = Pattern(@"\A\s*FUNCTION\s+""(" + Identifier + @")""\s*:\s*(" + Scalar + @")\s*"
            + @"(?:\{\s*S7_Optimized_Access\s*:=\s*'TRUE'\s*\}\s*)?(?:VERSION\s*:\s*\d+\.\d+\s*)?"
            + @"(?:(VAR_INPUT)\s+((?:" + Identifier + @"\s*:\s*" + Scalar + @"\s*;\s*)+)END_VAR\s+)?BEGIN\b");
        private static readonly Regex Member = Pattern("(" + Identifier + @")\s*:\s*(" + Scalar + @")\s*;");
        private static readonly Regex Token = Pattern(@"\G\s*(?:(#" + Identifier + @")|\b(?:IF|THEN|ELSIF|ELSE|END_IF|TRUE|FALSE|AND|OR|XOR|NOT|MOD|RETURN)\b|[0-9]+(?:\.[0-9]+)?|:=|<>|<=|>=|[()=<>+*/;-])");
        private static Regex Pattern(string pattern) => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(300));
        internal string Name { get; }
        internal string Signature { get; }
        internal string Body { get; }
        private SourceScope(string name, string signature, string body) { Name = name; Signature = signature; Body = body; }

        internal static SourceScope? Parse(string language, string code)
        {
            if (language != "SCL" || code.Length > 65536 || code.Any(c => c > 127) ||
                code.Contains("//") || code.Contains("(*") || code.Contains("*)")) return null;
            try
            {
                var head = Header.Match(code);
                string all = code.TrimEnd();
                const string end = "END_FUNCTION";
                if (!head.Success || !all.EndsWith(end, StringComparison.OrdinalIgnoreCase) || all.Length <= head.Length + end.Length) return null;
                string name = head.Groups[1].Value;
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
                var signature = new List<string> { name, head.Groups[2].Value.ToUpperInvariant() };
                foreach (Match match in Member.Matches(head.Groups[4].Value))
                {
                    if (!names.Add(match.Groups[1].Value)) return null;
                    signature.Add(match.Groups[1].Value + ":" + match.Groups[2].Value.ToUpperInvariant());
                }
                var tokens = new List<string>();
                string body = all.Substring(head.Length, all.Length - head.Length - end.Length).TrimEnd();
                int offset = 0;
                while (offset < body.Length)
                {
                    var token = Token.Match(body, offset);
                    if (!token.Success || token.Index != offset || (token.Groups[1].Success && !names.Contains(token.Groups[1].Value.Substring(1)))) return null;
                    tokens.Add(token.Value.Trim().ToUpperInvariant());
                    offset += token.Length;
                }
                if (tokens.Count == 0 || tokens.Last() != ";") return null;
                return new SourceScope(name, string.Join("|",signature),string.Join(" ",tokens));
            }
            catch (RegexMatchTimeoutException) { return null; }
        }

        internal static string InventoryHash(IEnumerable<string> members, IEnumerable<string> sources) =>
            TextListDocument.Hash(System.Text.Json.JsonSerializer.Serialize(new {
                members = members.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
                sources = sources.OrderBy(x => x, StringComparer.Ordinal).ToArray()
            }, JsonDefaults.Options));

        internal bool MatchesInterface(XDocument xml)
        {
            var attrs = xml.Root?.Element("SW.Blocks.FC")?.Element("AttributeList");
            if (attrs?.Element("Name")?.Value != Name || attrs.Element("ProgrammingLanguage")?.Value != "SCL" ||
                attrs.Element("MemoryLayout")?.Value != "Optimized") return false;
            var sections = attrs.Element("Interface")?.Elements().SingleOrDefault();
            if (sections == null) return false;
            var inputs = new List<string>();
            string? result = null;
            foreach (var section in sections.Elements())
            {
                foreach (var member in section.Elements())
                {
                    if (member.Name.LocalName != "Member" || member.HasElements) return false;
                    string? type = member.Attribute("Datatype")?.Value.ToUpperInvariant();
                    if (section.Attribute("Name")?.Value == "Return" && result == null) result = type;
                    else if (section.Attribute("Name")?.Value == "Input") inputs.Add(member.Attribute("Name")?.Value + ":" + type);
                    else return false;
                }
            }
            return result != null && Signature == string.Join("|",new[]{Name,result}.Concat(inputs));
        }

        internal bool CheckBlock(string name, bool protectedBlock, bool nested)
        {
            if (!string.Equals(name, Name, StringComparison.OrdinalIgnoreCase)) return false;
            if (protectedBlock || nested || name != Name)
                throw new InvalidOperationException("Protected, ambiguous or non-root target. No generation attempted.");
            return true;
        }
    }
}
