using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SiemensMCPServer.Mcp
{
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    internal sealed class EngineeringBatchItem
    {
        [System.Text.Json.Serialization.JsonRequired] public string Family { get; set; } = "";
        [System.Text.Json.Serialization.JsonRequired] public string Action { get; set; } = "";
        [System.Text.Json.Serialization.JsonRequired] public string TargetId { get; set; } = "";
        [System.Text.Json.Serialization.JsonRequired] public string Path { get; set; } = "";
        [System.Text.Json.Serialization.JsonRequired] public string ExpectedFingerprint { get; set; } = "";
        public EngineeringEdit[]? Edits { get; set; }
        public string SourceDirectory { get; set; } = "";
        public bool Overwrite { get; set; }
    }
    internal interface IEngineeringBackend
    {
        EngineeringSnapshot ReadEngineering(string targetId, string path);
        void ValidateCreation(EngineeringSnapshot state, string type, CreationArgument[] args);
        object ExportEngineering(string targetId, string path, string directory, bool requireComplete);
        object ValidateImport(EngineeringPlan plan);
        object ApplyEngineering(EngineeringPlan plan);
    }
    internal sealed class EngineeringPlan
    {
        public string Action { get; set; } = "";
        public EngineeringSnapshot Before { get; set; } = null!;
        public EngineeringSnapshot? Candidate { get; set; }
        public string NativeType { get; set; } = "";
        public CreationArgument[] Arguments { get; set; } = Array.Empty<CreationArgument>();
        public bool Overwrite { get; set; }
        public string Directory { get; set; } = "";
        public string BaselineHash { get; set; } = "";
        public string? SourceBlock { get; set; }
        public int? SourceBlockNumber { get; set; }
        public string? SourceInventory { get; set; }
        public string? SingleTargetName { get; set; }
        public string[]? DeclaredSourceTargets { get; set; }
        public SourcePlacement? Placement { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public object? OriginalSource { get; set; }
    }
    internal sealed class EngineeringWorkflow
    {
        private readonly IEngineeringBackend backend;
        private readonly string root;
        private readonly PreviewPolicy policy;
        private readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();
        internal bool ContainsPlan(string id) => pending.ContainsKey(id);
        internal object PreviewBatch(EngineeringBatchItem[] items, Func<EngineeringBatchItem, object> preview)
        {
            if (items == null || items.Length == 0 || items.Length > 32) throw new ArgumentException("批量预览需要 1..32 项。");
            string request = JsonSerializer.Serialize(items, JsonDefaults.Options);
            if (Encoding.UTF8.GetByteCount(request) > 4 * 1024 * 1024) throw new ArgumentException("批量请求超过 4 MiB。");
            foreach (var item in items)
            {
                if (item == null || !new[] { "plc", "hmi" }.Contains(item.Family) || !new[] { "edit", "import", "bundle" }.Contains(item.Action)
                    || string.IsNullOrWhiteSpace(item.TargetId) || item.TargetId.Length > 1024 || item.TargetId.Any(char.IsControl)
                    || item.Path == null || item.Path.Length > 4096 || item.Path.Any(char.IsControl) || item.SourceDirectory == null
                    || item.ExpectedFingerprint == null || item.ExpectedFingerprint.Length != 64 || item.ExpectedFingerprint.Any(c => "0123456789abcdef".IndexOf(c) < 0))
                    throw new ArgumentException("批次含无效系列、操作、目标、路径或指纹。");
                if (item.Action == "edit" ? item.Edits == null || item.Edits.Length == 0 || item.SourceDirectory.Length != 0 || item.Overwrite
                    : item.Edits != null || !Path.IsPathRooted(item.SourceDirectory)) throw new ArgumentException("编辑只接受 edits；导入只接受绝对 sourceDirectory 和显式 overwrite。");
            }
            string Canonical(string path) => string.Join("/", path.Split('/').Select(Uri.UnescapeDataString));
            bool Within(string a, string b) => b.Length == 0 || a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(b + "/", StringComparison.OrdinalIgnoreCase);
            for (int i = 0; i < items.Length; i++) for (int j = 0; j < i; j++)
            {
                string a = Canonical(items[i].Path), b = Canonical(items[j].Path);
                bool Graphics(EngineeringBatchItem item, string path) => item.Family == "hmi" && (path.Length == 0 && item.Action == "bundle"
                    || path.Equals("$projectGraphics", StringComparison.OrdinalIgnoreCase) || path.StartsWith("$projectGraphics/", StringComparison.OrdinalIgnoreCase));
                bool shared = Graphics(items[i], a) && Graphics(items[j], b);
                if ((shared || items[i].TargetId.Equals(items[j].TargetId, StringComparison.OrdinalIgnoreCase)) && (Within(a,b) || Within(b,a)))
                    throw new ArgumentException("批次含重复、别名或父子重叠目标；请合并为一个已审查的包。");
            }
            var existing = new HashSet<string>(pending.Keys, StringComparer.Ordinal);
            string batchId = Guid.NewGuid().ToString("N"), directory = Path.Combine(root, "batches", batchId);
            Directory.CreateDirectory(directory); var reports = new List<JsonElement>(); int index = 0;
            try
            {
                long bytes = 0; int count = 0;
                foreach (var item in items)
                {
                    var report = JsonSerializer.SerializeToElement(preview(item), JsonDefaults.Options); reports.Add(report);
                    foreach (var file in report.GetProperty("files").EnumerateArray()) { bytes += file.GetProperty("bytes").GetInt64(); count++; }
                    if (bytes > 512L * 1024 * 1024 || count > 10000) throw new ArgumentException("批次合计超过 512 MiB 或 10000 个文件。");
                    index++;
                }
                foreach (var report in reports)
                {
                    if (!pending.TryGetValue(report.GetProperty("planId").GetString()!, out var item) || policy.Expired(item.Created, item.Expires))
                        throw new InvalidOperationException("批量准备期间计划已过期，请重新预览。");
                    VerifyCandidate(item, item.Hash);
                    var current = backend.ReadEngineering(item.Plan.Before.TargetId, item.Plan.Before.Path);
                    if (current.Errors.Length != 0 || current.Fingerprint != item.Plan.Before.Fingerprint) throw new InvalidOperationException("批量准备期间工程已变化，请重新读取。");
                }
                var review = new { batchId, requests = items, plans = reports, projectChanged = false, projectSaved = false,
                    batchApplyAvailable = false, compileRequired = true, crossItemBindingsVerified = false,
                    scope = "逐项复用既有预览；不是跨 PLC/HMI 事务或最终绑定证明。应用必须逐项授权并重新校验，前项应用可能使后项失效。" };
                string json = JsonSerializer.Serialize(review, JsonDefaults.Options);
                if (Encoding.UTF8.GetByteCount(json) > 4 * 1024 * 1024) throw new ArgumentException("统一预览超过 4 MiB，请拆分批次。");
                string hash = TextListDocument.Hash(json);
                File.WriteAllText(Path.Combine(directory, "review.json"), json, new UTF8Encoding(false));
                return new { batchId, batchSha256 = hash, plans = reports, itemCount = reports.Count, projectChanged = false, projectSaved = false,
                    batchApplyAvailable = false, crossItemBindingsVerified = false, compileRequired = true, artifactDirectory = directory, review.scope };
            }
            catch (Exception error)
            {
                // 同一会话队列内仅本批能新增计划；保留用户已有计划和失败文件证据。
                foreach (string id in pending.Keys.Where(id => !existing.Contains(id)).ToArray()) pending.Remove(id);
                File.WriteAllText(Path.Combine(directory, "failed.json"), JsonSerializer.Serialize(new { completedItems = index, error = error.GetBaseException().Message, batchPlansRevoked = true }, JsonDefaults.Options), new UTF8Encoding(false));
                throw;
            }
        }
        public EngineeringWorkflow(IEngineeringBackend backend, string root, Func<SafeguardSettings>? settings = null, Func<DateTime>? utcNow = null) { this.backend = backend; this.root = root; policy = new PreviewPolicy(settings, utcNow); }
        public object Preview(string action, string targetId, string path, string fingerprint, EngineeringEdit[]? edits = null,
            string nativeType = "", CreationArgument[]? arguments = null, string sourceDirectory = "", bool overwrite = false,
            Action<EngineeringPlan, string>? exportBefore = null, SourcePlacement? placement = null, string? singleTargetName = null)
        {
            policy.RequireCapacity(pending, item => item.Created, item => item.Expires);
            var before = backend.ReadEngineering(targetId, path);
            if (before.Fingerprint != fingerprint) throw new InvalidOperationException("Object changed; read it again.");
            if (before.Errors.Length != 0) throw new InvalidOperationException("Object inspection is incomplete: " + string.Join("; ", before.Errors));
            if (placement != null && action != "source") throw new ArgumentException("Placement requires a source plan.");
            var plan = new EngineeringPlan { Action = action, Before = before, NativeType = nativeType, Arguments = arguments ?? Array.Empty<CreationArgument>(), Overwrite = overwrite, Placement = placement, SingleTargetName = singleTargetName };
            switch (action)
            {
                case "edit": plan.Candidate = before.Edit(edits!); break;
                case "create": backend.ValidateCreation(before, nativeType, plan.Arguments); break;
                case "delete": if (!before.CanDelete) throw new InvalidOperationException("This object cannot be deleted."); break;
                case "import": if (!before.CanImport) throw new NotSupportedException("This object has no supported native import."); break;
                case "bundle": TransferBundle.Read(sourceDirectory); break;
                case "source": PlcSourceFiles.Read(sourceDirectory); break;
                default: throw new ArgumentException("Unknown engineering action.");
            }
            string id = Guid.NewGuid().ToString("N");
            plan.Directory = Path.Combine(root, id); Directory.CreateDirectory(plan.Directory);
            object? importOperations = null;
            object? dbReinitRisk = null;
            if (HasFiles(action))
            {
                string candidateFiles = Path.Combine(plan.Directory, "candidate-files");
                TransferFiles.Copy(sourceDirectory, candidateFiles);
                importOperations = backend.ValidateImport(plan);
                string baseline = Path.Combine(plan.Directory, "before-export");
                if (exportBefore != null) exportBefore(plan, baseline);
                else backend.ExportEngineering(targetId, path, baseline, requireComplete: true);
                plan.BaselineHash = TransferFiles.SemanticHash(baseline);
                dbReinitRisk = SafetyGuard.AnalyzeDbReinitRisk(baseline, candidateFiles);
            }
            if (action == "delete")
            {
                backend.ExportEngineering(targetId, path, Path.Combine(plan.Directory, "before-export"), requireComplete: true);
                plan.BaselineHash = TransferFiles.SemanticHash(Path.Combine(plan.Directory, "before-export"));
            }
            // Exact plan bytes and the staged file inventory are bound together. Apply uses the in-memory plan.
            string json = JsonSerializer.Serialize(plan, JsonDefaults.Options);
            File.WriteAllText(Path.Combine(plan.Directory, "candidate.json"), json, new UTF8Encoding(false));
            var files = HasFiles(action) ? TransferFiles.Inventory(Path.Combine(plan.Directory, "candidate-files")) : Array.Empty<TransferFile>();
            string hash = TextListDocument.Hash(json + "\n" + TransferFiles.Hash(files));
            var item = new Pending { Plan = plan, Hash = hash, Created = policy.Now, Expires = policy.Expires };
            var report = new { planId = id, action, targetId, path, candidateSha256 = hash, beforeFingerprint = before.Fingerprint,
                changes = edits, nativeType, arguments = plan.Arguments, overwrite, files, importOperations, dbReinitRisk, artifactDirectory = plan.Directory, sourceBlock = plan.SourceBlock,
                sourceOptions = plan.Placement,
                nativeImportScope = placement != null ? "Generate the reviewed declaration in the selected group. Check sourceOptions for external source replacement or removal."
                    : action == "source" ? "Offline native source generation. May replace the blocks declared in the reviewed source; retains the external source in the project."
                    : HasFiles(action) ? "Native resource import. Unified directory imports can replace the entire exported composition. Review all candidate files and native scope." : null,
                expiresUtc = item.Expires, projectSaved = false, nativeWriteAcceptance = "pending" };
            File.WriteAllText(Path.Combine(plan.Directory, "preview.json"), JsonSerializer.Serialize(report, JsonDefaults.Options), new UTF8Encoding(false));
            pending.Add(id, item); return report;
        }
        public object Apply(string id, string hash)
        {
            if (!pending.TryGetValue(id, out var item)) throw new InvalidOperationException("Unknown or already attempted engineering plan.");
            if (policy.Expired(item.Created, item.Expires)) { pending.Remove(id); throw new InvalidOperationException("Preview expired."); }
            var plan = item.Plan;
            var guards = policy.Current;
            if (!guards.AllowApply) throw new InvalidOperationException("Apply is disabled in Safeguards.");
            if (plan.Action == "delete" && !guards.AllowDelete) throw new InvalidOperationException("Delete is disabled in Safeguards.");
            if (plan.Placement != null && (plan.Placement.ReplaceExistingSource || plan.Placement.CleanupSourceAfterGenerate) && !guards.AllowDelete)
                throw new InvalidOperationException("External source deletion is disabled in Safeguards.");
            if (plan.Overwrite && !guards.AllowOverwrite) throw new InvalidOperationException("Overwrite is disabled in Safeguards.");
            if (plan.Action == "source" && PlcSourceFiles.Read(Path.Combine(plan.Directory, "candidate-files")).AllowBlockReplacement && !guards.AllowSourceReplacement)
                throw new InvalidOperationException("PLC source block replacement is disabled in Safeguards.");
            VerifyCandidate(item, hash);
            pending.Remove(id);
            string log = Path.Combine(plan.Directory, "apply.json");
            File.WriteAllText(log, "{\"state\":\"started\",\"projectSaved\":false}", new UTF8Encoding(false));
            try
            {
                object nativeResult = backend.ApplyEngineering(plan);
                var result = new { planId = id, state = "applied", nativeResult, projectSaved = false, compileRequired = true, artifactDirectory = plan.Directory };
                File.WriteAllText(log, JsonSerializer.Serialize(result, JsonDefaults.Options), new UTF8Encoding(false)); return result;
            }
            catch (Exception ex)
            {
                File.WriteAllText(log, JsonSerializer.Serialize(new { state = "failed", error = ex.GetBaseException().Message, projectSaved = false, inspectCurrentTargetBeforeRetry = true }, JsonDefaults.Options), new UTF8Encoding(false)); throw;
            }
        }
        private sealed class Pending { public EngineeringPlan Plan = null!; public string Hash = ""; public DateTime Created, Expires; }
        private static void VerifyCandidate(Pending item, string hash)
        {
            var plan = item.Plan;
            string json = File.ReadAllText(Path.Combine(plan.Directory, "candidate.json"), Encoding.UTF8);
            var files = HasFiles(plan.Action) ? TransferFiles.Inventory(Path.Combine(plan.Directory, "candidate-files")) : Array.Empty<TransferFile>();
            if (hash != item.Hash || TextListDocument.Hash(json + "\n" + TransferFiles.Hash(files)) != hash
                || TextListDocument.Hash(File.ReadAllBytes(Path.Combine(plan.Directory, "candidate.json"))) != TextListDocument.Hash(JsonSerializer.Serialize(plan, JsonDefaults.Options)))
                throw new InvalidOperationException("Plan or staged files changed; preview again.");
        }
        private static bool HasFiles(string action) => action == "import" || action == "bundle" || action == "source";
    }
}
