using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 面向超大型 TIA Portal V16 工程（10 MiB+ / 数百至上千资源）的分片增量静态交叉引用索引与影响面引擎。
    /// 通过将整仓 XML 拆分为多批中小帧（建议 <= 512 KiB）或单文件分片投递，彻底规避离线 4 MiB 单次上限与
    /// net48 > 1 MiB 单帧读取退化，并支持全仓延迟 HMI 联结、毫秒级多维查询、调用链 BFS 影响面分析与健康度画像。
    /// 纯内存只读、无文件系统访问、受严格会话/容量/TTL 边界保护。
    /// </summary>
    internal static class LadV16CrossReferenceSession
    {
        internal const int MaxSessions = 16;
        internal const int MaxResourcesPerSession = 2048;
        internal const int MaxPlcRowsPerSession = 500000;
        internal const long MaxTotalXmlCharsPerSession = 256L * 1024 * 1024;
        internal const int MaxGlobalPlcRows = 1500000;
        internal const long MaxGlobalXmlChars = 512L * 1024 * 1024;
        internal const int MaxChunkedFileChars = 16 * 1024 * 1024;
        internal const int MaxChunkedFileNodes = 500000;
        internal const int MaxChunksPerFile = 128;
        internal const int MaxPendingChunkUploads = 4;
        private const int MaxUnresolvedUploads = 16;
        internal static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan PendingChunkTtl = TimeSpan.FromMinutes(5);

        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
        private static readonly Regex ObNamePattern = new Regex(@"\AOB[0-9]+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Sha256Pattern = new Regex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);

        private static readonly object StoreLock = new object();
        private static readonly Dictionary<string, IndexSession> Sessions = new Dictionary<string, IndexSession>(StringComparer.Ordinal);

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class SessionInput
        {
            [JsonRequired] public string Action { get; set; } = "";
            public string SessionId { get; set; } = "";
            public long? ExpectedRevision { get; set; }
            public LadV16CrossReferences.Mapping[]? Mappings { get; set; }
            public string[]? SkippedProtected { get; set; }
            public LadV16CrossReferences.Resource[]? Resources { get; set; }
            // ingest_chunk / remove
            public string DeviceId { get; set; } = "";
            public string Path { get; set; } = "";
            public int ChunkIndex { get; set; }
            public int TotalChunks { get; set; }
            public string Data { get; set; } = "";
            public string ExpectedSha256 { get; set; } = "";
            // query / impact / summary
            public string Symbol { get; set; } = "";
            public bool Exact { get; set; }
            public string Block { get; set; } = "";
            public string Access { get; set; } = "";
            public string Language { get; set; } = "";
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 100;
            public int MaxDepth { get; set; } = 3;
            public int MaxNodes { get; set; } = 100;
            public int TopN { get; set; } = 20;
        }

        private sealed class PendingChunkBuffer
        {
            public string DeviceId = "";
            public string Path = "";
            public int TotalChunks;
            public string ExpectedSha256 = "";
            public string?[] Parts = Array.Empty<string?>();
            public int Received;
            public int TotalChars;
            public DateTime LastUpdateUtc = DateTime.UtcNow;
        }

        private sealed class CallEdge
        {
            public string PlcId = "";
            public string Path = "";
            public string Caller = "";
            public string Callee = "";
            public string Network = "";
            public string Language = "";
            public string Scope = "";
        }

        private sealed class CompiledView
        {
            public long Revision;
            public List<LadV16CrossReferences.XrefRow> AllRows = new List<LadV16CrossReferences.XrefRow>();
            public List<LadV16CrossReferences.XrefRow> HmiRows = new List<LadV16CrossReferences.XrefRow>();
            public Dictionary<string, List<LadV16CrossReferences.XrefRow>> RowsByRootSymbol = new Dictionary<string, List<LadV16CrossReferences.XrefRow>>(Names);
            public Dictionary<string, List<LadV16CrossReferences.XrefRow>> RowsByBlock = new Dictionary<string, List<LadV16CrossReferences.XrefRow>>(Names);
            public HashSet<string> Limitations = new HashSet<string>(Names);
            public Dictionary<string, List<CallEdge>> CallersByCallee = new Dictionary<string, List<CallEdge>>(Names);
            public Dictionary<string, List<CallEdge>> CalleesByCaller = new Dictionary<string, List<CallEdge>>(Names);
            public HashSet<string> DeclaredBlocks = new HashSet<string>(Names);
            public HashSet<string> ObBlocks = new HashSet<string>(Names);
        }

        private sealed class IndexSession
        {
            public string Id = "";
            public long Revision = 1;
            public long HmiRevision = 1;
            public long CachedHmiRevision = -1;
            public HmiAnalysisReport? CachedHmiReport;
            public DateTime LastAccessUtc = DateTime.UtcNow;
            public Dictionary<string, string> Mappings = new Dictionary<string, string>(Names);
            public HashSet<string> SkippedProtected = new HashSet<string>(Names);
            public Dictionary<string, LadV16CrossReferences.ParsedResource> Resources = new Dictionary<string, LadV16CrossReferences.ParsedResource>(Names);
            public Dictionary<string, PendingChunkBuffer> PendingChunks = new Dictionary<string, PendingChunkBuffer>(Names);
            // Keep only identity and status after failure. The last indexed version remains readable,
            // but consumers must not consider it confirmed until a retry or explicit cancellation.
            public Dictionary<string, (string DeviceId, string Path, string Reason)> Interrupted =
                new Dictionary<string, (string, string, string)>(Names);
            public int TotalPlcRows;
            public long TotalXmlChars;
            public CompiledView? CachedView;

            public void Touch() => LastAccessUtc = DateTime.UtcNow;
            public void Invalidate(bool hmiChanged = false)
            {
                Revision++;
                CachedView = null;
                if (hmiChanged) { HmiRevision++; CachedHmiReport = null; CachedHmiRevision = -1; }
            }
        }

        /// <summary>
        /// 供 production_safety_audit_v16 与 io_table_audit_v16 直接复用千块级会话已解析资源（零重复解析，突破单次 4 MiB / 256 资源上限）。
        /// </summary>
        internal static bool TrySnapshotSession(
            string? sessionId,
            out List<LadV16CrossReferences.ParsedResource> parsedResources,
            out Dictionary<string, string> mappings,
            out string[] limitations)
        {
            limitations = Array.Empty<string>();
            parsedResources = new List<LadV16CrossReferences.ParsedResource>();
            mappings = new Dictionary<string, string>(Names);
            if (string.IsNullOrWhiteSpace(sessionId)) return false;
            lock (StoreLock)
            {
                PruneExpiredLocked();
                if (!Sessions.TryGetValue(sessionId!.Trim(), out var session)) return false;
                session.Touch();
                parsedResources.AddRange(session.Resources.Values);
                limitations = SnapshotLimitations(session);
                foreach (var kv in session.Mappings) mappings[kv.Key] = kv.Value;
                return true;
            }
        }

        // Staged parts must not silently count as an up-to-date complete file.
        private static string[] SnapshotLimitations(IndexSession session) =>
            session.SkippedProtected.Select(path => path + ":protected")
                .Concat(session.PendingChunks.Values.Select(part => part.DeviceId + "/" + part.Path + ":pending_upload"))
                .Concat(session.Interrupted.Values.Select(part => part.DeviceId + "/" + part.Path + ":" + part.Reason))
                .OrderBy(value => value, StringComparer.Ordinal).ToArray();

        private static string[] CoverageGaps(IndexSession session, CompiledView view) =>
            SnapshotLimitations(session).Concat(view.Limitations).Distinct(Names).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        private static void InterruptUploadLocked(IndexSession session, string key, string reason)
        {
            var part = session.PendingChunks[key];
            session.PendingChunks.Remove(key);
            session.Interrupted[key] = (part.DeviceId, part.Path, reason);
        }

        private static object[] InterruptedUploads(IndexSession session) =>
            session.Interrupted.Values.Select(p => new { p.DeviceId, p.Path, p.Reason,
                indexed = session.Resources.ContainsKey(p.DeviceId + "\n" + p.Path),
                recovery = "Resend the complete export or use cancel_upload to keep the previous index."
            }).ToArray();

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "create", "ingest", "ingest_chunk", "cancel_upload", "remove", "query", "impact", "summary", "close" } },
                    sessionId = new { type = "string", maxLength = 64 },
                    expectedRevision = new { type = "integer", minimum = 1,
                        description = "Optional committed revision guard. Use the previous revision when paging query results. If stale, restart at offset 0." },
                    mappings = new
                    {
                        type = "array", maxItems = 256,
                        items = new
                        {
                            type = "object", additionalProperties = false,
                            required = new[] { "hmiId", "connection", "plcId" },
                            properties = new { hmiId = name, connection = name, plcId = name }
                        }
                    },
                    skippedProtected = new { type = "array", items = name, maxItems = 1024 },
                    resources = new
                    {
                        type = "array", minItems = 1, maxItems = 256,
                        items = new
                        {
                            type = "object", additionalProperties = false,
                            required = new[] { "deviceId", "path", "xml" },
                            properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } }
                        }
                    },
                    deviceId = new { type = "string", maxLength = 512 },
                    path = new { type = "string", maxLength = 512 },
                    chunkIndex = new { type = "integer", minimum = 0, maximum = MaxChunksPerFile - 1,
                        description = "Required for ingest_chunk, zero-based. Check summary for missingChunks and interruptedUploads. Resend after failure or use cancel_upload to keep the last indexed version." },
                    totalChunks = new { type = "integer", minimum = 1, maximum = MaxChunksPerFile },
                    data = new { type = "string", maxLength = 2097152 },
                    expectedSha256 = new { type = "string", maxLength = 64 },
                    symbol = new { type = "string", maxLength = 512 },
                    exact = new { type = "boolean" },
                    block = new { type = "string", maxLength = 512 },
                    access = new { type = "string", maxLength = 32 },
                    language = new { type = "string", maxLength = 32 },
                    offset = new { type = "integer", minimum = 0 },
                    maxItems = new { type = "integer", minimum = 1, maximum = 200 },
                    maxDepth = new { type = "integer", minimum = 1, maximum = 8 },
                    maxNodes = new { type = "integer", minimum = 1, maximum = 200 },
                    topN = new { type = "integer", minimum = 1, maximum = 50 }
                }
            };
        }

        /// <summary>
        /// 仅用于单元测试重置静态会话表，避免测试间残留状态。
        /// </summary>
        internal static void ClearForTests()
        {
            lock (StoreLock) Sessions.Clear();
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<SessionInput>(args);
            input.SessionId = (input.SessionId ?? "").Trim();
            if (input.Action == "ingest_chunk" && !args.TryGetProperty("chunkIndex", out _))
                throw new ArgumentException("ingest_chunk requires a zero-based chunkIndex.");
            if (input.Action == "create" && input.ExpectedRevision.HasValue)
                throw new ArgumentException("expectedRevision requires an existing session.");
            if (input.Action != "ingest" && input.Resources != null)
                throw new ArgumentException("Supply resources only with action='ingest' after creating the session.");
            if (input.Action != "create" && input.Action != "ingest" && (input.Mappings != null || input.SkippedProtected != null))
                throw new ArgumentException("Supply mappings and skippedProtected with action='create' or 'ingest'.");
            if (string.IsNullOrWhiteSpace(input.Action))
                throw new ArgumentException("Supply action: create, ingest, ingest_chunk, cancel_upload, remove, query, impact, summary, or close.");

            // 将重型 XML 解析与 SHA-256 移出全局锁外执行，避免单会话解析阻塞其他并发会话。
            if (input.Action == "ingest") return IngestConcurrent(input);
            if (input.Action == "ingest_chunk") return IngestChunkConcurrent(input);

            lock (StoreLock)
            {
                PruneExpiredLocked();
                switch (input.Action)
                {
                    case "create": return CreateLocked(input);
                    case "cancel_upload": return CancelUploadLocked(input);
                    case "remove": return RemoveLocked(input);
                    case "query": return QueryLocked(input);
                    case "impact": return ImpactLocked(input);
                    case "summary": return SummaryLocked(input);
                    case "close": return CloseLocked(input);
                    default: throw new ArgumentException("Unknown xref_session_v16 action: " + input.Action);
                }
            }
        }

        private static void PruneExpiredLocked()
        {
            DateTime now = DateTime.UtcNow;
            DateTime cutoff = now - SessionTtl;
            DateTime chunkCutoff = now - PendingChunkTtl;
            foreach (var id in Sessions.Where(p => p.Value.LastAccessUtc < cutoff).Select(p => p.Key).ToArray())
                Sessions.Remove(id);
            foreach (var session in Sessions.Values)
            {
                if (session.PendingChunks.Count == 0) continue;
                foreach (var k in session.PendingChunks.Where(p => p.Value.LastUpdateUtc < chunkCutoff).Select(p => p.Key).ToArray())
                    InterruptUploadLocked(session, k, "expired_upload");
            }
        }

        private static void EnforceGlobalBudgetLocked(int incomingRows, long incomingChars)
        {
            // Never evict an unrelated active session, even on a rejected batch.
            long rows = Sessions.Values.Sum(s => (long)s.TotalPlcRows) + incomingRows;
            long chars = Sessions.Values.Sum(s => s.TotalXmlChars + s.PendingChunks.Values.Sum(c => (long)c.TotalChars)) + incomingChars;
            if (rows > MaxGlobalPlcRows || chars > MaxGlobalXmlChars)
                throw new InvalidOperationException("Global cross-reference session memory budget exceeded. Close unused sessions first (action='close').");
        }

        private static IndexSession RequireSessionLocked(SessionInput input)
        {
            if (string.IsNullOrWhiteSpace(input.SessionId) || !Sessions.TryGetValue(input.SessionId, out var session))
                throw new InvalidOperationException("Cross-reference session not found or expired. Call action='create' and ingest the original exports again.");
            if (input.ExpectedRevision.HasValue && input.ExpectedRevision.Value != session.Revision)
                throw new InvalidOperationException($"Stale expectedRevision {input.ExpectedRevision}. Current revision is {session.Revision}. Read summary and restart paging at offset 0.");
            session.Touch();
            return session;
        }

        private static void MergeMappingsAndSkipped(IndexSession session, LadV16CrossReferences.Mapping[]? mappings, string[]? skipped)
        {
            // Validate a complete tentative copy. A bad final row must not
            // modify a mapping, the revision, or an already cached query.
            var changes = LadV16CrossReferences.MergeMappings(mappings ?? Array.Empty<LadV16CrossReferences.Mapping>());
            var nextMappings = new Dictionary<string, string>(session.Mappings, Names);
            foreach (var change in changes) nextMappings[change.Key] = change.Value;
            if (nextMappings.Count > 512) throw new ArgumentException("Session mapping limit (512) exceeded.");
            var nextSkipped = new HashSet<string>(session.SkippedProtected, Names);
            if (skipped != null)
            {
                if (skipped.Length > 1024) throw new ArgumentException("Too many skippedProtected items.");
                foreach (var path in skipped)
                {
                    if (!LadV16CrossReferences.Valid(path)) throw new ArgumentException("Invalid skippedProtected entry.");
                    nextSkipped.Add(path);
                }
                if (nextSkipped.Count > 2048) throw new ArgumentException("Session skippedProtected limit (2048) exceeded.");
            }
            if (nextSkipped.Count == session.SkippedProtected.Count &&
                changes.All(change => session.Mappings.TryGetValue(change.Key, out var old) && Names.Equals(old, change.Value))) return;
            session.Mappings = nextMappings;
            session.SkippedProtected = nextSkipped;
            session.Invalidate();
        }

        private static JsonElement CreateLocked(SessionInput input)
        {
            var session = new IndexSession { Id = Guid.NewGuid().ToString("N") };
            MergeMappingsAndSkipped(session, input.Mappings, input.SkippedProtected);
            if (Sessions.Count >= MaxSessions)
                throw new InvalidOperationException($"Cross-reference session limit ({MaxSessions}) reached. Close an unused session (action='close') before creating another.");
            Sessions.Add(session.Id, session);
            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                expiresUtc = session.LastAccessUtc + SessionTtl,
                mappingsCount = session.Mappings.Count,
                skippedProtectedCount = session.SkippedProtected.Count,
                limits = new
                {
                    maxSessions = MaxSessions, idleMinutes = SessionTtl.TotalMinutes, chunkIdleMinutes = PendingChunkTtl.TotalMinutes,
                    maxResources = MaxResourcesPerSession,
                    maxPlcRows = MaxPlcRowsPerSession,
                    maxTotalXmlMiB = MaxTotalXmlCharsPerSession / (1024 * 1024),
                    maxChunkedFileMiB = MaxChunkedFileChars / (1024 * 1024),
                    recommendedBatchKiB = 512
                },
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }

        /// <summary>
        /// 并发友好且原子化的批量入库：在锁外完成参数校验、SHA-256 与 XML 解析，在短锁内预检全部配额并一次性原子提交。
        /// </summary>
        private static JsonElement IngestConcurrent(SessionInput input)
        {
            if (input.Resources == null || input.Resources.Length < 1 || input.Resources.Length > 256)
                throw new ArgumentException("Supply 1..256 resources per ingest batch.");

            var seen = new HashSet<string>(Names);
            int batchChars = 0;
            var preparedMeta = new List<(string key, LadV16CrossReferences.Resource res, string sha)>(input.Resources.Length);
            foreach (var r in input.Resources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path) || r.Xml == null)
                    throw new ArgumentException("Each resource requires valid deviceId, path and xml.");
                string key = r.DeviceId + "\n" + r.Path;
                if (!seen.Add(key))
                    throw new ArgumentException("Duplicate deviceId/path in the same ingest batch: " + r.Path);
                if ((batchChars += r.Xml.Length) > 4194304)
                    throw new ArgumentException("Single ingest batch exceeds 4 MiB; split into smaller batches or use ingest_chunk.");
                preparedMeta.Add((key, r, TextListDocument.Hash(r.Xml)));
            }

            var originals = new Dictionary<string, LadV16CrossReferences.ParsedResource?>(Names);
            var needParse = new List<(string key, LadV16CrossReferences.Resource res, string sha)>();
            lock (StoreLock)
            {
                PruneExpiredLocked();
                var session = RequireSessionLocked(input);
                foreach (var item in preparedMeta)
                {
                    if (session.PendingChunks.ContainsKey(item.key))
                        throw new InvalidOperationException("Pending upload: " + item.res.Path + ". Finish it or use action='cancel_upload' first.");
                    session.Resources.TryGetValue(item.key, out var existing);
                    originals.Add(item.key, existing);
                    if (existing?.Sha256 != item.sha) needParse.Add(item);
                }
            }

            var parsedMap = new Dictionary<string, LadV16CrossReferences.ParsedResource>(Names);
            foreach (var item in needParse)
            {
                int nodeCounter = 0;
                parsedMap[item.key] = LadV16CrossReferences.ParseResource(item.res, 4194304, 150000, ref nodeCounter, precomputedSha256: item.sha);
            }

            lock (StoreLock)
            {
                PruneExpiredLocked();
                var session = RequireSessionLocked(input);

                int nextResourceCount = session.Resources.Count;
                int deltaRows = 0;
                long deltaChars = 0;
                var toCommit = new List<(string key, LadV16CrossReferences.ParsedResource parsed, bool isNew)>();
                int unchanged = 0;

                foreach (var item in preparedMeta)
                {
                    bool exists = session.Resources.TryGetValue(item.key, out var existing);
                    if (session.PendingChunks.ContainsKey(item.key))
                        throw new InvalidOperationException("Upload started during ingest: " + item.res.Path + ". Check summary before resubmitting.");
                    if (exists && existing!.Sha256 == item.sha)
                    {
                        unchanged++;
                        continue;
                    }
                    if (!ReferenceEquals(existing, originals[item.key]))
                        throw new InvalidOperationException("Resource changed during ingest: " + item.res.Path + ". Check summary before resubmitting.");
                    var parsed = parsedMap[item.key];
                    if (!exists) nextResourceCount++;
                    deltaRows += parsed.PlcRows.Count - (existing?.PlcRows.Count ?? 0);
                    deltaChars += parsed.XmlChars - (existing?.XmlChars ?? 0);
                    toCommit.Add((item.key, parsed, !exists));
                }

                if (nextResourceCount > MaxResourcesPerSession)
                    throw new InvalidOperationException("Session resource limit (" + MaxResourcesPerSession + ") exceeded.");
                if (session.TotalPlcRows + deltaRows > MaxPlcRowsPerSession)
                    throw new InvalidOperationException("Session indexed row limit (" + MaxPlcRowsPerSession + ") exceeded.");
                if (session.TotalXmlChars + deltaChars > MaxTotalXmlCharsPerSession)
                    throw new InvalidOperationException("Session total XML size limit (256 MiB) exceeded.");
                EnforceGlobalBudgetLocked(Math.Max(0, deltaRows), Math.Max(0L, deltaChars));

                MergeMappingsAndSkipped(session, input.Mappings, input.SkippedProtected);
                foreach (var item in preparedMeta) session.Interrupted.Remove(item.key);
                int added = 0, updated = 0;
                bool hmiChanged = false;
                var gaps = new HashSet<string>(Names);
                foreach (var c in toCommit)
                {
                    if (c.parsed.IsHmi || (session.Resources.TryGetValue(c.key, out var prevRes) && prevRes.IsHmi))
                        hmiChanged = true;
                    session.Resources[c.key] = c.parsed;
                    if (c.isNew) added++; else updated++;
                    foreach (var g in c.parsed.Limitations) gaps.Add(g);
                }
                if (toCommit.Count > 0)
                {
                    session.TotalPlcRows += deltaRows;
                    session.TotalXmlChars += deltaChars;
                    session.Invalidate(hmiChanged);
                }

                int hmiCount = session.Resources.Values.Count(x => x.IsHmi);
                return ExtensionWire.Json(new
                {
                    sessionId = session.Id,
                    revision = session.Revision,
                    added, updated, unchanged,
                    totalResources = session.Resources.Count,
                    totalPlcRows = session.TotalPlcRows,
                    totalHmiResources = hmiCount,
                    totalXmlChars = session.TotalXmlChars,
                    batchLimitations = gaps.OrderBy(x => x, StringComparer.Ordinal).Take(50).ToArray(),
                    batchLimitationCount = gaps.Count,
                    staticAnalysisOnly = true,
                    nativeCrossReference = false,
                    projectChanged = false
                });
            }
        }

        private static JsonElement IngestChunkConcurrent(SessionInput input)
        {
            if (!LadV16CrossReferences.Valid(input.DeviceId) || !LadV16CrossReferences.Valid(input.Path))
                throw new ArgumentException("ingest_chunk requires valid deviceId and path.");
            if (input.TotalChunks < 1 || input.TotalChunks > MaxChunksPerFile)
                throw new ArgumentException("totalChunks must be 1.." + MaxChunksPerFile + ".");
            if (input.ChunkIndex < 0 || input.ChunkIndex >= input.TotalChunks)
                throw new ArgumentException("chunkIndex out of range.");
            if (string.IsNullOrEmpty(input.Data) || input.Data.Length > 2 * 1024 * 1024)
                throw new ArgumentException("Each chunk data must be 1..2097152 characters.");
            if (!string.IsNullOrEmpty(input.ExpectedSha256) && !Sha256Pattern.IsMatch(input.ExpectedSha256))
                throw new ArgumentException("expectedSha256 must be a 64-character hex SHA-256.");

            string key = input.DeviceId + "\n" + input.Path;
            PendingChunkBuffer completedBuf;

            lock (StoreLock)
            {
                PruneExpiredLocked();
                var session = RequireSessionLocked(input);
                if (!session.PendingChunks.TryGetValue(key, out var buf))
                {
                    if (!session.Interrupted.ContainsKey(key) && session.Interrupted.Count + session.PendingChunks.Count >= MaxUnresolvedUploads)
                        throw new InvalidOperationException("Check summary.interruptedUploads and retry or cancel interrupted uploads first.");
                    if (session.PendingChunks.Count >= MaxPendingChunkUploads)
                        throw new InvalidOperationException("Too many concurrent incomplete chunked uploads (max " + MaxPendingChunkUploads + ").");
                    EnforceGlobalBudgetLocked(0, input.Data.Length);
                    buf = new PendingChunkBuffer
                    {
                        DeviceId = input.DeviceId,
                        Path = input.Path,
                        TotalChunks = input.TotalChunks,
                        ExpectedSha256 = input.ExpectedSha256 ?? "",
                        Parts = new string?[input.TotalChunks],
                        LastUpdateUtc = DateTime.UtcNow
                    };
                    session.Interrupted.Remove(key);
                    session.PendingChunks.Add(key, buf);
                }
                else
                {
                    if (buf.TotalChunks != input.TotalChunks)
                        throw new ArgumentException("totalChunks differs from earlier chunks for the same resource.");
                    if (!string.IsNullOrEmpty(input.ExpectedSha256) && !string.IsNullOrEmpty(buf.ExpectedSha256) &&
                        !string.Equals(buf.ExpectedSha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("expectedSha256 differs from earlier chunks.");
                    if (buf.Parts[input.ChunkIndex] != null)
                        throw new ArgumentException("Duplicate chunkIndex " + input.ChunkIndex + ".");
                    EnforceGlobalBudgetLocked(0, input.Data.Length);
                }

                if (buf.TotalChars + input.Data.Length > MaxChunkedFileChars)
                {
                    InterruptUploadLocked(session, key, "failed_upload");
                    throw new ArgumentException("Reassembled XML exceeds the 16 MiB chunked file limit.");
                }
                if (string.IsNullOrEmpty(buf.ExpectedSha256) && !string.IsNullOrEmpty(input.ExpectedSha256))
                    buf.ExpectedSha256 = input.ExpectedSha256;
                buf.Parts[input.ChunkIndex] = input.Data;
                buf.Received++;
                buf.TotalChars += input.Data.Length;
                buf.LastUpdateUtc = DateTime.UtcNow;

                if (buf.Received < buf.TotalChunks)
                {
                    return ExtensionWire.Json(new
                    {
                        sessionId = session.Id,
                        revision = session.Revision,
                        completed = false,
                        deviceId = input.DeviceId,
                        path = input.Path,
                        receivedChunks = buf.Received,
                        totalChunks = buf.TotalChunks,
                        missingChunks = Enumerable.Range(0, buf.TotalChunks).Where(i => buf.Parts[i] == null).ToArray(),
                        expiresUtc = buf.LastUpdateUtc + PendingChunkTtl,
                        staticAnalysisOnly = true,
                        nativeCrossReference = false,
                        projectChanged = false
                    });
                }

                // Keep this exact buffer registered until the parse commits. A
                // concurrent cancel/remove must never resurrect an older export.
                completedBuf = buf;
            }
            try { return CommitUpload(input, key, completedBuf); }
            finally
            {
                lock (StoreLock)
                {
                    if (Sessions.TryGetValue(input.SessionId, out var session) &&
                        session.PendingChunks.TryGetValue(key, out var current) && ReferenceEquals(current, completedBuf))
                        InterruptUploadLocked(session, key, "failed_upload");
                }
            }
        }

        private static JsonElement CommitUpload(SessionInput input, string key, PendingChunkBuffer completedBuf)
        {
            var sb = new StringBuilder(completedBuf.TotalChars);
            for (int i = 0; i < completedBuf.TotalChunks; i++) sb.Append(completedBuf.Parts[i]);
            string fullXml = sb.ToString();
            string actualSha = TextListDocument.Hash(fullXml);
            if (!string.IsNullOrEmpty(completedBuf.ExpectedSha256) &&
                !string.Equals(actualSha, completedBuf.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Reassembled XML SHA-256 mismatch. The upload was discarded. Check the complete XML and restart with all chunks.");

            var resource = new LadV16CrossReferences.Resource { DeviceId = completedBuf.DeviceId, Path = completedBuf.Path, Xml = fullXml };
            int chunkNodeCounter = 0;
            var parsed = LadV16CrossReferences.ParseResource(resource, MaxChunkedFileChars, MaxChunkedFileNodes, ref chunkNodeCounter, precomputedSha256: actualSha);

            lock (StoreLock)
            {
                PruneExpiredLocked();
                var session = RequireSessionLocked(input);
                if (!session.PendingChunks.TryGetValue(key, out var current) || !ReferenceEquals(current, completedBuf))
                    throw new InvalidOperationException("Upload canceled or expired before indexing. No resource was replaced.");
                bool exists = session.Resources.TryGetValue(key, out var existing);
                string status;
                if (exists && existing!.Sha256 == actualSha)
                {
                    status = "unchanged";
                }
                else
                {
                    if (!exists && session.Resources.Count >= MaxResourcesPerSession)
                        throw new InvalidOperationException("Session resource limit (" + MaxResourcesPerSession + ") exceeded.");
                    int deltaRows = parsed.PlcRows.Count - (existing?.PlcRows.Count ?? 0);
                    long deltaChars = parsed.XmlChars - (existing?.XmlChars ?? 0);
                    if (session.TotalPlcRows + deltaRows > MaxPlcRowsPerSession)
                        throw new InvalidOperationException("Session indexed row limit (" + MaxPlcRowsPerSession + ") exceeded.");
                    if (session.TotalXmlChars + deltaChars > MaxTotalXmlCharsPerSession)
                        throw new InvalidOperationException("Session total XML size limit (256 MiB) exceeded.");
                    // All characters are still counted in PendingChunks until the swap below.
                    EnforceGlobalBudgetLocked(Math.Max(0, deltaRows), 0);
                    bool hmiChanged = parsed.IsHmi || (exists && existing!.IsHmi);
                    session.Resources[key] = parsed;
                    session.TotalPlcRows += deltaRows;
                    session.TotalXmlChars += deltaChars;
                    session.Invalidate(hmiChanged);
                    status = exists ? "updated" : "added";
                }
                session.PendingChunks.Remove(key);
                return ExtensionWire.Json(new
                {
                    sessionId = session.Id,
                    revision = session.Revision,
                    completed = true,
                    status,
                    deviceId = completedBuf.DeviceId,
                    path = completedBuf.Path,
                    sha256 = actualSha,
                    xmlChars = fullXml.Length,
                    resourceRows = parsed.PlcRows.Count,
                    totalResources = session.Resources.Count,
                    totalPlcRows = session.TotalPlcRows,
                    batchLimitations = parsed.Limitations.OrderBy(x => x, StringComparer.Ordinal).Take(50).ToArray(),
                    staticAnalysisOnly = true,
                    nativeCrossReference = false,
                    projectChanged = false
                });
            }
        }

        private static JsonElement CancelUploadLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input);
            if (!LadV16CrossReferences.Valid(input.DeviceId) || !LadV16CrossReferences.Valid(input.Path))
                throw new ArgumentException("cancel_upload requires valid deviceId and path.");
            string key = input.DeviceId + "\n" + input.Path;
            return ExtensionWire.Json(new
            {
                sessionId = session.Id, revision = session.Revision,
                canceled = session.PendingChunks.Remove(key) || session.Interrupted.Remove(key), indexed = session.Resources.ContainsKey(key),
                input.DeviceId, input.Path, staticAnalysisOnly = true, nativeCrossReference = false, projectChanged = false
            });
        }

        private static JsonElement RemoveLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input);
            if (!LadV16CrossReferences.Valid(input.DeviceId) || !LadV16CrossReferences.Valid(input.Path))
                throw new ArgumentException("remove requires valid deviceId and path.");
            string key = input.DeviceId + "\n" + input.Path;
            bool removed = false;
            if (session.Resources.TryGetValue(key, out var existing))
            {
                session.Resources.Remove(key);
                session.TotalPlcRows -= existing.PlcRows.Count;
                session.TotalXmlChars -= existing.XmlChars;
                session.Invalidate(existing.IsHmi);
                removed = true;
            }
            bool canceled = session.PendingChunks.Remove(key) || session.Interrupted.Remove(key);
            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                removed, canceled,
                totalResources = session.Resources.Count,
                totalPlcRows = session.TotalPlcRows,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }

        private static object[] PendingUploads(IndexSession session) =>
            session.PendingChunks.Values.Select(p => new
            {
                p.DeviceId, p.Path, receivedChunks = p.Received, p.TotalChunks,
                missingChunks = Enumerable.Range(0, p.TotalChunks).Where(i => p.Parts[i] == null).ToArray(),
                expiresUtc = p.LastUpdateUtc + PendingChunkTtl
            }).ToArray();

        private static string ExtractRootSymbol(string? symbol)
        {
            if (string.IsNullOrEmpty(symbol)) return "";
            int dot = symbol!.IndexOf('.');
            int brk = symbol.IndexOf('[');
            int cut = dot >= 0 && brk >= 0 ? Math.Min(dot, brk) : (dot >= 0 ? dot : brk);
            return cut > 0 ? symbol.Substring(0, cut) : symbol;
        }

        private static void IndexRow(CompiledView view, LadV16CrossReferences.XrefRow row)
        {
            if (!string.IsNullOrEmpty(row.Block))
            {
                if (!view.RowsByBlock.TryGetValue(row.Block, out var bList))
                    view.RowsByBlock[row.Block] = bList = new List<LadV16CrossReferences.XrefRow>();
                bList.Add(row);
            }

            void AddRoot(string? raw, HashSet<string> dedup)
            {
                string root = ExtractRootSymbol(raw);
                if (root.Length == 0 || !dedup.Add(root)) return;
                if (!view.RowsByRootSymbol.TryGetValue(root, out var rList))
                    view.RowsByRootSymbol[root] = rList = new List<LadV16CrossReferences.XrefRow>();
                rList.Add(row);
            }

            var seenRoots = new HashSet<string>(Names);
            AddRoot(row.Symbol, seenRoots);
            if (!row.IsHmi && row.Address.Length != 0) AddRoot(row.Address, seenRoots);
            if (row.IsHmi)
            {
                AddRoot(row.Tag, seenRoots);
                if (row.ControllerSymbol.Length != 0) AddRoot(row.ControllerSymbol, seenRoots);
            }
        }

        /// <summary>
        /// 按会话 revision 延迟编译全仓视图（合并 PLC 行 + 缓存 HMI 分析复用 + 倒排索引 + 正反向调用图），同 revision 下多次查询零重算。
        /// </summary>
        private static CompiledView EnsureCompiledView(IndexSession session)
        {
            if (session.CachedView != null && session.CachedView.Revision == session.Revision)
                return session.CachedView;

            var view = new CompiledView { Revision = session.Revision };
            var hmiInputs = new List<HmiResourceInput>();
            var declarations = new List<(string plc, string name, string address, string dataType)>();

            foreach (var res in session.Resources.Values)
            {
                foreach (var gap in res.Limitations) view.Limitations.Add(gap);
                if (res.IsHmi && res.HmiInput != null)
                {
                    hmiInputs.Add(res.HmiInput);
                    continue;
                }
                if (!string.IsNullOrEmpty(res.BlockName) && res.Kind != "PlcWatchTable" && res.Kind != "PlcTagTable")
                {
                    string blockKey = res.DeviceId + "\n" + res.BlockName;
                    view.DeclaredBlocks.Add(blockKey);
                    if (res.Kind == "OB" || ObNamePattern.IsMatch(res.BlockName))
                        view.ObBlocks.Add(blockKey);
                }
                declarations.AddRange(res.Declarations);
                foreach (var row in res.PlcRows)
                {
                    view.AllRows.Add(row);
                    IndexRow(view, row);
                    if (row.Access == "call" && (row.Scope == "block" || row.Scope == "instruction") &&
                        !string.IsNullOrEmpty(row.Block) && !string.IsNullOrEmpty(row.Symbol))
                    {
                        var edge = new CallEdge
                        {
                            PlcId = row.PlcId, Path = row.Path, Caller = row.Block, Callee = row.Symbol,
                            Network = row.Network, Language = row.Language, Scope = row.Scope
                        };
                        string calleeKey = row.PlcId + "\n" + row.Symbol;
                        if (!view.CallersByCallee.TryGetValue(calleeKey, out var callerList))
                            view.CallersByCallee.Add(calleeKey, callerList = new List<CallEdge>());
                        callerList.Add(edge);

                        string callerKey = row.PlcId + "\n" + row.Block;
                        if (!view.CalleesByCaller.TryGetValue(callerKey, out var calleeList))
                            view.CalleesByCaller.Add(callerKey, calleeList = new List<CallEdge>());
                        calleeList.Add(edge);
                    }
                }
            }

            if (hmiInputs.Count > 0)
            {
                if (session.CachedHmiReport == null || session.CachedHmiRevision != session.HmiRevision)
                {
                    session.CachedHmiReport = HmiReferenceAnalyzer.Analyze(new HmiAnalysisInput { Resources = hmiInputs.ToArray() });
                    session.CachedHmiRevision = session.HmiRevision;
                }
                view.HmiRows = LadV16CrossReferences.ResolveHmiBindingsFromReport(session.CachedHmiReport, declarations, session.Mappings, view.Limitations);
                foreach (var hRow in view.HmiRows)
                {
                    view.AllRows.Add(hRow);
                    IndexRow(view, hRow);
                }
            }
            else
            {
                session.CachedHmiReport = null;
                session.CachedHmiRevision = session.HmiRevision;
            }
            session.CachedView = view;
            return view;
        }

        private static bool RowMatchesSymbol(LadV16CrossReferences.XrefRow row, string filter, bool exact)
        {
            if (string.IsNullOrEmpty(filter)) return true;
            if (LadV16CrossReferences.MatchesSymbol(filter, row.Symbol, exact)) return true;
            if (!row.IsHmi && row.Address.Length != 0 && LadV16CrossReferences.MatchesSymbol(filter, row.Address, exact)) return true;
            if (row.IsHmi)
            {
                if (LadV16CrossReferences.MatchesSymbol(filter, row.Tag, exact)) return true;
                if (row.ControllerSymbol.Length != 0 && LadV16CrossReferences.MatchesSymbol(filter, row.ControllerSymbol, exact)) return true;
            }
            return false;
        }

        private static IReadOnlyList<LadV16CrossReferences.XrefRow> SelectCandidateRows(CompiledView view, string symbol, string block)
        {
            IReadOnlyList<LadV16CrossReferences.XrefRow>? symCandidates = null;
            if (!string.IsNullOrEmpty(symbol))
            {
                string root = ExtractRootSymbol(symbol);
                symCandidates = view.RowsByRootSymbol.TryGetValue(root, out var list)
                    ? (IReadOnlyList<LadV16CrossReferences.XrefRow>)list
                    : Array.Empty<LadV16CrossReferences.XrefRow>();
            }
            IReadOnlyList<LadV16CrossReferences.XrefRow>? blockCandidates = null;
            if (!string.IsNullOrEmpty(block))
            {
                blockCandidates = view.RowsByBlock.TryGetValue(block, out var list)
                    ? (IReadOnlyList<LadV16CrossReferences.XrefRow>)list
                    : Array.Empty<LadV16CrossReferences.XrefRow>();
            }
            if (symCandidates != null && blockCandidates != null)
                return symCandidates.Count <= blockCandidates.Count ? symCandidates : blockCandidates;
            return symCandidates ?? blockCandidates ?? view.AllRows;
        }

        private static JsonElement QueryLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input);
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 200)
                throw new ArgumentException("offset must be >= 0 and maxItems must be 1..200.");
            var view = EnsureCompiledView(session);
            var coverageGaps = CoverageGaps(session, view);

            // 倒排索引筛选 + 仅对当前分页窗口 [offset, offset + maxItems) 装箱匿名对象，彻底消除百万行全量分配
            var candidates = SelectCandidateRows(view, input.Symbol, input.Block);
            var pageItems = new List<object>(Math.Min(input.MaxItems, candidates.Count));
            int totalMatched = 0;
            long endExclusive = (long)input.Offset + input.MaxItems;
            for (int i = 0; i < candidates.Count; i++)
            {
                var row = candidates[i];
                if (!RowMatchesSymbol(row, input.Symbol, input.Exact)) continue;
                if (!string.IsNullOrEmpty(input.DeviceId) &&
                    !Names.Equals(row.PlcId, input.DeviceId) && !Names.Equals(row.HmiId, input.DeviceId)) continue;
                if (!string.IsNullOrEmpty(input.Block) && !Names.Equals(row.Block, input.Block)) continue;
                if (!string.IsNullOrEmpty(input.Access) && !Names.Equals(row.Access, input.Access)) continue;
                if (!string.IsNullOrEmpty(input.Language) && !Names.Equals(row.Language, input.Language)) continue;
                if (totalMatched >= input.Offset && totalMatched < endExclusive)
                    pageItems.Add(row.ToWireObject());
                totalMatched++;
            }

            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                complete = false,
                projectChanged = false,
                resources = session.Resources.Count,
                totalIndexedRows = view.AllRows.Count,
                hmiBindingCount = view.HmiRows.Count,
                skippedProtectedCount = session.SkippedProtected.Count,
                skippedProtected = session.SkippedProtected.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(),
                pendingUploads = PendingUploads(session), interruptedUploads = InterruptedUploads(session),
                limitations = coverageGaps.Take(100).ToArray(),
                limitationCount = coverageGaps.Length,
                page = new { total = totalMatched, offset = input.Offset, count = pageItems.Count, hasMore = endExclusive < totalMatched,
                    nextOffset = endExclusive < totalMatched ? (int?)endExclusive : null, items = pageItems.ToArray() },
                scope = "Session-indexed V16 exports only. Excludes protected code, scripts, indirect aliases and runtime state."
            });
        }

        private static JsonElement ImpactLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input);
            if (!LadV16CrossReferences.Valid(input.Symbol))
                throw new ArgumentException("impact requires a non-empty symbol or block name.");
            int maxDepth = input.MaxDepth < 1 || input.MaxDepth > 8 ? 3 : input.MaxDepth;
            int maxNodes = input.MaxNodes < 1 || input.MaxNodes > 200 ? 100 : input.MaxNodes;

            var view = EnsureCompiledView(session);
            var coverageGaps = CoverageGaps(session, view);
            int declarationCount = 0, writerCount = 0, readerCount = 0, typeUseCount = 0, bindingCount = 0, callCount = 0;
            bool graphTruncated = false, depthLimited = false;
            var declarations = new List<object>();
            var writers = new List<object>();
            var readers = new List<object>();
            var watches = new List<object>();
            int watchCount = 0;
            var typeUses = new List<object>();
            var hmiBindings = new List<object>();
            var directCalls = new List<object>();
            var seedBlocks = new HashSet<string>(Names);
            var affectedBlocks = new HashSet<string>(Names);
            var affectedTargets = new HashSet<string>(Names);
            bool reachesOb = false;

            // 若目标符号本身是某块名，将其作为调用链直接种子
            foreach (var blockKey in view.DeclaredBlocks)
            {
                int nl = blockKey.IndexOf('\n');
                string plc = blockKey.Substring(0, nl);
                string bName = blockKey.Substring(nl + 1);
                if (!string.IsNullOrEmpty(input.DeviceId) && !Names.Equals(plc, input.DeviceId)) continue;
                if (Names.Equals(bName, input.Symbol))
                {
                    seedBlocks.Add(blockKey);
                    affectedBlocks.Add(bName);
                    affectedTargets.Add(blockKey);
                    if (view.ObBlocks.Contains(blockKey)) reachesOb = true;
                }
            }

            foreach (var row in SelectCandidateRows(view, input.Symbol, ""))
            {
                if (!string.IsNullOrEmpty(input.DeviceId) &&
                    !Names.Equals(row.PlcId, input.DeviceId) && !Names.Equals(row.HmiId, input.DeviceId)) continue;
                if (!RowMatchesSymbol(row, input.Symbol, input.Exact)) continue;

                if (row.IsHmi)
                {
                    bindingCount++;
                    if (hmiBindings.Count < maxNodes) hmiBindings.Add(row.ToWireObject());
                    continue;
                }

                if (row.Access == "declaration")
                {
                    declarationCount++;
                    if (declarations.Count < maxNodes) declarations.Add(row.ToWireObject());
                }
                else if (row.Access == "watch")
                {
                    watchCount++;
                    if (watches.Count < maxNodes) watches.Add(row.ToWireObject());
                }
                else if (row.Access == "typeUse")
                {
                    typeUseCount++;
                    if (typeUses.Count < maxNodes) typeUses.Add(row.ToWireObject());
                    if (!string.IsNullOrEmpty(row.Block))
                    {
                        string bk = row.PlcId + "\n" + row.Block;
                        seedBlocks.Add(bk);
                        affectedBlocks.Add(row.Block);
                        affectedTargets.Add(bk);
                        if (view.ObBlocks.Contains(bk)) reachesOb = true;
                    }
                }
                else if (row.Access == "call")
                {
                    callCount++;
                    if (directCalls.Count < maxNodes) directCalls.Add(row.ToWireObject());
                    if (!string.IsNullOrEmpty(row.Block))
                    {
                        string bk = row.PlcId + "\n" + row.Block;
                        seedBlocks.Add(bk);
                        affectedBlocks.Add(row.Block);
                        affectedTargets.Add(bk);
                        if (view.ObBlocks.Contains(bk)) reachesOb = true;
                    }
                }
                else
                {
                    if (row.Access == "write" || row.Access == "readWrite")
                    {
                        writerCount++;
                        if (writers.Count < maxNodes) writers.Add(row.ToWireObject());
                    }
                    if (row.Access == "read" || row.Access == "readWrite")
                    {
                        readerCount++;
                        if (readers.Count < maxNodes) readers.Add(row.ToWireObject());
                    }
                    if (!string.IsNullOrEmpty(row.Block))
                    {
                        string bk = row.PlcId + "\n" + row.Block;
                        seedBlocks.Add(bk);
                        affectedBlocks.Add(row.Block);
                        affectedTargets.Add(bk);
                        if (view.ObBlocks.Contains(bk)) reachesOb = true;
                    }
                }
            }

            // 反向调用链 BFS：从种子块向上追溯到所有调用者（直至 OB 入口或 maxDepth）
            var callers = new List<object>();
            var visitedUp = new HashSet<string>(seedBlocks, Names);
            var seenUpEdges = new HashSet<string>(Names);
            var upQueue = new Queue<(string key, int depth)>();
            foreach (var s in seedBlocks) upQueue.Enqueue((s, 0));
            while (upQueue.Count > 0)
            {
                var (curr, depth) = upQueue.Dequeue();
                if (!view.CallersByCallee.TryGetValue(curr, out var incoming)) continue;
                if (depth >= maxDepth) { depthLimited = true; continue; }
                foreach (var edge in incoming)
                {
                    string edgeId = edge.PlcId + "\n" + edge.Path + "\n" + edge.Caller + "\n" + edge.Callee + "\n" + edge.Network;
                    if (!seenUpEdges.Add(edgeId)) continue;
                    if (callers.Count >= maxNodes) { graphTruncated = true; upQueue.Clear(); break; }
                    callers.Add(new { depth = depth + 1, plcId = edge.PlcId, caller = edge.Caller, callee = edge.Callee, path = edge.Path, network = edge.Network, language = edge.Language });
                    affectedBlocks.Add(edge.Caller);
                    string callerKey = edge.PlcId + "\n" + edge.Caller;
                    affectedTargets.Add(callerKey);
                    if (view.ObBlocks.Contains(callerKey)) reachesOb = true;
                    if (visitedUp.Add(callerKey)) upQueue.Enqueue((callerKey, depth + 1));
                }
            }

            // 正向调用链 BFS：从种子块向下追踪子块依赖
            var callees = new List<object>();
            var visitedDown = new HashSet<string>(seedBlocks, Names);
            var seenDownEdges = new HashSet<string>(Names);
            var downQueue = new Queue<(string key, int depth)>();
            foreach (var s in seedBlocks) downQueue.Enqueue((s, 0));
            while (downQueue.Count > 0)
            {
                var (curr, depth) = downQueue.Dequeue();
                if (!view.CalleesByCaller.TryGetValue(curr, out var outgoing)) continue;
                if (depth >= maxDepth) { depthLimited = true; continue; }
                foreach (var edge in outgoing)
                {
                    string edgeId = edge.PlcId + "\n" + edge.Path + "\n" + edge.Caller + "\n" + edge.Callee + "\n" + edge.Network;
                    if (!seenDownEdges.Add(edgeId)) continue;
                    if (callees.Count >= maxNodes) { graphTruncated = true; downQueue.Clear(); break; }
                    callees.Add(new { depth = depth + 1, plcId = edge.PlcId, caller = edge.Caller, callee = edge.Callee, path = edge.Path, network = edge.Network, language = edge.Language });
                    string calleeKey = edge.PlcId + "\n" + edge.Callee;
                    if (visitedDown.Add(calleeKey)) downQueue.Enqueue((calleeKey, depth + 1));
                }
            }

            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                symbol = input.Symbol,
                maxDepth,
                skippedProtectedCount = session.SkippedProtected.Count,
                reachesOb,
                maxNodes, graphTruncated, depthLimited,
                truncated = graphTruncated || affectedTargets.Count > maxNodes ||
                    new[] { declarationCount, writerCount, readerCount, typeUseCount, bindingCount, callCount, watchCount }.Any(n => n > maxNodes),
                affectedBlockCount = affectedTargets.Count,
                affectedBlockTargets = affectedTargets.OrderBy(key => key, StringComparer.Ordinal).Take(maxNodes)
                    .Select(key => new { plcId = key.Substring(0, key.IndexOf('\n')), block = key.Substring(key.IndexOf('\n') + 1) }).ToArray(),
                affectedBlocks = affectedBlocks.OrderBy(x => x, StringComparer.Ordinal).Take(maxNodes).ToArray(),
                counts = new
                {
                    declarations = declarationCount,
                    writers = writerCount,
                    readers = readerCount,
                    typeUses = typeUseCount,
                    watches = watchCount,
                    hmiBindings = bindingCount,
                    directCalls = callCount,
                    callerEdges = callers.Count,
                    calleeEdges = callees.Count
                },
                declarations,
                writers,
                readers,
                typeUses,
                watches,
                hmiBindings,
                directCalls,
                callers,
                callees,
                pendingUploads = PendingUploads(session), interruptedUploads = InterruptedUploads(session),
                limitations = coverageGaps.Take(50).ToArray(),
                limitationCount = coverageGaps.Length,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false,
                scope = "Static impact graph over session-indexed V16 exports. Excludes protected blocks, indirect pointers, HMI scripts and runtime state."
            });
        }

        private static JsonElement SummaryLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input);
            int topN = input.TopN < 1 || input.TopN > 50 ? 20 : input.TopN;
            var view = EnsureCompiledView(session);
            var coverageGaps = CoverageGaps(session, view);

            var byDevice = session.Resources.Values
                .GroupBy(r => r.DeviceId, Names)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count());
            var byResourceKind = session.Resources.Values
                .GroupBy(r => r.Kind, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count());
            var byLanguage = view.AllRows
                .GroupBy(r => r.Language, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count());
            var byAccess = view.AllRows
                .GroupBy(r => r.Access, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count());

            // 热点符号与多点写入（按 (PlcId, Symbol) 隔离统计并过滤 LocalVariable，防止多 PLC 同名或局部变量误报）
            var symbolStats = new Dictionary<string, (string deviceId, string block, string symbol, int total, int reads, int writes, int calls, int hmi)>(Names);
            var globalWriteSites = new Dictionary<string, (string plcId, string symbol, int writes, HashSet<string> sites)>(Names);
            var unresolvedCalls = new HashSet<string>(Names);

            foreach (var row in view.AllRows)
            {
                if (string.IsNullOrEmpty(row.Symbol)) continue;
                string deviceId = string.IsNullOrEmpty(row.PlcId) ? row.HmiId : row.PlcId;
                string localBlock = Names.Equals(row.Scope, "LocalVariable") ? row.Block : "";
                string statsKey = deviceId + "\n" + localBlock + "\n" + row.Symbol;
                if (!symbolStats.TryGetValue(statsKey, out var st))
                    st = (deviceId, localBlock, row.Symbol, 0, 0, 0, 0, 0);
                st.total++;
                if (row.Access == "read" || row.Access == "readWrite") st.reads++;
                if (row.Access == "write" || row.Access == "readWrite")
                {
                    st.writes++;
                    if (!string.Equals(row.Scope, "LocalVariable", StringComparison.OrdinalIgnoreCase))
                    {
                        string wKey = row.PlcId + "\n" + row.Symbol;
                        if (!globalWriteSites.TryGetValue(wKey, out var wst))
                            wst = (row.PlcId, row.Symbol, 0, new HashSet<string>(Names));
                        wst.writes++;
                        wst.sites.Add(row.PlcId + ":" + row.Block + "#" + row.Network);
                        globalWriteSites[wKey] = wst;
                    }
                }
                if (row.Access == "call")
                {
                    st.calls++;
                    if (row.Scope == "block" && !view.DeclaredBlocks.Contains(row.PlcId + "\n" + row.Symbol))
                        unresolvedCalls.Add(row.Symbol);
                }
                if (row.IsHmi) st.hmi++;
                symbolStats[statsKey] = st;
            }

            var topSymbols = symbolStats
                .OrderByDescending(p => p.Value.total)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(topN)
                .Select(p => new
                {
                    p.Value.deviceId, p.Value.block, p.Value.symbol,
                    total = p.Value.total,
                    reads = p.Value.reads,
                    writes = p.Value.writes,
                    calls = p.Value.calls,
                    hmiBindings = p.Value.hmi
                }).ToArray();

            var multiWriters = globalWriteSites.Values
                .Where(p => p.sites.Count >= 2)
                .OrderByDescending(p => p.sites.Count)
                .ThenByDescending(p => p.writes)
                .ThenBy(p => p.symbol, StringComparer.Ordinal)
                .Take(topN)
                .Select(p => new
                {
                    plcId = p.plcId,
                    symbol = p.symbol,
                    distinctWriteSites = p.sites.Count,
                    totalWrites = p.writes,
                    sampleSites = p.sites.OrderBy(x => x, StringComparer.Ordinal).Take(8).ToArray()
                }).ToArray();

            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                resourceCount = session.Resources.Count,
                plcRowCount = session.TotalPlcRows,
                hmiBindingCount = view.HmiRows.Count,
                totalIndexedRows = view.AllRows.Count,
                totalXmlChars = session.TotalXmlChars,
                byDevice,
                byResourceKind,
                byLanguage,
                byAccess,
                topSymbols,
                multiWriters,
                unresolvedCalls = unresolvedCalls.OrderBy(x => x, StringComparer.Ordinal).Take(50).ToArray(),
                unresolvedCallCount = unresolvedCalls.Count,
                skippedProtectedCount = session.SkippedProtected.Count,
                skippedProtected = session.SkippedProtected.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(),
                pendingUploads = PendingUploads(session), interruptedUploads = InterruptedUploads(session),
                limitations = coverageGaps.Take(100).ToArray(),
                limitationCount = coverageGaps.Length,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }

        private static JsonElement CloseLocked(SessionInput input)
        {
            if (string.IsNullOrWhiteSpace(input.SessionId))
                throw new ArgumentException("close requires sessionId.");
            if (input.ExpectedRevision.HasValue) RequireSessionLocked(input);
            bool removed = Sessions.Remove(input.SessionId);
            return ExtensionWire.Json(new
            {
                sessionId = input.SessionId,
                closed = removed,
                activeSessions = Sessions.Count,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }
    }
}
