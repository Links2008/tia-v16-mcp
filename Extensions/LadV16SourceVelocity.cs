using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// PLC 高速编写核心纯内存引擎（离线/原生/单测共享）：
    /// 1. 博途编译器消息行号提取与源码片段定位；
    /// 2. 多源（UDT/FC/FB/DB/OB）依赖分析与稳定拓扑排序；
    /// 3. 精确 Search-Replace 局部源码补丁引擎；
    /// 4. SimaticML 块/DB/UDT 轻量接口摘要提取（节省 80%~90% 上下文 Token）。
    /// </summary>
    internal static class PlcSourceVelocity
    {
        private static readonly Regex CompilerLinePattern = new Regex(
            @"(?:\bLine\s*[:#]?\s*(?<l1>\d+)|第\s*(?<l2>\d+)\s*行|\(\s*(?<l3>\d+)\s*,\s*\d+\s*\))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(200));

        private static readonly Regex DeclHeaderPattern = new Regex(
            @"(?:^|\r|\n)\s*(?<kind>FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)\s+(?:""(?<q>[^""\r\n]+)""|(?<u>[\p{L}_][\p{L}\p{Nd}_]*))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(500));

        private static readonly Regex IdentifierPattern = new Regex(
            @"""(?<q>[^""\r\n]+)""|(?<u>[\p{L}_][\p{L}\p{Nd}_]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(500));

        internal sealed class SourceBatchEntry
        {
            public int OriginalIndex { get; set; }
            public string Name { get; set; } = "";
            public string Language { get; set; } = "SCL";
            public string Code { get; set; } = "";
            public string TargetGroup { get; set; } = "";
            public string UnitName { get; set; } = "";
            public bool CleanupSourceAfterGenerate { get; set; } = true;
            public bool ReplaceExistingSource { get; set; } = true;
        }

        internal sealed class SourcePatchEdit
        {
            public string Target { get; set; } = "";
            public string Replacement { get; set; } = "";
            public bool ReplaceAll { get; set; }
        }

        internal sealed class DuplicateDeclaration : ArgumentException
        {
            internal DuplicateDeclaration(string message) : base(message) { }
        }

        internal sealed class OrderedBatchItem
        {
            public SourceBatchEntry Entry { get; set; } = null!;
            public string PrimaryKind { get; set; } = "UNKNOWN";
            public string[] DeclaredNames { get; set; } = Array.Empty<string>();
            public string[] DependsOnEntries { get; set; } = Array.Empty<string>();
        }

        /// <summary>
        /// 从博途 V16 编译器消息中提取行号（兼容英文 Line N、(N, M) 与中文“第 N 行”）。
        /// </summary>
        internal static int? TryExtractCompilerLine(string? description)
        {
            if (string.IsNullOrWhiteSpace(description)) return null;
            var m = CompilerLinePattern.Match(description!);
            if (!m.Success) return null;
            string digits = m.Groups["l1"].Success ? m.Groups["l1"].Value
                : m.Groups["l2"].Success ? m.Groups["l2"].Value
                : m.Groups["l3"].Value;
            return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int line) && line > 0
                ? (int?)line
                : null;
        }

        /// <summary>
        /// 按行号提取带行号前缀的上下文代码片段，便于 AI 一轮直接定位编译错误。
        /// </summary>
        internal static string ExtractSnippetAroundLine(string? source, int line, int radius = 3)
        {
            if (string.IsNullOrEmpty(source) || line <= 0) return "";
            string[] lines = source!.Replace("\r\n", "\n").Split('\n');
            int start = Math.Max(1, line - Math.Max(0, radius));
            int end = Math.Min(lines.Length, line + Math.Max(0, radius));
            if (start > lines.Length) return "";
            var sb = new StringBuilder();
            for (int i = start; i <= end; i++)
            {
                string marker = i == line ? ">>> " : "    ";
                sb.Append(marker).Append(i.ToString(CultureInfo.InvariantCulture)).Append(": ").AppendLine(lines[i - 1]);
            }
            return sb.ToString().TrimEnd();
        }

        private static int KindLayerPriority(string kind)
        {
            string k = (kind ?? "").ToUpperInvariant();
            if (k == "TYPE") return 0;
            if (k == "FUNCTION") return 1;
            if (k == "FUNCTION_BLOCK") return 2;
            if (k == "DATA_BLOCK") return 3;
            if (k == "ORGANIZATION_BLOCK") return 4;
            return 5;
        }

        /// <summary>
        /// 对多份 PLC 外部源码（UDT/FC/FB/DB/OB）进行声明提取、引用依赖构图与稳定 Kahn 拓扑排序，
        /// 自动确保被引用类型/函数块先于调用方与数据块生成，并检出循环依赖。
        /// </summary>
        internal static List<OrderedBatchItem> OrderSourcesByDependency(IList<SourceBatchEntry> entries, out List<string[]> cycles)
        {
            cycles = new List<string[]>();
            if (entries == null || entries.Count == 0) return new List<OrderedBatchItem>();

            int n = entries.Count;
            var strippedCodes = new string[n];
            var declLists = new List<(string Name, string Kind)>[n];
            var primaryKinds = new string[n];
            var declOwner = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var sourceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Scope(int i, string name) => entries[i].UnitName + "\0" + name;
            string Label(int i) => string.IsNullOrWhiteSpace(entries[i].Name) ? $"files[{i}]" : entries[i].Name;

            for (int i = 0; i < n; i++)
            {
                entries[i].OriginalIndex = i;
                string stripped = SafetyGuard.StripSourceCommentsAndStrings(entries[i].Code ?? "");
                strippedCodes[i] = stripped;
                var list = new List<(string Name, string Kind)>();
                if (!string.IsNullOrWhiteSpace(entries[i].Name) && !sourceNames.Add(Scope(i, entries[i].Name)))
                    throw new DuplicateDeclaration($"同一软件单元存在重复的外部源码名 {entries[i].Name}，请为每份文件指定不同的 name。");
                int minLayer = 99;
                string bestKind = "UNKNOWN";

                foreach (Match m in DeclHeaderPattern.Matches(stripped))
                {
                    string kind = m.Groups["kind"].Value.ToUpperInvariant();
                    string name = m.Groups["q"].Success ? m.Groups["q"].Value.Trim() : m.Groups["u"].Value.Trim();
                    if (name.Length == 0) continue;
                    string key = Scope(i, name);
                    if (declOwner.TryGetValue(key, out int previous))
                        throw new DuplicateDeclaration(previous == i
                            ? $"源码 {Label(i)} 中重复声明了 {name}。"
                            : $"同一软件单元的源码 {Label(previous)} 和 {Label(i)} 都声明了 {name}，请只保留一个定义或重命名。");
                    list.Add((name, kind));
                    declOwner.Add(key, i);
                    int layer = KindLayerPriority(kind);
                    if (layer < minLayer) { minLayer = layer; bestKind = kind; }
                }
                declLists[i] = list;
                primaryKinds[i] = bestKind;
            }

            // 构图：若文件 i 引用了文件 j (j != i) 声明的对象，则建立依赖边 j -> i（j 必须先于 i 生成）
            var outgoing = new List<int>[n];
            var depsOf = new HashSet<int>[n];
            var inDegree = new int[n];
            for (int i = 0; i < n; i++)
            {
                outgoing[i] = new List<int>();
                depsOf[i] = new HashSet<int>();
            }

            for (int i = 0; i < n; i++)
            {
                var ownNames = new HashSet<string>(declLists[i].Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
                foreach (Match m in IdentifierPattern.Matches(strippedCodes[i]))
                {
                    string token = m.Groups["q"].Success ? m.Groups["q"].Value.Trim() : m.Groups["u"].Value.Trim();
                    if (token.Length == 0 || ownNames.Contains(token)) continue;
                    if (m.Index > 0 && (strippedCodes[i][m.Index - 1] == '#' || strippedCodes[i][m.Index - 1] == '.')) continue;
                    if (declOwner.TryGetValue(Scope(i, token), out int provider) && provider != i)
                    {
                        if (depsOf[i].Add(provider))
                        {
                            outgoing[provider].Add(i);
                            inDegree[i]++;
                        }
                    }
                }
            }

            // Kahn 稳定拓扑排序：就绪节点按 (层级优先级 UDT<FC<FB<DB<OB, 原始输入顺序) 选择
            var ready = new List<int>();
            for (int i = 0; i < n; i++)
                if (inDegree[i] == 0) ready.Add(i);

            int CompareNode(int a, int b)
            {
                int cmp = KindLayerPriority(primaryKinds[a]).CompareTo(KindLayerPriority(primaryKinds[b]));
                return cmp != 0 ? cmp : a.CompareTo(b);
            }

            var orderedIdx = new List<int>(n);
            var placed = new bool[n];
            while (ready.Count > 0)
            {
                ready.Sort(CompareNode);
                int cur = ready[0];
                ready.RemoveAt(0);
                placed[cur] = true;
                orderedIdx.Add(cur);
                foreach (int next in outgoing[cur])
                {
                    inDegree[next]--;
                    if (inDegree[next] == 0) ready.Add(next);
                }
            }

            // 若存在未排入的环节点，提取环信息并按层级+原序保底追加（不崩溃）
            if (orderedIdx.Count < n)
            {
                var remaining = Enumerable.Range(0, n).Where(i => !placed[i]).ToList();
                remaining.Sort(CompareNode);
                // A consumer of a dependency cycle is blocked, but is not itself a member of the cycle.
                // Batches are limited to 128 files. Intersect forward/backward reachability for each component.
                var classified = new HashSet<int>();
                HashSet<int> Reachable(int start, bool reverse)
                {
                    var reached = new HashSet<int> { start };
                    var pending = new Stack<int>();
                    pending.Push(start);
                    while (pending.Count > 0)
                    {
                        int node = pending.Pop();
                        IEnumerable<int> edges = reverse ? depsOf[node] : outgoing[node];
                        foreach (int next in edges)
                            if (!placed[next] && reached.Add(next)) pending.Push(next);
                    }
                    return reached;
                }
                foreach (int start in remaining)
                {
                    if (classified.Contains(start)) continue;
                    var component = Reachable(start, false);
                    component.IntersectWith(Reachable(start, true));
                    classified.UnionWith(component);
                    if (component.Count > 1) cycles.Add(component.OrderBy(i => i).Select(Label).ToArray());
                }
                orderedIdx.AddRange(remaining);
            }

            var result = new List<OrderedBatchItem>(n);
            foreach (int idx in orderedIdx)
            {
                result.Add(new OrderedBatchItem
                {
                    Entry = entries[idx],
                    PrimaryKind = primaryKinds[idx],
                    DeclaredNames = declLists[idx].Select(d => d.Name).ToArray(),
                    DependsOnEntries = depsOf[idx]
                        .OrderBy(d => d)
                        .Select(d => !string.IsNullOrWhiteSpace(entries[d].Name) ? entries[d].Name : ("#" + d))
                        .ToArray()
                });
            }
            return result;
        }

        /// <summary>
        /// 精确 Search-Replace 源码局部补丁引擎：要求目标文本存在且在 replaceAll=false 时唯一命中，避免误改。
        /// </summary>
        internal static string ApplySourcePatches(string originalCode, IList<SourcePatchEdit> edits, out int totalReplacements)
        {
            if (originalCode == null) throw new ArgumentNullException(nameof(originalCode));
            if (edits == null || edits.Count == 0) throw new ArgumentException("At least one patch edit is required.");
            if (edits.Count > 128) throw new ArgumentException("At most 128 patch edits are allowed per call.");

            string current = originalCode;
            totalReplacements = 0;
            for (int i = 0; i < edits.Count; i++)
            {
                var edit = edits[i] ?? throw new ArgumentException("Null patch edit at index " + i);
                if (string.IsNullOrEmpty(edit.Target))
                    throw new ArgumentException("Patch edit #" + i + " target cannot be empty.");

                int count = CountOccurrences(current, edit.Target);
                if (count == 0)
                    throw new InvalidOperationException("Patch edit #" + i + " target text was not found in current PLC source.");
                if (!edit.ReplaceAll && count > 1)
                    throw new InvalidOperationException("Patch edit #" + i + " target matched " + count + " locations; supply more surrounding context or set replaceAll=true.");

                long length = current.Length + (long)count * ((edit.Replacement?.Length ?? 0) - edit.Target.Length);
                if (length > 4 * 1024 * 1024)
                    throw new ArgumentException($"Patch edit #{i} would produce {length} characters. Reduce its scope to stay within 4 MiB.");
                current = current.Replace(edit.Target, edit.Replacement ?? "");
                totalReplacements += count;
            }
            return current;
        }

        private static int CountOccurrences(string text, string pattern)
        {
            int count = 0, pos = 0;
            while ((pos = text.IndexOf(pattern, pos, StringComparison.Ordinal)) >= 0)
            {
                count++;
                pos += pattern.Length;
            }
            return count;
        }

        /// <summary>
        /// 从博途 SimaticML XML 提取紧凑接口签名摘要（跳过庞大 FlgNet 图形节点），节省 80%~90% AI 上下文 Token。
        /// </summary>
        internal static object ExtractXmlInterfaceSummary(string xml)
        {
            var doc = TransferFiles.Xml(xml);
            var root = doc.Root ?? throw new InvalidOperationException("Empty SimaticML XML.");
            var blockEl = root.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("SW.", StringComparison.Ordinal))
                ?? throw new InvalidOperationException("No SW.* element found in SimaticML XML.");
            var attrs = blockEl.Element("AttributeList");
            string name = attrs?.Element("Name")?.Value ?? "";
            string lang = attrs?.Element("ProgrammingLanguage")?.Value ?? "";
            string layout = attrs?.Element("MemoryLayout")?.Value ?? "";
            string number = attrs?.Element("Number")?.Value ?? "";
            string instanceOf = attrs?.Element("InstanceOfName")?.Value ?? "";
            string memReserve = attrs?.Element("MemoryReserve")?.Value ?? "";

            var sections = new List<object>();
            var iface = attrs?.Element("Interface");
            if (iface != null)
            {
                foreach (var sec in iface.Descendants().Where(e => e.Name.LocalName == "Section"))
                {
                    string secName = (string?)sec.Attribute("Name") ?? "";
                    var members = new List<object>();
                    CollectInterfaceMembers(sec, "", members, 0);
                    if (members.Count > 0)
                        sections.Add(new { section = secName, memberCount = members.Count, members = members.ToArray() });
                }
            }

            int networkCount = blockEl.Descendants().Count(e => e.Name.LocalName == "SW.Blocks.CompileUnit");
            return new
            {
                kind = blockEl.Name.LocalName,
                name,
                number,
                language = lang,
                memoryLayout = layout,
                memoryReserve = memReserve,
                instanceOfName = instanceOf,
                networkCount,
                sections = sections.ToArray()
            };
        }

        private static void CollectInterfaceMembers(XElement container, string prefix, List<object> acc, int depth)
        {
            if (depth > 16 || acc.Count >= 512) return;
            foreach (var mem in container.Elements().Where(e => e.Name.LocalName == "Member"))
            {
                string mName = (string?)mem.Attribute("Name") ?? "";
                if (string.IsNullOrWhiteSpace(mName)) continue;
                string fullName = prefix.Length == 0 ? mName : prefix + "." + mName;
                string dt = (string?)mem.Attribute("Datatype") ?? "";
                string rem = (string?)mem.Attribute("Remanence") ?? "";
                string sv = mem.Elements().FirstOrDefault(e => e.Name.LocalName == "StartValue")?.Value?.Trim() ?? "";
                string comment = mem.Elements().FirstOrDefault(e => e.Name.LocalName == "Comment")?
                    .Descendants().FirstOrDefault(e => e.Name.LocalName == "MultiLanguageText")?.Value?.Trim() ?? "";
                acc.Add(new
                {
                    name = fullName,
                    datatype = dt,
                    remanence = rem.Length > 0 ? rem : null,
                    startValue = sv.Length > 0 ? sv : null,
                    comment = comment.Length > 0 ? comment : null
                });
                if (acc.Count < 512)
                    CollectInterfaceMembers(mem, fullName, acc, depth + 1);
            }
        }
    }
}
