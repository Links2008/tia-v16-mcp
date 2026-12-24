using System;
using System.Collections.Generic;
using System.Linq;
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
            if (newSym.Length > 512 || oldSym.Length > 512 || newSym.Split('.').Any(k => string.IsNullOrWhiteSpace(k) || k.Length > 128 ||
                !(char.IsLetter(k[0]) || k[0] == '_') || k.Any(c => !char.IsLetterOrDigit(c) && c != '_')))
                throw new ArgumentException("Use a dotted symbolic identifier for newSymbol.");
            if (oldSym.Split('.').Concat(newSym.Split('.')).Any(k => k.Trim('"').StartsWith("F_", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("安全护栏拦截：禁止对 F_ 安全符号执行自动化重命名规划。");

            var parsedList = new List<LadV16CrossReferences.ParsedResource>();
            var mapDict = new Dictionary<string, string>(Names);
            if (!string.IsNullOrWhiteSpace(input.SessionId))
            {
                if (!LadV16CrossReferenceSession.TrySnapshotSession(input.SessionId, out var snap, out var smap))
                    throw new ArgumentException("找不到指定会话或会话已过期: " + input.SessionId);
                parsedList.AddRange(snap);
                foreach (var kv in smap) mapDict[kv.Key] = kv.Value;
            }
            int nodeCounter = 0;
            foreach (var r in input.Resources ?? Array.Empty<LadV16CrossReferences.Resource>())
            {
                if (r == null || string.IsNullOrWhiteSpace(r.Xml)) continue;
                parsedList.Add(LadV16CrossReferences.ParseResource(r, 4 * 1024 * 1024, 500_000, ref nodeCounter));
            }
            if (parsedList.Count == 0)
                throw new ArgumentException("请通过 sessionId 或 resources 提供至少 1 份 V16 导出资源。");

            foreach (var m in input.Mappings ?? Array.Empty<LadV16CrossReferences.Mapping>())
            {
                if (LadV16CrossReferences.Valid(m.HmiId) && LadV16CrossReferences.Valid(m.Connection) && LadV16CrossReferences.Valid(m.PlcId))
                    mapDict[m.HmiId + "\n" + m.Connection] = m.PlcId;
            }

            var allDecls = new List<(string plc, string name, string address, string dataType)>();
            var hmiInputs = new List<HmiResourceInput>();
            var declaredSymbols = new HashSet<string>(Names);
            var proposedSymbols = new HashSet<string>(Names);
            var owners = new HashSet<string>(Names);
            var declarationCount = 0;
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
                    if (!LadV16CrossReferences.MatchesSymbol(oldSym, row.Symbol, input.Exact)) continue;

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
                    string recommendedTool = row.Language == "LAD" || row.Language == "FBD" ? "edit_lad_v16"
                        : row.Language == "SCL" ? "plc_patch_and_batch_tags(patch_source)"
                        : row.Language == "TAG" ? "plc_patch_and_batch_tags(batch_tags)"
                        : "plc_preview_import";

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
            var gaps = new HashSet<string>(Names);
            foreach (var resource in parsedList.Where(r => string.IsNullOrEmpty(input.DeviceId) || Names.Equals(r.DeviceId, input.DeviceId) || r.IsHmi))
                foreach (var gap in resource.Limitations) gaps.Add(gap);
            var hmiRows = LadV16CrossReferences.ResolveHmiBindings(hmiInputs, allDecls, mapDict, gaps);
            var hmiEdits = new List<object>();
            foreach (var h in hmiRows)
            {
                if (!string.IsNullOrEmpty(input.DeviceId) && !Names.Equals(h.PlcId, input.DeviceId) && !Names.Equals(h.HmiId, input.DeviceId))
                    continue;
                if (!LadV16CrossReferences.MatchesSymbol(oldSym, h.Symbol, input.Exact) &&
                    !LadV16CrossReferences.MatchesSymbol(oldSym, h.ControllerSymbol, input.Exact))
                    continue;
                if (h.Status == "internal") continue;
                string original = h.ControllerSymbol.Length > 0 ? h.ControllerSymbol : h.Symbol;
                string renamed = RewriteSymbol(original, oldSym, newSym);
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
                    recommendedTool = "rebind_references / build_hmi_from_plc_v16"
                });
            }

            bool nameCollision = declaredSymbols.Contains(newSym) || proposedSymbols.Overlaps(declaredSymbols);
            bool safeToProceed = blockedBySafety.Count == 0 && !nameCollision && declarationCount == 1 &&
                owners.Count == 1 && gaps.Count == 0 && plcEdits.Count <= 200 && hmiEdits.Count <= 200;

            return ExtensionWire.Json(new
            {
                format = "tia-symbol-refactor-plan-v16-v1",
                oldSymbol = oldSym,
                newSymbol = newSym,
                safeToProceed,
                declarationCount,
                sourceDeviceCount = owners.Count,
                limitations = gaps.OrderBy(g => g, Names).Take(100).ToArray(),
                nameCollision,
                blockedBySafetyCount = blockedBySafety.Count,
                affectedFileCount = affectedFiles.Count,
                plcEditCount = plcEdits.Count,
                hmiEditCount = hmiEdits.Count,
                blockedBySafety = blockedBySafety.Take(64).ToArray(),
                plcEdits = plcEdits.Take(200).ToArray(),
                hmiEdits = hmiEdits.Take(200).ToArray(),
                truncated = plcEdits.Count > 200 || hmiEdits.Count > 200,
                readOnly = true,
                note = "本工具仅输出精确静态重构变更计划，不会直接修改工程；请按 recommendedTool 分步执行并复核原生编译。"
            });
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
