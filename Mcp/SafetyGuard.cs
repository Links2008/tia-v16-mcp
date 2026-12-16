using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    /// <summary>
    /// 西门子 F-CPU / STEP 7 Safety 安全程序代码级硬护栏。
    /// 只读查询允许列出并标注 safetyProtected，但任何写、改、删、覆盖、导入与源生成均前置强制拦截。
    /// </summary>
    internal static class SafetyGuard
    {
        private static readonly Regex SafetySourceHeader = new Regex(
            @"(?:\bF_(?:LAD|FBD|DB|STL|CALL|PROG)\b|S7_Failsafe\s*:=\s*'TRUE')",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

        /// <summary>
        /// 判断编程语言是否为 F-CPU 安全块语言（如 F_LAD、F_FBD、F_DB、F_STL、F_CALL、F_PROG 等）。
        /// </summary>
        internal static bool IsSafetyLanguage(string? language)
        {
            if (string.IsNullOrWhiteSpace(language)) return false;
            string trimmed = language!.Trim();
            return trimmed.StartsWith("F_", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 判断 Openness 原生对象或其父链是否为 F-CPU 安全对象（纯反射实现，不强绑定具体版本 DLL）。
        /// </summary>
        internal static bool IsSafetyObject(object? node, out string reason)
        {
            reason = "";
            object? current = node;
            for (int depth = 0; current != null && depth < 16; depth++)
            {
                if (IsSingleSafetyObject(current, out reason)) return true;
                current = TryReadProperty(current, "Parent");
            }
            return false;
        }

        private static bool IsSingleSafetyObject(object node, out string reason)
        {
            reason = "";
            string fullName = node.GetType().FullName ?? "";
            if (fullName.IndexOf(".Safety.", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullName.IndexOf("Failsafe", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullName.IndexOf("SafetyAdministration", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                reason = "native-type:" + fullName;
                return true;
            }

            string? lang = TryReadProperty(node, "ProgrammingLanguage")?.ToString();
            if (IsSafetyLanguage(lang))
            {
                reason = "programming-language:" + lang;
                return true;
            }

            object? failsafe = TryReadProperty(node, "IsFailsafe") ?? TryReadProperty(node, "IsSafety");
            if (failsafe is bool flag && flag)
            {
                reason = "failsafe-flag:true";
                return true;
            }

            return false;
        }

        /// <summary>
        /// 检测 Openness 对象是否处于 Know-How 加密保护状态。
        /// </summary>
        internal static bool IsKnowHowProtectedObject(object? node)
        {
            if (node == null) return false;
            object? value = TryReadProperty(node, "IsKnowHowProtected");
            return value is bool locked && locked;
        }

        /// <summary>
        /// 检测 SimaticML XML 文档是否包含 F-CPU 安全程序块或安全属性。
        /// </summary>
        internal static bool IsSafetyXml(XDocument document, out string reason)
        {
            reason = "";
            if (document?.Root == null) return false;
            foreach (var element in document.Descendants())
            {
                string local = element.Name.LocalName;
                if (local == "ProgrammingLanguage" && IsSafetyLanguage(element.Value))
                {
                    reason = "xml-programming-language:" + element.Value.Trim();
                    return true;
                }
                if ((local == "IsFailsafe" || local == "Failsafe") &&
                    string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "xml-failsafe:true";
                    return true;
                }
                if (local.StartsWith("SW.Blocks.F", StringComparison.Ordinal) &&
                    local != "SW.Blocks.FB" && local != "SW.Blocks.FC")
                {
                    reason = "xml-element:" + local;
                    return true;
                }
                if (element.Name.NamespaceName.IndexOf("/Safety/", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    element.Name.NamespaceName.IndexOf("Failsafe", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    reason = "xml-namespace:" + element.Name.NamespaceName;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 检测 XML 文本是否包含 F-CPU 安全程序内容。
        /// </summary>
        internal static bool IsSafetyXml(string? xml, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(xml)) return false;
            return IsSafetyXml(TransferFiles.Xml(xml!), out reason);
        }

        /// <summary>
        /// 扫描候选导入目录下的所有 XML 文件，拦截任何 F-CPU 安全程序 XML。
        /// </summary>
        internal static bool IsSafetyDirectory(string directory, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;
            foreach (string file in Directory.GetFiles(directory, "*.xml", SearchOption.AllDirectories))
            {
                string xml = File.ReadAllText(file);
                if (IsSafetyXml(xml, out reason))
                {
                    reason = Path.GetFileName(file) + " (" + reason + ")";
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 检测外部 PLC 源码是否声明了 F-CPU 安全属性或安全块标记。
        /// </summary>
        internal static bool IsSafetySource(string? code, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(code)) return false;
            var match = SafetySourceHeader.Match(code!);
            if (match.Success)
            {
                reason = "source-safety-marker:" + match.Value;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 强制要求原生对象不是 F-CPU 安全对象，否则抛异常阻断写操作。
        /// </summary>
        internal static void RequireNotSafety(object? node, string action)
        {
            if (IsSafetyObject(node, out string reason))
                throw new InvalidOperationException("Safety / F-CPU object is write-protected and cannot be modified via MCP (" + action + ": " + reason + ").");
        }

        /// <summary>
        /// 强制要求 XML 文档不包含 F-CPU 安全程序，否则抛异常阻断导入。
        /// </summary>
        internal static void RequireNotSafetyXml(XDocument document, string action)
        {
            if (IsSafetyXml(document, out string reason))
                throw new InvalidOperationException("Safety / F-CPU XML is write-protected and cannot be imported via MCP (" + action + ": " + reason + ").");
        }

        /// <summary>
        /// 强制要求候选导入目录不包含 F-CPU 安全程序 XML。
        /// </summary>
        internal static void RequireNotSafetyDirectory(string directory, string action)
        {
            if (IsSafetyDirectory(directory, out string reason))
                throw new InvalidOperationException("Safety / F-CPU candidate XML is write-protected and cannot be imported via MCP (" + action + ": " + reason + ").");
        }

        /// <summary>
        /// 强制要求外部源码不包含安全块/安全属性标记。
        /// </summary>
        internal static void RequireNotSafetySource(string? code, string action)
        {
            if (IsSafetySource(code, out string reason))
                throw new InvalidOperationException("Safety / F-CPU source generation is write-protected via MCP (" + action + ": " + reason + ").");
        }

        private static object? TryReadProperty(object target, string name)
        {
            try
            {
                var prop = target.GetType().GetProperty(name);
                if (prop == null || prop.GetIndexParameters().Length != 0) return null;
                return prop.GetValue(target, null);
            }
            catch
            {
                return null;
            }
        }
    }
}
