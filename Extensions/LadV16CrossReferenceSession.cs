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
        internal const int MaxChunkedFileChars = 16 * 1024 * 1024;
        internal const int MaxChunkedFileNodes = 500000;
        internal const int MaxChunksPerFile = 128;
        internal const int MaxPendingChunkUploads = 4;
        internal static readonly TimeSpan SessionTtl = TimeSpan.FromMinutes(30);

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
            public DateTime LastAccessUtc = DateTime.UtcNow;
            public Dictionary<string, string> Mappings = new Dictionary<string, string>(Names);
            public HashSet<string> SkippedProtected = new HashSet<string>(Names);
            public Dictionary<string, LadV16CrossReferences.ParsedResource> Resources = new Dictionary<string, LadV16CrossReferences.ParsedResource>(Names);
            public Dictionary<string, PendingChunkBuffer> PendingChunks = new Dictionary<string, PendingChunkBuffer>(Names);
            public int TotalPlcRows;
            public long TotalXmlChars;
            public CompiledView? CachedView;

            public void Touch() => LastAccessUtc = DateTime.UtcNow;
            public void Invalidate() { Revision++; CachedView = null; }
        }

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
                    action = new { type = "string", @enum = new[] { "create", "ingest", "ingest_chunk", "remove", "query", "impact", "summary", "close" } },
                    sessionId = new { type = "string", maxLength = 64 },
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
                    chunkIndex = new { type = "integer", minimum = 0, maximum = MaxChunksPerFile - 1 },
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
            if (string.IsNullOrWhiteSpace(input.Action))
                throw new ArgumentException("Supply action: create, ingest, ingest_chunk, remove, query, impact, summary, or close.");

            lock (StoreLock)
            {
                PruneExpiredLocked();
                switch (input.Action)
                {
                    case "create": return CreateLocked(input);
                    case "ingest": return IngestLocked(input);
                    case "ingest_chunk": return IngestChunkLocked(input);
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
            DateTime cutoff = DateTime.UtcNow - SessionTtl;
            foreach (var id in Sessions.Where(p => p.Value.LastAccessUtc < cutoff).Select(p => p.Key).ToArray())
                Sessions.Remove(id);
        }

        private static IndexSession RequireSessionLocked(string? sessionId)
        {
            if (string.IsNullOrWhiteSpace(sessionId) || !Sessions.TryGetValue(sessionId!, out var session))
                throw new InvalidOperationException("Cross-reference session not found or expired; call action='create' to initialize a new session.");
            session.Touch();
            return session;
        }

        private static void MergeMappingsAndSkipped(IndexSession session, LadV16CrossReferences.Mapping[]? mappings, string[]? skipped)
        {
            bool changed = false;
            if (mappings != null)
            {
                if (mappings.Length > 256) throw new ArgumentException("Too many mappings in one request.");
                foreach (var m in mappings)
                {
                    if (m == null || !LadV16CrossReferences.Valid(m.HmiId) || !LadV16CrossReferences.Valid(m.Connection) || !LadV16CrossReferences.Valid(m.PlcId))
                        throw new ArgumentException("Invalid connection mapping.");
                    string key = m.HmiId + "\n" + m.Connection;
                    if (session.Mappings.Count >= 512 && !session.Mappings.ContainsKey(key))
                        throw new ArgumentException("Session mapping limit (512) exceeded.");
                    if (!session.Mappings.TryGetValue(key, out var existing) || !Names.Equals(existing, m.PlcId))
                    {
                        session.Mappings[key] = m.PlcId;
                        changed = true;
                    }
                }
            }
            if (skipped != null)
            {
                if (skipped.Length > 1024) throw new ArgumentException("Too many skippedProtected items.");
                foreach (var s in skipped)
                {
                    if (!LadV16CrossReferences.Valid(s)) throw new ArgumentException("Invalid skippedProtected entry.");
                    if (session.SkippedProtected.Count >= 2048 && !session.SkippedProtected.Contains(s))
                        throw new ArgumentException("Session skippedProtected limit (2048) exceeded.");
                    if (session.SkippedProtected.Add(s)) changed = true;
                }
            }
            if (changed) session.Invalidate();
        }

        private static JsonElement CreateLocked(SessionInput input)
        {
            if (Sessions.Count >= MaxSessions)
            {
                // 淘汰最久未访问的会话，防止无限占用内存
                string oldest = Sessions.OrderBy(p => p.Value.LastAccessUtc).First().Key;
                Sessions.Remove(oldest);
            }
            var session = new IndexSession { Id = Guid.NewGuid().ToString("N") };
            MergeMappingsAndSkipped(session, input.Mappings, input.SkippedProtected);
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

        private static string UpsertResourceLocked(IndexSession session, LadV16CrossReferences.Resource r, int maxXmlChars, int maxNodes, out List<string> batchGaps, out int resourceRows)
        {
            string key = r.DeviceId + "\n" + r.Path;
            string sha = TextListDocument.Hash(r.Xml);
            batchGaps = new List<string>();
            if (session.Resources.TryGetValue(key, out var existing))
            {
                if (existing.Sha256 == sha)
                {
                    resourceRows = existing.PlcRows.Count;
                    return "unchanged";
                }
            }
            else if (session.Resources.Count >= MaxResourcesPerSession)
            {
                throw new InvalidOperationException("Session resource limit (" + MaxResourcesPerSession + ") exceeded.");
            }

            int nodeCounter = 0;
            var parsed = LadV16CrossReferences.ParseResource(r, maxXmlChars, maxNodes, ref nodeCounter, precomputedSha256: sha);

            int nextRows = session.TotalPlcRows - (existing?.PlcRows.Count ?? 0) + parsed.PlcRows.Count;
            long nextChars = session.TotalXmlChars - (existing?.XmlChars ?? 0) + parsed.XmlChars;
            if (nextRows > MaxPlcRowsPerSession)
                throw new InvalidOperationException("Session indexed row limit (" + MaxPlcRowsPerSession + ") exceeded.");
            if (nextChars > MaxTotalXmlCharsPerSession)
                throw new InvalidOperationException("Session total XML size limit (256 MiB) exceeded.");

            session.Resources[key] = parsed;
            session.TotalPlcRows = nextRows;
            session.TotalXmlChars = nextChars;
            session.Invalidate();
            batchGaps = parsed.Limitations;
            resourceRows = parsed.PlcRows.Count;
            return existing == null ? "added" : "updated";
        }

        private static JsonElement IngestLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input.SessionId);
            if (input.Resources == null || input.Resources.Length < 1 || input.Resources.Length > 256)
                throw new ArgumentException("Supply 1..256 resources per ingest batch.");
            MergeMappingsAndSkipped(session, input.Mappings, input.SkippedProtected);

            var seen = new HashSet<string>(Names);
            int batchChars = 0;
            foreach (var r in input.Resources)
            {
                if (r == null || !LadV16CrossReferences.Valid(r.DeviceId) || !LadV16CrossReferences.Valid(r.Path) || r.Xml == null)
                    throw new ArgumentException("Each resource requires valid deviceId, path and xml.");
                if (!seen.Add(r.DeviceId + "\n" + r.Path))
                    throw new ArgumentException("Duplicate deviceId/path in the same ingest batch: " + r.Path);
                if ((batchChars += r.Xml.Length) > 4194304)
                    throw new ArgumentException("Single ingest batch exceeds 4 MiB; split into smaller batches or use ingest_chunk.");
            }

            int added = 0, updated = 0, unchanged = 0;
            var gaps = new HashSet<string>(Names);
            foreach (var r in input.Resources)
            {
                string status = UpsertResourceLocked(session, r, 4194304, 150000, out var rGaps, out _);
                if (status == "added") added++;
                else if (status == "updated") updated++;
                else unchanged++;
                foreach (var g in rGaps) gaps.Add(g);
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

        private static JsonElement IngestChunkLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input.SessionId);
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
            if (!session.PendingChunks.TryGetValue(key, out var buf))
            {
                if (session.PendingChunks.Count >= MaxPendingChunkUploads)
                    throw new InvalidOperationException("Too many concurrent incomplete chunked uploads (max " + MaxPendingChunkUploads + ").");
                buf = new PendingChunkBuffer
                {
                    DeviceId = input.DeviceId,
                    Path = input.Path,
                    TotalChunks = input.TotalChunks,
                    ExpectedSha256 = input.ExpectedSha256 ?? "",
                    Parts = new string?[input.TotalChunks]
                };
                session.PendingChunks.Add(key, buf);
            }
            else
            {
                if (buf.TotalChunks != input.TotalChunks)
                    throw new ArgumentException("totalChunks differs from earlier chunks for the same resource.");
                if (!string.IsNullOrEmpty(input.ExpectedSha256) && !string.IsNullOrEmpty(buf.ExpectedSha256) &&
                    !string.Equals(buf.ExpectedSha256, input.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("expectedSha256 differs from earlier chunks.");
                if (string.IsNullOrEmpty(buf.ExpectedSha256) && !string.IsNullOrEmpty(input.ExpectedSha256))
                    buf.ExpectedSha256 = input.ExpectedSha256;
                if (buf.Parts[input.ChunkIndex] != null)
                    throw new ArgumentException("Duplicate chunkIndex " + input.ChunkIndex + ".");
            }

            if (buf.TotalChars + input.Data.Length > MaxChunkedFileChars)
            {
                session.PendingChunks.Remove(key);
                throw new ArgumentException("Reassembled XML exceeds the 16 MiB chunked file limit.");
            }
            buf.Parts[input.ChunkIndex] = input.Data;
            buf.Received++;
            buf.TotalChars += input.Data.Length;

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
                    staticAnalysisOnly = true,
                    nativeCrossReference = false,
                    projectChanged = false
                });
            }

            session.PendingChunks.Remove(key);
            var sb = new StringBuilder(buf.TotalChars);
            for (int i = 0; i < buf.TotalChunks; i++) sb.Append(buf.Parts[i]);
            string fullXml = sb.ToString();
            string actualSha = TextListDocument.Hash(fullXml);
            if (!string.IsNullOrEmpty(buf.ExpectedSha256) &&
                !string.Equals(actualSha, buf.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Reassembled XML SHA-256 mismatch.");

            var resource = new LadV16CrossReferences.Resource { DeviceId = buf.DeviceId, Path = buf.Path, Xml = fullXml };
            string status = UpsertResourceLocked(session, resource, MaxChunkedFileChars, MaxChunkedFileNodes, out var gaps, out int rows);
            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                completed = true,
                status,
                deviceId = buf.DeviceId,
                path = buf.Path,
                sha256 = actualSha,
                xmlChars = fullXml.Length,
                resourceRows = rows,
                totalResources = session.Resources.Count,
                totalPlcRows = session.TotalPlcRows,
                batchLimitations = gaps.OrderBy(x => x, StringComparer.Ordinal).Take(50).ToArray(),
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }

        private static JsonElement RemoveLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input.SessionId);
            if (!LadV16CrossReferences.Valid(input.DeviceId) || !LadV16CrossReferences.Valid(input.Path))
                throw new ArgumentException("remove requires valid deviceId and path.");
            string key = input.DeviceId + "\n" + input.Path;
            bool removed = false;
            if (session.Resources.TryGetValue(key, out var existing))
            {
                session.Resources.Remove(key);
                session.TotalPlcRows -= existing.PlcRows.Count;
                session.TotalXmlChars -= existing.XmlChars;
                session.Invalidate();
                removed = true;
            }
            session.PendingChunks.Remove(key);
            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                removed,
                totalResources = session.Resources.Count,
                totalPlcRows = session.TotalPlcRows,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }

        /// <summary>
        /// 按会话 revision 延迟编译全仓视图（合并 PLC 行 + 跨连接 HMI 绑定 + 正反向调用图），同 revision 下多次查询零重算。
        /// </summary>
        private static CompiledView EnsureCompiledView(IndexSession session)
        {
            if (session.CachedView != null && session.CachedView.Revision == session.Revision)
                return session.CachedView;

            var view = new CompiledView { Revision = session.Revision };
            var hmiInputs = new List<HmiResourceInput>();
            var declarations = new List<(string plc, string name, string address)>();

            foreach (var res in session.Resources.Values)
            {
                foreach (var gap in res.Limitations) view.Limitations.Add(gap);
                if (res.IsHmi && res.HmiInput != null)
                {
                    hmiInputs.Add(res.HmiInput);
                    continue;
                }
                if (!string.IsNullOrEmpty(res.BlockName))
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

            view.HmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, declarations, session.Mappings, view.Limitations);
            view.AllRows.AddRange(view.HmiRows);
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

        private static JsonElement QueryLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input.SessionId);
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 200)
                throw new ArgumentException("offset must be >= 0 and maxItems must be 1..200.");
            var view = EnsureCompiledView(session);

            var matched = new List<object>();
            foreach (var row in view.AllRows)
            {
                if (!RowMatchesSymbol(row, input.Symbol, input.Exact)) continue;
                if (!string.IsNullOrEmpty(input.DeviceId) &&
                    !Names.Equals(row.PlcId, input.DeviceId) && !Names.Equals(row.HmiId, input.DeviceId)) continue;
                if (!string.IsNullOrEmpty(input.Block) && !Names.Equals(row.Block, input.Block)) continue;
                if (!string.IsNullOrEmpty(input.Access) && !Names.Equals(row.Access, input.Access)) continue;
                if (!string.IsNullOrEmpty(input.Language) && !Names.Equals(row.Language, input.Language)) continue;
                matched.Add(row.ToWireObject());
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
                skippedProtected = session.SkippedProtected.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(),
                limitations = view.Limitations.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(),
                limitationCount = view.Limitations.Count,
                page = HmiAnalysisOperations.Page(matched, input.Offset, input.MaxItems),
                scope = "Session-indexed V16 exports only. Excludes protected code, scripts, indirect aliases and runtime state."
            });
        }

        private static JsonElement ImpactLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input.SessionId);
            if (!LadV16CrossReferences.Valid(input.Symbol))
                throw new ArgumentException("impact requires a non-empty symbol or block name.");
            int maxDepth = input.MaxDepth < 1 || input.MaxDepth > 8 ? 3 : input.MaxDepth;
            int maxNodes = input.MaxNodes < 1 || input.MaxNodes > 200 ? 100 : input.MaxNodes;

            var view = EnsureCompiledView(session);
            var declarations = new List<object>();
            var writers = new List<object>();
            var readers = new List<object>();
            var typeUses = new List<object>();
            var hmiBindings = new List<object>();
            var directCalls = new List<object>();
            var seedBlocks = new HashSet<string>(Names);
            var affectedBlocks = new HashSet<string>(Names);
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
                    if (view.ObBlocks.Contains(blockKey)) reachesOb = true;
                }
            }

            foreach (var row in view.AllRows)
            {
                if (!string.IsNullOrEmpty(input.DeviceId) &&
                    !Names.Equals(row.PlcId, input.DeviceId) && !Names.Equals(row.HmiId, input.DeviceId)) continue;
                if (!RowMatchesSymbol(row, input.Symbol, input.Exact)) continue;

                if (row.IsHmi)
                {
                    if (hmiBindings.Count < maxNodes) hmiBindings.Add(row.ToWireObject());
                    continue;
                }

                if (row.Access == "declaration")
                {
                    if (declarations.Count < maxNodes) declarations.Add(row.ToWireObject());
                }
                else if (row.Access == "typeUse")
                {
                    if (typeUses.Count < maxNodes) typeUses.Add(row.ToWireObject());
                    if (!string.IsNullOrEmpty(row.Block))
                    {
                        string bk = row.PlcId + "\n" + row.Block;
                        seedBlocks.Add(bk);
                        affectedBlocks.Add(row.Block);
                        if (view.ObBlocks.Contains(bk)) reachesOb = true;
                    }
                }
                else if (row.Access == "call")
                {
                    if (directCalls.Count < maxNodes) directCalls.Add(row.ToWireObject());
                    if (!string.IsNullOrEmpty(row.Block))
                    {
                        string bk = row.PlcId + "\n" + row.Block;
                        seedBlocks.Add(bk);
                        affectedBlocks.Add(row.Block);
                        if (view.ObBlocks.Contains(bk)) reachesOb = true;
                    }
                }
                else
                {
                    if ((row.Access == "write" || row.Access == "readWrite") && writers.Count < maxNodes)
                        writers.Add(row.ToWireObject());
                    if ((row.Access == "read" || row.Access == "readWrite") && readers.Count < maxNodes)
                        readers.Add(row.ToWireObject());
                    if (!string.IsNullOrEmpty(row.Block))
                    {
                        string bk = row.PlcId + "\n" + row.Block;
                        seedBlocks.Add(bk);
                        affectedBlocks.Add(row.Block);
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
            while (upQueue.Count > 0 && callers.Count < maxNodes)
            {
                var (curr, depth) = upQueue.Dequeue();
                if (depth >= maxDepth) continue;
                if (!view.CallersByCallee.TryGetValue(curr, out var incoming)) continue;
                foreach (var edge in incoming)
                {
                    string edgeId = edge.PlcId + "\n" + edge.Caller + "->" + edge.Callee + "\n" + edge.Network;
                    if (!seenUpEdges.Add(edgeId)) continue;
                    callers.Add(new { depth = depth + 1, plcId = edge.PlcId, caller = edge.Caller, callee = edge.Callee, path = edge.Path, network = edge.Network, language = edge.Language });
                    affectedBlocks.Add(edge.Caller);
                    string callerKey = edge.PlcId + "\n" + edge.Caller;
                    if (view.ObBlocks.Contains(callerKey)) reachesOb = true;
                    if (visitedUp.Add(callerKey)) upQueue.Enqueue((callerKey, depth + 1));
                    if (callers.Count >= maxNodes) break;
                }
            }

            // 正向调用链 BFS：从种子块向下追踪子块依赖
            var callees = new List<object>();
            var visitedDown = new HashSet<string>(seedBlocks, Names);
            var seenDownEdges = new HashSet<string>(Names);
            var downQueue = new Queue<(string key, int depth)>();
            foreach (var s in seedBlocks) downQueue.Enqueue((s, 0));
            while (downQueue.Count > 0 && callees.Count < maxNodes)
            {
                var (curr, depth) = downQueue.Dequeue();
                if (depth >= maxDepth) continue;
                if (!view.CalleesByCaller.TryGetValue(curr, out var outgoing)) continue;
                foreach (var edge in outgoing)
                {
                    string edgeId = edge.PlcId + "\n" + edge.Caller + "->" + edge.Callee + "\n" + edge.Network;
                    if (!seenDownEdges.Add(edgeId)) continue;
                    callees.Add(new { depth = depth + 1, plcId = edge.PlcId, caller = edge.Caller, callee = edge.Callee, path = edge.Path, network = edge.Network, language = edge.Language });
                    string calleeKey = edge.PlcId + "\n" + edge.Callee;
                    if (visitedDown.Add(calleeKey)) downQueue.Enqueue((calleeKey, depth + 1));
                    if (callees.Count >= maxNodes) break;
                }
            }

            return ExtensionWire.Json(new
            {
                sessionId = session.Id,
                revision = session.Revision,
                symbol = input.Symbol,
                maxDepth,
                reachesOb,
                affectedBlockCount = affectedBlocks.Count,
                affectedBlocks = affectedBlocks.OrderBy(x => x, StringComparer.Ordinal).Take(maxNodes).ToArray(),
                counts = new
                {
                    declarations = declarations.Count,
                    writers = writers.Count,
                    readers = readers.Count,
                    typeUses = typeUses.Count,
                    hmiBindings = hmiBindings.Count,
                    directCalls = directCalls.Count,
                    callerEdges = callers.Count,
                    calleeEdges = callees.Count
                },
                declarations,
                writers,
                readers,
                typeUses,
                hmiBindings,
                directCalls,
                callers,
                callees,
                limitations = view.Limitations.OrderBy(x => x, StringComparer.Ordinal).Take(50).ToArray(),
                limitationCount = view.Limitations.Count,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false,
                scope = "Static impact graph over session-indexed V16 exports. Excludes protected blocks, indirect pointers, HMI scripts and runtime state."
            });
        }

        private static JsonElement SummaryLocked(SessionInput input)
        {
            var session = RequireSessionLocked(input.SessionId);
            int topN = input.TopN < 1 || input.TopN > 50 ? 20 : input.TopN;
            var view = EnsureCompiledView(session);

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

            // 热点符号与多点写入（潜在双线圈/并发写嫌疑）
            var symbolStats = new Dictionary<string, (int total, int reads, int writes, int calls, int hmi, HashSet<string> writeSites)>(Names);
            var unresolvedCalls = new HashSet<string>(Names);

            foreach (var row in view.AllRows)
            {
                if (string.IsNullOrEmpty(row.Symbol)) continue;
                if (!symbolStats.TryGetValue(row.Symbol, out var st))
                    st = (0, 0, 0, 0, 0, new HashSet<string>(Names));
                st.total++;
                if (row.Access == "read" || row.Access == "readWrite") st.reads++;
                if (row.Access == "write" || row.Access == "readWrite")
                {
                    st.writes++;
                    st.writeSites.Add(row.PlcId + ":" + row.Block + "#" + row.Network);
                }
                if (row.Access == "call")
                {
                    st.calls++;
                    if (row.Scope == "block" && !view.DeclaredBlocks.Contains(row.PlcId + "\n" + row.Symbol))
                        unresolvedCalls.Add(row.Symbol);
                }
                if (row.IsHmi) st.hmi++;
                symbolStats[row.Symbol] = st;
            }

            var topSymbols = symbolStats
                .OrderByDescending(p => p.Value.total)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(topN)
                .Select(p => new
                {
                    symbol = p.Key,
                    total = p.Value.total,
                    reads = p.Value.reads,
                    writes = p.Value.writes,
                    calls = p.Value.calls,
                    hmiBindings = p.Value.hmi
                }).ToArray();

            var multiWriters = symbolStats
                .Where(p => p.Value.writeSites.Count >= 2)
                .OrderByDescending(p => p.Value.writeSites.Count)
                .ThenByDescending(p => p.Value.writes)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(topN)
                .Select(p => new
                {
                    symbol = p.Key,
                    distinctWriteSites = p.Value.writeSites.Count,
                    totalWrites = p.Value.writes,
                    sampleSites = p.Value.writeSites.OrderBy(x => x, StringComparer.Ordinal).Take(8).ToArray()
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
                skippedProtected = session.SkippedProtected.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(),
                limitations = view.Limitations.OrderBy(x => x, StringComparer.Ordinal).Take(100).ToArray(),
                limitationCount = view.Limitations.Count,
                staticAnalysisOnly = true,
                nativeCrossReference = false,
                projectChanged = false
            });
        }

        private static JsonElement CloseLocked(SessionInput input)
        {
            if (string.IsNullOrWhiteSpace(input.SessionId))
                throw new ArgumentException("close requires sessionId.");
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
