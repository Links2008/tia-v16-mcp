using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SiemensMCPServer.Extensions
{
    // Used only after a request fails. Deserialization remains the authority, including legacy inputs.
    internal static class ExtensionArguments
    {
        internal static string Suggest(string value, IEnumerable<string> names)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return "";
            value = value.Trim().ToLowerInvariant();
            int best = value.Length < 5 ? 2 : 3;
            string match = "";
            foreach (string name in names)
            {
                if (name.Length > 128 || Math.Abs(name.Length - value.Length) > best) continue;
                string candidate = name.ToLowerInvariant();
                int[] row = Enumerable.Range(0, value.Length + 1).ToArray();
                for (int i = 1; i <= candidate.Length; i++)
                {
                    int previous = row[0];
                    row[0] = i;
                    for (int j = 1; j <= value.Length; j++)
                    {
                        int diagonal = previous;
                        previous = row[j];
                        row[j] = Math.Min(Math.Min(row[j - 1], row[j]) + 1, diagonal + (candidate[i - 1] == value[j - 1] ? 0 : 1));
                    }
                }
                int distance = row[value.Length];
                if (distance < best) { match = name; best = distance; }
                else if (distance == best) match = ""; // Don't guess between equally likely operations.
            }
            return match.Length == 0 ? "" : " 你可能想用 " + match + "。";
        }

        private static string Label(string name) =>
            new string(name.Take(96).Select(c => char.IsControl(c) || char.IsSurrogate(c) ? '?' : c).ToArray());

        internal static string Explain(string operation, JsonElement input, JsonElement schema, JsonException error)
        {
            string message = Problem(input, schema, "$") ??
                "请检查 " + Label(error.Path ?? "$") + " 的字段名、类型和取值范围。";
            return operation + " 参数无效。" + message;
        }

        private static string? Problem(JsonElement value, JsonElement schema, string path)
        {
            if (schema.ValueKind != JsonValueKind.Object) return null;
            if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
            {
                bool valid = type.GetString() switch {
                    "string" => value.ValueKind == JsonValueKind.String,
                    "object" => value.ValueKind == JsonValueKind.Object,
                    "array" => value.ValueKind == JsonValueKind.Array,
                    "boolean" => value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False,
                    "number" => value.ValueKind == JsonValueKind.Number,
                    "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                    _ => true
                };
                if (!valid) return path + " 应为 " + type.GetString() + "。";
            }
            if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var itemSchema))
            {
                int i = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var issue = Problem(item, itemSchema, path + "[" + i++ + "]");
                    if (issue != null) return issue;
                }
            }
            if (value.ValueKind != JsonValueKind.Object) return null;
            if (schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object)
            {
                bool strict = schema.TryGetProperty("additionalProperties", out var rule) && rule.ValueKind == JsonValueKind.False;
                foreach (var property in value.EnumerateObject())
                {
                    string name = property.Name;
                    if (properties.TryGetProperty(name, out var child))
                    {
                        var issue = Problem(property.Value, child, path + "." + name);
                        if (issue != null) return issue;
                    }
                    else if (strict)
                        return "不支持字段 " + path + "." + Label(name) + "。" + Suggest(name, properties.EnumerateObject().Select(p => p.Name));
                }
            }
            if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
            {
                var missing = required.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.String && !value.TryGetProperty(k.GetString()!, out _))
                    .Select(k => path + "." + k.GetString()).Take(12).ToArray();
                if (missing.Length > 0) return "缺少必填字段 " + string.Join("、", missing) + "。";
            }
            return null;
        }
    }
}
