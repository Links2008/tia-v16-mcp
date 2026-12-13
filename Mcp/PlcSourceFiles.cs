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
            @"//[^\r\n]*|""[^""\r\n]*""|'(?:\$'|[^'\r\n])*'|[\p{L}\p{Nd}_]+|:=|<>|>=|<=|\S",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static string[] Tokens(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Length > 262144 || code.Contains("(*") || code.Contains("*)"))
                throw new ArgumentException("Managed generation needs a single source up to 256 KiB without block comments.");
            return Lex.Matches(code).Cast<Match>().Select(m=>m.Value).Where(t=>!t.StartsWith("//",StringComparison.Ordinal))
                .Select(t=> t[0]=='"' || t[0]=='\'' ? t : t.ToUpperInvariant()).ToArray();
        }
        public static SourcePlacement Create(string language,string code,bool replace,bool cleanup,string group)
        {
            if (replace && cleanup) throw new ArgumentException("Cleanup is only allowed for a newly created external source.");
            if (group == null || group.Length > 512 || group.Split('/').Length > 16 ||
                group.Length > 0 && group.Split('/').Any(p=>p.Length==0 || p.Length>128 || p.Trim()!=p || p=="." || p==".." ||
                    p.Any(c=>char.IsControl(c) || "\\:*?\"<>|".Contains(c))))
                throw new ArgumentException("Use slash-separated TIA user group names.");
            var parts = Tokens(code);
            string kind = (language,parts.FirstOrDefault()) switch {
                ("SCL","FUNCTION") => "FC", ("SCL","FUNCTION_BLOCK") => "FB",
                ("UDT","TYPE") => "PlcStruct", ("DB","DATA_BLOCK") => "GlobalDB",
                _ => throw new NotSupportedException("Expected an SCL function or FB, DB, or UDT.")
            };
            string[] markers = { "FUNCTION","FUNCTION_BLOCK","TYPE","DATA_BLOCK","ORGANIZATION_BLOCK",
                "END_FUNCTION","END_FUNCTION_BLOCK","END_TYPE","END_DATA_BLOCK","END_ORGANIZATION_BLOCK" };
            if (parts.Length<4 || parts.Last()!="END_"+parts[0] || parts.Count(p=>markers.Contains(p))!=2 ||
                !Regex.IsMatch(parts[1],@"\A""[\p{L}_][\p{L}\p{Nd}_]{0,63}""\z") ||
                parts.Any(p=>p=="\"" || p=="'") || (kind=="GlobalDB" && !parts.Contains("VAR")))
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
    }
}
