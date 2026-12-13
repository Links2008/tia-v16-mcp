using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Analysis;

namespace SiemensMCPServer.Extensions
{
    internal static class LadV16Impact
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static LadV16Graph[] Models(LadV16BlockInput[] blocks)
        {
            if (blocks == null || blocks.Length > 64 || blocks.Any(b => b == null || string.IsNullOrWhiteSpace(b.Id) || b.Id.Length > 256 || b.Id.Any(char.IsControl)))
                throw new ArgumentException("每版最多 64 个块，块 ID 必须明确且不超过 256 字符。");
            if (blocks.Select(b => b.Id).Distinct(Names).Count() != blocks.Length) throw new ArgumentException("块 ID 不能重复。");
            return blocks.Select(b => new LadV16Document(b.Xml).AnalysisGraph(b.Id)).ToArray();
        }
        private static string Version(LadV16Graph[] models) => TextListDocument.Hash(JsonSerializer.Serialize(models.OrderBy(m => m.BlockId, Names)
            .Select(m => new { id = m.BlockId, sha256 = m.SourceSha256 }), ExtensionWire.Options));
        private static Dictionary<string, string> Signatures(IEnumerable<LadV16Graph> models) => models.SelectMany(m => m.Writers)
            .GroupBy(w => w.Key, Names).ToDictionary(g => g.Key, g => string.Join("\n", g.Select(w => w.Signature).OrderBy(s => s, StringComparer.Ordinal)), Names);
        private static string CodeSignature(IEnumerable<LadV16Graph> models) => TextListDocument.Hash(string.Join("\n", models.OrderBy(m => m.BlockId, Names)
            .Select(m => m.BlockId + ":" + m.HeaderSignature + ":" + string.Join("\n", m.Networks.Select(n => n.Signature)))));
        internal static string[]? AddressParts(string address)
        {
            if (string.IsNullOrEmpty(address) || address.Length > 4096) return null;
            var parts = new List<string>(); int index = 0;
            while (index < address.Length)
            {
                var text = new StringBuilder();
                if (address[index] == '"')
                {
                    index++; bool closed = false;
                    while (index < address.Length)
                    {
                        char c = address[index++];
                        if (c != '"') { text.Append(c); continue; }
                        if (index < address.Length && address[index] == '"') { text.Append('"'); index++; }
                        else { closed = true; break; }
                    }
                    if (!closed) return null;
                }
                else
                {
                    while (index < address.Length && address[index] != '.') text.Append(address[index++]);
                    if (text.Length == 0 || !(char.IsLetter(text[0]) || text[0] == '_') || text.ToString().Any(c => !(char.IsLetterOrDigit(c) || c == '_'))) return null;
                }
                if (text.Length == 0 || text.Length > 128 || text.ToString().Any(char.IsControl) || parts.Count == 32) return null;
                parts.Add(text.ToString());
                if (index == address.Length) break;
                if (address[index++] != '.' || index == address.Length) return null;
            }
            return parts.ToArray();
        }
        internal static object Compare(LadV16ImpactInput input)
        {
            if (string.IsNullOrWhiteSpace(input.ControllerId) || input.ControllerId.Length > 256 || input.ControllerId.Any(char.IsControl)
                || input.Offset < 0 || input.Offset > 1000000 || input.MaxItems < 1 || input.MaxItems > 200) throw new ArgumentException("需要明确控制器 ID、有效 offset 和 1..200 条明细。");
            var before = Models(input.Before); var after = Models(input.After);
            if (before.Length + after.Length == 0) throw new ArgumentException("至少提供一版 LAD 块。");
            var all = before.Concat(after).ToArray(); var oldSignatures = Signatures(before); var newSignatures = Signatures(after);
            var symbols = all.SelectMany(m => m.References).GroupBy(r => r.Symbol.Key(r.BlockId), Names).ToDictionary(g => g.Key, g => g.First(), Names);
            if (symbols.Count > 4096) throw new ArgumentException("已知符号超过 4096，请缩小比较范围。");
            bool changed = CodeSignature(before) != CodeSignature(after);
            var changedWrites = oldSignatures.Keys.Concat(newSignatures.Keys).Distinct(Names).Where(key =>
                !oldSignatures.TryGetValue(key, out var oldValue) || !newSignatures.TryGetValue(key, out var newValue) || oldValue != newValue).ToArray();
            var issues = all.SelectMany(m => m.Issues.Select(i => m.BlockId + ":" + i)).Distinct().ToArray();
            var edges = new Dictionary<string, HashSet<string>>(Names);
            foreach (var model in all)
                foreach (var writer in model.Writers)
                    foreach (var read in model.Reads(writer))
                    {
                        string key = read.Symbol.Key(read.BlockId);
                        if (!edges.TryGetValue(key, out var targets)) edges[key] = targets = new HashSet<string>(Names);
                        targets.Add(writer.Key);
                    }
            var reasons = changedWrites.ToDictionary(k => k, k => "changed_writer", Names);
            var parents = new Dictionary<string, string>(Names);
            if (changed && issues.Length != 0)
                foreach (string key in symbols.Keys) if (!reasons.ContainsKey(key)) reasons[key] = "conservative_unknown_context";
            var queue = new Queue<string>(reasons.Keys);
            while (queue.Count != 0)
            {
                string key = queue.Dequeue();
                if (!edges.TryGetValue(key, out var next)) continue;
                foreach (string target in next) if (!reasons.ContainsKey(target)) { reasons[target] = "depends_on"; parents[target] = key; queue.Enqueue(target); }
            }
            object Display(string key) => new { symbol = symbols[key].Symbol,
                blockId = symbols[key].Symbol.Scope == "LocalVariable" ? symbols[key].BlockId : "", reason = reasons.TryGetValue(key, out var why) ? why : "changed_writer",
                dependsOn = parents.TryGetValue(key, out var parent) ? symbols[parent].Symbol : null };
            var affected = reasons.Keys.OrderBy(k => k, Names).ToArray();
            var hmiRows = new List<object>(); var hmiIssues = new List<string>(); string? hmiHash = null;
            if (input.Hmi != null)
            {
                var hmi = HmiReferenceAnalyzer.Analyze(input.Hmi); hmiHash = hmi.AnalysisSha256;
                hmiIssues.AddRange(hmi.Diagnostics.Select(d => d.Code + ":" + d.ResourcePath));
                hmiIssues.AddRange(hmi.ExportFailures); hmiIssues.AddRange(hmi.UnsupportedResources);
                if (!hmi.ExportReportedComplete) hmiIssues.Add("提供的 HMI 导出未声明完整");
                foreach (var reference in hmi.References)
                {
                    if (reference.ControllerId.Length == 0 && reference.LinkType == "Tag") { hmiIssues.Add("未确定控制器映射: " + reference.ResourcePath); continue; }
                    if (!Names.Equals(reference.ControllerId, input.ControllerId)) continue;
                    var components = AddressParts(reference.ControllerAddress);
                    if (components == null) { hmiIssues.Add("未解析 HMI 地址: " + reference.ControllerAddress); continue; }
                    var symbol = new LadV16Symbol { Components = components };
                    if (!reasons.ContainsKey(symbol.Key(""))) continue;
                    hmiRows.Add(new { reference.HmiId, reference.ResourcePath, reference.ControlName, reference.OwnerName, reference.XPath,
                        reference.ReferenceText, plcSymbol = symbol, bindingStatus = reference.Status, certainty = "declared_static_candidate", nativeBindingVerified = false });
                    if (reference.Status != "valid") hmiIssues.Add("绑定仍需核验: " + reference.Status + ":" + reference.ResourcePath);
                }
            }
            var recommendations = new List<object>();
            if (changed) recommendations.Add(new { kind = "plc", status = "recommended", executed = false, checks = new[] { "触发与禁止条件真值组合", "停止、故障、复位及恢复后状态", "原生编译和完整工程交叉引用" } });
            if (changed && (input.Hmi == null || hmiRows.Count != 0 || hmiIssues.Count != 0)) recommendations.Add(new { kind = "hmi", status = "recommended", executed = false,
                checks = new[] { "受影响画面与控件的显示、操作许可和反馈", "变量类型、连接对象及实际绑定", "未提供或动态引用的人工核对" } });
            if (changed && issues.Length != 0) recommendations.Add(new { kind = "unknown_context", status = "recommended", executed = false, checks = new[] { "未知调用、寻址及有状态指令的完整复测" } });
            string beforeHash = Version(before), afterHash = Version(after);
            return new { readOnly = true, controllerId = input.ControllerId, beforeSha256 = beforeHash, afterSha256 = afterHash,
                codeChanged = changed, metadataOnly = !changed && beforeHash != afterHash,
                changedWrites = changedWrites.OrderBy(k => k, Names).Skip(input.Offset).Take(input.MaxItems).Select(Display).ToArray(), totalChangedWrites = changedWrites.Length,
                affectedSymbols = affected.Skip(input.Offset).Take(input.MaxItems).Select(Display).ToArray(), totalAffectedSymbols = affected.Length,
                offset = input.Offset, nextOffset = Math.Min(Math.Max(affected.Length, hmiRows.Count), input.Offset + input.MaxItems),
                hasMore = Math.Max(affected.Length, hmiRows.Count) > input.Offset + input.MaxItems, truncated = Math.Max(affected.Length, hmiRows.Count) > input.Offset + input.MaxItems,
                hmiAnalyzed = input.Hmi != null, hmiAnalysisStatus = input.Hmi == null ? "not_provided" : hmiIssues.Count == 0 ? "provided_static_scope" : "partial",
                hmiAnalysisSha256 = hmiHash, affectedHmi = hmiRows.Skip(input.Offset).Take(input.MaxItems).ToArray(), totalAffectedHmi = hmiRows.Count,
                hmiTruncated = hmiRows.Count > input.Offset + input.MaxItems, hmiBlindSpots = hmiIssues.Distinct().Take(100).ToArray(),
                analysisComplete = issues.Length == 0, blindSpots = issues.Take(100).ToArray(), retestRecommendations = recommendations,
                runtimeVerified = false, nativeCompileVerified = false, externalMappingsVerified = false,
                scope = "仅比较提供的 LAD 块；按网络读写建立保守依赖，含变更前后关系。HMI 只关联显式控制器映射和可解析符号；不是语义等价、在线程序匹配或复测通过证明。" };
        }
    }
}
