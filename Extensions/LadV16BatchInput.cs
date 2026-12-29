using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace SiemensMCPServer.Extensions
{
    // Native patch tools accept nested JSON strings. Validate the inner document before
    // using optional getters, whose defaults can otherwise silently replace user choices.
    internal static class LadV16BatchInput
    {
        private static void Check(JsonElement obj, string path, string fields,
            string flags = "", string arrays = "", string numbers = "")
        {
            if (obj.ValueKind != JsonValueKind.Object) throw new ArgumentException(path + " 必须为 JSON 对象。");
            var booleanFields = flags.Split(' ');
            var arrayFields = arrays.Split(' ');
            var numberFields = numbers.Split(' ');
            var allowed = fields.Split(' ').Concat(booleanFields).Concat(arrayFields).Concat(numberFields)
                .Where(name => name.Length > 0).ToArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in obj.EnumerateObject())
            {
                string name = property.Name;
                string key = path + "." + name;
                if (!seen.Add(name)) throw new ArgumentException("重复字段 " + key);
                if (!allowed.Contains(name, StringComparer.Ordinal))
                    throw new ArgumentException("不支持字段 " + key + "。" + ExtensionArguments.Suggest(name, allowed));
                var value = property.Value;
                if (booleanFields.Contains(name))
                {
                    if (value.ValueKind != JsonValueKind.True && value.ValueKind != JsonValueKind.False)
                        throw new ArgumentException(key + " 必须为布尔值 true 或 false，请去掉引号。");
                }
                else if (arrayFields.Contains(name))
                {
                    if (value.ValueKind != JsonValueKind.Array) throw new ArgumentException(key + " 必须为数组。");
                }
                else if (numberFields.Contains(name))
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out _))
                        throw new ArgumentException(key + " 必须为整数。");
                }
                else if (value.ValueKind != JsonValueKind.String)
                    throw new ArgumentException(key + " 必须为字符串。");
            }
        }

        internal static void Source(JsonElement source, int index) => Check(source, $"sourcesJson[{index}]",
            "name language code targetGroup unitName", "cleanupSourceAfterGenerate replaceExistingSource");

        internal static void Instance(JsonElement item, int index) =>
            Check(item, $"instanceDbsJson[{index}]", "name instanceOfName unitName targetGroup", "autoNumber", numbers: "number");

        internal static void Validate(string action, JsonElement input)
        {
            switch (action)
            {
                case "patch_source":
                    Check(input, action, "blockName unitName expectedSha256", "compileAfter", "edits");
                    if (input.TryGetProperty("edits", out var edits))
                    {
                        int i = 0;
                        foreach (var edit in edits.EnumerateArray())
                            Check(edit, $"edits[{i++}]", "target replacement", "replaceAll");
                    }
                    break;
                case "create_instance_dbs":
                    Check(input, action, "", arrays: "items");
                    break;
                case "batch_tags":
                    Check(input, action, "tableName unitName targetGroup culture", "overwrite", "tags constants");
                    if (input.TryGetProperty("tags", out var tags))
                    {
                        if (tags.GetArrayLength() > 2000) throw new ArgumentException("At most 2000 tags per batch_tags call.");
                        int i = 0;
                        foreach (var tag in tags.EnumerateArray())
                            Check(tag, $"tags[{i++}]", "name address dataType comment", "externalAccessible externalWritable externalVisible");
                    }
                    if (input.TryGetProperty("constants", out var constants))
                    {
                        if (constants.GetArrayLength() > 1000) throw new ArgumentException("At most 1000 user constants per batch_tags call.");
                        int i = 0;
                        foreach (var constant in constants.EnumerateArray())
                            Check(constant, $"constants[{i++}]", "name dataType value comment");
                    }
                    break;
            }
        }

        internal static string Address(string name, string type, string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (!LadV16ProductionAudit.TryParseMemoryBitRange(raw, out _, out long start, out long end))
                throw new ArgumentException("Unsupported physical address: " + name + " " + raw);
            LadV16Io.RequireWidth(name, type, raw, end - start + 1);
            return LadV16Io.NormalizeAddress(raw);
        }

        internal static CultureInfo CommentCulture(string requested, IEnumerable<string> activeLanguages)
        {
            var languages = activeLanguages.ToArray();
            if (requested.Length == 0 || !languages.Contains(requested, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException($"变量注释语言 {requested} 未启用。请设置 culture 为工程已启用的语言 " +
                    string.Join("、", languages) + "。不会改写其他语言的注释。");
            return CultureInfo.GetCultureInfo(requested);
        }
    }
}
