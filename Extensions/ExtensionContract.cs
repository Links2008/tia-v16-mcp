using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    internal static class ExtensionWire
    {
        public const int Protocol = 1;
        public const int MaxFrame = 32 * 1024 * 1024;
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false };
        public static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, Options);
        public static T Parse<T>(JsonElement value) => JsonSerializer.Deserialize<T>(value.GetRawText(), Options) ?? throw new ArgumentException("Missing extension value.");
        public static string? ReadLine(TextReader reader)
        {
            var line = new StringBuilder();
            int c;
            while ((c = reader.Read()) != -1 && c != '\n')
            {
                if (line.Length >= MaxFrame) throw new InvalidDataException("Extension frame exceeds 32 MiB.");
                line.Append((char)c);
            }
            return c == -1 && line.Length == 0 ? null : line.ToString();
        }
        public static string Serialize(object value)
        {
            string json = JsonSerializer.Serialize(value, Options);
            if (json.Length > MaxFrame) throw new ArgumentException("Extension frame exceeds 32 MiB.");
            return json;
        }
    }

    /// <summary>
    /// 基于 64 KiB 分块读取的扩展帧行读取器：替代逐字符 reader.Read()，同时保留剩余字符供多请求连接复用并严格限制 32 MiB 帧上限。
    /// </summary>
    internal sealed class ExtensionLineReader
    {
        private readonly TextReader reader;
        private readonly char[] buffer = new char[65536];
        private int pos;
        private int len;

        public ExtensionLineReader(TextReader reader) { this.reader = reader; }

        public string? ReadLine()
        {
            var line = new StringBuilder();
            while (true)
            {
                if (pos >= len)
                {
                    len = reader.Read(buffer, 0, buffer.Length);
                    pos = 0;
                    if (len == 0) return line.Length == 0 ? null : line.ToString();
                }
                int nl = Array.IndexOf(buffer, '\n', pos, len - pos);
                int chunk = nl >= 0 ? nl - pos : len - pos;
                if (line.Length + chunk > ExtensionWire.MaxFrame)
                    throw new InvalidDataException("Extension frame exceeds 32 MiB.");
                if (chunk > 0) line.Append(buffer, pos, chunk);
                if (nl >= 0)
                {
                    pos = nl + 1;
                    return line.ToString();
                }
                pos = len;
            }
        }
    }
    internal sealed class ExtensionOperation
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Route { get; set; } = "local";
        public bool Preview { get; set; }
        public string SnapshotKind { get; set; } = "";
        public JsonElement InputSchema { get; set; }
        // Schema elements are immutable. The public properties themselves remain writable for deserialization.
        internal ExtensionOperation Copy() => (ExtensionOperation)MemberwiseClone();
        public bool IsCompatible(string module) => !string.IsNullOrEmpty(Name) && Name.Length <= 128 && InputSchema.ValueKind == JsonValueKind.Object
            && new[] { "local", "internal", "internalText", "classicXml", "unifiedObject", "plcSource", "plcRead", "projectRead", "projectTexts" }.Contains(Route)
            && (Route != "internalText" || module == "comfort" && Preview && SnapshotKind == "literalTextV1" && new[] { "edit_text_list", "change_text_list" }.Contains(Name))
            && (Route == "plcRead" ? module == "plc" && !Preview && new[] { "source", "crossReferences" }.Contains(SnapshotKind)
                : Route == "projectRead" ? module == "project" && !Preview && new[] { "libraryCatalog", "projectLanguages", "projectTexts" }.Contains(SnapshotKind)
                : Route == "projectTexts" ? module == "project" && Preview && string.IsNullOrEmpty(SnapshotKind)
                : Route == "internalText" ? SnapshotKind == "literalTextV1"
                : Route == "classicXml" && new[] { "screenText", "classicReferences" }.Contains(SnapshotKind) ? module == "comfort" && Preview : string.IsNullOrEmpty(SnapshotKind));
    }
    internal sealed class ExtensionHello
    {
        public int Protocol { get; set; }
        public string Module { get; set; } = "";
        public string Version { get; set; } = "";
        public ExtensionOperation[] Operations { get; set; } = Array.Empty<ExtensionOperation>();
    }
    internal sealed class ExtensionRequest
    {
        public long Id { get; set; }
        public string Operation { get; set; } = "";
        public JsonElement Input { get; set; }
    }
    internal sealed class ExtensionResponse
    {
        public long Id { get; set; }
        public JsonElement Result { get; set; } = ExtensionWire.Json(new { });
        public string? Error { get; set; }
    }
    internal interface IFeatureEngine
    {
        JsonElement Execute(string module, string operation, object input);
    }
    // Used by pure unit fixtures only. The production host always injects worker processes.
    internal sealed class LocalFeatureEngine : IFeatureEngine
    {
        public JsonElement Execute(string module, string operation, object input) => FeatureOperations.Execute(module, operation, ExtensionWire.Json(input));
    }
    internal sealed class ClassicInspection
    {
        public string Name { get; set; } = "";
        public string NativeType { get; set; } = "";
        public JsonElement ScalarCatalog { get; set; }
        public JsonElement BehaviorCatalog { get; set; }
    }
}
