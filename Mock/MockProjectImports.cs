using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal static class MockProjectImports
    {
        private static readonly Regex Header = new Regex(@"\A\s*(?:(?://[^\r\n]*)(?:\r?\n|\r)\s*)*(FUNCTION_BLOCK|ORGANIZATION_BLOCK|FUNCTION)\s+(?:""([^""\r\n]+)""|([A-Za-z_][A-Za-z0-9_]*))(?=\s|:|$)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        internal static MockProjectResource Source(string code)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Length > 4 * 1024 * 1024 || code.Contains('\0')) throw new ArgumentException("需要有界、完整的 SCL 源代码。");
            var match = Header.Match(code);
            if (!match.Success) throw new NotSupportedException("模拟源生成只支持一个明确的 FUNCTION、FUNCTION_BLOCK 或 ORGANIZATION_BLOCK。");
            string kind = match.Groups[1].Value.ToUpperInvariant();
            string name = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
            Name(name);
            string body = Regex.Replace(code, @"//[^\r\n]*", "", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            string ending = "END_" + kind;
            if (!Regex.IsMatch(body, @"\bBEGIN\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
                || !Regex.IsMatch(body, @"\b" + ending + @"\s*;?\s*\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
                || Regex.Matches(body, @"(?m)^\s*(FUNCTION_BLOCK|ORGANIZATION_BLOCK|FUNCTION)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Count != 1)
                throw new ArgumentException("SCL 声明、BEGIN 或对应 END 边界不完整；不接受多块源文件。");
            string native = kind == "FUNCTION" ? "FC" : kind == "FUNCTION_BLOCK" ? "FB" : "OB";
            return MockSamples.Resource("PLC_1", MockSamples.PlcBlocks, name, "Siemens.Engineering.SW.Blocks." + native, "scl", code);
        }
        internal static void Name(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl) || name != name.Trim()) throw new ArgumentException("资源名称为空、过长或含控制字符/首尾空格。");
        }
        internal static MockProjectResource SourceResource(string target, string collection, string code, string sourceName)
        {
            if (target != "PLC_1") throw new NotSupportedException("SCL 资源必须属于模拟 PLC。");
            var block = Source(code);
            if (collection == MockSamples.PlcBlocks) return block;
            if (collection != MockSamples.PlcSources) throw new NotSupportedException("SCL 资源组合不受支持。");
            Name(sourceName);
            return MockSamples.Resource(target, collection, sourceName, "Siemens.Engineering.SW.ExternalSources.ExternalSource", "scl", code);
        }
        internal static void ValidateStoredResource(MockProjectResource resource, MockPanel panel)
        {
            int separator = resource.Path.LastIndexOf('/');
            if (separator < 1) throw new InvalidDataException("保存的资源缺少明确组合路径。");
            string collection = resource.Path.Substring(0, separator);
            var parsed = resource.Format == "xml" ? Xml(resource.TargetId, collection, resource.Content, panel)
                : SourceResource(resource.TargetId, collection, resource.Content, resource.Name);
            if (parsed.Path != resource.Path || parsed.Name != resource.Name || parsed.NativeType != resource.NativeType)
                throw new InvalidDataException("保存的资源路径、名称、类型与内容身份不一致。");
        }
        private static uint ScreenNumber(XElement screen)
        {
            var fields = screen.Elements("AttributeList").Elements("Number").ToArray();
            if (fields.Length != 1 || fields[0].HasElements || !uint.TryParse(fields[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint number))
                throw new ArgumentException("模拟画面必须有一个明确的非负整数 Number。");
            return number;
        }
        internal static void ValidateScreenNumbers(IEnumerable<MockProjectResource> resources)
        {
            var numbers = new HashSet<uint>();
            foreach (var resource in resources.Where(r => r.TargetId == "HMI_1" && r.NativeType == "Siemens.Engineering.Hmi.Screen.Screen"))
            {
                var screen = TransferFiles.Xml(resource.Content).Root?.Element("Hmi.Screen.Screen") ?? throw new ArgumentException("画面资源结构无效。");
                if (!numbers.Add(ScreenNumber(screen))) throw new ArgumentException("模拟 HMI 画面编号重复；V16 导入要求编号唯一。");
            }
        }
        private static void ValidateScreenSize(XElement screen, MockPanel panel)
        {
            foreach (var item in new[] { new { Field = "Width", Value = panel.Width }, new { Field = "Height", Value = panel.Height } })
            {
                var fields = screen.Elements("AttributeList").Elements(item.Field).ToArray();
                if (fields.Length != 1 || fields[0].HasElements || !int.TryParse(fields[0].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int size) || size != item.Value)
                    throw new ArgumentException("画面尺寸与模拟面板 " + panel.Model + " 的 " + panel.Width + "×" + panel.Height + " 不一致。");
            }
            ScreenNumber(screen);
        }
        internal static MockProjectResource Xml(string target, string collection, string xml, MockPanel panel)
        {
            if (xml == null || xml.Length == 0 || xml.Length > 4 * 1024 * 1024) throw new ArgumentException("资源 XML 超过限制。");
            var document = TransferFiles.Xml(xml);
            if (document.Root?.Name != "Document" || document.Root.Elements("Engineering").Count() != 1 || (string?)document.Root.Element("Engineering")?.Attribute("version") != "V16") throw new ArgumentException("模拟导入要求完整 V16 原生形状 Document；不改写版本。");
            var nodes = document.Descendants().Take(50001).ToArray();
            if (nodes.Length > 50000 || nodes.Any(n => n.Ancestors().Take(65).Count() > 64)) throw new ArgumentException("XML 超过结构预算。");
            var roots = document.Root.Elements().Where(n => n.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal) || n.Name.LocalName.StartsWith("Hmi.", StringComparison.Ordinal)).ToArray();
            if (roots.Length != 1) throw new ArgumentException("每个导入文件必须恰有一个工程资源。");
            var root = roots[0]; string type = root.Name.ToString();
            string[] allowed = target == "PLC_1" && collection == MockSamples.PlcBlocks ? new[] { "SW.Blocks.FC", "SW.Blocks.FB", "SW.Blocks.OB" }
                : target == "PLC_1" && collection == MockSamples.PlcTags ? new[] { "SW.Tags.PlcTagTable" }
                : target == "HMI_1" && collection == MockSamples.Screens ? new[] { "Hmi.Screen.Screen" }
                : target == "HMI_1" && collection == MockSamples.HmiTags ? new[] { "Hmi.Tag.TagTable" } : Array.Empty<string>();
            if (!allowed.Contains(type, StringComparer.Ordinal)) throw new NotSupportedException("资源类型与所选模拟组合不一致。");
            var names = root.Elements("AttributeList").Elements("Name").ToArray();
            if (names.Length != 1 || names[0].HasElements) throw new ArgumentException("资源必须有唯一标量 Name。");
            Name(names[0].Value);
            if (collection == MockSamples.PlcBlocks) new LadV16Document(xml).Inspect();
            if (target == "HMI_1" && collection == MockSamples.Screens) ValidateScreenSize(root, panel);
            if (target == "HMI_1") new ClassicXmlDocument(xml).ValidateNativeLineGeometry();
            return MockSamples.Resource(target, collection, names[0].Value, "Siemens.Engineering." + type, "xml", xml);
        }
    }
}
