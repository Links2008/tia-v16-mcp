using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SiemensMCPServer.Analysis;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 全仓跨 PLC + HMI 符号安全重命名规划器（plan_symbol_refactor_v16）：
    /// 基于精确静态交叉引用定位全仓所有精确匹配与前缀成员引用位点（按 PLC 隔离、跳过无关局部变量、拦截安全块与命名冲突），
    /// 输出按文件与工具分组的可审查重构计划，避免盲目文本替换误伤注释或子串。
    /// </summary>
    internal static class LadV16SymbolRefactor
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        internal sealed class Input
        {
            [JsonRequired] public string OldSymbol { get; set; } = "";
            [JsonRequired] public string NewSymbol { get; set; } = "";
            public string DeviceId { get; set; } = "";
            public bool Exact { get; set; } = false;
            public int Offset { get; set; }
            public int MaxItems { get; set; } = 200;
            public string ExpectedSelectionSha256 { get; set; } = "";
            public string SessionId { get; set; } = "";
            public LadV16CrossReferences.Resource[] Resources { get; set; } = Array.Empty<LadV16CrossReferences.Resource>();
            public LadV16CrossReferences.Mapping[] Mappings { get; set; } = Array.Empty<LadV16CrossReferences.Mapping>();
        }

        public static object Schema()
        {
            var name = new { type = "string", minLength = 1, maxLength = 512 };
            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "oldSymbol", "newSymbol" },
                properties = new
                {
                    oldSymbol = new { type = "string", minLength = 1, maxLength = 256, description = "待重命名的原全局符号或块/DB/字段名（如 MotorRun 或 DB_Motor.Speed）。" },
                    newSymbol = new { type = "string", minLength = 1, maxLength = 256, description = "目标新符号名（禁止 F_ 安全前缀或与现有符号冲突）。" },
                    deviceId = new { type = "string", maxLength = 512, description = "可选：限定只规划指定 PLC/HMI 设备的变更。" },
                    exact = new { type = "boolean", @default = false, description = "false（默认）时同时包含子成员路径（如改名 DB_Motor 同时覆盖 DB_Motor.Speed）。" },
                    offset = new { type = "integer", minimum = 0, @default = 0 },
                    maxItems = new { type = "integer", minimum = 1, maximum = 200, @default = 200 },
                    expectedSelectionSha256 = new { type = "string", pattern = "^[0-9a-fA-F]{64}$", description = "翻页时传回首页 selectionSha256，防止合并不同工程版本的计划。" },
                    sessionId = new { type = "string", maxLength = 64, description = "可选：复用 xref_session_v16 会话 ID 零重解析规划千块级重构。" },
                    resources = new
                    {
                        type = "array",
                        maxItems = 256,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "deviceId", "path", "xml" },
                            properties = new { deviceId = name, path = name, xml = new { type = "string", maxLength = 4194304 } }
                        }
                    },
                    mappings = new
                    {
                        type = "array",
                        maxItems = 256,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "hmiId", "connection", "plcId" },
                            properties = new { hmiId = name, connection = name, plcId = name }
                        }
                    }
                }
            };
        }

        public static JsonElement Run(JsonElement args)
        {
            var input = ExtensionWire.Parse<Input>(args);
            string oldSym = (input.OldSymbol ?? "").Trim();
            string newSym = (input.NewSymbol ?? "").Trim();
            if (oldSym.Length == 0 || newSym.Length == 0 || oldSym.Any(char.IsControl) || newSym.Any(char.IsControl))
                throw new ArgumentException("oldSymbol 与 newSymbol 不能为空或包含控制字符。");
            if (Names.Equals(oldSym, newSym))
                throw new ArgumentException("newSymbol 不能与 oldSymbol 相同。");
            if (input.Offset < 0 || input.MaxItems < 1 || input.MaxItems > 200 || input.Resources == null || input.Resources.Length > 256 ||
                input.DeviceId == null || (input.DeviceId.Length != 0 && !LadV16CrossReferences.Valid(input.DeviceId)))
                throw new ArgumentException("Check deviceId and resources (up to 256). Use offset >= 0 and maxItems 1..200.");
            if (newSym.Length > 256 || oldSym.Length > 256 || newSym.Split('.').Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 128 ||
                !(char.IsLetter(k[0]) || k[0] == '_') || k.Any(c => !char.IsLetterOrDigit(c) && c != '_')))
                throw new ArgumentException("Use a dotted symbolic identifier for newSymbol.");
            if (oldSym.Split('.').Concat(newSym.Split('.')).Any(k => k.Trim('"').StartsWith("F_", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("安全护栏拦截：禁止对 F_ 安全符号执行自动化重命名规划。");

            if (oldSym.LastIndexOf('.') != newSym.LastIndexOf('.') ||
                !Names.Equals(oldSym.Substring(0, oldSym.LastIndexOf('.') + 1), newSym.Substring(0, newSym.LastIndexOf('.') + 1)))
                throw new ArgumentException("Rename one symbol or member at a time. Keep the same parent path, e.g. Line.Speed → Line.Rate.");

            var sessionGaps = Array.Empty<string>();
            var parsedList = new List<LadV16CrossReferences.ParsedResource>();
            var mapDict = new Dictionary<string, string>(Names);
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out var snap, out var smap, out sessionGaps))
                    throw new ArgumentException("找不到指定会话或会话已过期: " + input.SessionId);
                parsedList.AddRange(snap);
                foreach (var kv in smap) mapDict[kv.Key] = kv.Value;
            }
            int nodeCounter = 0;
            foreach (var r in input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>())
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Xml)) throw new ArgumentException("Every resource must include non-empty V16 XML.");
                parsedList.Add(LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter));
            }
            if (parsedList.Count == 0)
                throw new ArgumentException("请通过 sessionId 或 resources 提供至少 1 份 V16 导出资源。");

            mapDict = LadV16CrossReferences.MergeMappings(input.Mappings, mapDict);
            parsedList = parsedList.OrderBy(r => r.DeviceId, StringComparer.Ordinal).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
            if (parsedList.Select(r => r.DeviceId + "\n" + r.Path).Distinct(Names).Count() != parsedList.Count)
                throw new ArgumentException("Duplicate deviceId and path. Supply only one version of each resource.");

            var allDecls = new List<(string plc, string name, string address, string dataType)>();
            var hmiInputs = new List<HmiResourceInput>();
            var declaredSymbols = new HashSet<string>(Names);
            var proposedSymbols = new HashSet<string>(Names);
            var owners = new HashSet<string>(Names);
            var declarationCount = 0;
            var excludedMembers = 0;
            var blockedBySafety = new List<object>();
            var plcEdits = new List<object>();
            var affectedFiles = new HashSet<string>(Names);

            foreach (var res in parsedList)
            {
                if (res.IsHmi && res.HmiInput != null)
                {
                    hmiInputs.Add(res.HmiInput);
                    continue;
                }
                allDecls.AddRange(res.Declarations);
                if (!string.IsNullOrEmpty(input.DeviceId) && !Names.Equals(res.DeviceId, input.DeviceId)) continue;

                foreach (var row in res.PlcRows)
                {
                    if (string.Equals(row.Access, "declaration", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(row.Scope, "LocalVariable", StringComparison.OrdinalIgnoreCase))
                    {
                        declaredSymbols.Add(row.Symbol);
                    }
                }

                foreach (var row in res.PlcRows)
                {
                    // 跳过块内局部变量（避免同名局部 #Start 误参与全局 Start 重命名）
                    if (string.Equals(row.Scope, "LocalVariable", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!LadV16CrossReferences.MatchesSymbol(oldSym, row.Symbol, input.Exact))
                    {
                        if (input.Exact && LadV16CrossReferences.MatchesSymbol(oldSym, row.Symbol, false)) excludedMembers++;
                        continue;
                    }

                    string proposed = RewriteSymbol(row.Symbol, oldSym, newSym);
                    owners.Add(res.DeviceId);
                    proposedSymbols.Add(proposed);
                    if (row.Access == "declaration" && Names.Equals(row.Symbol, oldSym)) declarationCount++;
                    if (res.IsSafety || row.Symbol.Split('.').Any(k => k.StartsWith("F_", StringComparison.OrdinalIgnoreCase)))
                    {
                        blockedBySafety.Add(new
                        {
                            deviceId = res.DeviceId,
                            path = res.Path,
                            block = res.BlockName,
                            symbol = row.Symbol,
                            reason = "F-CPU 安全对象受 SafetyGuard 永久只读保护，禁止自动重命名。"
                        });
                        continue;
                    }

                    affectedFiles.Add(res.DeviceId + ":" + res.Path);
                    string recommendedTool = row.Language == "LAD" ? "edit_lad_v16"
                        : row.Language == "SCL" ? "plc_patch_and_batch_tags(patch_source,dryRun=true)"
                        : row.Language == "WATCH" ? "plc_create_watch_table(dryRun=true)"
                        : "plc_preview_xml_import";

                    plcEdits.Add(new
                    {
                        deviceId = row.PlcId,
                        path = row.Path,
                        block = row.Block,
                        network = row.Network,
                        uid = row.Uid,
                        language = row.Language,
                        access = row.Access,
                        beforeSymbol = row.Symbol,
                        afterSymbol = proposed,
                        recommendedTool
                    });
                }
            }

            // 同步定位受影响的 HMI 绑定
            var gaps = new HashSet<string>(sessionGaps, Names);
            foreach (var resource in parsedList.Where(r => string.IsNullOrEmpty(input.DeviceId) || Names.Equals(r.DeviceId, input.DeviceId) || r.IsHmi))
                foreach (var gap in resource.Limitations) gaps.Add(gap);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDecls, mapDict, gaps, controllerTargets: true);
            var hmiEdits = new List<object>();
            foreach (var h in hmiRows)
            {
                if (!string.IsNullOrEmpty(input.DeviceId) && !Names.Equals(h.PlcId, input.DeviceId) && !Names.Equals(h.HmiId, input.DeviceId))
                    continue;
                if (h.Status == "internal") continue;
                string field = LadV16CrossReferences.ControllerField(h.ControllerSymbol);
                if (!LadV16CrossReferences.MatchesSymbol(oldSym, h.Symbol, input.Exact) &&
                    !LadV16CrossReferences.MatchesSymbol(oldSym, field, input.Exact))
                {
                    if (input.Exact && LadV16CrossReferences.MatchesSymbol(oldSym, h.Symbol, false)) excludedMembers++;
                    continue;
                }
                string original = h.ControllerSymbol.Length > 0 ? h.ControllerSymbol : h.Symbol;
                string renamed = RewriteControllerSymbol(original, oldSym, newSym);
                if (h.Status != "mapped" || Names.Equals(renamed, original))
                {
                    gaps.Add(h.Path + ":review-binding");
                    continue;
                }
                affectedFiles.Add(h.HmiId + ":" + h.Path);
                hmiEdits.Add(new
                {
                    hmiId = h.HmiId,
                    plcId = h.PlcId,
                    path = h.Path,
                    screen = h.Screen,
                    control = h.Control,
                    tag = h.Tag,
                    connection = h.Connection,
                    beforeControllerSymbol = h.ControllerSymbol,
                    afterControllerSymbol = renamed,
                    xPath = h.XPath,
                    linkType = "ControllerTag",
                    recommendedTool = "rebind_references"
                });
            }

            bool nameCollision = declaredSymbols.Contains(newSym) || proposedSymbols.Overlaps(declaredSymbols);
            var limitations = gaps.OrderBy(g => g, StringComparer.Ordinal).ToArray();
            string selectionSha256 = TextListDocument.Hash(JsonSerializer.Serialize(new {
                oldSym, newSym, input.DeviceId, input.Exact,
                files = parsedList.Select(r => new { r.DeviceId, r.Path, r.Sha256 }),
                mappings = mapDict.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => new { m.Key, m.Value }),
                limitations
            }, ExtensionWire.Options));
            if (args.TryGetProperty("expectedSelectionSha256", out _) && !Names.Equals(input.ExpectedSelectionSha256, selectionSha256))
                throw new ArgumentException("expectedSelectionSha256 不匹配。工程、映射或重命名范围已变化，请从 offset=0 重新核对。");

            var reasons = new List<string>();
            if (blockedBySafety.Count != 0) reasons.Add("protected_object");
            if (nameCollision) reasons.Add("name_collision");
            if (declarationCount != 1) reasons.Add(declarationCount == 0 ? "missing_declaration" : "ambiguous_declaration");
            if (owners.Count > 1) reasons.Add("multiple_devices");
            if (gaps.Count != 0) reasons.Add("incomplete_evidence");
            if (excludedMembers != 0) reasons.Add("members_excluded_by_exact");
            int largest = new[] { plcEdits.Count, hmiEdits.Count, blockedBySafety.Count, limitations.Length }.Max();
            int limit = input.MaxItems;
            while (true)
            {
                bool more = (long)input.Offset + limit < largest;
                bool partial = input.Offset != 0 || more;
                var pageReasons = partial ? reasons.Concat(new[] { "partial_page" }).ToArray() : reasons.ToArray();
                var result = ExtensionWire.Json(new
                {
                    format = "tia-symbol-refactor-plan-v16-v1",
                    oldSymbol = oldSym, newSymbol = newSym, selectionSha256,
                    safeToProceed = pageReasons.Length == 0, blockedReasons = pageReasons,
                    declarationCount, excludedMembers, sourceDeviceCount = owners.Count,
                    limitationCount = limitations.Length, limitations = limitations.Skip(input.Offset).Take(limit).ToArray(),
                    nameCollision, blockedBySafetyCount = blockedBySafety.Count, affectedFileCount = affectedFiles.Count,
                    plcEditCount = plcEdits.Count, hmiEditCount = hmiEdits.Count,
                    blockedBySafety = blockedBySafety.Skip(input.Offset).Take(limit).ToArray(),
                    plcEdits = plcEdits.Skip(input.Offset).Take(limit).ToArray(),
                    hmiEdits = hmiEdits.Skip(input.Offset).Take(limit).ToArray(),
                    page = new { input.Offset, maxItems = limit, nextOffset = more ? (int?)(input.Offset + limit) : null },
                    truncated = partial, readOnly = true,
                    note = "静态计划仅覆盖所给资源。请核对所有分页和原生交叉引用。PLC 变量表需用完整候选表、集合指纹及覆盖差异做预览，批量新增不会改名。HMI 请定位变量表的 ControllerTag，复核旧值和指纹。最后原生编译并回读。"
                });
                if (Encoding.UTF8.GetByteCount(result.GetRawText()) <= 896 * 1024) return result;
                if (limit == 1) throw new ArgumentException("单项过长，请缩小重命名范围或检查 XML 中的异常长字段。");
                limit = Math.Max(1, limit / 2);
            }
        }

        private static string RewriteControllerSymbol(string original, string oldSym, string newSym)
        {
            string key = LadV16CrossReferences.ControllerField(original);
            string renamed = RewriteSymbol(key, oldSym, newSym);
            if (Names.Equals(key, renamed)) return original;
            if (original.IndexOf('"') < 0) return renamed;
            // Preserve V16's "DB".Field and "DB"."Field" spelling for a deterministic suggestion.
            if (original.IndexOf("\".\"", StringComparison.Ordinal) >= 0)
                return "\"" + string.Join("\".\"", renamed.Split('.')) + "\"";
            int end = renamed.IndexOfAny(new[] { '.', '[' });
            return end < 0 ? "\"" + renamed + "\"" : "\"" + renamed.Substring(0, end) + "\"" + renamed.Substring(end);
        }

        private static string RewriteSymbol(string current, string oldPrefix, string newPrefix)
        {
            if (Names.Equals(current, oldPrefix)) return newPrefix;
            if (current.StartsWith(oldPrefix + ".", StringComparison.OrdinalIgnoreCase) ||
                current.StartsWith(oldPrefix + "[", StringComparison.OrdinalIgnoreCase))
            {
                return newPrefix + current.Substring(oldPrefix.Length);
            }
            return current;
        }
    }
}
