using System;
using System.Collections.Generic;
using System.Text.Json;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16Operations
    {
        internal static object Schema(string operation)
        {
            var properties = new Dictionary<string, object> {
                ["xml"] = new { type = "string", minLength = 1, maxLength = 4 * 1024 * 1024, description = "完整 V16 原生导出的 LAD 或 FBD OB/FB/FC；本版支持已核对的 FlgNet/v4 模板，不更改命名空间，拒绝安全块。" }
            };
            if (operation == "inspect_lad_v16") return new { type = "object", additionalProperties = false, required = new[] { "xml" }, properties };
            if (operation != "build_lad_v16" && operation != "edit_lad_v16") throw new ArgumentException("未知 LAD V16 操作。");
            var uid = new { type = "string", pattern = "^[0-9]+$", description = "使用 inspect_lad_v16 返回的精确 UID。" };
            var components = new { type = "array", minItems = 1, maxItems = 32, items = new { type = "string", minLength = 1, maxLength = 128 }, description = "按原生 Symbol/Component 分段；不要自行添加引号、井号或拆分点号。" };
            var symbols = new { type = "array", maxItems = 512, items = new { type = "object", additionalProperties = false,
                required = new[] { "accessUid", "expectedComponents", "components" }, properties = new { accessUid = uid, expectedComponents = components, components } } };
            var instances = new { type = "array", maxItems = 512, items = new { type = "object", additionalProperties = false,
                required = new[] { "partUid", "expectedComponents", "components" }, properties = new { partUid = uid, expectedComponents = components, components } } };
            var constants = new { type = "array", maxItems = 512, items = new { type = "object", additionalProperties = false,
                required = new[] { "accessUid", "expectedValue", "value" }, properties = new {
                    accessUid = uid, expectedValue = new { type = "string", maxLength = 4096 }, value = new { type = "string", minLength = 1, maxLength = 4096, description = "保留原 ConstantType；数值/时间语法及范围仍需 V16 编译器验证。" }
                } } };
            properties["expectedSha256"] = new { type = "string", pattern = "^[0-9a-f]{64}$", description = "完整输入 XML 字符串的 UTF-8 SHA-256。" };
            var text = new { type = "string" };
            var index = new { type = "integer", minimum = 0 };
            var integer = new { type = "integer" };
            var indices = new { type = "array", maxItems = 512, items = new { type = "object", additionalProperties = false,
                required = new[] { "accessUid", "component", "dimension", "expectedValue", "value" },
                properties = new { accessUid = uid, component = index, dimension = index, expectedValue = integer, value = integer } } };
            var texts = new { type = "array", maxItems = 512, items = new { type = "object", additionalProperties = false,
                required = new[] { "field", "culture", "expectedText", "text" },
                properties = new { field = new { type = "string", @enum = new[]{"Title","Comment"} }, culture = text, expectedText = text, text } } };
            properties["declarations"] = new { type = "array", maxItems = 128, items = new { type = "object", additionalProperties = false,
                required = new[] { "action", "section", "name" },
                properties = new { action = new { type = "string", @enum = new[]{"add","setType","remove"} },
                    section = new { type = "string", @enum = new[]{"Input","Output","InOut","Static","Temp"} }, name = text, expectedDataType = text, dataType = text } } };
            properties["networks"] = new { type = "array", minItems = operation == "edit_lad_v16" ? 0 : 1, maxItems = 128, items = new { type = "object", additionalProperties = false,
                required = new[] { "networkId" }, properties = new {
                    networkId = new { type = "string", minLength = 1, maxLength = 8, description = "原生网络 ID。build 可重复选择同一模板；edit 不可重复。" }, symbols, constants, instances, indices, texts
                } } };
            properties["includeInspection"] = new { type = "boolean", description = "默认为 true 返回完整结构检查；大型块可传 false 省略 inspection 以避免超出离线 1 MiB 输出限制。" };
            if (operation == "edit_lad_v16") return new { type = "object", additionalProperties = false, required = new[] { "xml", "expectedSha256", "networks" }, properties };
            properties["name"] = new { type = "string", minLength = 1, maxLength = 128, description = "生成块的名称，接口变更必须显式声明。" };
            properties["number"] = new { type = "integer", minimum = 1, maximum = 65535, description = "生成块的块号，仍须检查工程内冲突与 CPU 限制。" };
            return new { type = "object", additionalProperties = false, required = new[] { "xml", "expectedSha256", "name", "number", "networks" }, properties };
        }
        internal static JsonElement Run(string operation, JsonElement input)
        {
            switch (operation)
            {
                case "inspect_lad_v16":
                    return ExtensionWire.Json(new LadV16Document(ExtensionWire.Parse<LadV16InspectInput>(input).Xml).Inspect());
                case "build_lad_v16":
                    var build = ExtensionWire.Parse<LadV16BuildInput>(input);
                    var template = new LadV16Document(build.Xml); template.RequireHash(build.ExpectedSha256);
                    return ExtensionWire.Json(template.Build(build.Name, build.Number, build.Networks, build.Declarations, build.IncludeInspection));
                case "edit_lad_v16":
                    var edit = ExtensionWire.Parse<LadV16EditInput>(input);
                    var document = new LadV16Document(edit.Xml); document.RequireHash(edit.ExpectedSha256);
                    return ExtensionWire.Json(document.Edit(edit.Networks, edit.Declarations, edit.IncludeInspection));
                default: throw new ArgumentException("未知 LAD V16 操作。");
            }
        }
    }
}
