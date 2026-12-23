using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SiemensMCPServer.Mcp
{
    internal interface ISourcePlacementSession
    {
        object PreviewPlacedSource(string plcId, string fingerprint, string name, string language, string code,
            bool allowBlockReplacement, bool replaceExistingSource, bool cleanupSourceAfterGenerate, string targetGroup);
    }

    internal sealed class SourcePlacement
    {
        public string Name { get; private set; } = "";
        public string Kind { get; private set; } = "";
        public string TargetGroup { get; private set; } = "";
        public bool ReplaceExistingSource { get; private set; }
        public bool CleanupSourceAfterGenerate { get; private set; }
        private string[] tokens = Array.Empty<string>();
        private static readonly Regex Lex = new Regex(
            @"//[^\r\n]*|""[^""\r\n]*""|'(?:\$\$|\$'|[^'\r\n])*'|[\p{L}\p{Nd}_]+|:=|<>|>=|<=|\S",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        /// <summary>
        /// 在保留引号字面量与行注释的前提下安全剥离配对的 (* ... *) 与 /* ... */ 块注释；未闭合或孤立闭合符直接拒绝。
        /// </summary>
        private static string StripBlockComments(string code)
        {
            if (code.IndexOf("(*", StringComparison.Ordinal) < 0 && code.IndexOf("*)", StringComparison.Ordinal) < 0 &&
                code.IndexOf("/*", StringComparison.Ordinal) < 0 && code.IndexOf("*/", StringComparison.Ordinal) < 0)
                return code;
            var sb = new StringBuilder(code.Length);
            bool inLine = false, inParenBlock = false, inSlashBlock = false, inDouble = false, inSingle = false;
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                char next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (inLine)
                {
                    sb.Append(c);
                    if (c == '\r' || c == '\n') inLine = false;
                    continue;
                }
                if (inParenBlock)
                {
                    if (c == '*' && next == ')') { inParenBlock = false; sb.Append(' '); i++; }
                    else if (c == '\r' || c == '\n') sb.Append(c);
                    continue;
                }
                if (inSlashBlock)
                {
                    if (c == '*' && next == '/') { inSlashBlock = false; sb.Append(' '); i++; }
                    else if (c == '\r' || c == '\n') sb.Append(c);
                    continue;
                }
                if (inDouble)
                {
                    sb.Append(c);
                    if (c == '"' || c == '\r' || c == '\n') inDouble = false;
                    continue;
                }
                if (inSingle)
                {
                    sb.Append(c);
                    if (c == '$' && (next == '\'' || next == '$')) { sb.Append(next); i++; }
                    else if (c == '\'' || c == '\r' || c == '\n') inSingle = false;
                    continue;
                }
                if (c == '/' && next == '/') { inLine = true; sb.Append(c); continue; }
                if (c == '(' && next == '*') { inParenBlock = true; sb.Append(' '); i++; continue; }
                if (c == '/' && next == '*') { inSlashBlock = true; sb.Append(' '); i++; continue; }
                if (c == '*' && next == ')') throw new ArgumentException("Unmatched SCL block comment terminator '*)' .");
                if (c == '*' && next == '/') throw new ArgumentException("Unmatched SCL block comment terminator '*/' .");
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                sb.Append(c);
            }
            if (inParenBlock) throw new ArgumentException("Unterminated SCL block comment '(* ... *)'.");
            if (inSlashBlock) throw new ArgumentException("Unterminated SCL block comment '/* ... */'.");
            return sb.ToString();
        }
        private static bool IsValidQuotedName(string token)
        {
            if (token == null || token.Length < 3 || token[0] != '"' || token[token.Length - 1] != '"') return false;
            string inner = token.Substring(1, token.Length - 2);
            if (inner.Length == 0 || inner.Length > 128 || string.IsNullOrWhiteSpace(inner) || inner == "." || inner == "..") return false;
            return !inner.Any(c => char.IsControl(c) || "\\/:*?\"<>|".IndexOf(c) >= 0);
        }
        /// <summary>
        /// 仅在声明头部（首个 VAR*/STRUCT/BEGIN 之前）忽略博途回读时自动补写的等价头属性
        /// （{ S7_Optimized_Access := 'TRUE' } 与 VERSION : 0.1），其余位置严格逐词元比对。
        /// </summary>
        private static string[] NormalizeHeader(string[] raw)
        {
            var result = new System.Collections.Generic.List<string>(raw.Length);
            bool inHeader = true;
            for (int i = 0; i < raw.Length; i++)
            {
                string t = raw[i];
                if (inHeader && (t == "BEGIN" || t == "STRUCT" || t == "VAR" || t.StartsWith("VAR_", StringComparison.Ordinal)))
                    inHeader = false;
                if (inHeader)
                {
                    // 跳过 { S7_Optimized_Access := 'TRUE' }
                    if (t == "{" && i + 4 < raw.Length &&
                        raw[i + 1] == "S7_OPTIMIZED_ACCESS" && raw[i + 2] == ":=" &&
                        string.Equals(raw[i + 3], "'TRUE'", StringComparison.OrdinalIgnoreCase) &&
                        raw[i + 4] == "}")
                    {
                        i += 4;
                        continue;
                    }
                    // 跳过 VERSION : 0.1（词法器将 0.1 分为 0、.、1 三个 token）
                    if (t == "VERSION" && i + 4 < raw.Length &&
                        raw[i + 1] == ":" && raw[i + 2] == "0" && raw[i + 3] == "." && raw[i + 4] == "1")
                    {
                        i += 4;
                        continue;
                    }
                }
                result.Add(t);
            }
            return result.ToArray();
        }
        private static string[] Tokens(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Length > 262144)
                throw new ArgumentException("Managed generation needs a single source up to 256 KiB.");
            string stripped = StripBlockComments(code);
            var raw = Lex.Matches(stripped).Cast<Match>().Select(m => m.Value).Where(t => !t.StartsWith("//", StringComparison.Ordinal))
                .Select(t => t[0] == '"' || t[0] == '\'' ? t : t.ToUpperInvariant()).ToArray();
            return NormalizeHeader(raw);
        }
        public static SourcePlacement Create(string language,string code,bool replace,bool cleanup,string group)
        {
            if (replace && cleanup) throw new ArgumentException("Cleanup is only allowed for a newly created external source.");
            SafetyGuard.RequireNotSafetySource(code, "plc_preview_generate_source");
            if (group == null || group.Length > 512 || group.Split('/').Length > 16 ||
                group.Length > 0 && group.Split('/').Any(p=>p.Length==0 || p.Length>128 || p.Trim()!=p || p=="." || p==".." ||
                    p.Any(c=>char.IsControl(c) || "\\:*?\"<>|".IndexOf(c) >= 0)))
                throw new ArgumentException("Use slash-separated TIA user group names.");
            var parts = Tokens(code);
            string kind = (language,parts.FirstOrDefault()) switch {
                ("SCL","FUNCTION") => "FC", ("SCL","FUNCTION_BLOCK") => "FB",
                ("UDT","TYPE") => "PlcStruct", ("DB","DATA_BLOCK") => "GlobalDB",
                _ => throw new NotSupportedException("Expected an SCL function or FB, DB, or UDT.")
            };
            string[] startMarkers = { "FUNCTION", "FUNCTION_BLOCK", "TYPE", "DATA_BLOCK", "ORGANIZATION_BLOCK" };
            string[] endMarkers = { "END_FUNCTION", "END_FUNCTION_BLOCK", "END_TYPE", "END_DATA_BLOCK", "END_ORGANIZATION_BLOCK" };
            // 仅统计独立顶层声明起止，避免结构体/接口中合法的 "Type : Int;" 成员名误触发多声明拦截。
            int topStarts = 0, topEnds = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                if (endMarkers.Contains(parts[i])) { topEnds++; continue; }
                if (startMarkers.Contains(parts[i]))
                {
                    bool isMemberDecl = i + 1 < parts.Length && parts[i + 1] == ":";
                    bool isDotAccess = i > 0 && parts[i - 1] == ".";
                    if (!isMemberDecl && !isDotAccess) topStarts++;
                }
            }
            if (parts.Length < 4 || parts.Last() != "END_" + parts[0] || topStarts != 1 || topEnds != 1 ||
                !IsValidQuotedName(parts[1]) ||
                parts.Any(p => p == "\"" || p == "'") || (kind == "GlobalDB" && !parts.Contains("VAR") && !parts.Contains("STRUCT")))
                throw new ArgumentException("Select one quoted, named declaration. No multi-object or instance DB placement.");
            return new SourcePlacement { Name=parts[1].Trim('"'), Kind=kind, TargetGroup=group,
                ReplaceExistingSource=replace, CleanupSourceAfterGenerate=cleanup, tokens=parts };
        }
        public bool Matches(string readback) => tokens.SequenceEqual(Tokens(readback),StringComparer.Ordinal);
    }

    internal sealed class PlcSourceInput
    {
        public string Name { get; set; } = "";
        public string Language { get; set; } = "";
        public string Code { get; set; } = "";
        public bool AllowBlockReplacement { get; set; }
        public void Validate(bool requireBlockReplacement = true)
        {
            if (string.IsNullOrWhiteSpace(Name) || Name.Length > 128 || Name.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c))) throw new ArgumentException("Use a bounded native source name without path characters.");
            _ = FileName;
            if (string.IsNullOrWhiteSpace(Code) || Code.Length > 4 * 1024 * 1024 || Code.Contains('\0')) throw new ArgumentException("Supply bounded, nonempty PLC source code.");
            if (requireBlockReplacement && !AllowBlockReplacement) throw new ArgumentException("Native source generation may replace blocks declared in the source. Set allowBlockReplacement=true only for that reviewed scope.");
        }
        public string FileName => Language switch
        {
            "SCL" => "payload.scl", "STL" => "payload.awl",
            "DB" => "payload.db", "UDT" => "payload.udt",
            _ => throw new ArgumentException("Source language must be SCL, STL, DB or UDT.")
        };
        public void RequireExactCandidate(PlcSourceInput candidate)
        {
            Validate(); candidate.Validate();
            if (Name != candidate.Name || Language != candidate.Language || Code != candidate.Code || AllowBlockReplacement != candidate.AllowBlockReplacement)
                throw new InvalidOperationException("Extension cannot change the exact PLC source or replacement scope supplied to this tool.");
        }
    }
    internal static class PlcSourceFiles
    {
        internal static void Write(string directory, PlcSourceInput source)
        {
            source.Validate(); Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "source.json"), JsonSerializer.Serialize(new { source.Name, source.Language, source.AllowBlockReplacement }, JsonDefaults.Options), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(directory, source.FileName), source.Code, new UTF8Encoding(true));
        }
        internal static PlcSourceInput Read(string directory)
        {
            var source = JsonSerializer.Deserialize<PlcSourceInput>(File.ReadAllText(Path.Combine(directory, "source.json")), JsonDefaults.Options) ?? throw new ArgumentException("Missing source metadata.");
            source.Code = File.ReadAllText(Path.Combine(directory, source.FileName), new UTF8Encoding(false, true));
            source.Validate();
            var files = TransferFiles.Inventory(directory);
            if (files.Length != 2 || files.Any(f => f.Path != "source.json" && f.Path != source.FileName)) throw new ArgumentException("A source plan must contain only its metadata and native source file.");
            return source;
        }
        private static readonly Regex TopLevelDeclPattern = new Regex(
            @"(?:^|\r|\n)\s*(?:FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)\s+(?:""(?<q>[^""\r\n]+)""|(?<u>[\p{L}_][\p{L}\p{Nd}_]*))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(500));

        /// <summary>
        /// 剥离注释与字符串后提取 PLC 外部源码中声明的全部顶层对象名（支持多声明文件），用于安全护栏与 ProtectedObjectPatterns 前置核验。
        /// </summary>
        internal static string[] ExtractDeclaredNames(string? code)
        {
            if (string.IsNullOrWhiteSpace(code)) return Array.Empty<string>();
            string stripped = SafetyGuard.StripSourceCommentsAndStrings(code!);
            var names = new System.Collections.Generic.List<string>();
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in TopLevelDeclPattern.Matches(stripped))
            {
                string raw = m.Groups["q"].Success ? m.Groups["q"].Value.Trim() : m.Groups["u"].Value.Trim();
                if (raw.Length > 0 && seen.Add(raw)) names.Add(raw);
            }
            return names.ToArray();
        }
    }
}
