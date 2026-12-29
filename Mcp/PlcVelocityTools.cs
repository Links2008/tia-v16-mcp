using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.Types;
using Siemens.Engineering.SW.Units;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mcp
{
    /// <summary>
    /// 博途 V16 AI 高速 PLC 编程原语接口：
    /// 扁平目录快查、带依赖一键源码/接口上下文读取、单块/软件单元/脏块增量编译、
    /// 拓扑排序事务批量源码生成、以及精准局部源码补丁与变量表/背景 DB 批量直写。
    /// </summary>
    internal interface IPlcVelocitySession
    {
        object PlcCatalog(string plcId, string argumentsJson);
        object PlcReadContext(string plcId, string[] names, string unitName, bool withDependencies, bool interfaceOnly);
        object PlcCompileFast(string plcId, string scope, string[]? names, string unitName, bool includeInfo, int maxMessages);
        object PlcBatchGenerateSources(string plcId, string sourcesJson, string instanceDbsJson, bool compileAfter, bool dryRun);
        object PlcPatchAndBatchTags(string plcId, string action, string argumentsJson, bool dryRun);
    }

    internal sealed partial class McpTools
    {
        [McpServerTool(Name = "plc_catalog", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("单次调用扁平列出 PLC 主程序与全部 S7-1500 Software Units 内的块（含类型、编号、语言、一致性、脏状态 dirty、安全标志、优化访问与分组）、UDT、变量表与外部源，替代多跳逐层 plc_read_object。")]
        public Task<CallToolResult> PlcCatalog(
            string plcId,
            [Description("可选 JSON 过滤参数：{nameContains?, groupPrefix?, unitName?, onlyDirty?:false, includeTypes?:true, includeTagTables?:true, includeSources?:false, maxItems?:256}。")] string argumentsJson,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IPlcVelocitySession)s).PlcCatalog(plcId, argumentsJson), token));

        [McpServerTool(Name = "plc_read_context", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("高速读取目标 PLC 块/UDT 上下文：对 SCL/DB/UDT 优先调用 V16 原生 GenerateSource（支持 withDependencies=true 一次性打包所有被引用 UDT/子块，比导出 XML 省 80%~90% Token）；对 LAD/FBD/GRAPH 自动用 ExportOptions.None 导出精简 XML；支持 interfaceOnly=true 仅返回紧凑接口摘要，内置按 ModifiedDate 校验的读缓存。")]
        public Task<CallToolResult> PlcReadContext(
            string plcId,
            [Description("要读取的块或 UDT 名称数组（1..32 项）。")] string[] names,
            [Description("可选：S7-1500 Software Unit 名称，留空表示主程序树。")] string unitName,
            [Description("为 true 时通过 GenerateOptions.WithDependencies 一次性连同依赖 UDT/子块打包导出。")] bool withDependencies,
            [Description("为 true 时仅返回轻量接口签名摘要（跳过庞大 FlgNet 图形体）。")] bool interfaceOnly,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IPlcVelocitySession)s).PlcReadContext(plcId, names, unitName, withDependencies, interfaceOnly), token));

        [McpServerTool(Name = "plc_compile_fast", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("高速增量编译：scope 支持 block（按 names 单块/UDT 编译）、unit（仅编译指定 Software Unit）、dirty（自动仅编译不一致或修改晚于编译时间的脏块）与 plc（整站）。保留父子块归属 owner、自动解析报错行号 line，默认过滤 Success/Information 噪声。需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> PlcCompileFast(
            string plcId,
            [Description("编译范围：block | unit | dirty | plc。")] string scope,
            [Description("当 scope='block' 时指定要编译的块/UDT 名称列表（1..64 项）。")] string[]? names,
            [Description("可选：当 scope='unit'/'block'/'dirty' 时限定 S7-1500 Software Unit 名称。")] string unitName,
            [Description("是否包含 Success/Information 级别消息，默认 false 以节省上下文 Token。")] bool includeInfo,
            [Description("返回的最大诊断条数（1..500，默认 100）。")] int maxMessages,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IPlcVelocitySession)s).PlcCompileFast(plcId, scope, names, unitName, includeInfo, maxMessages), token, writes: true));

        [McpServerTool(Name = "plc_batch_generate_sources", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("事务级批量生成 PLC 源码（SCL/DB/UDT/STL）与可选背景 DB：自动按 UDT→FC→FB→DB→OB 依赖拓扑排序、自动检测覆盖 DB 的 Reinit 风险、单事务全部生成并归入指定分组/Software Unit、可选提交后自动增量编译并附带报错行上下文片段。支持 dryRun=true 预检；实际写入需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> PlcBatchGenerateSources(
            string plcId,
            [Description("JSON 数组：[{name?, language:'SCL'|'DB'|'UDT'|'STL', code, targetGroup?, unitName?, cleanupSourceAfterGenerate?:true, replaceExistingSource?:true}]（1..64 项）。")] string sourcesJson,
            [Description("可选 JSON 数组，生成完后同事务批量创建背景 DB：[{name, instanceOfName, targetGroup?, unitName?, autoNumber?:true, number?:0}]。")] string instanceDbsJson,
            [Description("提交后是否立即对本批生成对象执行增量编译并返回带源码行片段的诊断。")] bool compileAfter,
            [Description("为 true 时仅执行拓扑排序、安全校验与 DB Reinit 预检，不修改工程。")] bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IPlcVelocitySession)s).PlcBatchGenerateSources(plcId, sourcesJson, instanceDbsJson, compileAfter, dryRun), token, writes: !dryRun));

        [McpServerTool(Name = "plc_patch_and_batch_tags", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("高频局部写入与批量建表原语：action='patch_source' 对已有 SCL/DB/UDT 执行精确 Search-Replace 局部补丁（支持 expectedSha256、dbReinitRisk 预检与 compileAfter）；action='batch_tags' 单事务原生批量创建/更新 PLC 变量表与用户常量（内建跨位宽地址重叠拦截）；action='create_instance_dbs' 批量创建背景 DB。支持 dryRun=true 预检；写操作需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> PlcPatchAndBatchTags(
            string plcId,
            [Description("操作类型：patch_source | batch_tags | create_instance_dbs。")] string action,
            [Description("按 action 传 JSON 对象：patch_source{blockName,unitName?,expectedSha256?,edits:[{target,replacement,replaceAll?}],compileAfter?:false}；batch_tags{tableName,targetGroup?,unitName?,overwrite?:true,culture?:'zh-CN',tags?:[{name,dataType,address?,comment?,externalAccessible?,externalWritable?,externalVisible?}],constants?:[{name,dataType,value,comment?}]}；create_instance_dbs{items:[{name,instanceOfName,targetGroup?,unitName?,autoNumber?:true,number?:0}]}。")] string argumentsJson,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IPlcVelocitySession)s).PlcPatchAndBatchTags(plcId, action, argumentsJson, dryRun), token, writes: !dryRun));
    }

    internal sealed partial class HmiSession : IPlcVelocitySession
    {
        private readonly Dictionary<string, (string Stamp, object Payload)> contextReadCache =
            new Dictionary<string, (string Stamp, object Payload)>(StringComparer.Ordinal);
        private const int MaxContextCacheEntries = 64;

        private void ClearContextCache() => contextReadCache.Clear();

        private static (PlcBlockGroup Blocks, PlcTypeGroup Types, PlcTagTableGroup TagTables, PlcExternalSourceSystemGroup Sources, string ScopeLabel)
            ResolvePlcScope(PlcSoftware software, string? unitName)
        {
            if (string.IsNullOrWhiteSpace(unitName))
                return (software.BlockGroup, software.TypeGroup, software.TagTableGroup, software.ExternalSourceGroup, "Main");

            var provider = software.GetService<PlcUnitProvider>()
                ?? throw new NotSupportedException("PlcUnitProvider (Software Units) is unavailable on this PLC.");
            var unit = provider.UnitGroup.Units.Find(unitName!.Trim())
                ?? throw new ArgumentException("Software Unit not found: " + unitName);
            return (unit.BlockGroup, unit.TypeGroup, unit.TagTableGroup, unit.ExternalSourceGroup, "Unit:" + unit.Name);
        }

        private static PlcBlock? FindBlockInScope(PlcBlockGroup root, string name, out string groupPath, int depth = 0, string prefix = "")
        {
            groupPath = prefix;
            if (depth > 32) return null;
            var hit = root.Blocks.Find(name);
            if (hit != null) { groupPath = prefix; return hit; }
            foreach (var g in root.Groups)
            {
                string nextPrefix = prefix.Length == 0 ? g.Name : prefix + "/" + g.Name;
                var sub = FindBlockInScope(g, name, out string subPath, depth + 1, nextPrefix);
                if (sub != null) { groupPath = subPath; return sub; }
            }
            return null;
        }

        private static PlcType? FindTypeInScope(PlcTypeGroup root, string name, out string groupPath, int depth = 0, string prefix = "")
        {
            groupPath = prefix;
            if (depth > 32) return null;
            var hit = root.Types.Find(name);
            if (hit != null) { groupPath = prefix; return hit; }
            foreach (var g in root.Groups)
            {
                string nextPrefix = prefix.Length == 0 ? g.Name : prefix + "/" + g.Name;
                var sub = FindTypeInScope(g, name, out string subPath, depth + 1, nextPrefix);
                if (sub != null) { groupPath = subPath; return sub; }
            }
            return null;
        }

        /// <summary>
        /// 扁平化快速巡检 PLC 主程序与全部 Software Units 目录（含 dirty/安全/优化访问元数据）。
        /// </summary>
        public object PlcCatalog(string plcId, string argumentsJson)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var args = ParseJsonObject(argumentsJson, "argumentsJson");

            string nameContains = StrProp(args, "nameContains").Trim();
            string groupPrefix = StrProp(args, "groupPrefix").Trim().Trim('/');
            string unitFilter = StrProp(args, "unitName").Trim();
            bool onlyDirty = BoolProp(args, "onlyDirty", false);
            bool includeTypes = BoolProp(args, "includeTypes", true);
            bool includeTagTables = BoolProp(args, "includeTagTables", true);
            bool includeSources = BoolProp(args, "includeSources", false);
            int maxItems = IntProp(args, "maxItems", fallback: 256);
            if (maxItems < 1 || maxItems > 2000) maxItems = 256;

            bool MatchesName(string n) => string.IsNullOrEmpty(nameContains) || n.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) >= 0;
            bool MatchesGroup(string g) => string.IsNullOrEmpty(groupPrefix)
                || string.Equals(g, groupPrefix, StringComparison.OrdinalIgnoreCase)
                || g.StartsWith(groupPrefix + "/", StringComparison.OrdinalIgnoreCase);

            var blocks = new List<object>();
            var types = new List<object>();
            var tagTables = new List<object>();
            var externalSources = new List<object>();
            int totalBlocks = 0, dirtyBlocks = 0, totalTypes = 0, totalTagTables = 0;

            void ScanBlocks(PlcBlockGroup grp, string unitLabel, string prefix, int depth)
            {
                if (depth > 32) return;
                foreach (var b in grp.Blocks)
                {
                    bool dirty = !b.IsConsistent || b.ModifiedDate > b.CompileDate;
                    if (dirty) dirtyBlocks++;
                    totalBlocks++;
                    if (onlyDirty && !dirty) continue;
                    if (!MatchesName(b.Name) || !MatchesGroup(prefix)) continue;
                    if (blocks.Count < maxItems)
                    {
                        blocks.Add(new
                        {
                            name = b.Name,
                            kind = b.GetType().Name,
                            number = b.Number,
                            language = b.ProgrammingLanguage.ToString(),
                            memoryLayout = b.MemoryLayout.ToString(),
                            group = prefix,
                            unit = unitLabel,
                            isConsistent = b.IsConsistent,
                            dirty,
                            isKnowHowProtected = b.IsKnowHowProtected,
                            isSafety = SafetyGuard.IsSafetyObject(b, out _),
                            modifiedDate = b.ModifiedDate,
                            compileDate = b.CompileDate
                        });
                    }
                }
                foreach (var sub in grp.Groups)
                    ScanBlocks(sub, unitLabel, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
            }

            void ScanTypes(PlcTypeGroup grp, string unitLabel, string prefix, int depth)
            {
                if (depth > 32) return;
                foreach (var t in grp.Types)
                {
                    bool dirty = !t.IsConsistent;
                    totalTypes++;
                    if (onlyDirty && !dirty) continue;
                    if (!MatchesName(t.Name) || !MatchesGroup(prefix)) continue;
                    if (types.Count < maxItems)
                    {
                        types.Add(new
                        {
                            name = t.Name,
                            kind = t.GetType().Name,
                            group = prefix,
                            unit = unitLabel,
                            isConsistent = t.IsConsistent,
                            isKnowHowProtected = t.IsKnowHowProtected,
                            isSafety = SafetyGuard.IsSafetyObject(t, out _),
                            modifiedDate = t.ModifiedDate
                        });
                    }
                }
                foreach (var sub in grp.Groups)
                    ScanTypes(sub, unitLabel, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
            }

            void ScanTagTables(PlcTagTableGroup grp, string unitLabel, string prefix, int depth)
            {
                if (depth > 32) return;
                foreach (var tt in grp.TagTables)
                {
                    totalTagTables++;
                    if (!MatchesName(tt.Name) || !MatchesGroup(prefix)) continue;
                    if (tagTables.Count < maxItems)
                    {
                        tagTables.Add(new
                        {
                            name = tt.Name,
                            group = prefix,
                            unit = unitLabel,
                            isDefault = tt.IsDefault,
                            tagCount = tt.Tags.Count,
                            userConstantCount = tt.UserConstants.Count,
                            modifiedTimeStamp = tt.ModifiedTimeStamp
                        });
                    }
                }
                foreach (var sub in grp.Groups)
                    ScanTagTables(sub, unitLabel, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
            }

            var unitNames = new List<string>();
            if (string.IsNullOrEmpty(unitFilter) || string.Equals(unitFilter, "Main", StringComparison.OrdinalIgnoreCase))
            {
                ScanBlocks(software.BlockGroup, "", "", 0);
                if (includeTypes) ScanTypes(software.TypeGroup, "", "", 0);
                if (includeTagTables) ScanTagTables(software.TagTableGroup, "", "", 0);
                if (includeSources)
                {
                    foreach (var s in software.ExternalSourceGroup.ExternalSources)
                        if (MatchesName(s.Name) && externalSources.Count < maxItems)
                            externalSources.Add(new { name = s.Name, unit = "" });
                }
            }

            var unitProvider = software.GetService<PlcUnitProvider>();
            if (unitProvider != null)
            {
                foreach (var u in unitProvider.UnitGroup.Units)
                {
                    unitNames.Add(u.Name);
                    if (!string.IsNullOrEmpty(unitFilter) && !string.Equals(u.Name, unitFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                    ScanBlocks(u.BlockGroup, u.Name, "", 0);
                    if (includeTypes) ScanTypes(u.TypeGroup, u.Name, "", 0);
                    if (includeTagTables) ScanTagTables(u.TagTableGroup, u.Name, "", 0);
                    if (includeSources)
                    {
                        foreach (var s in u.ExternalSourceGroup.ExternalSources)
                            if (MatchesName(s.Name) && externalSources.Count < maxItems)
                                externalSources.Add(new { name = s.Name, unit = u.Name });
                    }
                }
            }

            return new
            {
                ok = true,
                plcId,
                plcName = software.Name,
                onlineState = OnlineStateOf(reference),
                softwareUnits = unitNames.ToArray(),
                summary = new
                {
                    totalBlocks,
                    dirtyBlocks,
                    returnedBlocks = blocks.Count,
                    totalTypes,
                    returnedTypes = types.Count,
                    totalTagTables,
                    returnedTagTables = tagTables.Count
                },
                blocks = blocks.ToArray(),
                types = includeTypes ? types.ToArray() : null,
                tagTables = includeTagTables ? tagTables.ToArray() : null,
                externalSources = includeSources ? externalSources.ToArray() : null,
                readOnly = true
            };
        }

        /// <summary>
        /// 高速上下文读取：优先使用 V16 原生 GenerateSource(WithDependencies) 导出紧凑源码，
        /// 对 LAD/FBD/GRAPH 或 interfaceOnly=true 导出 ExportOptions.None 精简 XML / 接口摘要，并按 ModifiedDate 缓存。
        /// </summary>
        public object PlcReadContext(string plcId, string[] names, string unitName, bool withDependencies, bool interfaceOnly)
        {
            CheckProject();
            if (names == null || names.Length == 0 || names.Length > 32)
                throw new ArgumentException("Supply 1..32 block or UDT names.");
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var scope = ResolvePlcScope(software, unitName);

            var resolvedObjs = new List<(string Name, string Kind, string Group, string Language, DateTime ModifiedUtc, object Node, bool IsSourceCapable)>();
            var stampSb = new StringBuilder();
            foreach (string raw in names)
            {
                string n = (raw ?? "").Trim();
                if (n.Length == 0) continue;
                var blk = FindBlockInScope(scope.Blocks, n, out string bGrp);
                if (blk != null)
                {
                    string lang = blk.ProgrammingLanguage.ToString();
                    bool canSource = blk is IGenerateSource && !blk.IsKnowHowProtected
                        && (lang == "SCL" || lang == "STL" || lang == "DB");
                    resolvedObjs.Add((blk.Name, blk.GetType().Name, bGrp, lang, blk.ModifiedDate.ToUniversalTime(), blk, canSource));
                    stampSb.Append(blk.Name).Append('@').Append(blk.ModifiedDate.Ticks).Append(';');
                    continue;
                }
                var tp = FindTypeInScope(scope.Types, n, out string tGrp);
                if (tp != null)
                {
                    bool canSource = tp is IGenerateSource && !tp.IsKnowHowProtected;
                    resolvedObjs.Add((tp.Name, tp.GetType().Name, tGrp, "UDT", tp.ModifiedDate.ToUniversalTime(), tp, canSource));
                    stampSb.Append("T:").Append(tp.Name).Append('@').Append(tp.ModifiedDate.Ticks).Append(';');
                    continue;
                }
                throw new ArgumentException("PLC block or UDT not found in scope '" + scope.ScopeLabel + "': " + n);
            }
            if (resolvedObjs.Count == 0) throw new ArgumentException("Supply at least one non-empty name.");

            string cacheKey = $"{plcId}|{scope.ScopeLabel}|{withDependencies}|{interfaceOnly}|{string.Join(",", resolvedObjs.Select(r => r.Name))}";
            string stamp = stampSb.ToString();
            if (!withDependencies && contextReadCache.TryGetValue(cacheKey, out var cached) && cached.Stamp == stamp)
                return cached.Payload;

            string dir = Path.Combine(artifactRoot, "plc-context-reads", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            object payload;

            // 全员支持源码导出且非 interfaceOnly 时：1 次原生 GenerateSource 一次性打包所有块及依赖！
            if (!interfaceOnly && resolvedObjs.All(r => r.IsSourceCapable))
            {
                var genList = resolvedObjs.Select(r => (IGenerateSource)r.Node).ToArray();
                var outFile = new FileInfo(Path.Combine(dir, "context.scl"));
                scope.Sources.GenerateSource(genList, outFile, withDependencies ? GenerateOptions.WithDependencies : GenerateOptions.None);
                string text = File.ReadAllText(outFile.FullName, Encoding.UTF8);
                if (text.Length > 4 * 1024 * 1024)
                    throw new InvalidOperationException("Generated context source exceeds 4 MiB; reduce selection or set withDependencies=false.");
                payload = new
                {
                    ok = true,
                    plcId,
                    scope = scope.ScopeLabel,
                    format = "scl-source",
                    withDependencies,
                    sha256 = TextListDocument.Hash(text),
                    bytes = Encoding.UTF8.GetByteCount(text),
                    items = resolvedObjs.Select(r => new { r.Name, r.Kind, r.Group, r.Language, modifiedUtc = r.ModifiedUtc }).ToArray(),
                    source = text,
                    artifactPath = outFile.FullName,
                    cacheHit = false,
                    readOnly = true
                };
            }
            else
            {
                var itemPayloads = new List<object>();
                int idx = 0;
                foreach (var item in resolvedObjs)
                {
                    idx++;
                    if (!interfaceOnly && item.IsSourceCapable)
                    {
                        var sf = new FileInfo(Path.Combine(dir, $"item-{idx}.scl"));
                        scope.Sources.GenerateSource(new[] { (IGenerateSource)item.Node }, sf, withDependencies ? GenerateOptions.WithDependencies : GenerateOptions.None);
                        string text = File.ReadAllText(sf.FullName, Encoding.UTF8);
                        itemPayloads.Add(new
                        {
                            item.Name,
                            item.Kind,
                            item.Group,
                            item.Language,
                            format = "scl-source",
                            sha256 = TextListDocument.Hash(text),
                            source = text
                        });
                    }
                    else
                    {
                        var xf = new FileInfo(Path.Combine(dir, $"item-{idx}.xml"));
                        if (item.Node is PlcBlock blk) blk.Export(xf, ExportOptions.None);
                        else if (item.Node is PlcType tp) tp.Export(xf, ExportOptions.None);
                        else throw new NotSupportedException("Unsupported object for XML context export: " + item.Name);

                        string xml = File.ReadAllText(xf.FullName, Encoding.UTF8);
                        if (interfaceOnly)
                        {
                            itemPayloads.Add(new
                            {
                                item.Name,
                                item.Kind,
                                item.Group,
                                item.Language,
                                format = "interface-summary",
                                sha256 = TextListDocument.Hash(xml),
                                @interface = PlcSourceVelocity.ExtractXmlInterfaceSummary(xml)
                            });
                        }
                        else
                        {
                            if (xml.Length > 4 * 1024 * 1024)
                                throw new InvalidOperationException("Exported XML exceeds 4 MiB for " + item.Name + "; pass interfaceOnly=true.");
                            itemPayloads.Add(new
                            {
                                item.Name,
                                item.Kind,
                                item.Group,
                                item.Language,
                                format = "simaticml-minimal",
                                sha256 = TextListDocument.Hash(xml),
                                xml
                            });
                        }
                    }
                }
                payload = new
                {
                    ok = true,
                    plcId,
                    scope = scope.ScopeLabel,
                    format = interfaceOnly ? "interface-summary" : "mixed",
                    withDependencies,
                    interfaceOnly,
                    count = itemPayloads.Count,
                    items = itemPayloads.ToArray(),
                    artifactDirectory = dir,
                    cacheHit = false,
                    readOnly = true
                };
            }

            if (!withDependencies)
            {
                if (contextReadCache.Count >= MaxContextCacheEntries) contextReadCache.Clear();
                contextReadCache[cacheKey] = (stamp, payload);
            }
            return payload;
        }

        /// <summary>
        /// 高速增量编译：支持单块/UDT、单 Software Unit、全站脏块与整 PLC，输出带父子归属与行号的精简诊断。
        /// </summary>
        public object PlcCompileFast(string plcId, string scope, string[]? names, string unitName, bool includeInfo, int maxMessages)
        {
            safeguards().Require(GuardedOperation.Compile, mcp: true);
            RequireProjectWrite();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            string op = (scope ?? "dirty").Trim().ToLowerInvariant();
            if (maxMessages < 1 || maxMessages > 500) maxMessages = 100;

            using (var exclusive = portal!.ExclusiveAccess("TIA MCP fast compile (" + op + ")"))
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);

                if (op == "plc")
                {
                    var comp = software.GetService<ICompilable>() ?? throw new NotSupportedException("ICompilable unavailable on PLC software.");
                    var res = comp.Compile();
                    ClearContextCache();
                    return FormatStructuredCompile(plcId, op, software.Name, res, includeInfo, maxMessages, null);
                }

                if (op == "unit")
                {
                    if (string.IsNullOrWhiteSpace(unitName))
                        throw new ArgumentException("unitName is required when scope='unit'.");
                    var up = software.GetService<PlcUnitProvider>() ?? throw new NotSupportedException("PlcUnitProvider unavailable.");
                    var unit = up.UnitGroup.Units.Find(unitName.Trim()) ?? throw new ArgumentException("Software Unit not found: " + unitName);
                    var comp = unit.GetService<ICompilable>() ?? throw new NotSupportedException("ICompilable unavailable on Software Unit: " + unit.Name);
                    var res = comp.Compile();
                    ClearContextCache();
                    return FormatStructuredCompile(plcId, op, "Unit:" + unit.Name, res, includeInfo, maxMessages, null);
                }

                var plcScope = ResolvePlcScope(software, unitName);
                var targets = new List<(string Name, ICompilable Compiler)>();
                var skipped = new List<object>();

                if (op == "block")
                {
                    if (names == null || names.Length == 0 || names.Length > 64)
                        throw new ArgumentException("Supply 1..64 block/UDT names when scope='block'.");
                    foreach (string raw in names)
                    {
                        string n = (raw ?? "").Trim();
                        if (n.Length == 0) continue;
                        object? found = (object?)FindBlockInScope(plcScope.Blocks, n, out _) ?? FindTypeInScope(plcScope.Types, n, out _);
                        if (found == null) throw new ArgumentException("Target not found in " + plcScope.ScopeLabel + ": " + n);
                        if (SafetyGuard.IsSafetyObject(found, out string sReason))
                        {
                            skipped.Add(new { name = n, reason = "safety-protected:" + sReason });
                            continue;
                        }
                        var comp = (found as IEngineeringServiceProvider)?.GetService<ICompilable>();
                        if (comp == null) { skipped.Add(new { name = n, reason = "no-ICompilable-service" }); continue; }
                        targets.Add((n, comp));
                    }
                }
                else if (op == "dirty")
                {
                    void CollectDirtyTypes(PlcTypeGroup grp, int depth)
                    {
                        if (depth > 32 || targets.Count >= 128) return;
                        foreach (var t in grp.Types)
                        {
                            if (targets.Count >= 128) return;
                            if (t.IsConsistent) continue;
                            if (t.IsKnowHowProtected || SafetyGuard.IsSafetyObject(t, out _)) { skipped.Add(new { name = t.Name, reason = "protected" }); continue; }
                            var comp = t.GetService<ICompilable>();
                            if (comp != null) targets.Add((t.Name, comp));
                        }
                        foreach (var sub in grp.Groups) CollectDirtyTypes(sub, depth + 1);
                    }
                    void CollectDirtyBlocks(PlcBlockGroup grp, int depth)
                    {
                        if (depth > 32 || targets.Count >= 128) return;
                        foreach (var b in grp.Blocks)
                        {
                            if (targets.Count >= 128) return;
                            if (b.IsConsistent && b.ModifiedDate <= b.CompileDate) continue;
                            if (b.IsKnowHowProtected || SafetyGuard.IsSafetyObject(b, out _)) { skipped.Add(new { name = b.Name, reason = "protected" }); continue; }
                            var comp = b.GetService<ICompilable>();
                            if (comp != null) targets.Add((b.Name, comp));
                        }
                        foreach (var sub in grp.Groups) CollectDirtyBlocks(sub, depth + 1);
                    }
                    CollectDirtyTypes(plcScope.Types, 0);
                    CollectDirtyBlocks(plcScope.Blocks, 0);
                }
                else
                {
                    throw new ArgumentException("scope must be block, unit, dirty, or plc.");
                }

                int totalErrors = 0, totalWarnings = 0;
                var perTarget = new List<object>();
                foreach (var t in targets)
                {
                    var res = t.Compiler.Compile();
                    totalErrors += res.ErrorCount;
                    totalWarnings += res.WarningCount;
                    perTarget.Add(FormatStructuredCompile(plcId, op, t.Name, res, includeInfo, Math.Max(10, maxMessages / Math.Max(1, targets.Count)), null));
                }
                ClearContextCache();
                return new
                {
                    ok = totalErrors == 0,
                    plcId,
                    scope = op,
                    scopeLabel = plcScope.ScopeLabel,
                    compiledCount = targets.Count,
                    skippedCount = skipped.Count,
                    totalErrors,
                    totalWarnings,
                    results = perTarget.ToArray(),
                    skipped = skipped.ToArray(),
                    projectSaved = false
                };
            }
        }

        private static object FormatStructuredCompile(
            string plcId, string scope, string targetLabel, CompilerResult result,
            bool includeInfo, int maxMessages, Dictionary<string, string>? sourceLookup)
        {
            var items = new List<object>();
            int totalSeen = 0;
            void Walk(IEnumerable<CompilerResultMessage> msgs, string parentOwner, int depth)
            {
                if (depth > 16) return;
                foreach (var m in msgs)
                {
                    string st = m.State.ToString();
                    string desc = m.Description ?? "";
                    string owner = !string.IsNullOrWhiteSpace(m.Path) ? m.Path : parentOwner;
                    bool isImportant = st == "Error" || st == "Warning";
                    if ((includeInfo || isImportant) && !string.IsNullOrWhiteSpace(desc))
                    {
                        totalSeen++;
                        if (items.Count < maxMessages)
                        {
                            int? line = PlcSourceVelocity.TryExtractCompilerLine(desc);
                            string? snippet = null;
                            if (line.HasValue && sourceLookup != null)
                            {
                                string? matchedSource = FindSourceForOwner(owner, targetLabel, sourceLookup);
                                if (!string.IsNullOrEmpty(matchedSource))
                                    snippet = PlcSourceVelocity.ExtractSnippetAroundLine(matchedSource, line.Value, radius: 3);
                            }
                            items.Add(new
                            {
                                state = st,
                                owner,
                                path = m.Path,
                                line,
                                description = desc,
                                snippet,
                                errorCount = m.ErrorCount,
                                warningCount = m.WarningCount
                            });
                        }
                    }
                    string nextOwner = !string.IsNullOrWhiteSpace(m.Path)
                        ? m.Path
                        : (!string.IsNullOrWhiteSpace(desc) && m.Messages.Count > 0 ? desc : parentOwner);
                    Walk(m.Messages, nextOwner, depth + 1);
                }
            }
            Walk(result.Messages, targetLabel, 0);
            return new
            {
                ok = result.ErrorCount == 0 && result.State != CompilerResultState.Error,
                plcId,
                scope,
                target = targetLabel,
                state = result.State.ToString(),
                errors = result.ErrorCount,
                warnings = result.WarningCount,
                returnedMessages = items.Count,
                totalFilteredMessages = totalSeen,
                truncated = totalSeen > maxMessages,
                messages = items.ToArray(),
                projectSaved = false
            };
        }

        private static string? FindSourceForOwner(string owner, string targetLabel, Dictionary<string, string> sourceLookup)
        {
            if (sourceLookup.TryGetValue(targetLabel, out string? direct)) return direct;
            if (!string.IsNullOrWhiteSpace(owner))
            {
                foreach (var kv in sourceLookup)
                    if (owner.IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase) >= 0)
                        return kv.Value;
            }
            return null;
        }

        /// <summary>
        /// 事务级批量依赖拓扑生成多份 PLC 外部源码（UDT→FC→FB→DB→OB）与可选背景 DB，支持 dryRun 与提交后增量编译。
        /// </summary>
        public object PlcBatchGenerateSources(string plcId, string sourcesJson, string instanceDbsJson, bool compileAfter, bool dryRun)
        {
            CheckProject();
            if (!dryRun)
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
            }
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_batch_generate_sources");

            var entries = ParseBatchSourceEntries(sourcesJson);
            var instDbs = ParseInstanceDbSpecs(instanceDbsJson);
            if (compileAfter && !dryRun) safeguards().Require(GuardedOperation.Compile, mcp: true);
            if (entries.Count == 0 && instDbs.Count == 0)
                throw new ArgumentException("Supply at least one item in sourcesJson or instanceDbsJson.");

            // 1. 全量安全护栏、受保护对象与源码语法基础校验
            var sourceLookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries)
            {
                SafetyGuard.RequireNotSafetySource(e.Code, "plc_batch_generate_sources");
#if V16_COMBINED
                SiemensMCPServer.Extensions.LadV16Cpu.RequireSource(reference.Owner.TypeIdentifier ?? "", e.Language, e.Code);
#endif
                string[] declared = PlcSourceFiles.ExtractDeclaredNames(e.Code);
                if (declared.Length == 0)
                    throw new ArgumentException("No top-level PLC declaration found in source: " + e.Name);
                foreach (string declName in declared)
                {
                    RequireWriteTarget(e.TargetGroup, declName, explicitGroup: string.IsNullOrEmpty(e.TargetGroup) ? null : e.TargetGroup);
                    sourceLookup[declName] = e.Code;
                }
                if (string.IsNullOrWhiteSpace(e.Name))
                    e.Name = declared[0] + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                var validateInput = new PlcSourceInput { Name = e.Name, Language = e.Language, Code = e.Code, AllowBlockReplacement = true };
                validateInput.Validate(requireBlockReplacement: false);
                // 写前离线 SCL/DB/UDT 词法与结构预检：在进入博途事务前即拦截漏分号/未闭合块/C 风格运算符等低级错误
                if (!string.Equals(e.Language, "STL", StringComparison.OrdinalIgnoreCase))
                {
                    var lintErrs = LadV16SclLinter.LintCode(e.Code).Where(d => d.Severity == "error").ToList();
                    if (lintErrs.Count > 0)
                    {
                        var first = lintErrs[0];
                        throw new ArgumentException($"SCL/DB/UDT 预检拦截（{e.Name} 第 {first.Line} 行，共 {lintErrs.Count} 处错误）：{first.Message}");
                    }
                }
            }
            foreach (var idb in instDbs)
            {
                if (!ValidSimpleName(idb.Name) || !ValidSimpleName(idb.InstanceOfName))
                    throw new ArgumentException("Invalid InstanceDB name or instanceOfName.");
                RequireWriteTarget(idb.TargetGroup, idb.Name, explicitGroup: string.IsNullOrEmpty(idb.TargetGroup) ? null : idb.TargetGroup);
            }

            // 2. 自动依赖拓扑排序（UDT -> FC -> FB -> DB -> OB）
            var ordered = PlcSourceVelocity.OrderSourcesByDependency(entries, out var cycles);

            // 3. 预检已有对象安全状态与 DB Reinit 风险（精准单块导出，不导全站！）
            string stageDir = Path.Combine(artifactRoot, "plc-batch-gen", Guid.NewGuid().ToString("N"));
            string baseDbDir = Path.Combine(stageDir, "baseline-dbs");
            string candDbDir = Path.Combine(stageDir, "candidate-dbs");
            Directory.CreateDirectory(baseDbDir);
            Directory.CreateDirectory(candDbDir);

            var planSummary = new List<object>();
            int dbIdx = 0;
            foreach (var item in ordered)
            {
                var scope = ResolvePlcScope(software, item.Entry.UnitName);
                var existingMatches = new List<string>();
                foreach (string decl in item.DeclaredNames)
                {
                    var exBlk = FindBlockInScope(scope.Blocks, decl, out _);
                    if (exBlk != null)
                    {
                        SafetyGuard.RequireNotSafety(exBlk, "plc_batch_generate_sources:existing-block");
                        if (exBlk.IsKnowHowProtected)
                            throw new InvalidOperationException("Cannot overwrite Know-How protected block: " + decl);
                        existingMatches.Add(decl);
                        if (exBlk is GlobalDB || exBlk is InstanceDB)
                        {
                            // A failed baseline read is not evidence that a DB replacement is harmless.
                            exBlk.Export(new FileInfo(Path.Combine(baseDbDir, $"base-{dbIdx}.xml")), ExportOptions.None);
                            File.WriteAllText(Path.Combine(candDbDir, $"cand-{dbIdx++}.db"), item.Entry.Code, new UTF8Encoding(false));
                        }
                    }
                    var exType = FindTypeInScope(scope.Types, decl, out _);
                    if (exType != null)
                    {
                        SafetyGuard.RequireNotSafety(exType, "plc_batch_generate_sources:existing-type");
                        if (exType.IsKnowHowProtected)
                            throw new InvalidOperationException("Cannot overwrite Know-How protected UDT: " + decl);
                        existingMatches.Add(decl);
                    }
                }
                planSummary.Add(new
                {
                    sourceName = item.Entry.Name,
                    language = item.Entry.Language,
                    primaryKind = item.PrimaryKind,
                    declaredNames = item.DeclaredNames,
                    dependsOn = item.DependsOnEntries,
                    targetGroup = item.Entry.TargetGroup,
                    unitName = item.Entry.UnitName,
                    willOverwrite = existingMatches.ToArray()
                });
            }

            object? dbReinitRisk = SafetyGuard.AnalyzeDbReinitRisk(baseDbDir, candDbDir);
            if (dryRun)
            {
                return new
                {
                    ok = cycles.Count == 0,
                    dryRun = true,
                    plcId,
                    sourceCount = ordered.Count,
                    instanceDbCount = instDbs.Count,
                    dependencyCycles = cycles.ToArray(),
                    executionOrder = planSummary.ToArray(),
                    instanceDbs = instDbs.Select(d => new { d.Name, d.InstanceOfName, d.TargetGroup, d.UnitName, d.AutoNumber, d.Number }).ToArray(),
                    dbReinitRisk,
                    projectChanged = false
                };
            }

            // 4. 单次 ExclusiveAccess + 单次 Transaction 批量拓扑生成
            if (ordered.Any(o => o.DeclaredNames.Any(d =>
                FindBlockInScope(ResolvePlcScope(software, o.Entry.UnitName).Blocks, d, out _) != null ||
                FindTypeInScope(ResolvePlcScope(software, o.Entry.UnitName).Types, d, out _) != null)))
            {
                safeguards().Require(GuardedOperation.SourceReplacement, mcp: true);
            }

            var generatedObjects = new List<(string Name, string Kind, string Unit, object NativeObj)>();
            var createdIdbs = new List<object>();
            bool compileComplete = false, compileOk = false;

            using (var exclusive = portal!.ExclusiveAccess("TIA MCP batch generate PLC sources"))
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
                using (var tx = exclusive.Transaction(project!, "Batch generate PLC sources"))
                {
                    int seq = 0;
                    foreach (var item in ordered)
                    {
                        seq++;
                        var e = item.Entry;
                        var scope = ResolvePlcScope(software, e.UnitName);

                        // 如指定了 targetGroup 且单声明尚不存在，预先在目标组内占位以使 V16 生成直接落入该分组
                        if (!string.IsNullOrEmpty(e.TargetGroup) && item.DeclaredNames.Length == 1)
                        {
                            string singleName = item.DeclaredNames[0];
                            string kind = item.PrimaryKind == "TYPE" ? "PlcStruct"
                                : item.PrimaryKind == "FUNCTION" ? "FC"
                                : item.PrimaryKind == "FUNCTION_BLOCK" ? "FB"
                                : item.PrimaryKind == "DATA_BLOCK" ? "GlobalDB" : "";
                            if (kind.Length > 0)
                            {
                                bool udt = kind == "PlcStruct";
                                bool alreadySomewhere = udt
                                    ? FindTypeInScope(scope.Types, singleName, out _) != null
                                    : FindBlockInScope(scope.Blocks, singleName, out _) != null;
                                if (!alreadySomewhere)
                                {
                                    PlcBlockGroup bGrp = udt ? scope.Blocks : EnsureBlockGroup(scope.Blocks, e.TargetGroup);
                                    PlcTypeGroup tGrp = udt ? EnsureTypeGroup(scope.Types, e.TargetGroup) : scope.Types;
                                    string resDir = Path.Combine(stageDir, "reserve-" + seq);
                                    Directory.CreateDirectory(resDir);
                                    var placementStub = SourcePlacement.Create(e.Language, e.Code, false, false, e.TargetGroup);
                                    ReserveDeclaration(placementStub, resDir, bGrp, tGrp);
                                }
                            }
                        }

                        var extSources = scope.Sources.ExternalSources;
                        var existingSrc = extSources.Find(e.Name);
                        if (existingSrc != null)
                        {
                            if (!e.ReplaceExistingSource)
                                throw new InvalidOperationException("External source already exists: " + e.Name);
                            safeguards().Require(GuardedOperation.Delete, mcp: true);
                            existingSrc.Delete();
                        }

                        string fileExt = e.Language.Equals("UDT", StringComparison.OrdinalIgnoreCase) ? ".udt"
                            : e.Language.Equals("DB", StringComparison.OrdinalIgnoreCase) ? ".db"
                            : e.Language.Equals("STL", StringComparison.OrdinalIgnoreCase) ? ".awl" : ".scl";
                        string srcPath = Path.Combine(stageDir, $"src-{seq}{fileExt}");
                        File.WriteAllText(srcPath, e.Code, new UTF8Encoding(true));

                        var nativeSrc = extSources.CreateFromFile(e.Name, srcPath);
                        var gen = nativeSrc.GenerateBlocksFromSource(GenerateBlockOption.None);
                        if (gen == null || gen.Count == 0)
                            throw new InvalidOperationException("Source generation produced no objects for " + e.Name);

                        foreach (var g in gen)
                        {
                            SafetyGuard.RequireNotSafety(g, "plc_batch_generate_sources:generated");
                            string gName = Convert.ToString(g.GetType().GetProperty("Name")?.GetValue(g, null)) ?? "";
                            generatedObjects.Add((gName, g.GetType().Name, e.UnitName, g));
                        }

                        if (e.CleanupSourceAfterGenerate)
                        {
                            safeguards().Require(GuardedOperation.Delete, mcp: true);
                            nativeSrc.Delete();
                        }
                    }

                    foreach (var idb in instDbs)
                    {
                        var scope = ResolvePlcScope(software, idb.UnitName);
                        PlcBlockGroup grp = EnsureBlockGroup(scope.Blocks, idb.TargetGroup);
                        var created = grp.Blocks.CreateInstanceDB(idb.Name, idb.AutoNumber, idb.Number, idb.InstanceOfName);
                        SafetyGuard.RequireNotSafety(created, "plc_batch_generate_sources:create_instance_db");
                        createdIdbs.Add(new { created.Name, created.Number, created.InstanceOfName, group = idb.TargetGroup, unit = idb.UnitName });
                        generatedObjects.Add((created.Name, created.GetType().Name, idb.UnitName, created));
                    }

                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Batch source generation transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                ClearContextCache();

                // 5. 提交后可选对本批生成对象执行增量编译，附带报错行上下文片段
                object? compileReport = null;
                if (compileAfter && generatedObjects.Count > 0)
                {
                    int cErr = 0, cWarn = 0;
                    bool stateError = false;
                    var cList = new List<object>();
                    foreach (var obj in generatedObjects)
                    {
                        var comp = (obj.NativeObj as IEngineeringServiceProvider)?.GetService<ICompilable>();
                        if (comp == null) continue;
                        var res = comp.Compile();
                        stateError |= res.State == CompilerResultState.Error;
                        cErr += res.ErrorCount;
                        cWarn += res.WarningCount;
                        cList.Add(FormatStructuredCompile(plcId, "block", obj.Name, res, includeInfo: false, maxMessages: 30, sourceLookup));
                    }
                    compileComplete = cList.Count == generatedObjects.Count;
                    compileOk = compileComplete && !stateError && cErr == 0;
                    compileReport = new { ok = compileOk, compileComplete, totalErrors = cErr, totalWarnings = cWarn, results = cList.ToArray() };
                }

                return new
                {
                    ok = !compileAfter || compileOk,
                    changesCommitted = true,
                    plcId,
                    dependencyCycles = cycles.ToArray(),
                    generatedCount = generatedObjects.Count,
                    generated = generatedObjects.Select(g => new { g.Name, g.Kind, g.Unit }).ToArray(),
                    createdInstanceDbs = createdIdbs.ToArray(),
                    dbReinitRisk,
                    compileReport,
                    compileRequired = !compileOk,
                    projectSaved = false
                };
            }
        }

        private sealed class InstanceDbSpec
        {
            public string Name = "";
            public string InstanceOfName = "";
            public string TargetGroup = "";
            public string UnitName = "";
            public bool AutoNumber = true;
            public int Number;
        }

        private static List<PlcSourceVelocity.SourceBatchEntry> ParseBatchSourceEntries(string? json)
        {
            var list = new List<PlcSourceVelocity.SourceBatchEntry>();
            if (string.IsNullOrWhiteSpace(json)) return list;
            using var doc = JsonDocument.Parse(json!, JsonDefaults.DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("sourcesJson must be a JSON array.");
            if (doc.RootElement.GetArrayLength() > 64)
                throw new ArgumentException("At most 64 sources are allowed per batch call.");
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                LadV16BatchInput.Source(el, list.Count);
                list.Add(new PlcSourceVelocity.SourceBatchEntry
                {
                    Name = StrProp(el, "name").Trim(),
                    Language = StrProp(el, "language", fallback: "SCL").Trim().ToUpperInvariant(),
                    Code = StrProp(el, "code", required: true),
                    TargetGroup = StrProp(el, "targetGroup").Trim().Trim('/'),
                    UnitName = StrProp(el, "unitName").Trim(),
                    CleanupSourceAfterGenerate = BoolProp(el, "cleanupSourceAfterGenerate", true),
                    ReplaceExistingSource = BoolProp(el, "replaceExistingSource", true)
                });
            }
            return list;
        }

        private static List<InstanceDbSpec> ParseInstanceDbSpecs(string? json)
        {
            var list = new List<InstanceDbSpec>();
            if (string.IsNullOrWhiteSpace(json)) return list;
            using var doc = JsonDocument.Parse(json!, JsonDefaults.DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("instanceDbsJson must be a JSON array.");
            if (doc.RootElement.GetArrayLength() > 128)
                throw new ArgumentException("At most 128 InstanceDB items are allowed per call.");
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                LadV16BatchInput.Instance(el, list.Count);
                list.Add(new InstanceDbSpec
                {
                    Name = StrProp(el, "name", required: true).Trim(),
                    InstanceOfName = StrProp(el, "instanceOfName", required: true).Trim(),
                    TargetGroup = StrProp(el, "targetGroup").Trim().Trim('/'),
                    UnitName = StrProp(el, "unitName").Trim(),
                    AutoNumber = BoolProp(el, "autoNumber", true),
                    Number = IntProp(el, "number", fallback: 0)
                });
            }
            return list;
        }

        /// <summary>
        /// 局部源码补丁（patch_source）、批量变量表与用户常量直写（batch_tags）、以及批量创建背景 DB（create_instance_dbs）。
        /// </summary>
        public object PlcPatchAndBatchTags(string plcId, string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            if (!dryRun)
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
            }
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_patch_and_batch_tags:" + action);
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            LadV16BatchInput.Validate(op, args);
            if (op == "patch_source")
            {
                string blockName = StrProp(args, "blockName", required: true).Trim();
                string unitName = StrProp(args, "unitName").Trim();
                string expectedSha = StrProp(args, "expectedSha256").Trim();
                bool compileAfter = BoolProp(args, "compileAfter", false);
                if (compileAfter && !dryRun) safeguards().Require(GuardedOperation.Compile, mcp: true);

                if (!args.TryGetProperty("edits", out var editsEl) || editsEl.ValueKind != JsonValueKind.Array || editsEl.GetArrayLength() == 0)
                    throw new ArgumentException("edits must be a non-empty JSON array of {target, replacement, replaceAll?}.");
                var edits = new List<PlcSourceVelocity.SourcePatchEdit>();
                foreach (var eEl in editsEl.EnumerateArray())
                {
                    if (eEl.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each patch edit must be a JSON object.");
                    edits.Add(new PlcSourceVelocity.SourcePatchEdit
                    {
                        Target = StrProp(eEl, "target", required: true),
                        Replacement = eEl.TryGetProperty("replacement", out var replacement) && replacement.ValueKind == JsonValueKind.String
                            ? replacement.GetString()! : throw new ArgumentException("Specify replacement explicitly, including an empty replacement."),
                        ReplaceAll = BoolProp(eEl, "replaceAll", false)
                    });
                }

                var scope = ResolvePlcScope(software, unitName);
                object? targetObj = (object?)FindBlockInScope(scope.Blocks, blockName, out string groupPath);
                string language = "SCL";
                if (targetObj is PlcBlock blk)
                {
                    SafetyGuard.RequireNotSafety(blk, "plc_patch_source");
                    if (blk.IsKnowHowProtected) throw new InvalidOperationException("Cannot patch Know-How protected block: " + blockName);
                    string pl = blk.ProgrammingLanguage.ToString();
                    if (pl != "SCL" && pl != "STL" && pl != "DB")
                        throw new NotSupportedException("patch_source supports SCL/STL/DB/UDT only (block language is " + pl + ").");
                    language = pl;
                }
                else
                {
                    var tp = FindTypeInScope(scope.Types, blockName, out groupPath);
                    if (tp == null) throw new ArgumentException("PLC block or UDT not found: " + blockName);
                    SafetyGuard.RequireNotSafety(tp, "plc_patch_source");
                    if (tp.IsKnowHowProtected) throw new InvalidOperationException("Cannot patch Know-How protected UDT: " + blockName);
                    targetObj = tp;
                    language = "UDT";
                }

                RequireWriteTarget(groupPath, blockName, explicitGroup: string.IsNullOrEmpty(groupPath) ? null : groupPath);
                if (!(targetObj is IGenerateSource genSource))
                    throw new NotSupportedException("Target does not support native GenerateSource: " + blockName);

                string stageDir = Path.Combine(artifactRoot, "plc-patch-source", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);
                var currentFile = new FileInfo(Path.Combine(stageDir, "before.scl"));
                scope.Sources.GenerateSource(new[] { genSource }, currentFile, GenerateOptions.None);
                string originalCode = File.ReadAllText(currentFile.FullName, Encoding.UTF8);
                string beforeSha = TextListDocument.Hash(originalCode);
                if (!string.IsNullOrEmpty(expectedSha) && !string.Equals(beforeSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Source SHA-256 mismatch; reread with plc_read_context (actual: " + beforeSha + ").");

                string patchedCode = PlcSourceVelocity.ApplySourcePatches(originalCode, edits, out int replacements);
                SafetyGuard.RequireNotSafetySource(patchedCode, "plc_patch_source");
#if V16_COMBINED
                SiemensMCPServer.Extensions.LadV16Cpu.RequireSource(reference.Owner.TypeIdentifier ?? "", language, patchedCode);
#endif
                var declarations = PlcSourceFiles.ExtractDeclaredNames(patchedCode);
                if (declarations.Length != 1 || !string.Equals(declarations[0], blockName, StringComparison.Ordinal))
                    throw new ArgumentException("A source patch must keep the selected block name and may not introduce other declarations.");
                if (!string.Equals(language, "STL", StringComparison.OrdinalIgnoreCase))
                {
                    var lintErrs = LadV16SclLinter.LintCode(patchedCode).Where(d => d.Severity == "error").ToList();
                    if (lintErrs.Count > 0)
                    {
                        var first = lintErrs[0];
                        throw new ArgumentException($"补丁后源码预检拦截（{blockName} 第 {first.Line} 行，共 {lintErrs.Count} 处错误）：{first.Message}");
                    }
                }
                string afterSha = TextListDocument.Hash(patchedCode);

                object? dbReinitRisk = null;
                if (targetObj is GlobalDB || targetObj is InstanceDB)
                {
                    string bDir = Path.Combine(stageDir, "base-db");
                    string cDir = Path.Combine(stageDir, "cand-db");
                    Directory.CreateDirectory(bDir); Directory.CreateDirectory(cDir);
                    File.WriteAllText(Path.Combine(bDir, "before.db"), originalCode, new UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(cDir, "after.db"), patchedCode, new UTF8Encoding(false));
                    dbReinitRisk = SafetyGuard.AnalyzeDbReinitRisk(bDir, cDir);
                }

                int linesBefore = originalCode.Replace("\r\n", "\n").Split('\n').Length;
                int linesAfter = patchedCode.Replace("\r\n", "\n").Split('\n').Length;

                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        plcId,
                        blockName,
                        unitName,
                        groupPath,
                        language,
                        replacements,
                        linesBefore,
                        linesAfter,
                        beforeSha256 = beforeSha,
                        afterSha256 = afterSha,
                        dbReinitRisk,
                        projectChanged = false
                    };
                }

                safeguards().Require(GuardedOperation.SourceReplacement, mcp: true);
                safeguards().Require(GuardedOperation.Delete, mcp: true);

                string ext = language == "UDT" ? ".udt" : language == "DB" ? ".db" : language == "STL" ? ".awl" : ".scl";
                string patchedFile = Path.Combine(stageDir, "patched" + ext);
                File.WriteAllText(patchedFile, patchedCode, new UTF8Encoding(true));
                string tempSrcName = "mcp_patch_" + Guid.NewGuid().ToString("N").Substring(0, 10);

                bool compileOk = false;
                object? compileReport = null;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP patch PLC source"))
                {
                    RequireProjectWrite();
                    RequireOfflineIfPlc(plcId);
                    var checkedFile = new FileInfo(Path.Combine(stageDir, "verified.scl"));
                    scope.Sources.GenerateSource(new[] { genSource }, checkedFile, GenerateOptions.None);
                    if (!string.Equals(originalCode, File.ReadAllText(checkedFile.FullName, Encoding.UTF8), StringComparison.Ordinal))
                        throw new InvalidOperationException("Source changed during patch preparation. Read the block again.");
                    object regenerated;
                    using (var tx = exclusive.Transaction(project!, "Patch PLC source " + blockName))
                    {
                        var nativeSrc = scope.Sources.ExternalSources.CreateFromFile(tempSrcName, patchedFile);
                        var gen = nativeSrc.GenerateBlocksFromSource(GenerateBlockOption.None);
                        if (gen == null || gen.Count == 0)
                            throw new InvalidOperationException("Patched source generation produced no objects.");
                        if (gen.Count != 1 || !string.Equals(gen.First().GetType().GetProperty("Name")?.GetValue(gen.First(), null) as string, blockName, StringComparison.Ordinal))
                            throw new InvalidOperationException("Generated object differs from the selected patch target.");
                        foreach (var g in gen) SafetyGuard.RequireNotSafety(g, "plc_patch_source");
                        regenerated = gen.First();
                        nativeSrc.Delete();
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Patch source transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    ClearContextCache();

                    if (compileAfter)
                    {
                        var comp = (regenerated as IEngineeringServiceProvider)?.GetService<ICompilable>();
                        if (comp != null)
                        {
                            var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [blockName] = patchedCode };
                            var result = comp.Compile();
                            compileOk = result.ErrorCount == 0 && result.State != CompilerResultState.Error;
                            compileReport = FormatStructuredCompile(plcId, "block", blockName, result, includeInfo: false, maxMessages: 30, lookup);
                        }
                    }
                }

                return new
                {
                    ok = !compileAfter || compileOk,
                    changesCommitted = true,
                    action = op,
                    plcId,
                    blockName,
                    unitName,
                    groupPath,
                    language,
                    replacements,
                    linesBefore,
                    linesAfter,
                    beforeSha256 = beforeSha,
                    afterSha256 = afterSha,
                    dbReinitRisk,
                    compileReport,
                    compileRequired = !compileOk,
                    projectSaved = false
                };
            }

            if (op == "batch_tags")
            {
                string tableName = StrProp(args, "tableName", required: true).Trim();
                string targetGroup = StrProp(args, "targetGroup").Trim().Trim('/');
                string unitName = StrProp(args, "unitName").Trim();
                bool overwrite = BoolProp(args, "overwrite", true);
                string culture = StrProp(args, "culture", fallback: "zh-CN").Trim();
                if (!ValidSimpleName(tableName)) throw new ArgumentException("Invalid tag table name.");
                RequireWriteTarget(targetGroup, tableName, explicitGroup: string.IsNullOrEmpty(targetGroup) ? null : targetGroup);

                var tagSpecs = new List<(string Name, string DataType, string Address, string Comment, bool? Acc, bool? Wrt, bool? Vis)>();
                if (args.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tagsEl.EnumerateArray())
                    {
                        if (t.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each tag entry must be an object.");
                        string tName = StrProp(t, "name", required: true).Trim();
                        string tType = StrProp(t, "dataType", required: true).Trim();
                        string tAddr = LadV16BatchInput.Address(tName, tType, StrProp(t, "address").Trim());
                        string tCmt = StrProp(t, "comment");
                        bool? OptionalFlag(string key) => t.TryGetProperty(key, out var value) ? (bool?)value.GetBoolean() : null;
                        bool? acc = OptionalFlag("externalAccessible");
                        bool? wrt = OptionalFlag("externalWritable");
                        bool? vis = OptionalFlag("externalVisible");
                        tagSpecs.Add((tName, tType, tAddr, tCmt, acc, wrt, vis));
                    }
                }

                var constSpecs = new List<(string Name, string DataType, string Value, string Comment)>();
                if (args.TryGetProperty("constants", out var constEl) && constEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in constEl.EnumerateArray())
                    {
                        if (c.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each constant entry must be an object.");
                        constSpecs.Add((
                            StrProp(c, "name", required: true).Trim(),
                            StrProp(c, "dataType", required: true).Trim(),
                            StrProp(c, "value", required: true).Trim(),
                            StrProp(c, "comment")
                        ));
                    }
                }

                if (tagSpecs.Count == 0 && constSpecs.Count == 0)
                    throw new ArgumentException("Supply at least one item in 'tags' or 'constants'.");
#if V16_COMBINED
                SiemensMCPServer.Extensions.LadV16Cpu.RequireTags(reference.Owner.TypeIdentifier ?? "",
                    tagSpecs.Select(t => (t.DataType, t.Address)).Concat(constSpecs.Select(c => (c.DataType, ""))));
#endif

                var incoming = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string name in tagSpecs.Select(t => t.Name).Concat(constSpecs.Select(t => t.Name)))
                {
                    if (!ValidSimpleName(name) || name.StartsWith("F_", StringComparison.OrdinalIgnoreCase) || !incoming.Add(name))
                        throw new ArgumentException("Invalid, safety-prefixed or duplicate PLC symbol: " + name);
                }
                if (tableName.StartsWith("F_", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Safety-prefixed tag table is read-only.");
                var tagNames = new HashSet<string>(tagSpecs.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                var constantNames = new HashSet<string>(constSpecs.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
                bool hasComments = tagSpecs.Any(t => t.Comment.Length != 0) || constSpecs.Any(c => c.Comment.Length != 0);
                CultureInfo? commentCulture = hasComments
                    ? LadV16BatchInput.CommentCulture(culture, project!.LanguageSettings.ActiveLanguages.Select(l => l.Culture.Name))
                    : null;
                void ValidateAddresses()
                {
                    var ranges = new List<(char Area, long Start, long End, string Label, bool Batch)>();
                    void Add(string address, string label, bool batch)
                    {
                        if (string.IsNullOrEmpty(address)) return;
                        if (!LadV16ProductionAudit.TryParseMemoryBitRange(address, out char area, out long start, out long end))
                        {
                            if (batch) throw new ArgumentException("Unsupported physical address: " + address);
                            return;
                        }
                        ranges.Add((area, start, end, label + "(" + address + ")", batch));
                    }
                    foreach (var tag in tagSpecs) Add(tag.Address, tableName + "." + tag.Name, true);
                    void Visit(PlcTagTableGroup group, string path, string unit, int depth)
                    {
                        if (depth > 64) throw new InvalidOperationException("Tag group nesting exceeds inspection limit.");
                        foreach (var table in group.TagTables)
                        {
                            bool target = string.Equals(unitName, unit, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(targetGroup, path, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(tableName, table.Name, StringComparison.OrdinalIgnoreCase);
                            if (target) SafetyGuard.RequireNotSafety(table, op);
                            bool sameUnit = string.Equals(unitName, unit, StringComparison.OrdinalIgnoreCase);
                            if (sameUnit)
                            {
                                foreach (var constant in table.UserConstants)
                                {
                                    if (tagNames.Contains(constant.Name))
                                        throw new ArgumentException($"PLC tag {constant.Name} conflicts with a user constant in {table.Name}.");
                                    if (constantNames.Contains(constant.Name) && (!target || !overwrite))
                                        throw new ArgumentException($"User constant already exists in {table.Name}: {constant.Name}.");
                                }
                            }
                            foreach (var tag in table.Tags)
                            {
                                if (sameUnit && (constantNames.Contains(tag.Name) || !target && tagNames.Contains(tag.Name)))
                                    throw new ArgumentException($"PLC symbol already exists in {table.Name}: {tag.Name}.");
                                if (target && tagNames.Contains(tag.Name))
                                {
                                    if (!overwrite) throw new ArgumentException("Tag already exists: " + tag.Name);
                                    var update = tagSpecs.Single(t => t.Name.Equals(tag.Name, StringComparison.OrdinalIgnoreCase));
                                    if (update.Address.Length > 0) continue;
                                    if (!string.Equals(update.DataType, tag.DataTypeName, StringComparison.OrdinalIgnoreCase))
                                        throw new ArgumentException("Changing a tag type requires an explicit address.");
                                }
                                Add(tag.LogicalAddress ?? "", string.Join("/", new[] { unit, path, table.Name + "." + tag.Name }
                                    .Where(segment => !string.IsNullOrEmpty(segment))), false);
                            }
                        }
                        foreach (var sub in group.Groups) Visit(sub, path.Length == 0 ? sub.Name : path + "/" + sub.Name, unit, depth + 1);
                    }
                    Visit(software.TagTableGroup, "", "", 0);
                    var provider = software.GetService<PlcUnitProvider>();
                    if (provider != null)
                        foreach (var unit in provider.UnitGroup.Units) Visit(unit.TagTableGroup, "", unit.Name, 0);
                    foreach (var byArea in ranges.GroupBy(r => r.Area))
                    {
                        long maxEnd = -1, maxBatchEnd = -1;
                        string longest = "", longestBatch = "";
                        foreach (var r in byArea.OrderBy(r => r.Start))
                        {
                            if (r.Start <= (r.Batch ? maxEnd : maxBatchEnd))
                                throw new ArgumentException($"Overlapping physical address in batch_tags: {r.Label} overlaps {(r.Batch ? longest : longestBatch)}.");
                            if (r.End > maxEnd) { maxEnd = r.End; longest = r.Label; }
                            if (r.Batch && r.End > maxBatchEnd) { maxBatchEnd = r.End; longestBatch = r.Label; }
                        }
                    }
                }

                if (dryRun)
                {
                    ResolvePlcScope(software, unitName);
                    ValidateAddresses();
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        plcId,
                        tableName,
                        targetGroup,
                        unitName,
                        tagCount = tagSpecs.Count,
                        constantCount = constSpecs.Count,
                        overwrite,
                        commentCulture = commentCulture?.Name,
                        addressOverlapCheckPassed = true,
                        projectChanged = false
                    };
                }

                var scope = ResolvePlcScope(software, unitName);
                int createdTags = 0, updatedTags = 0, createdConsts = 0, updatedConsts = 0;

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP batch PLC tags"))
                using (var tx = exclusive.Transaction(project!, "Batch update PLC tag table " + tableName))
                {
                    RequireProjectWrite();
                    RequireOfflineIfPlc(plcId);
                    ValidateAddresses();
                    PlcTagTableGroup ttGrp = EnsureTagTableGroup(scope.TagTables, targetGroup);
                    var table = ttGrp.TagTables.Find(tableName) ?? ttGrp.TagTables.Create(tableName);
                    SafetyGuard.RequireNotSafety(table, "plc_patch_and_batch_tags:batch_tags");

                    foreach (var ts in tagSpecs)
                    {
                        var existing = table.Tags.Find(ts.Name);
                        PlcTag tag;
                        if (existing != null)
                        {
                            if (!overwrite) throw new InvalidOperationException("PLC tag already exists (overwrite=false): " + ts.Name);
                            tag = existing;
                            tag.DataTypeName = ts.DataType;
                            if (!string.IsNullOrEmpty(ts.Address)) tag.LogicalAddress = ts.Address;
                            updatedTags++;
                        }
                        else
                        {
                            tag = string.IsNullOrEmpty(ts.Address)
                                ? table.Tags.Create(ts.Name)
                                : table.Tags.Create(ts.Name, ts.DataType, ts.Address);
                            if (string.IsNullOrEmpty(ts.Address)) tag.DataTypeName = ts.DataType;
                            createdTags++;
                        }
                        if (ts.Acc.HasValue) tag.ExternalAccessible = ts.Acc.Value;
                        if (ts.Wrt.HasValue) tag.ExternalWritable = ts.Wrt.Value;
                        if (ts.Vis.HasValue) tag.ExternalVisible = ts.Vis.Value;
                        if (!string.IsNullOrEmpty(ts.Comment) && commentCulture != null)
                            SetBatchComment(tag.Comment, commentCulture, ts.Comment);
                    }

                    foreach (var cs in constSpecs)
                    {
                        var existing = table.UserConstants.Find(cs.Name);
                        PlcUserConstant uc;
                        if (existing != null)
                        {
                            if (!overwrite) throw new InvalidOperationException("PLC user constant already exists (overwrite=false): " + cs.Name);
                            uc = existing;
                            uc.DataTypeName = cs.DataType;
                            uc.Value = cs.Value;
                            updatedConsts++;
                        }
                        else
                        {
                            uc = table.UserConstants.Create(cs.Name, cs.DataType, cs.Value);
                            createdConsts++;
                        }
                        if (!string.IsNullOrEmpty(cs.Comment) && commentCulture != null)
                            SetBatchComment(uc.Comment, commentCulture, cs.Comment);
                    }

                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Batch tags transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    tableName,
                    targetGroup,
                    unitName,
                    createdTags,
                    updatedTags,
                    createdConstants = createdConsts,
                    updatedConstants = updatedConsts,
                    projectSaved = false
                };
            }

            if (op == "create_instance_dbs")
            {
                if (!args.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array || itemsEl.GetArrayLength() == 0)
                    throw new ArgumentException("items must be a non-empty JSON array.");
                var specs = ParseInstanceDbSpecs(itemsEl.GetRawText());
                foreach (var s in specs)
                {
                    if (!ValidSimpleName(s.Name) || !ValidSimpleName(s.InstanceOfName))
                        throw new ArgumentException("Invalid InstanceDB name or instanceOfName.");
                    RequireWriteTarget(s.TargetGroup, s.Name, explicitGroup: string.IsNullOrEmpty(s.TargetGroup) ? null : s.TargetGroup);
                }
                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        plcId,
                        count = specs.Count,
                        items = specs.Select(s => new { s.Name, s.InstanceOfName, s.TargetGroup, s.UnitName, s.AutoNumber, s.Number }).ToArray(),
                        projectChanged = false
                    };
                }

                var createdList = new List<object>();
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP batch create InstanceDBs"))
                using (var tx = exclusive.Transaction(project!, "Batch create InstanceDBs"))
                {
                    foreach (var s in specs)
                    {
                        var scope = ResolvePlcScope(software, s.UnitName);
                        PlcBlockGroup grp = EnsureBlockGroup(scope.Blocks, s.TargetGroup);
                        var db = grp.Blocks.CreateInstanceDB(s.Name, s.AutoNumber, s.Number, s.InstanceOfName);
                        SafetyGuard.RequireNotSafety(db, "plc_patch_and_batch_tags:create_instance_dbs");
                        createdList.Add(new { db.Name, db.Number, db.InstanceOfName, group = s.TargetGroup, unit = s.UnitName });
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Batch InstanceDB creation transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                ClearContextCache();
                return new { ok = true, action = op, plcId, createdCount = createdList.Count, created = createdList.ToArray(), projectSaved = false };
            }

            throw new ArgumentException("Unknown plc_patch_and_batch_tags action: " + action);
        }

        private static void SetBatchComment(MultilingualText? mlText, CultureInfo culture, string value)
        {
            var item = mlText?.Items.FirstOrDefault(it => it.Language?.Culture?.Equals(culture) == true);
            if (item == null)
                throw new InvalidOperationException("未找到变量注释语言 " + culture.Name + "，已中止本次批量事务。");
            item.Text = value;
        }
    }
}
