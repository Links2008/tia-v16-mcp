using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    internal sealed class LadV16Condition
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "unknown";
        public bool? Value { get; set; }
        public LadV16Symbol? Symbol { get; set; }
        public bool? Actual { get; set; }
        public bool Negated { get; set; }
        public string[] Inputs { get; set; } = Array.Empty<string>();
        public string Reason { get; set; } = "";
    }
    internal sealed class LadV16Evaluator
    {
        private readonly Dictionary<string, bool> values;
        private readonly HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
        internal readonly Dictionary<string, LadV16Condition> Nodes = new Dictionary<string, LadV16Condition>(StringComparer.Ordinal);
        internal readonly Dictionary<string, LadV16Symbol> Required = new Dictionary<string, LadV16Symbol>(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> Issues = new HashSet<string>(StringComparer.Ordinal);
        internal LadV16Evaluator(Dictionary<string, bool> samples) { values = samples; }
        internal void Require(LadV16Symbol symbol, string owner) { Required[symbol.Key(owner)] = symbol; if (Required.Count > 256) throw new ArgumentException("所需采样超过 256 个，请缩小诊断范围。"); }
        private LadV16Condition Unknown(string id, string reason)
        {
            Issues.Add(reason); var node = new LadV16Condition { Id = id, Reason = reason }; Nodes[id] = node; return node;
        }
        private LadV16Condition Node(string id, Func<LadV16Condition> build)
        {
            if (Nodes.TryGetValue(id, out var known)) return known;
            if (Nodes.Count >= 512 || active.Count >= 64) return Unknown("limit", "诊断节点或深度超过范围");
            if (!active.Add(id)) return Unknown("cycle:" + id, "能流存在循环引用");
            try { var value = build(); Nodes[id] = value; return value; } finally { active.Remove(id); }
        }
        private LadV16Condition Join(string id, string kind, IEnumerable<LadV16Condition> children)
        {
            var nodes = children.ToArray(); var states = nodes.Select(n => n.Value).ToArray();
            bool? value = kind == "any" ? states.Any(v => v == true) ? true : states.Any(v => v == null) ? (bool?)null : false
                : states.Any(v => v == false) ? false : states.Any(v => v == null) ? (bool?)null : true;
            return new LadV16Condition { Id = id, Kind = kind, Value = value, Inputs = nodes.Select(n => n.Id).ToArray() };
        }
        internal LadV16Condition Input(LadV16Network net, string uid, string pin, bool negatedPin = false)
        {
            string id = net.Id + ":in:" + uid + ":" + pin + (negatedPin ? ":not" : "");
            return Node(id, () => {
                if (!net.Ports.TryGetValue(uid + ":" + pin, out var wire)) return Unknown(id, "缺少能流端口: " + uid + ":" + pin);
                var sources = wire.Elements().Where(e => e.Name == LadV16Document.Flg + "Powerrail" || e.Name == LadV16Document.Flg + "IdentCon" || e.Name == LadV16Document.Flg + "NameCon" && (string?)e.Attribute("Name") == "out").ToArray();
                if (sources.Length != 1 || wire.Elements().Any(e => e.Name == LadV16Document.Flg + "OpenCon" || e.Name == LadV16Document.Flg + "Openbranch"))
                    return Unknown(id, "能流来源不唯一或端点未解析");
                if (sources[0].Name == LadV16Document.Flg + "Powerrail") return new LadV16Condition { Id = id, Kind = "constant", Value = !negatedPin };
                if (sources[0].Name == LadV16Document.Flg + "IdentCon")
                {
                    // FBD 门电路输入端直接接 IdentCon 符号或 Bool 常量
                    string aUid = LadV16Network.Uid(sources[0]);
                    if (!net.Accesses.TryGetValue(aUid, out var access)) return Unknown(id, "FBD 输入引脚未找到对应操作数");
                    return EvalAccess(net, id, access, negatedPin);
                }
                var source = Output(net, LadV16Network.Uid(sources[0]));
                if (!negatedPin) return Join(id, "all", new[] { source });
                return new LadV16Condition { Id = id, Kind = "not", Negated = true, Value = source.Value.HasValue ? !source.Value.Value : (bool?)null, Inputs = new[] { source.Id } };
            });
        }
        private LadV16Condition EvalAccess(LadV16Network net, string id, XElement? access, bool negated)
        {
            var symbol = LadV16Network.Symbol(access);
            if (symbol != null)
            {
                Require(symbol, net.BlockId);
                bool? actual = values.TryGetValue(symbol.Key(net.BlockId), out bool value) ? value : (bool?)null;
                return new LadV16Condition { Id = id, Kind = "contact", Symbol = symbol, Actual = actual, Negated = negated,
                    Value = actual.HasValue ? actual.Value != negated : (bool?)null, Reason = actual.HasValue ? "提供的布尔采样" : "缺少采样" };
            }
            var literal = LadV16Network.BooleanLiteral(access);
            if (literal.HasValue) return new LadV16Condition { Id = id, Kind = "constant", Value = literal.Value != negated };
            return Unknown(id, "仅求值明确布尔符号或 Bool 字面量");
        }
        private LadV16Condition Output(LadV16Network net, string uid)
        {
            string id = net.Id + ":out:" + uid;
            return Node(id, () => {
                var part = net.Parts[uid]; string kind = LadV16Network.Kind(part);
                if (!LadV16Network.Supported(part)) return Unknown(id, "未解释指令: " + kind);
                if (kind == "Contact") return Join(id, "all", new[] { Input(net, uid, "in"), Operand(net, uid, part) });
                var negatedPins = new HashSet<string>(part.Elements(LadV16Document.Flg + "Negated").Select(e => (string?)e.Attribute("Name") ?? ""), StringComparer.Ordinal);
                if (kind == "O" || kind == "A")
                {
                    int count = int.Parse(part.Elements(LadV16Document.Flg + "TemplateValue").Single(e => (string?)e.Attribute("Name") == "Card").Value);
                    var inputs = Enumerable.Range(1, count).Select(i => Input(net, uid, "in" + i, negatedPins.Contains("in" + i)));
                    return Join(id, kind == "O" ? "any" : "all", inputs);
                }
                if (kind == "X")
                {
                    int count = int.Parse(part.Elements(LadV16Document.Flg + "TemplateValue").Single(e => (string?)e.Attribute("Name") == "Card").Value);
                    var nodes = Enumerable.Range(1, count).Select(i => Input(net, uid, "in" + i, negatedPins.Contains("in" + i))).ToArray();
                    bool? val = nodes.Any(n => !n.Value.HasValue) ? (bool?)null : (nodes.Count(n => n.Value == true) % 2 == 1);
                    return new LadV16Condition { Id = id, Kind = "xor", Value = val, Inputs = nodes.Select(n => n.Id).ToArray() };
                }
                if (kind == "Not")
                {
                    var child = Input(net, uid, "in");
                    return new LadV16Condition { Id = id, Kind = "not", Negated = true, Value = child.Value.HasValue ? !child.Value.Value : (bool?)null, Inputs = new[] { child.Id } };
                }
                return Unknown(id, "不推断线圈、调用或有状态指令的后续能流");
            });
        }
        private LadV16Condition Operand(LadV16Network net, string uid, XElement part)
        {
            string id = net.Id + ":operand:" + uid;
            return Node(id, () => {
                var access = net.Operand(uid); var symbol = LadV16Network.Symbol(access);
                bool negated = part.Elements(LadV16Document.Flg + "Negated").Any();
                if (symbol != null)
                {
                    Require(symbol, net.BlockId); bool? actual = values.TryGetValue(symbol.Key(net.BlockId), out bool value) ? value : (bool?)null;
                    return new LadV16Condition { Id = id, Kind = "contact", Symbol = symbol, Actual = actual, Negated = negated,
                        Value = actual.HasValue ? actual.Value != negated : (bool?)null, Reason = actual.HasValue ? "提供的布尔采样" : "缺少采样" };
                }
                var literal = LadV16Network.BooleanLiteral(access);
                if (literal.HasValue) return new LadV16Condition { Id = id, Kind = "constant", Value = literal.Value != negated };
                return Unknown(id, "仅求值明确布尔符号或 Bool 字面量");
            });
        }
        internal object? Unmet(LadV16Condition root, bool wanted)
        {
            int budget = 128; var visited = new HashSet<string>(StringComparer.Ordinal);
            object? Walk(LadV16Condition node, bool required, int depth)
            {
                if (node.Value == required) return null;
                if (--budget < 0 || depth > 32 || !visited.Add(node.Id + ":" + required)) return new { reference = node.Id, required, truncated = true };
                if (node.Kind == "not" && node.Inputs.Length == 1)
                    return new { kind = "not", value = node.Value, children = new[] { Walk(Nodes[node.Inputs[0]], !required, depth + 1) }.Where(x => x != null).ToArray() };
                if (node.Kind == "all" || node.Kind == "any") return new {
                    kind = required ? node.Kind : node.Kind == "all" ? "any" : "all", value = node.Value,
                    children = node.Inputs.Select(id => Walk(Nodes[id], required, depth + 1)).Where(x => x != null).ToArray() };
                return new { kind = node.Kind, node.Id, value = node.Value, required, symbol = node.Symbol, actual = node.Actual, requiredActual = node.Symbol == null ? (bool?)null : required != node.Negated, node.Reason };
            }
            return Walk(root, wanted, 0);
        }
    }
    internal static class LadV16Diagnostics
    {
        internal static object Diagnose(LadV16DiagnosticInput input)
        {
            if (input.Target == null || input.Snapshot == null || input.Snapshot.Length > 256) throw new ArgumentException("需要明确目标和至多 256 个布尔采样。");
            input.Target.Validate(); var document = new LadV16Document(input.Xml); document.RequireHash(input.ExpectedSha256);
            return Evaluate(input, document.AnalysisGraph());
        }

        internal static object Evaluate(LadV16DiagnosticInput input, LadV16Graph graph)
        {
            var values = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var sample in input.Snapshot)
            {
                if (sample == null) throw new ArgumentException("采样不能为 null。"); sample.Validate();
                string key = sample.Key(graph.BlockId); if (values.ContainsKey(key)) throw new ArgumentException("采样包含重复符号。"); values.Add(key, sample.Value);
            }
            var evaluation = new LadV16Evaluator(values); evaluation.Require(input.Target, graph.BlockId);
            string target = input.Target.Key(graph.BlockId);
            var writers = graph.Writers.Where(w => StringComparer.OrdinalIgnoreCase.Equals(w.Key, target)).ToArray();
            if (writers.Length > 32) throw new ArgumentException("目标超过 32 个写入点，请缩小诊断范围。");
            var rows = writers.Select(writer => {
                var condition = evaluation.Input(writer.Network, writer.Reference.PartUid, "in");
                bool negated = writer.Network.Parts[writer.Reference.PartUid].Elements(LadV16Document.Flg + "Negated").Any();
                bool? written = writer.Reference.Instruction == "Coil" && condition.Value.HasValue ? condition.Value.Value != negated : (bool?)null;
                return new { writer.Reference.NetworkId, writer.Reference.PartUid, instruction = writer.Reference.Instruction, condition = condition.Value, writtenValue = written,
                    negated, evidenceRoot = condition.Id, unmet = writer.Reference.Instruction == "Coil" ? evaluation.Unmet(condition, !negated) : null };
            }).ToArray();
            var missing = evaluation.Required.Where(s => !values.ContainsKey(s.Key)).Select(s => s.Value).ToArray();
            bool? actual = values.TryGetValue(target, out bool current) ? current : (bool?)null;
            var issues = graph.Issues.Concat(evaluation.Issues).Distinct().ToArray();
            string status = issues.Length != 0 ? "unsupported_context" : rows.Length == 0 ? "no_writer" : rows.Length > 1 ? "multiple_writers"
                : rows[0].instruction != "Coil" ? "history_required" : missing.Length != 0 || rows[0].writtenValue == null ? "unknown"
                : actual != rows[0].writtenValue ? "condition_disagrees" : actual == true ? "active" : "blocked";
            var summaries = new Dictionary<string, string> {
                ["unsupported_context"] = "存在未解释的指令、寻址或能流；已知条件仍返回，但不判定输出原因。",
                ["no_writer"] = "提供的块中未找到明确写入点，须核对其他块及外部映射。", ["multiple_writers"] = "目标有多处写入，须核对扫描顺序与实际活动网络。",
                ["history_required"] = "置位/复位或其他有状态写入需要执行历史，不能只用一次采样判断。", ["unknown"] = "缺少采样或条件未知。",
                ["condition_disagrees"] = "采样输出与静态条件不一致，须核对版本、采样时机和其他写入。", ["active"] = "采样与已知条件均为真；不据此判断机械状态。",
                ["blocked"] = "按所提供程序和采样，输出成立条件未满足；all 为全部满足，any 为任一路满足。" };
            return new { readOnly = true, sourceSha256 = graph.SourceSha256, snapshotSha256 = TextListDocument.Hash(JsonSerializer.Serialize(input.Snapshot, ExtensionWire.Options)),
                target = input.Target, actual, status, summary = summaries[status], writers = rows,
                evidence = evaluation.Nodes.Values.OrderBy(n => n.Id, StringComparer.Ordinal).ToArray(), requiredSymbols = evaluation.Required.Values.ToArray(), missingSymbols = missing,
                analysisComplete = issues.Length == 0, samplingComplete = missing.Length == 0, blindSpots = issues, runtimeVerified = false, nativeCompileVerified = false, programMatchVerified = false,
                scope = "仅解释所提供的一个 LAD 块和非原子布尔采样；不执行扫描、不写输入、不核对实际装载程序或硬件。" };
        }
        internal static object Trace(LadV16TraceInput input)
        {
            if (input.Target == null || input.MaxDepth < 1 || input.MaxDepth > 16 || input.MaxItems < 1 || input.MaxItems > 200) throw new ArgumentException("需要明确目标、1..16 层深度和 1..200 条明细。");
            input.Target.Validate(); var document = new LadV16Document(input.Xml); document.RequireHash(input.ExpectedSha256);
            var graph = document.AnalysisGraph(); string target = input.Target.Key(graph.BlockId);
            var sites = graph.References.Where(r => StringComparer.OrdinalIgnoreCase.Equals(r.Symbol.Key(graph.BlockId), target)).ToArray();
            var found = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase); var queue = new Queue<(string Key, int Depth)>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { target }; queue.Enqueue((target, 0)); bool depthLimited = false;
            while (queue.Count != 0)
            {
                var next = queue.Dequeue();
                foreach (var writer in graph.Writers.Where(w => StringComparer.OrdinalIgnoreCase.Equals(w.Key, next.Key)))
                    foreach (var read in graph.Reads(writer))
                    {
                        string key = read.Symbol.Key(graph.BlockId);
                        if (visited.Contains(key)) continue;
                        if (next.Depth >= input.MaxDepth) { depthLimited = true; continue; }
                        visited.Add(key); found[key] = new { symbol = read.Symbol, depth = next.Depth + 1, read.NetworkId, read.PartUid, certainty = "static_candidate" };
                        queue.Enqueue((key, next.Depth + 1));
                    }
            }
            return new { readOnly = true, sourceSha256 = graph.SourceSha256, target = input.Target,
                sites = sites.Take(input.MaxItems).ToArray(), totalSites = sites.Length,
                dependencies = found.Values.Take(input.MaxItems).ToArray(), totalDependencies = found.Count, depthLimited,
                truncated = sites.Length > input.MaxItems || found.Count > input.MaxItems, analysisComplete = !graph.Issues.Any() && !depthLimited,
                blindSpots = graph.Issues.Distinct().ToArray(), runtimeVerified = false, nativeCompileVerified = false,
                scope = "所提供块的静态引用；每个写入点保守关联同一网络的已知读取，不证明运行顺序或完整工程依赖。" };
        }
    }
}
