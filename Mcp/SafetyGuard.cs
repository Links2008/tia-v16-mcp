using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SiemensMCPServer.Mcp
{
    /// <summary>
    /// 西门子 F-CPU / STEP 7 Safety 安全程序代码级硬护栏与 DB 保持性变更风控辅助。
    /// 只读查询允许列出并标注 safetyProtected，但任何写、改、删、覆盖、导入与源生成均前置强制拦截。
    /// </summary>
    internal static class SafetyGuard
    {
        private const long MaxSafetyXmlBytes = 32L * 1024 * 1024;
        private static readonly Regex SafetySourceHeader = new Regex(
            @"(?:\bF_(?:LAD|FBD|DB|STL|CALL|PROG)\b|S7_Failsafe\s*:=\s*(?:'TRUE'|""TRUE""|\bTRUE\b|\b1\b))",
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
#if V16_COMBINED
            if (node is Siemens.Engineering.HW.DeviceItem item && item.Classification.ToString() == "CPU")
            {
                if (SiemensMCPServer.Extensions.LadV16Cpu.IsFailsafe(item.TypeIdentifier ?? ""))
                {
                    reason = "v16-f-cpu";
                    return true;
                }
                if (item.GetAttributeInfos().Any(a => a.Name == "Failsafe_FCapabilityActivated") &&
                    !Equals(item.GetAttribute("Failsafe_FCapabilityActivated"), false))
                {
                    reason = "v16-f-activation";
                    return true;
                }
            }
#endif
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
                if (local.StartsWith("SW.Blocks.F", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(local, "SW.Blocks.FB", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(local, "SW.Blocks.FC", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "xml-element:" + local;
                    return true;
                }
                if (string.Equals(local, "S7_Failsafe", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "xml-s7-failsafe:true";
                    return true;
                }
                string? attrName = (string?)element.Attribute("Name");
                if (string.Equals(attrName, "S7_Failsafe", StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals((string?)element.Attribute("Value"), "true", StringComparison.OrdinalIgnoreCase)))
                {
                    reason = "xml-attr-s7-failsafe:true";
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
            var rootInfo = new DirectoryInfo(directory);
            if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Safety scan refused reparse-point directory.");
            foreach (string file in Directory.GetFiles(directory, "*.xml", SearchOption.AllDirectories))
            {
                var info = new FileInfo(file);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Safety scan refused reparse-point XML file: " + Path.GetFileName(file));
                if (info.Length > MaxSafetyXmlBytes)
                    throw new InvalidOperationException("XML file exceeds the 32 MiB safety scan limit: " + Path.GetFileName(file));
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
        /// 在保留双引号标识符与行结构的前提下剥离 SCL/STL 行注释（//）、块注释（(* *) 与 /* */）及单引号字符串，避免注释文本误触安全护栏。
        /// </summary>
        internal static string StripSourceCommentsAndStrings(string code)
        {
            if (string.IsNullOrEmpty(code)) return "";
            var sb = new StringBuilder(code.Length);
            bool inLine = false, inParenBlock = false, inSlashBlock = false, inSingle = false, inDouble = false;
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                char next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (inLine)
                {
                    if (c == '\r' || c == '\n') { inLine = false; sb.Append(c); }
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
                    if (c == '$' && (next == '\'' || next == '$')) { i++; continue; }
                    if (c == '\'' || c == '\r' || c == '\n')
                    {
                        inSingle = false;
                        if (c == '\r' || c == '\n') sb.Append(c);
                        else sb.Append('\'');
                    }
                    continue;
                }
                if (c == '/' && next == '/') { inLine = true; sb.Append(' '); i++; continue; }
                if (c == '(' && next == '*') { inParenBlock = true; sb.Append(' '); i++; continue; }
                if (c == '/' && next == '*') { inSlashBlock = true; sb.Append(' '); i++; continue; }
                if (c == '"') { inDouble = true; sb.Append(c); continue; }
                if (c == '\'') { inSingle = true; sb.Append('\''); continue; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 检测外部 PLC 源码是否声明了 F-CPU 安全属性或安全块标记（先剥离注释，保留属性块中的 'TRUE' 字面量）。
        /// </summary>
        internal static bool IsSafetySource(string? code, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(code)) return false;
            string stripped = StripSourceCommentsOnly(code!);
            var match = SafetySourceHeader.Match(stripped);
            if (match.Success)
            {
                reason = "source-safety-marker:" + match.Value;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 仅剥离 SCL/STL 注释（保留 { S7_Failsafe := 'TRUE' } 等属性字面量，同时屏蔽非属性字符串中的干扰）。
        /// </summary>
        private static string StripSourceCommentsOnly(string code)
        {
            var sb = new StringBuilder(code.Length);
            bool inLine = false, inParenBlock = false, inSlashBlock = false, inSingle = false, inDouble = false;
            int braceDepth = 0;
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                char next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (inLine)
                {
                    if (c == '\r' || c == '\n') { inLine = false; sb.Append(c); }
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
                    if (c == '$' && (next == '\'' || next == '$'))
                    {
                        if (braceDepth > 0) { sb.Append(c); sb.Append(next); }
                        i++;
                        continue;
                    }
                    if (c == '\'' || c == '\r' || c == '\n')
                    {
                        inSingle = false;
                        sb.Append(c);
                    }
                    else if (braceDepth > 0) sb.Append(c);
                    continue;
                }
                if (c == '/' && next == '/') { inLine = true; sb.Append(' '); i++; continue; }
                if (c == '(' && next == '*') { inParenBlock = true; sb.Append(' '); i++; continue; }
                if (c == '/' && next == '*') { inSlashBlock = true; sb.Append(' '); i++; continue; }
                if (c == '{') braceDepth++;
                else if (c == '}' && braceDepth > 0) braceDepth--;
                if (c == '"') { inDouble = true; sb.Append(c); continue; }
                if (c == '\'') { inSingle = true; sb.Append(c); continue; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 递归遍历目标子树，检查是否存在任意 F-CPU 安全对象或 Know-How 保护对象，封堵通过删除父组连带删除安全块的绕过路径。
        /// </summary>
        internal static bool ContainsSafetyOrProtectedDescendant(
            object? root,
            Func<object, IEnumerable<object>> childrenOf,
            out string reason,
            bool blockKnowHowProtected = true)
        {
            reason = "";
            if (root == null) return false;
            var visited = new HashSet<object>();
            var stack = new Stack<(object node, int depth)>();
            stack.Push((root, 0));
            int count = 0;
            while (stack.Count > 0)
            {
                var (current, depth) = stack.Pop();
                if (current == null || !visited.Add(current)) continue;
                if (++count > 20000 || depth > 64)
                    throw new InvalidOperationException("Subtree safety inspection limit reached; refusing destructive operation on unbounded subtree.");
                if (IsSafetyObject(current, out reason)) return true;
                if (blockKnowHowProtected && IsKnowHowProtectedObject(current))
                {
                    string name = Convert.ToString(TryReadProperty(current, "Name")) ?? current.GetType().Name;
                    reason = "know-how-protected:" + name;
                    return true;
                }
                IEnumerable<object>? children;
                try { children = childrenOf(current); }
                catch { continue; }
                if (children == null) continue;
                foreach (var child in children)
                    if (child != null) stack.Push((child, depth + 1));
            }
            return false;
        }

        internal static void RequireNoSafetyInSubtree(
            object? root,
            Func<object, IEnumerable<object>> childrenOf,
            string action,
            bool blockKnowHowProtected = true)
        {
            if (ContainsSafetyOrProtectedDescendant(root, childrenOf, out string reason, blockKnowHowProtected))
                throw new InvalidOperationException("Safety / protected object inside subtree blocks this operation (" + action + ": " + reason + ").");
        }

        /// <summary>
        /// 提取目录下所有 SimaticML XML 顶层对象的 Name，供 ProtectedObjectPatterns 与已有安全块覆盖前检查。
        /// </summary>
        internal static string[] ExtractXmlObjectNames(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return Array.Empty<string>();
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(directory, "*.xml", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxSafetyXmlBytes) continue;
                    var doc = TransferFiles.Xml(File.ReadAllText(file, Encoding.UTF8));
                    if (doc.Root == null) continue;
                    foreach (var el in doc.Root.Elements())
                    {
                        string? name = el.Element("AttributeList")?.Element("Name")?.Value;
                        if (!string.IsNullOrWhiteSpace(name) && seen.Add(name!))
                            names.Add(name!);
                    }
                }
                catch { }
            }
            return names.ToArray();
        }

        /// <summary>
        /// 比对基线目录与候选目录中的 GlobalDB / InstanceDB（同时支持 SimaticML XML 与 .db/.scl DATA_BLOCK 源码），
        /// 识别可能触发下载重新初始化（Reinit）的 RETAIN 保持性变更、初始值（StartValue）变更、字段重排与成员结构变化。
        /// 优先扫描候选目录，非 DB 变更零成本快速跳过全基线扫描。
        /// </summary>
        internal static object? AnalyzeDbReinitRisk(string baselineDir, string candidateDir)
        {
            if (string.IsNullOrWhiteSpace(baselineDir) || string.IsNullOrWhiteSpace(candidateDir) ||
                !Directory.Exists(baselineDir) || !Directory.Exists(candidateDir))
                return null;

            // 先扫描候选目录：非 DB 编辑直接返回 null，避免无谓解析基线目录下数百个旁观 XML。
            var candidateDbs = ReadDbSnapshots(candidateDir);
            if (candidateDbs.Count == 0) return null;
            var baselineDbs = ReadDbSnapshots(baselineDir, filterNames: new HashSet<string>(candidateDbs.Keys, StringComparer.OrdinalIgnoreCase));
            if (baselineDbs.Count == 0) return null;

            var warnings = new List<object>();
            foreach (var kv in candidateDbs)
            {
                if (!baselineDbs.TryGetValue(kv.Key, out var before)) continue;
                var after = kv.Value;
                var retainChanges = new List<object>();
                var startValueChanges = new List<object>();
                var layoutChanges = new List<object>();

                foreach (var bm in before.Members)
                {
                    if (!after.Members.TryGetValue(bm.Key, out var am))
                    {
                        layoutChanges.Add(new { member = bm.Key, change = "removed", beforeType = bm.Value.Datatype, wasRetain = bm.Value.Retain });
                        if (bm.Value.Retain)
                            retainChanges.Add(new { member = bm.Key, change = "retain_member_removed", beforeRetain = bm.Value.Remanence });
                        continue;
                    }
                    if (!string.Equals(bm.Value.Datatype, am.Datatype, StringComparison.OrdinalIgnoreCase))
                        layoutChanges.Add(new { member = bm.Key, change = "type_changed", beforeType = bm.Value.Datatype, afterType = am.Datatype });
                    if (!string.Equals(bm.Value.Remanence, am.Remanence, StringComparison.OrdinalIgnoreCase))
                        retainChanges.Add(new { member = bm.Key, change = "remanence_changed", beforeRetain = bm.Value.Remanence, afterRetain = am.Remanence });
                    if (!string.Equals(bm.Value.StartValue, am.StartValue, StringComparison.Ordinal))
                        startValueChanges.Add(new { member = bm.Key, beforeStartValue = bm.Value.StartValue, afterStartValue = am.StartValue, retain = am.Retain || bm.Value.Retain });
                }
                foreach (var am in after.Members)
                {
                    if (!before.Members.ContainsKey(am.Key))
                        layoutChanges.Add(new { member = am.Key, change = "added", afterType = am.Value.Datatype, isRetain = am.Value.Retain });
                }

                // 检测共有成员顺序重排：S7-1200/1500 中调换已有字段顺序同样触发整块 DB 重新初始化。
                var commonBefore = before.Members
                    .Where(m => after.Members.ContainsKey(m.Key))
                    .OrderBy(m => m.Value.Order)
                    .Select(m => m.Key)
                    .ToList();
                var commonAfter = after.Members
                    .Where(m => before.Members.ContainsKey(m.Key))
                    .OrderBy(m => m.Value.Order)
                    .Select(m => m.Key)
                    .ToList();
                for (int idx = 0; idx < commonBefore.Count && idx < commonAfter.Count; idx++)
                {
                    if (!string.Equals(commonBefore[idx], commonAfter[idx], StringComparison.OrdinalIgnoreCase))
                    {
                        string movedKey = commonAfter[idx];
                        int oldPos = commonBefore.FindIndex(k => string.Equals(k, movedKey, StringComparison.OrdinalIgnoreCase));
                        layoutChanges.Add(new { member = movedKey, change = "reordered", beforeOrder = oldPos, afterOrder = idx });
                    }
                }

                if (retainChanges.Count > 0 || startValueChanges.Count > 0 || layoutChanges.Count > 0)
                {
                    bool hasRetainImpact = retainChanges.Count > 0 || before.HasAnyRetain || after.HasAnyRetain;
                    bool hasMemoryReserve = before.MemoryReserveBytes > 0 || after.MemoryReserveBytes > 0;
                    warnings.Add(new
                    {
                        dbName = kv.Key,
                        dbKind = after.Kind,
                        riskLevel = hasRetainImpact && (layoutChanges.Count > 0 || retainChanges.Count > 0) ? "high" : "medium",
                        hasRetainMembers = before.HasAnyRetain || after.HasAnyRetain,
                        memoryReserveBytes = after.MemoryReserveBytes > 0 ? after.MemoryReserveBytes : before.MemoryReserveBytes,
                        retainChangeCount = retainChanges.Count,
                        startValueChangeCount = startValueChanges.Count,
                        layoutChangeCount = layoutChanges.Count,
                        retainChanges = retainChanges.Take(32).ToArray(),
                        startValueChanges = startValueChanges.Take(32).ToArray(),
                        layoutChanges = layoutChanges.Take(32).ToArray(),
                        warning = hasMemoryReserve
                            ? "覆盖已有 DB 成员结构、顺序、保持性（RETAIN）或初始值可能导致下次下载触发 DB 重新初始化；当前已配置 MemoryReserve，但删改/重排已有成员仍会触发重初始化。"
                            : "覆盖已有 DB 成员结构、顺序、保持性（RETAIN）或初始值可能导致下次下载触发 DB 重新初始化（且未检测到 MemoryReserve 预留区），请提前做好在线实际值快照备份。"
                    });
                }
            }

            if (warnings.Count == 0) return null;
            return new
            {
                detected = true,
                affectedDbCount = warnings.Count,
                dbs = warnings.ToArray()
            };
        }

        private sealed class DbMemberInfo
        {
            public string Datatype = "";
            public string Remanence = "";
            public string StartValue = "";
            public int Order;
            public bool Retain => string.Equals(Remanence, "Retain", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class DbSnapshotInfo
        {
            public string Kind = "";
            public int MemoryReserveBytes;
            public Dictionary<string, DbMemberInfo> Members = new Dictionary<string, DbMemberInfo>(StringComparer.OrdinalIgnoreCase);
            public bool HasAnyRetain => Members.Values.Any(m => m.Retain);
        }

        private static readonly Regex DbSourceBlockPattern = new Regex(
            @"(?:^|\r|\n)\s*DATA_BLOCK\s+(?:""(?<q>[^""\r\n]+)""|(?<u>[\p{L}_][\p{L}\p{Nd}_]*))(?<body>[\s\S]*?)END_DATA_BLOCK",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
        private static readonly Regex DbSourceMemberPattern = new Regex(
            @"^\s*(?:""(?<qn>[^""]+)""|(?<un>[\p{L}_][\p{L}\p{Nd}_]*))\s*(?:\{[^}]*\}\s*)?:\s*(?<dt>[^:=;]+?)(?:\s*:=\s*(?<sv>[^;]+?))?\s*;\s*$",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        private static readonly Regex DbSourceBeginAssignPattern = new Regex(
            @"^\s*(?<lhs>[\p{L}\p{Nd}_"".\[\]]+?)\s*:=\s*(?<rhs>[^;]+?)\s*;\s*$",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        private static Dictionary<string, DbSnapshotInfo> ReadDbSnapshots(string directory, HashSet<string>? filterNames = null)
        {
            var result = new Dictionary<string, DbSnapshotInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in Directory.GetFiles(directory, "*.xml", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(file);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxSafetyXmlBytes) continue;
                    string text = File.ReadAllText(file, Encoding.UTF8);
                    // 快速子串预筛：非 GlobalDB/InstanceDB XML 跳过昂贵的 XDocument.Load。
                    if (text.IndexOf("SW.Blocks.GlobalDB", StringComparison.Ordinal) < 0 &&
                        text.IndexOf("SW.Blocks.InstanceDB", StringComparison.Ordinal) < 0)
                        continue;
                    var doc = TransferFiles.Xml(text);
                    var root = doc.Root;
                    if (root == null) continue;
                    foreach (var el in root.Elements())
                    {
                        string local = el.Name.LocalName;
                        if (local != "SW.Blocks.GlobalDB" && local != "SW.Blocks.InstanceDB") continue;
                        var attrList = el.Element("AttributeList");
                        string? name = attrList?.Element("Name")?.Value;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (filterNames != null && !filterNames.Contains(name!)) continue;
                        int reserve = 0;
                        string? reserveVal = attrList?.Element("MemoryReserve")?.Value;
                        if (!string.IsNullOrWhiteSpace(reserveVal))
                            int.TryParse(reserveVal!.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out reserve);
                        var snap = new DbSnapshotInfo { Kind = local == "SW.Blocks.GlobalDB" ? "GlobalDB" : "InstanceDB", MemoryReserveBytes = reserve };
                        var iface = attrList?.Element("Interface");
                        int order = 0;
                        if (iface != null) CollectDbMembers(iface, "", "", snap.Members, ref order);
                        result[name!] = snap;
                    }
                }
                catch { }
            }

            // 兼容 plc_preview_generate_source 路径中的 .db / .scl DATA_BLOCK 源码。
            foreach (string ext in new[] { "*.db", "*.scl" })
            {
                foreach (string file in Directory.GetFiles(directory, ext, SearchOption.AllDirectories))
                {
                    try
                    {
                        var info = new FileInfo(file);
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxSafetyXmlBytes) continue;
                        string raw = File.ReadAllText(file, Encoding.UTF8);
                        if (raw.IndexOf("DATA_BLOCK", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        ParseDbSourceText(raw, result, filterNames);
                    }
                    catch { }
                }
            }
            return result;
        }

        private static string StripCommentsKeepStrings(string code)
        {
            var sb = new StringBuilder(code.Length);
            bool inLine = false, inParen = false, inSlash = false, inDouble = false, inSingle = false;
            for (int i = 0; i < code.Length; i++)
            {
                char c = code[i];
                char next = i + 1 < code.Length ? code[i + 1] : '\0';
                if (inLine) { if (c == '\r' || c == '\n') { inLine = false; sb.Append(c); } continue; }
                if (inParen) { if (c == '*' && next == ')') { inParen = false; sb.Append(' '); i++; } else if (c == '\r' || c == '\n') sb.Append(c); continue; }
                if (inSlash) { if (c == '*' && next == '/') { inSlash = false; sb.Append(' '); i++; } else if (c == '\r' || c == '\n') sb.Append(c); continue; }
                if (inDouble) { sb.Append(c); if (c == '"' || c == '\r' || c == '\n') inDouble = false; continue; }
                if (inSingle) { sb.Append(c); if (c == '$' && (next == '\'' || next == '$')) { sb.Append(next); i++; } else if (c == '\'' || c == '\r' || c == '\n') inSingle = false; continue; }
                if (c == '/' && next == '/') { inLine = true; continue; }
                if (c == '(' && next == '*') { inParen = true; i++; continue; }
                if (c == '/' && next == '*') { inSlash = true; i++; continue; }
                if (c == '"') inDouble = true;
                else if (c == '\'') inSingle = true;
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static void ParseDbSourceText(string raw, Dictionary<string, DbSnapshotInfo> result, HashSet<string>? filterNames)
        {
            string cleaned = StripCommentsKeepStrings(raw);
            foreach (Match m in DbSourceBlockPattern.Matches(cleaned))
            {
                string name = m.Groups["q"].Success ? m.Groups["q"].Value.Trim() : m.Groups["u"].Value.Trim();
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (filterNames != null && !filterNames.Contains(name)) continue;

                string body = m.Groups["body"].Value;
                var snap = new DbSnapshotInfo { Kind = "GlobalDB" };
                var structStack = new Stack<string>();
                string currentRem = "";
                bool inVarOrStruct = false;
                bool inBegin = false;
                int order = 0;

                foreach (string rawLine in body.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0) continue;

                    if (string.Equals(line, "BEGIN", StringComparison.OrdinalIgnoreCase))
                    {
                        inBegin = true;
                        inVarOrStruct = false;
                        continue;
                    }
                    if (inBegin)
                    {
                        var am = DbSourceBeginAssignPattern.Match(line);
                        if (am.Success)
                        {
                            string lhs = am.Groups["lhs"].Value.Replace("\"", "").Trim();
                            string rhs = am.Groups["rhs"].Value.Trim();
                            if (snap.Members.TryGetValue(lhs, out var mem)) mem.StartValue = rhs;
                        }
                        continue;
                    }

                    if (line.StartsWith("NON_RETAIN", StringComparison.OrdinalIgnoreCase)) { currentRem = "NonRetain"; continue; }
                    if (string.Equals(line, "RETAIN", StringComparison.OrdinalIgnoreCase)) { currentRem = "Retain"; continue; }
                    if (line.StartsWith("VAR", StringComparison.OrdinalIgnoreCase))
                    {
                        inVarOrStruct = true;
                        if (line.IndexOf("NON_RETAIN", StringComparison.OrdinalIgnoreCase) >= 0) currentRem = "NonRetain";
                        else if (line.IndexOf("RETAIN", StringComparison.OrdinalIgnoreCase) >= 0) currentRem = "Retain";
                        continue;
                    }
                    if (string.Equals(line, "STRUCT", StringComparison.OrdinalIgnoreCase))
                    {
                        inVarOrStruct = true;
                        continue;
                    }
                    if (line.StartsWith("END_VAR", StringComparison.OrdinalIgnoreCase))
                    {
                        inVarOrStruct = false;
                        currentRem = "";
                        continue;
                    }
                    if (line.StartsWith("END_STRUCT", StringComparison.OrdinalIgnoreCase))
                    {
                        if (structStack.Count > 0) structStack.Pop();
                        else inVarOrStruct = false;
                        continue;
                    }
                    if (!inVarOrStruct) continue;

                    // 匹配嵌套结构体开头：GroupName : STRUCT
                    int colonIdx = line.IndexOf(':');
                    if (colonIdx > 0 && line.IndexOf("STRUCT", colonIdx, StringComparison.OrdinalIgnoreCase) >= 0 && line.IndexOf(';') < 0)
                    {
                        string lhsPart = line.Substring(0, colonIdx).Trim();
                        int braceIdx = lhsPart.IndexOf('{');
                        if (braceIdx >= 0) lhsPart = lhsPart.Substring(0, braceIdx).Trim();
                        string sName = lhsPart.Trim('"').Trim();
                        if (sName.Length > 0)
                        {
                            string sKey = structStack.Count == 0 ? sName : string.Join(".", structStack.Reverse()) + "." + sName;
                            snap.Members[sKey] = new DbMemberInfo { Datatype = "Struct", Remanence = currentRem, StartValue = "", Order = order++ };
                            structStack.Push(sName);
                        }
                        continue;
                    }

                    var mm = DbSourceMemberPattern.Match(line);
                    if (!mm.Success) continue;
                    string memName = mm.Groups["qn"].Success ? mm.Groups["qn"].Value.Trim() : mm.Groups["un"].Value.Trim();
                    if (string.IsNullOrWhiteSpace(memName)) continue;
                    string key = structStack.Count == 0 ? memName : string.Join(".", structStack.Reverse()) + "." + memName;
                    string dt = Regex.Replace(mm.Groups["dt"].Value.Trim(), @"\s+", " ");
                    string sv = mm.Groups["sv"].Success ? mm.Groups["sv"].Value.Trim() : "";
                    string rem = currentRem;
                    if (line.IndexOf("NON_RETAIN", StringComparison.OrdinalIgnoreCase) >= 0) rem = "NonRetain";
                    else if (line.IndexOf("RETAIN", StringComparison.OrdinalIgnoreCase) >= 0) rem = "Retain";
                    snap.Members[key] = new DbMemberInfo { Datatype = dt, Remanence = rem, StartValue = sv, Order = order++ };
                }

                if (snap.Members.Count > 0) result[name] = snap;
            }
        }

        private static void CollectDbMembers(XElement container, string prefix, string inheritedRemanence, Dictionary<string, DbMemberInfo> members, ref int order)
        {
            foreach (var child in container.Elements())
            {
                string local = child.Name.LocalName;
                if (local == "Sections" || local == "Section")
                {
                    CollectDbMembers(child, prefix, inheritedRemanence, members, ref order);
                }
                else if (local == "Member")
                {
                    string memberName = (string?)child.Attribute("Name") ?? "";
                    if (string.IsNullOrWhiteSpace(memberName)) continue;
                    string key = prefix.Length == 0 ? memberName : prefix + "." + memberName;
                    string rem = (string?)child.Attribute("Remanence") ?? inheritedRemanence;
                    string dt = (string?)child.Attribute("Datatype") ?? "";
                    string sv = child.Elements().FirstOrDefault(e => e.Name.LocalName == "StartValue")?.Value?.Trim() ?? "";
                    members[key] = new DbMemberInfo { Datatype = dt, Remanence = rem, StartValue = sv, Order = order++ };
                    CollectDbMembers(child, key, rem, members, ref order);
                }
            }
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
