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
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ComfortGenerationResource
    {
        [JsonRequired] public string TemplatePath { get; set; } = "";
        [JsonRequired] public string Name { get; set; } = "";
        [JsonRequired] public bool KeepTemplateMembers { get; set; }
        public ComfortMemberSpec[] Members { get; set; } = Array.Empty<ComfortMemberSpec>();
        public ClassicXmlEdit[] Edits { get; set; } = Array.Empty<ClassicXmlEdit>();
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ClassicNamedGrid[]? Grids { get; set; }

        public ComfortResourceSpec WithTemplate(string kind, string xml) => new ComfortResourceSpec
        {
            Kind = kind, TemplateXml = xml, Name = Name, KeepTemplateMembers = KeepTemplateMembers,
            Members = Members, Edits = Edits, Grids = Grids
        };
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ComfortV16Target
    {
        [JsonRequired] public string DeviceType { get; set; } = "";
        [JsonRequired] public int Width { get; set; }
        [JsonRequired] public int Height { get; set; }
        [JsonRequired] public ComfortV16ExistingScreen[] ExistingScreens { get; set; } = Array.Empty<ComfortV16ExistingScreen>();
        [JsonRequired] public string[] ExistingTagTables { get; set; } = Array.Empty<string>();
        [JsonRequired] public string[] ExistingTagNames { get; set; } = Array.Empty<string>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ComfortV16ExistingScreen
    {
        [JsonRequired] public string Name { get; set; } = "";
        [JsonRequired] public uint Number { get; set; }
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ComfortV16BuildInput
    {
        [JsonRequired] public string TemplateDeviceType { get; set; } = "";
        [JsonRequired] public ComfortV16Target Target { get; set; } = null!;
        [JsonRequired] public ComfortPackageSpec Package { get; set; } = null!;
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class ComfortV16InspectInput
    {
        [JsonRequired] public string Xml { get; set; } = "";
        [JsonRequired] public string DeclaredDeviceType { get; set; } = "";
    }

    internal static class ComfortV16Package
    {
        private const int MaxBytes = 4 * 1024 * 1024;
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        public static object Schema(string operation)
        {
            if (operation == "inspect_template_v16") return new { type = "object", additionalProperties = false,
                required = new[] { "xml", "declaredDeviceType" }, properties = new {
                    xml = new { type = "string", description = "完整的 V16 原生画面或标签表导出 XML；不改写 Engineering 版本。" },
                    declaredDeviceType = new { type = "string", maxLength = 256, description = "调用者声明的源设备确切型号；该字段不是原生设备核验结果。" } } };
            if (operation != "build_screen_package_v16") throw new ArgumentException("未知的 V16 HMI 操作。");
            var names = new { type = "array", maxItems = 10000, uniqueItems = true, items = new { type = "string", maxLength = 256 } };
            return new { type = "object", additionalProperties = false, required = new[] { "target", "templateDeviceType", "package" }, properties = new {
                templateDeviceType = new { type = "string", maxLength = 256, description = "全部模板来自同一设备型号的声明；必须与目标声明完全相同。" },
                target = new { type = "object", additionalProperties = false,
                    required = new[] { "deviceType", "width", "height", "existingScreens", "existingTagTables", "existingTagNames" }, properties = new {
                        deviceType = new { type = "string", maxLength = 256 }, width = new { type = "integer", minimum = 1, maximum = 16384 },
                        height = new { type = "integer", minimum = 1, maximum = 16384 },
                        existingScreens = new { type = "array", maxItems = 10000, description = "目标 HMI 全部现有画面的名称和编号；新建空工程才传空数组。",
                            items = new { type = "object", additionalProperties = false, required = new[] { "name", "number" }, properties = new {
                                name = new { type = "string", maxLength = 256 }, number = new { type = "integer", minimum = 0, maximum = 4294967295L } } } },
                        existingTagTables = names, existingTagNames = names } },
                package = ComfortPackage.Schema(true) } };
        }
        public static JsonElement Run(string operation, JsonElement input)
        {
            if (operation == "inspect_template_v16") return Inspect(ExtensionWire.Parse<ComfortV16InspectInput>(input));
            if (operation == "build_screen_package_v16") return Build(ExtensionWire.Parse<ComfortV16BuildInput>(input));
            throw new ArgumentException("未知的 V16 HMI 操作。");
        }
        private static void Name(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl))
                throw new ArgumentException("名称或型号声明不能为空、包含控制字符或超过 256 字符。");
        }
        private static XDocument Parse(string xml)
        {
            if (xml == null || Encoding.UTF8.GetByteCount(xml) > MaxBytes) throw new ArgumentException("模板 XML 不能超过 4 MiB。");
            var document = TransferFiles.Xml(xml);
            if (document.Root?.Name != "Document") throw new ArgumentException("需要完整、无命名空间的原生 Document。");
            var headers = document.Root.Elements("Engineering").ToArray();
            if (headers.Length != 1 || (string?)headers[0].Attribute("version") != "V16")
                throw new ArgumentException("只接受原生 Engineering version=V16 的模板，不转换其他版本。");
            var resources = document.Root.Elements().Where(e => e.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal)).ToArray();
            if (resources.Length != 1 || resources[0].Name != "Hmi.Screen.Screen" && resources[0].Name != "Hmi.Tag.TagTable")
                throw new ArgumentException("每个模板需要且只能包含一个经典 HMI 画面或标签表。");
            if (document.Root.Elements().Any(e => e != resources[0] && e.Name != "Engineering" && e.Name != "DocumentInfo"))
                throw new ArgumentException("模板含有未支持的根级数据；请单独导出目标资源。");
            int nodeCount = 0;
            var stack = new Stack<(XElement El, int Depth)>();
            stack.Push((document.Root, 0));
            while (stack.Count > 0)
            {
                var (el, depth) = stack.Pop();
                if (depth > 0)
                {
                    if (++nodeCount > 50000 || depth > 64) throw new ArgumentException("模板超过 50000 个元素或 64 层。");
                    if (el.Attributes().Any(a => a.Name.LocalName == "UId") || string.Equals((string?)el.Attribute("external"), "path", StringComparison.OrdinalIgnoreCase))
                        throw new NotSupportedException("该构建器不处理 UId 格式或外部附件；请使用原生资源传输流程。");
                }
                foreach (var child in el.Elements()) stack.Push((child, depth + 1));
            }
            NativeXmlIds.Normalize(new XDocument(document));
            NativeXmlIds.VerifyReferences(resources[0], document); Name(ObjectName(resources[0]));
            return document;
        }
        private static int Integer(XElement element, string field)
        {
            var values = element.Elements("AttributeList").Elements(field).ToArray();
            if (values.Length != 1 || values[0].HasAttributes || values[0].HasElements
                || !int.TryParse(values[0].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value))
                throw new ArgumentException("需要唯一的原生整数属性：" + field);
            return value;
        }
        private static void UniqueNames(string[] names)
        {
            if (names == null || names.Length > 10000) throw new ArgumentException("必须显式提供不超过 10000 项的目标清单。");
            foreach (string name in names) Name(name);
            if (names.Distinct(Names).Count() != names.Length) throw new ArgumentException("目标清单中的名称重复。");
        }
        private static void ValidateTarget(ComfortV16Target target)
        {
            if (target == null) throw new ArgumentException("必须提供目标 HMI 信息。");
            Name(target.DeviceType);
            if (target.Width < 1 || target.Width > 16384 || target.Height < 1 || target.Height > 16384)
                throw new ArgumentException("目标尺寸应为 1..16384 的正整数。");
            if (target.ExistingScreens == null || target.ExistingScreens.Length > 10000 || target.ExistingScreens.Any(s => s == null))
                throw new ArgumentException("必须显式提供完整的现有画面清单。");
            UniqueNames(target.ExistingScreens.Select(s => s.Name).ToArray());
            if (target.ExistingScreens.Select(s => s.Number).Distinct().Count() != target.ExistingScreens.Length)
                throw new ArgumentException("目标清单中的画面编号重复。");
            UniqueNames(target.ExistingTagTables); UniqueNames(target.ExistingTagNames);
        }
        private static uint ScreenNumber(XElement screen)
        {
            var fields = screen.Elements("AttributeList").Elements("Number").ToArray();
            if (fields.Length != 1 || fields[0].HasAttributes || fields[0].HasElements
                || !uint.TryParse(fields[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out uint number))
                throw new ArgumentException("画面需要唯一的非负整数 Number。");
            return number;
        }
        private static void ValidateScreen(XElement screen, ComfortV16Target target, bool geometry, bool simulateGroups = false)
        {
            if (screen.Name != "Hmi.Screen.Screen") return;
            if (Integer(screen, "Width") != target.Width || Integer(screen, "Height") != target.Height)
                throw new ArgumentException("画面尺寸与声明的目标设备不一致；不能自动拉伸原生模板。");
            ScreenNumber(screen);
            if (!geometry) return;
            if (screen.Descendants("Hmi.Screen.Line").Any())
                new ClassicXmlDocument(screen.Document!.ToString(SaveOptions.DisableFormatting)).ValidateNativeLineGeometry();
            var groupOffsets = new Dictionary<XElement, (long Left, long Top)>();
            foreach (var control in screen.Descendants().Where(Member))
            {
                var parent = control.Parent!.Parent;
                var enclosingControl = control.Ancestors().FirstOrDefault(Member);
                (long Left, long Top) offset = default;
                if (enclosingControl != null && (enclosingControl != parent || !groupOffsets.TryGetValue(enclosingControl, out offset)))
                    throw new NotSupportedException("嵌套控件必须直接位于经典 Group 的 ObjectList。");
                if (control.Name == "Hmi.Screen.Group")
                {
                    if (enclosingControl == null && parent != screen
                        && (parent?.Name != "Hmi.Screen.ScreenLayer" || parent.Parent?.Name != "ObjectList" || parent.Parent.Parent != screen))
                        throw new NotSupportedException("经典 Group 必须位于画面、直接图层或另一个 Group。");
                    if (!ClassicXmlDocument.TryDrawingGroupOffset(control, out int x, out int y))
                        throw new ArgumentException("Group 需要一对明确的 Left/Top，或同时省略两个坐标：" + ObjectName(control));
                    if (!simulateGroups && (x != 0 || y != 0))
                        throw new NotSupportedException("原生候选的非零组坐标需由博途确认。模拟工程可按组偏移校验。");
                    groupOffsets.Add(control, (offset.Left + x, offset.Top + y));
                    continue;
                }
                long left = offset.Left + Integer(control, "Left"), top = offset.Top + Integer(control, "Top");
                int width = Integer(control, "Width"), height = Integer(control, "Height");
                bool line = control.Name == "Hmi.Screen.Line";
                bool invalidSize = line ? width < 0 || height < 0 || width == 0 && height == 0 : width <= 0 || height <= 0;
                if (left < 0 || top < 0 || invalidSize || (long)left + width > target.Width || (long)top + height > target.Height)
                    throw new ArgumentException("控件静态矩形超出画面或尺寸无效：" + ObjectName(control));
            }
        }
        private static JsonElement Inspect(ComfortV16InspectInput input)
        {
            Name(input.DeclaredDeviceType);
            var document = Parse(input.Xml); var resource = Resource(document);
            var members = resource.Descendants().Where(Member).Take(501).ToArray();
            if (members.Length > 500) throw new ArgumentException("模板原型不得超过 500 项。");
            UniqueNames(members.Select(ObjectName).ToArray());
            bool screen = resource.Name == "Hmi.Screen.Screen";
            int? width = screen ? Integer(resource, "Width") : (int?)null, height = screen ? Integer(resource, "Height") : (int?)null;
            if (screen && (width <= 0 || height <= 0 || width > 16384 || height > 16384)) throw new ArgumentException("原生画面尺寸无效。");
            return ExtensionWire.Json(new { engineeringVersion = "V16", kind = screen ? "screen" : "tagTable", name = ObjectName(resource),
                input.DeclaredDeviceType, sourceSha256 = TextListDocument.Hash(input.Xml), width, height,
                number = screen ? ScreenNumber(resource) : (uint?)null,
                prototypes = members.Select(e => new { name = ObjectName(e), nativeType = e.Name.LocalName, sha256 = TextListDocument.Hash(e.ToString(SaveOptions.DisableFormatting)) }).ToArray(),
                scalarCatalog = new ClassicXmlDocument(input.Xml).Catalog(true), nativeDeviceVerified = false, nativeAcceptance = "not-run",
                scope = "只检查调用者提供的 XML。设备型号来自声明；原生导出来源、实际设备、导入、编译和运行效果均未核验。" });
        }
        private static void CheckCollision(XElement resource, ComfortV16Target target)
        {
            string name = ObjectName(resource);
            if (resource.Name == "Hmi.Screen.Screen")
            {
                uint number = ScreenNumber(resource);
                if (target.ExistingScreens.Any(s => Names.Equals(s.Name, name) || s.Number == number))
                    throw new InvalidOperationException("新画面名称或编号已存在；修改已有画面请走带指纹的预览/应用流程。");
            }
            else
            {
                if (target.ExistingTagTables.Contains(name, Names)) throw new InvalidOperationException("目标标签表已存在，不能覆盖。");
                var existing = new HashSet<string>(target.ExistingTagNames, Names);
                if (resource.Descendants().Where(Member).Any(tag => existing.Contains(ObjectName(tag))))
                    throw new InvalidOperationException("新标签与目标 HMI 全局标签重名，不能覆盖或隐式重绑。");
            }
        }
        internal static void ValidateProjectResource(string xml, int width, int height, bool simulateGroups = false)
        {
            var resource = Resource(Parse(xml));
            UniqueNames(resource.Descendants().Where(Member).Select(ObjectName).ToArray());
            ValidateScreen(resource, new ComfortV16Target { Width = width, Height = height }, true, simulateGroups);
        }
        internal static JsonElement Build(ComfortV16BuildInput input, string[]? existingResourceXml = null, bool simulateGroups = false)
        {
            ValidateTarget(input.Target); Name(input.TemplateDeviceType);
            if (input.TemplateDeviceType != input.Target.DeviceType) throw new ArgumentException("源模板与目标设备型号声明必须完全一致。");
            if (input.Package?.Resources == null || input.Package.Resources.Length == 0 || input.Package.Resources.Length > 50)
                throw new ArgumentException("需要 1..50 个原生模板资源。");
            var templates = new List<object>(); long sourceBytes = 0;
            foreach (var requested in input.Package.Resources)
            {
                if (requested?.TemplateXml == null || (sourceBytes += Encoding.UTF8.GetByteCount(requested.TemplateXml)) > MaxBytes)
                    throw new ArgumentException("全部模板输入不得超过 4 MiB。");
                var resource = Resource(Parse(requested.TemplateXml)); ValidateScreen(resource, input.Target, false);
                templates.Add(new { kind = requested.Kind, sourceName = ObjectName(resource), outputName = requested.Name,
                    sourceSha256 = TextListDocument.Hash(requested.TemplateXml), declaredDeviceType = input.TemplateDeviceType });
            }
            // 复用上游的原型克隆、ID 重映射、旧值检查和 PLC/HMI 符号校验。
            var result = ComfortPackage.Build(input.Package, existingResourceXml);
            foreach (var file in result.Files.Where(f => f.Path.EndsWith("/payload.xml", StringComparison.Ordinal)))
            {
                var resource = Resource(Parse(file.Content));
                ValidateScreen(resource, input.Target, true, simulateGroups); CheckCollision(resource, input.Target);
            }
            var evidence = new { version = "V16", profile = "tia-v16-comfort", result.Validation, target = input.Target, templates,
                deviceDeclarationMatches = true, targetInventoryVerified = false, nativeDeviceVerified = false,
                nativeImportAccepted = false, nativeCompileVerified = false, nativeAcceptance = "not-run",
                scope = "仅根据输入模板与目标清单执行静态校验；设备型号和清单来自调用者声明。旋转、动态布局、脚本、目标实时状态及原生导入编译仍须验证。" };
            // 保留现有写包脚本要求的文件数量，把 V16 证据并入原报告。
            var report = result.Files.Single(f => f.Path == "package-report.json");
            report.Content = JsonSerializer.Serialize(evidence, ExtensionWire.Options); report.Sha256 = TextListDocument.Hash(report.Content);
            if (result.Files.Sum(f => (long)Encoding.UTF8.GetByteCount(f.Content)) > MaxBytes) throw new ArgumentException("生成包超过 4 MiB。");
            return ExtensionWire.Json(new { result.Format, profile = "tia-v16-comfort", result.Files, result.Validation, result.Sha256, templates,
                deviceDeclarationMatches = true, targetInventoryVerified = false, nativeDeviceVerified = false,
                nativeImportAccepted = false, nativeCompileVerified = false, nativeAcceptance = "not-run", result.NextStep });
        }
        private static string ObjectName(XElement element) => ClassicXmlDocument.ObjectNameField(element)?.Value ?? "";
        private static XElement Resource(XDocument document) => document.Root!.Elements().Single(e => e.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal));
        private static bool Member(XElement element) => element.Parent?.Name == "ObjectList"
            && (element.Name == "Hmi.Tag.Tag" && (string?)element.Attribute("CompositionName") == "Tags"
                || element.Name.NamespaceName.Length == 0 && element.Name.LocalName.StartsWith("Hmi.Screen.", StringComparison.Ordinal)
                && (string?)element.Attribute("CompositionName") == "ScreenItems");
    }
}
