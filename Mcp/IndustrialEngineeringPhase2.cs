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
using Siemens.Engineering.Connection;
using Siemens.Engineering.Download;
using Siemens.Engineering.Download.Configurations;
using Siemens.Engineering.Hmi;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Utilities;
using Siemens.Engineering.Library;
using Siemens.Engineering.Library.MasterCopies;
using Siemens.Engineering.Library.Types;
using Siemens.Engineering.Online;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Alarm;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.OpcUa;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.TechnologicalObjects;
using Siemens.Engineering.SW.TechnologicalObjects.Motion;
using Siemens.Engineering.SW.Types;
using Siemens.Engineering.SW.Units;

namespace SiemensMCPServer.Mcp
{
    /// <summary>
    /// 博途 V16 第二阶段工业级工程扩展接口：
    /// PLC 报警文本与文本列表 Excel 同步、OPC UA 服务器接口与节点集管理、工艺对象(TO)参数与硬件连接管理、
    /// S7-1500 软件单元架构治理、企业库巡检/反向入库/一致性升级，以及受控在线对比与 PLCSIM 仿真下载。
    /// </summary>
    internal interface IIndustrialEngineeringPhase2Session
    {
        object ManagePlcAlarmsAndTexts(string plcId, string action, string argumentsJson);
        object ManagePlcOpcUa(string plcId, string action, string argumentsJson);
        object ManageTechnologyObjects(string plcId, string action, string argumentsJson, bool dryRun);
        object ManageSoftwareUnits(string plcId, string action, string argumentsJson, bool dryRun);
        object ManageLibrary(string action, string libraryPath, string argumentsJson, bool dryRun);
        object OnlineAndSimulation(string action, string argumentsJson, bool dryRun);
    }

    internal sealed partial class McpTools
    {
        [McpServerTool(Name = "plc_manage_alarms_and_texts", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("管理 PLC 报警实例文本与报警文本列表的 Excel (.xlsx) 批量导出与导入。action 支持 export_alarm_texts、import_alarm_texts、export_text_lists、import_text_lists。导入需 --allow-writes、离线 PLC、SafetyGuard 校验与事务保护，不自动保存。")]
        public Task<CallToolResult> ManagePlcAlarmsAndTexts(
            string plcId,
            string action,
            [Description("JSON 对象参数：export_alarm_texts{languages?:string[],exportOption?:'All'|'None'|'IncludeInfoText'|'IncludeAdditionalTexts'|'IncludeAlarmClass'}；import_alarm_texts{xlsxPath,expectedSha256?,languages?:string[]}；export_text_lists{textListNames?:string[],languages?:string[]}；import_text_lists{xlsxPath,expectedSha256?,importOption?:'None'|'Override'}。")] string argumentsJson,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase2Session)s).ManagePlcAlarmsAndTexts(plcId, action, argumentsJson),
                token,
                writes: string.Equals(action, "import_alarm_texts", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(action, "import_text_lists", StringComparison.OrdinalIgnoreCase)));

        [McpServerTool(Name = "plc_manage_opcua", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("管理 PLC OPC UA 服务器接口、Simatic 接口、参考命名空间与整机节点模型 XML 导出。action 支持 list、export_server_interface、export_simatic_interface、export_reference_namespace、export_device_nodeset、create_server_interface、import_server_interface、import_reference_namespace、set_enabled、delete_interface。写操作需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> ManagePlcOpcUa(
            string plcId,
            string action,
            [Description("JSON 对象参数：export_*{name}（export_device_nodeset 无需 name）；create_server_interface{name,author?,enabled?,xmlPath?,expectedSha256?}；import_server_interface{name,xmlPath,expectedSha256?,createIfMissing?}；import_reference_namespace{name,xmlPath,expectedSha256?}；set_enabled{kind:'server_interface'|'simatic_interface'|'reference_namespace',name,enabled}；delete_interface{kind,name}。")] string argumentsJson,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase2Session)s).ManagePlcOpcUa(plcId, action, argumentsJson),
                token,
                writes: !IsOpcUaReadOnlyAction(action)));

        [McpServerTool(Name = "plc_manage_technology_objects", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("管理 PLC 工艺对象（TO，如运动控制轴/PID 回路）：inspect（含驱动/编码器/转矩硬件连接与过滤参数）、export（导出 SimaticML XML）、create、import 与 set_parameters（支持 dryRun=true 预检与回读确认）。写操作需 --allow-writes、离线 PLC 与 SafetyGuard 护栏，不自动保存。")]
        public Task<CallToolResult> ManageTechnologyObjects(
            string plcId,
            string action,
            [Description("JSON 对象参数：inspect{name?,parameterPrefix?,maxParameters?}；export{name}；create{name,systemLibElement,systemLibVersion}；import{xmlPath,expectedSha256?,importOption?:'None'|'Override'}；set_parameters{name,parameters:[{name,value}]}。")] string argumentsJson,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase2Session)s).ManageTechnologyObjects(plcId, action, argumentsJson, dryRun),
                token,
                writes: !dryRun && !IsToReadOnlyAction(action)));

        [McpServerTool(Name = "plc_manage_software_units", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("管理 S7-1500 软件单元（Software Units）模块化架构：inspect（含块/UDT/变量表清单、关系图与循环依赖检测）、create_unit、add_relation、remove_relation、delete_unit。支持 dryRun 预检；写操作需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> ManageSoftwareUnits(
            string plcId,
            string action,
            [Description("JSON 对象参数：inspect{}；create_unit{name,author?}；add_relation{unitName,relatedObject,relationType:'SoftwareUnit'|'NonUnitDB'|'TODB'}；remove_relation{unitName,relatedObject}；delete_unit{name}。")] string argumentsJson,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase2Session)s).ManageSoftwareUnits(plcId, action, argumentsJson, dryRun),
                token,
                writes: !dryRun && !string.Equals(action, "inspect", StringComparison.OrdinalIgnoreCase)));

        [McpServerTool(Name = "tia_manage_library", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("企业库与项目库全生命周期治理：inspect（只读浏览 MasterCopies/Types 与版本）、update_check（巡检项目实例与库版本漂移）、create_master_copy（反向发布非安全对象到项目库）与 update_project（批量升级工程实例，支持 dryRun）。写操作需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> ManageLibrary(
            string action,
            [Description("全局库 .al16 本地绝对路径（只读挂载）；留空表示使用当前工程的 ProjectLibrary。")] string libraryPath,
            [Description("JSON 对象参数：inspect{maxItems?}；update_check{mode?:'ReportOutOfDateOnly'|'ReportOutOfDateAndUpToDate',maxMessages?}；create_master_copy{sourceKind:'plc_block'|'plc_type'|'plc_tag_table'|'technology_object'|'software_unit'|'device',sourceTargetId?,sourceName,folderPath?,copyName?}；update_project{typePaths?:string[],targetIds?:string[]}。")] string argumentsJson,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase2Session)s).ManageLibrary(action, libraryPath, argumentsJson, dryRun),
                token,
                writes: !dryRun && (string.Equals(action, "create_master_copy", StringComparison.OrdinalIgnoreCase)
                                 || string.Equals(action, "update_project", StringComparison.OrdinalIgnoreCase))));

        [McpServerTool(Name = "tia_online_and_simulation", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("受控在线连接、只读在线/离线程序对比与严格锁定 S7-PLCSIM 仿真接口的受控下载。action 支持 list_interfaces（只读）、online_status（只读）、compare_online（只读对比后自动断线）与 download_plcsim（仅允许含 PLCSIM 的仿真接口，硬拒绝真实物理网卡与 F-CPU 安全站，支持 dryRun）。")]
        public Task<CallToolResult> OnlineAndSimulation(
            string action,
            [Description("JSON 对象参数：list_interfaces{plcId?}；online_status{plcId}；compare_online{plcId,autoConnect?,modeName?,pcInterfaceName?,targetInterfaceName?,subnetName?,maxNodes?}；download_plcsim{plcId,modeName?:'PN/IE',pcInterfaceName,targetInterfaceName?,subnetName?,downloadOptions?:'Software'|'Hardware'|'HardwareAndSoftware',startAfterDownload?:true,overwriteTargetLanguages?:false}。仅在已确认可覆盖本次专用仿真站的目标语言时显式传 true，限定 PN/IE、PLCSIM #1、1 X1，不支持子网或地址。")] string argumentsJson,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase2Session)s).OnlineAndSimulation(action, argumentsJson, dryRun),
                token,
                writes: !dryRun && string.Equals(action, "download_plcsim", StringComparison.OrdinalIgnoreCase)));

        private static bool IsOpcUaReadOnlyAction(string? action)
        {
            string op = (action ?? "").Trim().ToLowerInvariant();
            return op == "list" || op.StartsWith("export_", StringComparison.Ordinal);
        }

        private static bool IsToReadOnlyAction(string? action)
        {
            string op = (action ?? "").Trim().ToLowerInvariant();
            return op == "inspect" || op == "export";
        }
    }

    internal sealed partial class HmiSession : IIndustrialEngineeringPhase2Session
    {
        private static bool BoolProp(JsonElement obj, string name, bool fallback = false)
        {
            if (!obj.TryGetProperty(name, out var val)) return fallback;
            if (val.ValueKind == JsonValueKind.True) return true;
            if (val.ValueKind == JsonValueKind.False) return false;
            return fallback;
        }

        private static string[] StrArrayProp(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var val) || val.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();
            var list = new List<string>();
            foreach (var item in val.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    list.Add(item.GetString()!.Trim());
            return list.ToArray();
        }

        private static FileInfo ValidateLocalInputFile(string path, string expectedExt, string expectedSha256, out string actualSha)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
                throw new ArgumentException("Supply an absolute local " + expectedExt + " file path.");
            string full = Path.GetFullPath(path);
            if (!string.IsNullOrEmpty(expectedExt) && !string.Equals(Path.GetExtension(full), expectedExt, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("File extension must be " + expectedExt + ".");
            var file = new FileInfo(full);
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaxCaxFileBytes)
                throw new InvalidDataException("Input file is missing, is a reparse point, or exceeds 64 MiB.");
            actualSha = ComputeFileSha256(file.FullName);
            if (!string.IsNullOrWhiteSpace(expectedSha256) && !string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Input file SHA-256 mismatch (actual: " + actualSha + ").");
            return file;
        }

        private static string ReadLogPreview(FileInfo? logFile)
        {
            if (logFile == null || !logFile.Exists) return "";
            string text = File.ReadAllText(logFile.FullName, Encoding.UTF8);
            return text.Length > 4096 ? text.Substring(0, 4096) : text;
        }

        private List<Language> ResolveProjectLanguages(string[] requestedCultures)
        {
            var settings = project!.LanguageSettings;
            if (requestedCultures == null || requestedCultures.Length == 0)
            {
                var active = settings.ActiveLanguages.ToList();
                if (active.Count == 0 && settings.EditingLanguage != null) active.Add(settings.EditingLanguage);
                return active;
            }
            var resolved = new List<Language>();
            foreach (string c in requestedCultures)
            {
                var culture = CultureInfo.GetCultureInfo(c);
                var lang = settings.Languages.Find(culture)
                    ?? throw new ArgumentException("Language culture not available in TIA project: " + c);
                resolved.Add(lang);
            }
            return resolved;
        }

        private static Device? FindParentDevice(IEngineeringObject? obj)
        {
            IEngineeringObject? cur = obj;
            int guard = 0;
            while (cur != null && guard++ < 32)
            {
                if (cur is Device d) return d;
                cur = cur.Parent;
            }
            return null;
        }

        private void RequireDeviceAndChildrenNotSafety(DeviceItem cpuItem, string operation)
        {
            SafetyGuard.RequireNotSafety(cpuItem, operation);
            var parentDevice = FindParentDevice(cpuItem);
            if (parentDevice != null)
            {
                SafetyGuard.RequireNotSafety(parentDevice, operation);
                foreach (var child in FlattenDeviceItems(parentDevice))
                    SafetyGuard.RequireNotSafety(child, operation);
            }
        }

        /// <summary>
        /// PLC 报警实例文本与报警文本列表 .xlsx 批量导出/导入。
        /// </summary>
        public object ManagePlcAlarmsAndTexts(string plcId, string action, string argumentsJson)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            if (op == "export_alarm_texts")
            {
                var provider = software.GetService<PlcAlarmTextProvider>()
                    ?? throw new NotSupportedException("PlcAlarmTextProvider is unavailable on this PLC.");
                var langs = ResolveProjectLanguages(StrArrayProp(args, "languages"));
                if (langs.Count == 0) throw new InvalidOperationException("No active project languages found.");
                PlcAlarmTextXlsxExportOption exportOpt = PlcAlarmTextXlsxExportOption.All;
                string optRaw = StrProp(args, "exportOption");
                if (!string.IsNullOrWhiteSpace(optRaw) && !Enum.TryParse(optRaw.Trim(), true, out exportOpt))
                    throw new ArgumentException("Invalid exportOption: " + optRaw);

                string dir = Path.Combine(artifactRoot, "plc-alarms", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var outFile = new FileInfo(Path.Combine(dir, "alarm-texts.xlsx"));
                PlcAlarmTextXlsxResult res;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP export PLC alarm texts"))
                {
                    res = provider.ExportInstanceTextsToXlsx(outFile, langs, exportOpt);
                }
                return new
                {
                    ok = res.State != PlcAlarmTextXlsxResultState.Error && outFile.Exists,
                    action = op,
                    plcId,
                    state = res.State.ToString(),
                    xlsxPath = outFile.FullName,
                    bytes = outFile.Exists ? outFile.Length : 0,
                    sha256 = outFile.Exists ? ComputeFileSha256(outFile.FullName) : null,
                    logFilePath = res.LogFilePath?.FullName,
                    logPreview = ReadLogPreview(res.LogFilePath),
                    languages = langs.Select(l => l.Culture.Name).ToArray(),
                    exportOption = exportOpt.ToString(),
                    projectChanged = false
                };
            }

            if (op == "import_alarm_texts")
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
                RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_manage_alarms_and_texts:import_alarm_texts");
                var provider = software.GetService<PlcAlarmTextProvider>()
                    ?? throw new NotSupportedException("PlcAlarmTextProvider is unavailable on this PLC.");
                var file = ValidateLocalInputFile(StrProp(args, "xlsxPath", required: true), ".xlsx", StrProp(args, "expectedSha256"), out string actualSha);
                var langs = ResolveProjectLanguages(StrArrayProp(args, "languages"));
                if (langs.Count == 0) throw new InvalidOperationException("No active project languages found.");

                PlcAlarmTextXlsxResult res;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP import PLC alarm texts"))
                using (var tx = exclusive.Transaction(project!, "Import PLC alarm texts"))
                {
                    res = provider.ImportInstanceTextsFromXlsx(file, langs);
                    if (res.State == PlcAlarmTextXlsxResultState.Error || exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Alarm text import failed (" + res.State + "). Inspect log: " + res.LogFilePath?.FullName);
                    tx.CommitOnDispose();
                }
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    state = res.State.ToString(),
                    xlsxPath = file.FullName,
                    sha256 = actualSha,
                    languages = langs.Select(l => l.Culture.Name).ToArray(),
                    logFilePath = res.LogFilePath?.FullName,
                    logPreview = ReadLogPreview(res.LogFilePath),
                    projectSaved = false
                };
            }

            if (op == "export_text_lists")
            {
                var provider = software.GetService<PlcAlarmTextListProvider>()
                    ?? throw new NotSupportedException("PlcAlarmTextListProvider is unavailable on this PLC.");
                string[] listNames = StrArrayProp(args, "textListNames");
                string[] langCodes = StrArrayProp(args, "languages");

                string dir = Path.Combine(artifactRoot, "plc-text-lists", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var outFile = new FileInfo(Path.Combine(dir, "plc-text-lists.xlsx"));
                TextListXlsxResult res;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP export PLC alarm text lists"))
                {
                    if (listNames.Length == 0 && langCodes.Length == 0)
                    {
                        res = provider.ExportToXlsx(outFile);
                    }
                    else
                    {
                        var langs = ResolveProjectLanguages(langCodes);
                        res = provider.ExportToXlsx(outFile, listNames, langs);
                    }
                }
                return new
                {
                    ok = res.State != TextListXlsxResultState.Error && outFile.Exists,
                    action = op,
                    plcId,
                    state = res.State.ToString(),
                    xlsxPath = outFile.FullName,
                    bytes = outFile.Exists ? outFile.Length : 0,
                    sha256 = outFile.Exists ? ComputeFileSha256(outFile.FullName) : null,
                    logFilePath = res.LogFilePath?.FullName,
                    logPreview = ReadLogPreview(res.LogFilePath),
                    projectChanged = false
                };
            }

            if (op == "import_text_lists")
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
                RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_manage_alarms_and_texts:import_text_lists");
                var provider = software.GetService<PlcAlarmTextListProvider>()
                    ?? throw new NotSupportedException("PlcAlarmTextListProvider is unavailable on this PLC.");
                var file = ValidateLocalInputFile(StrProp(args, "xlsxPath", required: true), ".xlsx", StrProp(args, "expectedSha256"), out string actualSha);
                ImportOptions importOpt = ImportOptions.None;
                string optRaw = StrProp(args, "importOption");
                if (!string.IsNullOrWhiteSpace(optRaw) && !Enum.TryParse(optRaw.Trim(), true, out importOpt))
                    throw new ArgumentException("importOption must be None or Override.");
                if (importOpt == ImportOptions.Override)
                    safeguards().Require(GuardedOperation.Overwrite, mcp: true);

                TextListXlsxResult res;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP import PLC alarm text lists"))
                using (var tx = exclusive.Transaction(project!, "Import PLC alarm text lists"))
                {
                    res = provider.ImportFromXlsx(file, importOpt);
                    if (res.State == TextListXlsxResultState.Error || exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("PLC text list import failed (" + res.State + "). Inspect log: " + res.LogFilePath?.FullName);
                    tx.CommitOnDispose();
                }
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    state = res.State.ToString(),
                    xlsxPath = file.FullName,
                    sha256 = actualSha,
                    importOption = importOpt.ToString(),
                    logFilePath = res.LogFilePath?.FullName,
                    logPreview = ReadLogPreview(res.LogFilePath),
                    projectSaved = false
                };
            }

            throw new ArgumentException("Unknown plc_manage_alarms_and_texts action: " + action);
        }

        /// <summary>
        /// PLC OPC UA 服务器接口、Simatic 接口、参考命名空间与整机节点集 XML 导出导入。
        /// </summary>
        public object ManagePlcOpcUa(string plcId, string action, string argumentsJson)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            if (op == "export_device_nodeset")
            {
                var exporter = project!.HwUtilities.Find("OpcUaExportProvider") as OpcUaExportProvider
                    ?? throw new NotSupportedException("OpcUaExportProvider is unavailable in this TIA project/installation.");
                string dir = Path.Combine(artifactRoot, "opcua-exports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var outFile = new FileInfo(Path.Combine(dir, "device-nodeset.xml"));
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP export OPC UA device nodeset"))
                {
                    exporter.Export(reference.Owner, outFile);
                }
                return new
                {
                    ok = outFile.Exists,
                    action = op,
                    plcId,
                    deviceItem = reference.Owner.Name,
                    xmlPath = outFile.FullName,
                    bytes = outFile.Exists ? outFile.Length : 0,
                    sha256 = outFile.Exists ? ComputeFileSha256(outFile.FullName) : null,
                    projectChanged = false
                };
            }

            var opcProvider = software.GetService<OpcUaProvider>()
                ?? throw new NotSupportedException("OpcUaProvider is unavailable on this PLC (requires S7-1500/supporting CPU).");
            var sig = opcProvider.CommunicationGroup.ServerInterfaceGroup;

            if (op == "list")
            {
                bool deviceExportSupported = project!.HwUtilities.Find("OpcUaExportProvider") is OpcUaExportProvider;
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    deviceNodeSetExportAvailable = deviceExportSupported,
                    serverInterfaces = sig.ServerInterfaces.Select(s => new { s.Name, s.Enabled, s.Author, s.CreationTime, s.LastModified }).ToArray(),
                    simaticInterfaces = sig.SimaticInterfaces.Select(s => new { s.Name, s.Enabled, s.Author, s.CreationTime, s.LastModified }).ToArray(),
                    referenceNamespaces = sig.ReferenceNamespaces.Select(r => new { r.Name, r.Enabled, r.Author, r.CreationTime, r.LastModified }).ToArray(),
                    readOnly = true
                };
            }

            if (op == "export_server_interface" || op == "export_simatic_interface" || op == "export_reference_namespace")
            {
                string name = StrProp(args, "name", required: true);
                string dir = Path.Combine(artifactRoot, "opcua-exports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                string safeName = ValidSimpleName(name) ? name.Trim() : "opcua-interface";
                var outFile = new FileInfo(Path.Combine(dir, safeName + ".xml"));

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP export OPC UA interface"))
                {
                    if (op == "export_server_interface")
                    {
                        var item = sig.ServerInterfaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException("ServerInterface not found: " + name);
                        item.Export(outFile);
                    }
                    else if (op == "export_simatic_interface")
                    {
                        var item = sig.SimaticInterfaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException("SimaticInterface not found: " + name);
                        item.Export(outFile);
                    }
                    else
                    {
                        var item = sig.ReferenceNamespaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException("ReferenceNamespace not found: " + name);
                        item.Export(outFile);
                    }
                }
                return new
                {
                    ok = outFile.Exists,
                    action = op,
                    plcId,
                    name,
                    xmlPath = outFile.FullName,
                    bytes = outFile.Exists ? outFile.Length : 0,
                    sha256 = outFile.Exists ? ComputeFileSha256(outFile.FullName) : null,
                    projectChanged = false
                };
            }

            // 写操作统一安全护栏
            RequireProjectWrite();
            RequireOfflineIfPlc(plcId);
            RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_manage_opcua:" + op);

            if (op == "create_server_interface")
            {
                string name = StrProp(args, "name", required: true).Trim();
                if (!ValidSimpleName(name)) throw new ArgumentException("Invalid OPC UA interface name.");
                RequireWriteTarget("OpcUa", name);
                string author = StrProp(args, "author");
                bool enabled = BoolProp(args, "enabled", true);
                string xmlPath = StrProp(args, "xmlPath");
                FileInfo? importFile = null;
                string? actualSha = null;
                if (!string.IsNullOrWhiteSpace(xmlPath))
                    importFile = ValidateLocalInputFile(xmlPath, ".xml", StrProp(args, "expectedSha256"), out actualSha);

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP create OPC UA server interface"))
                using (var tx = exclusive.Transaction(project!, "Create OPC UA server interface"))
                {
                    var created = sig.ServerInterfaces.Create(name);
                    if (!string.IsNullOrWhiteSpace(author)) created.Author = author.Trim();
                    created.Enabled = enabled;
                    if (importFile != null) created.Import(importFile);
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("OPC UA transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, name, enabled, importedXml = importFile?.FullName, sha256 = actualSha, projectSaved = false };
            }

            if (op == "import_server_interface")
            {
                string name = StrProp(args, "name", required: true).Trim();
                if (!ValidSimpleName(name)) throw new ArgumentException("Invalid OPC UA interface name.");
                RequireWriteTarget("OpcUa", name);
                bool createIfMissing = BoolProp(args, "createIfMissing", false);
                var importFile = ValidateLocalInputFile(StrProp(args, "xmlPath", required: true), ".xml", StrProp(args, "expectedSha256"), out string actualSha);

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP import OPC UA server interface"))
                using (var tx = exclusive.Transaction(project!, "Import OPC UA server interface"))
                {
                    var target = sig.ServerInterfaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (target == null)
                    {
                        if (!createIfMissing) throw new ArgumentException("ServerInterface not found: " + name);
                        target = sig.ServerInterfaces.Create(name);
                    }
                    else
                    {
                        safeguards().Require(GuardedOperation.Overwrite, mcp: true);
                    }
                    target.Import(importFile);
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("OPC UA import transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, name, xmlPath = importFile.FullName, sha256 = actualSha, projectSaved = false };
            }

            if (op == "import_reference_namespace")
            {
                string name = StrProp(args, "name", required: true).Trim();
                if (!ValidSimpleName(name)) throw new ArgumentException("Invalid OPC UA reference namespace name.");
                RequireWriteTarget("OpcUa", name);
                var importFile = ValidateLocalInputFile(StrProp(args, "xmlPath", required: true), ".xml", StrProp(args, "expectedSha256"), out string actualSha);

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP import OPC UA reference namespace"))
                using (var tx = exclusive.Transaction(project!, "Import OPC UA reference namespace"))
                {
                    var existing = sig.ReferenceNamespaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        safeguards().Require(GuardedOperation.Overwrite, mcp: true);
                        existing.Import(importFile);
                    }
                    else
                    {
                        sig.ReferenceNamespaces.Create(name, importFile);
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("OPC UA reference namespace transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, name, xmlPath = importFile.FullName, sha256 = actualSha, projectSaved = false };
            }

            if (op == "set_enabled" || op == "delete_interface")
            {
                string kind = StrProp(args, "kind", required: true).Trim().ToLowerInvariant();
                string name = StrProp(args, "name", required: true).Trim();
                RequireWriteTarget("OpcUa", name);
                if (op == "delete_interface") safeguards().Require(GuardedOperation.Delete, mcp: true);
                bool enabled = BoolProp(args, "enabled", true);

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP " + op))
                using (var tx = exclusive.Transaction(project!, "OPC UA " + op))
                {
                    if (kind == "server_interface")
                    {
                        var target = sig.ServerInterfaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException("ServerInterface not found: " + name);
                        if (op == "delete_interface") target.Delete(); else target.Enabled = enabled;
                    }
                    else if (kind == "simatic_interface")
                    {
                        var target = sig.SimaticInterfaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException("SimaticInterface not found: " + name);
                        if (op == "delete_interface") target.Delete(); else target.Enabled = enabled;
                    }
                    else if (kind == "reference_namespace")
                    {
                        var target = sig.ReferenceNamespaces.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? throw new ArgumentException("ReferenceNamespace not found: " + name);
                        if (op == "delete_interface") target.Delete(); else target.Enabled = enabled;
                    }
                    else
                    {
                        throw new ArgumentException("kind must be server_interface, simatic_interface, or reference_namespace.");
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("OPC UA modification transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, kind, name, enabled = op == "set_enabled" ? (bool?)enabled : null, projectSaved = false };
            }

            throw new ArgumentException("Unknown plc_manage_opcua action: " + action);
        }

        /// <summary>
        /// 工艺对象（Technology Objects）深度管理：巡检参数与轴硬件连接、导出 XML、创建、导入与批量参数写入。
        /// </summary>
        public object ManageTechnologyObjects(string plcId, string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();
            var toComp = software.TechnologicalObjectGroup.TechnologicalObjects;

            if (op == "inspect")
            {
                string name = StrProp(args, "name");
                string prefix = StrProp(args, "parameterPrefix");
                int maxParams = IntProp(args, "maxParameters", fallback: 200);
                if (maxParams < 1 || maxParams > 1000) maxParams = 200;

                if (string.IsNullOrWhiteSpace(name))
                {
                    var summary = toComp.Select(to => new
                    {
                        to.Name,
                        to.Number,
                        to.InstanceOfName,
                        systemLibElement = to.OfSystemLibElement,
                        systemLibVersion = to.OfSystemLibVersion?.ToString(),
                        to.IsConsistent,
                        to.IsKnowHowProtected,
                        parameterCount = to.Parameters.Count,
                        hasAxisHardwareConnection = to.GetService<AxisHardwareConnectionProvider>() != null
                    }).ToArray();
                    return new { ok = true, action = op, plcId, count = summary.Length, items = summary, readOnly = true };
                }

                var target = toComp.Find(name) ?? throw new ArgumentException("Technology object not found: " + name);
                var matchedParams = new List<object>();
                int totalMatched = 0;
                foreach (var p in target.Parameters)
                {
                    if (!string.IsNullOrWhiteSpace(prefix) && p.Name.IndexOf(prefix, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    totalMatched++;
                    if (matchedParams.Count < maxParams)
                    {
                        matchedParams.Add(new
                        {
                            name = p.Name,
                            clrType = p.Value?.GetType().Name,
                            value = Convert.ToString(p.Value, CultureInfo.InvariantCulture)
                        });
                    }
                }

                object? axisHardware = null;
                var hwConn = target.GetService<AxisHardwareConnectionProvider>();
                if (hwConn != null)
                {
                    axisHardware = new
                    {
                        actor = DescribeAxisInterface(hwConn.ActorInterface),
                        sensors = hwConn.SensorInterface.Select(DescribeAxisInterface).ToArray(),
                        torque = hwConn.TorqueInterface == null ? null : new
                        {
                            isConnected = hwConn.TorqueInterface.IsConnected,
                            connectOption = hwConn.TorqueInterface.ConnectOption.ToString(),
                            inputAddress = hwConn.TorqueInterface.InputAddress,
                            outputAddress = hwConn.TorqueInterface.OutputAddress,
                            inputModule = hwConn.TorqueInterface.InputModule?.Name,
                            outputModule = hwConn.TorqueInterface.OutputModule?.Name,
                            inputOutputModule = hwConn.TorqueInterface.InputOutputModule?.Name,
                            pathToDbMember = hwConn.TorqueInterface.PathToDBMember
                        }
                    };
                }

                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    name = target.Name,
                    number = target.Number,
                    instanceOfName = target.InstanceOfName,
                    systemLibElement = target.OfSystemLibElement,
                    systemLibVersion = target.OfSystemLibVersion?.ToString(),
                    isConsistent = target.IsConsistent,
                    isKnowHowProtected = target.IsKnowHowProtected,
                    totalParameterCount = target.Parameters.Count,
                    matchedParameterCount = totalMatched,
                    truncated = totalMatched > maxParams,
                    parameters = matchedParams.ToArray(),
                    axisHardwareConnection = axisHardware,
                    readOnly = true
                };
            }

            if (op == "export")
            {
                string name = StrProp(args, "name", required: true);
                var target = toComp.Find(name) ?? throw new ArgumentException("Technology object not found: " + name);
                string dir = Path.Combine(artifactRoot, "to-exports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var outFile = new FileInfo(Path.Combine(dir, (ValidSimpleName(target.Name) ? target.Name : "to") + ".xml"));
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP export technology object"))
                {
                    target.Export(outFile, ExportOptions.WithDefaults);
                }
                return new
                {
                    ok = outFile.Exists,
                    action = op,
                    plcId,
                    name = target.Name,
                    xmlPath = outFile.FullName,
                    bytes = outFile.Exists ? outFile.Length : 0,
                    sha256 = outFile.Exists ? ComputeFileSha256(outFile.FullName) : null,
                    projectChanged = false
                };
            }

            if (!dryRun)
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
                RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_manage_technology_objects:" + op);
            }

            if (op == "create")
            {
                string name = StrProp(args, "name", required: true).Trim();
                string libElem = StrProp(args, "systemLibElement", required: true).Trim();
                string libVerStr = StrProp(args, "systemLibVersion", required: true).Trim();
                if (!ValidSimpleName(name)) throw new ArgumentException("Invalid technology object name.");
                if (!Version.TryParse(libVerStr, out Version? libVer))
                    throw new ArgumentException("Invalid systemLibVersion (expected e.g. '5.0'): " + libVerStr);
                if (toComp.Find(name) != null)
                    throw new InvalidOperationException("Technology object already exists: " + name);
                if (dryRun)
                    return new { ok = true, dryRun = true, action = op, plcId, name, systemLibElement = libElem, systemLibVersion = libVer.ToString() };

                RequireWriteTarget("TechnologyObjects", name);
                TechnologicalInstanceDB created;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP create technology object"))
                using (var tx = exclusive.Transaction(project!, "Create technology object"))
                {
                    created = toComp.Create(name, libElem, libVer);
                    SafetyGuard.RequireNotSafety(created, "plc_manage_technology_objects:create");
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Technology object create transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    name = created.Name,
                    number = created.Number,
                    systemLibElement = created.OfSystemLibElement,
                    systemLibVersion = created.OfSystemLibVersion?.ToString(),
                    projectSaved = false
                };
            }

            if (op == "import")
            {
                var file = ValidateLocalInputFile(StrProp(args, "xmlPath", required: true), ".xml", StrProp(args, "expectedSha256"), out string actualSha);
                ImportOptions importOpt = ImportOptions.None;
                string optRaw = StrProp(args, "importOption");
                if (!string.IsNullOrWhiteSpace(optRaw) && !Enum.TryParse(optRaw.Trim(), true, out importOpt))
                    throw new ArgumentException("importOption must be None or Override.");
                if (dryRun)
                    return new { ok = true, dryRun = true, action = op, plcId, xmlPath = file.FullName, sha256 = actualSha, importOption = importOpt.ToString() };

                if (importOpt == ImportOptions.Override) safeguards().Require(GuardedOperation.Overwrite, mcp: true);
                IList<TechnologicalInstanceDB> imported;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP import technology object"))
                using (var tx = exclusive.Transaction(project!, "Import technology object"))
                {
                    imported = toComp.Import(file, importOpt);
                    foreach (var item in imported)
                    {
                        SafetyGuard.RequireNotSafety(item, "plc_manage_technology_objects:import");
                        RequireWriteTarget("TechnologyObjects", item.Name);
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Technology object import transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    xmlPath = file.FullName,
                    sha256 = actualSha,
                    imported = imported.Select(i => new { i.Name, i.Number, systemLibElement = i.OfSystemLibElement }).ToArray(),
                    projectSaved = false
                };
            }

            if (op == "set_parameters")
            {
                string name = StrProp(args, "name", required: true).Trim();
                var target = toComp.Find(name) ?? throw new ArgumentException("Technology object not found: " + name);
                SafetyGuard.RequireNotSafety(target, "plc_manage_technology_objects:set_parameters");
                if (!args.TryGetProperty("parameters", out var paramsEl) || paramsEl.ValueKind != JsonValueKind.Array || paramsEl.GetArrayLength() == 0)
                    throw new ArgumentException("parameters must be a non-empty JSON array of {name, value}.");
                if (paramsEl.GetArrayLength() > 200)
                    throw new ArgumentException("At most 200 technology parameters can be edited per call.");

                var plan = new List<(TechnologicalParameter Param, object? Before, object Converted)>();
                foreach (var item in paramsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) throw new ArgumentException("Each parameter entry must be a JSON object.");
                    string pName = StrProp(item, "name", required: true);
                    if (!item.TryGetProperty("value", out var vEl)) throw new ArgumentException("Missing 'value' for parameter: " + pName);
                    var param = target.Parameters.Find(pName) ?? throw new ArgumentException("Technology parameter not found: " + pName);
                    object? before = param.Value;
                    object converted = ConvertParameterValue(vEl, before?.GetType());
                    plan.Add((param, before, converted));
                }

                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        plcId,
                        name = target.Name,
                        changes = plan.Select(p => new
                        {
                            name = p.Param.Name,
                            clrType = p.Before?.GetType().Name,
                            before = Convert.ToString(p.Before, CultureInfo.InvariantCulture),
                            plannedAfter = Convert.ToString(p.Converted, CultureInfo.InvariantCulture)
                        }).ToArray()
                    };
                }

                RequireWriteTarget("TechnologyObjects", target.Name);
                var results = new List<object>();
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP set technology parameters"))
                using (var tx = exclusive.Transaction(project!, "Update technology object parameters"))
                {
                    foreach (var step in plan)
                    {
                        step.Param.Value = step.Converted;
                        results.Add(new
                        {
                            name = step.Param.Name,
                            before = Convert.ToString(step.Before, CultureInfo.InvariantCulture),
                            after = Convert.ToString(step.Param.Value, CultureInfo.InvariantCulture)
                        });
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Technology parameter transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, name = target.Name, updatedCount = results.Count, changes = results.ToArray(), projectSaved = false };
            }

            throw new ArgumentException("Unknown plc_manage_technology_objects action: " + action);
        }

        private static object? DescribeAxisInterface(AxisEncoderHardwareConnectionInterface? iface)
        {
            if (iface == null) return null;
            return new
            {
                isConnected = iface.IsConnected,
                connectOption = iface.ConnectOption.ToString(),
                inputAddress = iface.InputAddress,
                outputAddress = iface.OutputAddress,
                inputModule = iface.InputModule?.Name,
                outputModule = iface.OutputModule?.Name,
                inputOutputModule = iface.InputOutputModule?.Name,
                outputTag = iface.OutputTag?.Name,
                pathToDbMember = iface.PathToDBMember,
                sensorIndexInActorTelegram = iface.SensorIndexInActorTelegram
            };
        }

        private static object ConvertParameterValue(JsonElement el, Type? targetType)
        {
            if (targetType == null || targetType == typeof(string))
                return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.GetRawText();

            if (targetType == typeof(bool))
            {
                if (el.ValueKind == JsonValueKind.True) return true;
                if (el.ValueKind == JsonValueKind.False) return false;
                if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b)) return b;
                throw new ArgumentException("Expected boolean value.");
            }
            if (targetType.IsEnum)
            {
                string raw = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.GetRawText();
                return Enum.Parse(targetType, raw, ignoreCase: true);
            }
            string numText = el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.GetRawText();
            if (targetType == typeof(int)) return int.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(uint)) return uint.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(long)) return long.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(ulong)) return ulong.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(short)) return short.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(ushort)) return ushort.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(byte)) return byte.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(sbyte)) return sbyte.Parse(numText, NumberStyles.Integer, CultureInfo.InvariantCulture);
            if (targetType == typeof(double)) return double.Parse(numText, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (targetType == typeof(float)) return float.Parse(numText, NumberStyles.Float, CultureInfo.InvariantCulture);
            return Convert.ChangeType(numText, targetType, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// S7-1500 软件单元（Software Units）模块化架构治理：巡检依赖与循环检测、创建、维护关系与安全删除。
        /// </summary>
        public object ManageSoftwareUnits(string plcId, string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var unitProvider = software.GetService<PlcUnitProvider>()
                ?? throw new NotSupportedException("PlcUnitProvider (Software Units) is unavailable on this PLC (requires S7-1500 V2.6+ / TIA V16).");
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();
            var units = unitProvider.UnitGroup.Units;

            if (op == "inspect")
            {
                var unitItems = new List<object>();
                var graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                foreach (var u in units)
                {
                    var rels = u.Relations.Select(r => new { relatedObject = r.RelatedObject, relationType = r.RelationType.ToString() }).ToArray();
                    graph[u.Name] = u.Relations
                        .Where(r => r.RelationType == UnitRelationType.SoftwareUnit && !string.IsNullOrWhiteSpace(r.RelatedObject))
                        .Select(r => r.RelatedObject)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var blockNames = new List<string>();
                    CollectSimpleBlockNames(u.BlockGroup, "", blockNames, 0);
                    var typeNames = new List<string>();
                    CollectSimpleTypeNames(u.TypeGroup, "", typeNames, 0);
                    var tagTables = new List<string>();
                    CollectSimpleTagTableNames(u.TagTableGroup, "", tagTables, 0);

                    unitItems.Add(new
                    {
                        name = u.Name,
                        author = u.Author,
                        blockCount = blockNames.Count,
                        blocks = blockNames.Take(128).ToArray(),
                        typeCount = typeNames.Count,
                        types = typeNames.Take(128).ToArray(),
                        tagTableCount = tagTables.Count,
                        tagTables = tagTables.Take(128).ToArray(),
                        relations = rels
                    });
                }

                var cycles = DetectUnitCycles(graph);
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    unitCount = unitItems.Count,
                    cycleDetected = cycles.Count > 0,
                    cycles = cycles.ToArray(),
                    units = unitItems.ToArray(),
                    readOnly = true
                };
            }

            if (!dryRun)
            {
                RequireProjectWrite();
                RequireOfflineIfPlc(plcId);
                RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_manage_software_units:" + op);
            }

            if (op == "create_unit")
            {
                string name = StrProp(args, "name", required: true).Trim();
                string author = StrProp(args, "author").Trim();
                if (!ValidSimpleName(name)) throw new ArgumentException("Invalid Software Unit name.");
                if (units.Find(name) != null) throw new InvalidOperationException("Software Unit already exists: " + name);
                if (dryRun) return new { ok = true, dryRun = true, action = op, plcId, name, author };

                RequireWriteTarget("SoftwareUnits", name);
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP create software unit"))
                using (var tx = exclusive.Transaction(project!, "Create software unit"))
                {
                    var created = units.Create(name);
                    if (!string.IsNullOrEmpty(author)) created.Author = author;
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Software unit creation transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, name, author, projectSaved = false };
            }

            if (op == "add_relation")
            {
                string unitName = StrProp(args, "unitName", required: true).Trim();
                string relatedObj = StrProp(args, "relatedObject", required: true).Trim();
                string relTypeStr = StrProp(args, "relationType", fallback: "SoftwareUnit").Trim();
                if (!Enum.TryParse(relTypeStr, true, out UnitRelationType relType))
                    throw new ArgumentException("relationType must be SoftwareUnit, NonUnitDB, or TODB.");
                var unit = units.Find(unitName) ?? throw new ArgumentException("Software Unit not found: " + unitName);
                if (unit.Relations.Find(relatedObj) != null)
                    throw new InvalidOperationException("Relation already exists to: " + relatedObj);
                if (dryRun) return new { ok = true, dryRun = true, action = op, plcId, unitName, relatedObject = relatedObj, relationType = relType.ToString() };

                RequireWriteTarget("SoftwareUnits", unitName);
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP add software unit relation"))
                using (var tx = exclusive.Transaction(project!, "Add software unit relation"))
                {
                    unit.Relations.Create(relatedObj, relType);
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Software unit relation transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, unitName, relatedObject = relatedObj, relationType = relType.ToString(), projectSaved = false };
            }

            if (op == "remove_relation")
            {
                string unitName = StrProp(args, "unitName", required: true).Trim();
                string relatedObj = StrProp(args, "relatedObject", required: true).Trim();
                var unit = units.Find(unitName) ?? throw new ArgumentException("Software Unit not found: " + unitName);
                var rel = unit.Relations.Find(relatedObj) ?? throw new ArgumentException("Relation not found: " + relatedObj);
                if (dryRun) return new { ok = true, dryRun = true, action = op, plcId, unitName, relatedObject = relatedObj };

                RequireWriteTarget("SoftwareUnits", unitName);
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP remove software unit relation"))
                using (var tx = exclusive.Transaction(project!, "Remove software unit relation"))
                {
                    rel.Delete();
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Remove software unit relation transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, unitName, relatedObject = relatedObj, projectSaved = false };
            }

            if (op == "delete_unit")
            {
                string name = StrProp(args, "name", required: true).Trim();
                var unit = units.Find(name) ?? throw new ArgumentException("Software Unit not found: " + name);
                EnsureUnitContainsNoSafetyBlocks(unit.BlockGroup, 0);
                if (dryRun) return new { ok = true, dryRun = true, action = op, plcId, name };

                safeguards().Require(GuardedOperation.Delete, mcp: true);
                RequireWriteTarget("SoftwareUnits", name);
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP delete software unit"))
                using (var tx = exclusive.Transaction(project!, "Delete software unit"))
                {
                    unit.Delete();
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Delete software unit transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new { ok = true, action = op, plcId, name, deleted = true, projectSaved = false };
            }

            throw new ArgumentException("Unknown plc_manage_software_units action: " + action);
        }

        private static void CollectSimpleBlockNames(PlcBlockGroup grp, string prefix, List<string> acc, int depth)
        {
            if (depth > 32) return;
            foreach (var b in grp.Blocks) acc.Add(prefix.Length == 0 ? b.Name : prefix + "/" + b.Name);
            foreach (var g in grp.Groups) CollectSimpleBlockNames(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc, depth + 1);
        }

        private static void CollectSimpleTypeNames(PlcTypeGroup grp, string prefix, List<string> acc, int depth)
        {
            if (depth > 32) return;
            foreach (var t in grp.Types) acc.Add(prefix.Length == 0 ? t.Name : prefix + "/" + t.Name);
            foreach (var g in grp.Groups) CollectSimpleTypeNames(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc, depth + 1);
        }

        private static void CollectSimpleTagTableNames(PlcTagTableGroup grp, string prefix, List<string> acc, int depth)
        {
            if (depth > 32) return;
            foreach (var t in grp.TagTables) acc.Add(prefix.Length == 0 ? t.Name : prefix + "/" + t.Name);
            foreach (var g in grp.Groups) CollectSimpleTagTableNames(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc, depth + 1);
        }

        private static void EnsureUnitContainsNoSafetyBlocks(PlcBlockGroup grp, int depth)
        {
            if (depth > 32) return;
            foreach (var b in grp.Blocks) SafetyGuard.RequireNotSafety(b, "plc_manage_software_units:delete_unit");
            foreach (var g in grp.Groups) EnsureUnitContainsNoSafetyBlocks(g, depth + 1);
        }

        private static List<string[]> DetectUnitCycles(Dictionary<string, List<string>> graph)
        {
            var cycles = new List<string[]>();
            var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=未访问, 1=递归栈中, 2=已完成
            var stack = new List<string>();
            void Dfs(string node)
            {
                state[node] = 1;
                stack.Add(node);
                if (graph.TryGetValue(node, out var neighbors))
                {
                    foreach (var next in neighbors)
                    {
                        if (!graph.ContainsKey(next)) continue;
                        int st = state.TryGetValue(next, out int s) ? s : 0;
                        if (st == 1)
                        {
                            int idx = stack.FindIndex(x => string.Equals(x, next, StringComparison.OrdinalIgnoreCase));
                            if (idx >= 0 && cycles.Count < 32)
                                cycles.Add(stack.Skip(idx).Concat(new[] { next }).ToArray());
                        }
                        else if (st == 0)
                        {
                            Dfs(next);
                        }
                    }
                }
                stack.RemoveAt(stack.Count - 1);
                state[node] = 2;
            }
            foreach (var node in graph.Keys)
                if (!state.ContainsKey(node)) Dfs(node);
            return cycles;
        }

        /// <summary>
        /// 企业库与项目库全生命周期治理：浏览内容、UpdateCheck 漂移巡检、反向发布 MasterCopy 到项目库与受控 UpdateProject。
        /// </summary>
        public object ManageLibrary(string action, string libraryPath, string argumentsJson, bool dryRun)
        {
            CheckProject();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            UserGlobalLibrary? openedGlobal = null;
            try
            {
                ILibrary library;
                string sourceLabel;
                if (string.IsNullOrWhiteSpace(libraryPath))
                {
                    library = project!.ProjectLibrary;
                    sourceLabel = "ProjectLibrary";
                }
                else
                {
                    if (op == "create_master_copy")
                        throw new NotSupportedException("Global libraries are mounted read-only; leave libraryPath empty to publish MasterCopies into ProjectLibrary without mutating external files.");
                    if (!Path.IsPathRooted(libraryPath) || !string.Equals(Path.GetExtension(libraryPath), ".al16", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Supply an absolute .al16 global library file path, or empty string for ProjectLibrary.");
                    var libFile = new FileInfo(Path.GetFullPath(libraryPath));
                    if (!libFile.Exists || (libFile.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new FileNotFoundException("Global library .al16 file not found or invalid.", libFile.FullName);
                    openedGlobal = portal!.GlobalLibraries.Open(libFile, OpenMode.ReadOnly);
                    library = openedGlobal;
                    sourceLabel = libFile.FullName;
                }

                if (op == "inspect")
                {
                    int maxItems = IntProp(args, "maxItems", fallback: 256);
                    if (maxItems < 1 || maxItems > 1000) maxItems = 256;
                    var masterCopies = new List<object>();
                    var types = new List<object>();
                    int totalCopies = 0, totalTypes = 0;

                    void ScanCopies(MasterCopyComposition mcComp, MasterCopyUserFolderComposition subFolders, string prefix, int depth)
                    {
                        if (depth > 32) return;
                        foreach (var mc in mcComp)
                        {
                            totalCopies++;
                            if (masterCopies.Count < maxItems)
                            {
                                masterCopies.Add(new
                                {
                                    path = prefix + "/" + mc.Name,
                                    name = mc.Name,
                                    contentDescriptions = mc.ContentDescriptions.Select(d => d.GetType().Name).ToArray()
                                });
                            }
                        }
                        foreach (var f in subFolders)
                            ScanCopies(f.MasterCopies, f.Folders, prefix + "/" + f.Name, depth + 1);
                    }

                    void ScanTypes(LibraryTypeComposition ltComp, LibraryTypeUserFolderComposition subFolders, string prefix, int depth)
                    {
                        if (depth > 32) return;
                        foreach (var lt in ltComp)
                        {
                            totalTypes++;
                            if (types.Count < maxItems)
                            {
                                var versions = lt.Versions
                                    .OrderByDescending(v => v.VersionNumber)
                                    .Take(10)
                                    .Select(v => new
                                    {
                                        version = v.VersionNumber?.ToString(),
                                        state = v.State.ToString(),
                                        author = v.Author,
                                        modifiedDate = v.ModifiedDate
                                    }).ToArray();
                                types.Add(new
                                {
                                    path = prefix + "/" + lt.Name,
                                    name = lt.Name,
                                    kind = lt.GetType().Name,
                                    guid = lt.Guid,
                                    author = lt.Author,
                                    versionCount = lt.Versions.Count,
                                    versions
                                });
                            }
                        }
                        foreach (var f in subFolders)
                            ScanTypes(f.Types, f.Folders, prefix + "/" + f.Name, depth + 1);
                    }

                    ScanCopies(library.MasterCopyFolder.MasterCopies, library.MasterCopyFolder.Folders, "MasterCopies", 0);
                    ScanTypes(library.TypeFolder.Types, library.TypeFolder.Folders, "Types", 0);

                    return new
                    {
                        ok = true,
                        action = op,
                        sourceLibrary = sourceLabel,
                        masterCopyCount = totalCopies,
                        masterCopiesTruncated = totalCopies > maxItems,
                        masterCopies = masterCopies.ToArray(),
                        typeCount = totalTypes,
                        typesTruncated = totalTypes > maxItems,
                        types = types.ToArray(),
                        readOnly = true
                    };
                }

                if (op == "update_check")
                {
                    string modeStr = StrProp(args, "mode", fallback: "ReportOutOfDateOnly").Trim();
                    if (!Enum.TryParse(modeStr, true, out UpdateCheckMode mode))
                        throw new ArgumentException("mode must be ReportOutOfDateOnly or ReportOutOfDateAndUpToDate.");
                    int maxMessages = IntProp(args, "maxMessages", fallback: 200);
                    if (maxMessages < 1 || maxMessages > 1000) maxMessages = 200;

                    var checkRes = library.UpdateCheck(project!, mode);
                    var msgs = FlattenUpdateCheckMessages(checkRes.Messages, maxMessages, out int totalMsgs);
                    return new
                    {
                        ok = true,
                        action = op,
                        sourceLibrary = sourceLabel,
                        mode = mode.ToString(),
                        totalMessages = totalMsgs,
                        truncated = totalMsgs > maxMessages,
                        messages = msgs,
                        readOnly = true
                    };
                }

                if (op == "create_master_copy")
                {
                    string sourceKind = StrProp(args, "sourceKind", required: true).Trim().ToLowerInvariant();
                    string sourceTargetId = StrProp(args, "sourceTargetId").Trim();
                    string sourceName = StrProp(args, "sourceName", required: true).Trim();
                    string folderPath = StrProp(args, "folderPath").Trim();
                    string copyName = StrProp(args, "copyName").Trim();
                    if (!string.IsNullOrEmpty(copyName) && !ValidSimpleName(copyName))
                        throw new ArgumentException("Invalid copyName.");

                    IMasterCopySource sourceObj = ResolveMasterCopySource(sourceKind, sourceTargetId, sourceName);
                    SafetyGuard.RequireNotSafety(sourceObj, "tia_manage_library:create_master_copy");
                    if (sourceObj is Device dev)
                    {
                        foreach (var child in FlattenDeviceItems(dev))
                            SafetyGuard.RequireNotSafety(child, "tia_manage_library:create_master_copy");
                    }

                    if (dryRun)
                    {
                        return new
                        {
                            ok = true,
                            dryRun = true,
                            action = op,
                            sourceLibrary = sourceLabel,
                            sourceKind,
                            sourceTargetId,
                            sourceName,
                            folderPath,
                            copyName = string.IsNullOrEmpty(copyName) ? sourceName : copyName
                        };
                    }

                    RequireProjectWrite();
                    RequireWriteTarget("ProjectLibrary/" + folderPath, string.IsNullOrEmpty(copyName) ? sourceName : copyName);
                    string createdName;
                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP create library MasterCopy"))
                    using (var tx = exclusive.Transaction(project!, "Publish MasterCopy to ProjectLibrary"))
                    {
                        MasterCopyComposition targetCopies = EnsureMasterCopyFolder(project!.ProjectLibrary.MasterCopyFolder, folderPath);
                        var created = targetCopies.Create(sourceObj);
                        if (!string.IsNullOrEmpty(copyName) && !string.Equals(created.Name, copyName, StringComparison.Ordinal))
                            created.Name = copyName;
                        createdName = created.Name;
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("MasterCopy creation transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    return new
                    {
                        ok = true,
                        action = op,
                        sourceLibrary = sourceLabel,
                        folderPath,
                        createdMasterCopyName = createdName,
                        sourceKind,
                        sourceName,
                        projectSaved = false
                    };
                }

                if (op == "update_project")
                {
                    string[] typePaths = StrArrayProp(args, "typePaths");
                    string[] targetIds = StrArrayProp(args, "targetIds");

                    var selections = new List<ILibraryTypeOrFolderSelection>();
                    if (typePaths.Length == 0)
                    {
                        selections.Add(library.TypeFolder);
                    }
                    else
                    {
                        foreach (string tp in typePaths)
                            selections.Add(ResolveLibraryTypeOrFolder(library, tp));
                    }

                    var scopes = new List<IUpdateProjectScope>();
                    var scopeNames = new List<string>();
                    if (targetIds.Length == 0)
                    {
                        foreach (var swRef in SoftwareCatalog.Discover(project!))
                        {
                            if (swRef.Software is IUpdateProjectScope scope)
                            {
                                if (swRef.Family == "plc")
                                {
                                    RequireOfflineIfPlc(swRef.Id);
                                    RequireDeviceAndChildrenNotSafety(swRef.Owner, "tia_manage_library:update_project");
                                }
                                scopes.Add(scope);
                                scopeNames.Add(swRef.Id + ":" + swRef.Software.Name);
                            }
                        }
                    }
                    else
                    {
                        foreach (string tid in targetIds)
                        {
                            var swRef = FindEngineeringReference(tid);
                            if (!(swRef.Software is IUpdateProjectScope scope))
                                throw new NotSupportedException("Target does not support library UpdateProject: " + tid);
                            if (swRef.Family == "plc")
                            {
                                RequireOfflineIfPlc(swRef.Id);
                                RequireDeviceAndChildrenNotSafety(swRef.Owner, "tia_manage_library:update_project");
                            }
                            scopes.Add(scope);
                            scopeNames.Add(swRef.Id + ":" + swRef.Software.Name);
                        }
                    }

                    if (scopes.Count == 0)
                        throw new InvalidOperationException("No eligible PLC or HMI scopes found for library update.");

                    var preCheck = library.UpdateCheck(project!, UpdateCheckMode.ReportOutOfDateOnly);
                    var preMsgs = FlattenUpdateCheckMessages(preCheck.Messages, 200, out int preTotal);
                    if (dryRun)
                    {
                        return new
                        {
                            ok = true,
                            dryRun = true,
                            action = op,
                            sourceLibrary = sourceLabel,
                            selectionCount = selections.Count,
                            scopes = scopeNames.ToArray(),
                            outOfDateMessageCount = preTotal,
                            outOfDateMessages = preMsgs
                        };
                    }

                    RequireProjectWrite();
                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP update project from library"))
                    using (var tx = exclusive.Transaction(project!, "Update project instances from library"))
                    {
                        library.UpdateProject(selections, scopes);
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Library UpdateProject transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    var postCheck = library.UpdateCheck(project!, UpdateCheckMode.ReportOutOfDateOnly);
                    var postMsgs = FlattenUpdateCheckMessages(postCheck.Messages, 100, out int postTotal);
                    return new
                    {
                        ok = true,
                        action = op,
                        sourceLibrary = sourceLabel,
                        selectionCount = selections.Count,
                        scopes = scopeNames.ToArray(),
                        beforeOutOfDateCount = preTotal,
                        afterOutOfDateCount = postTotal,
                        remainingMessages = postMsgs,
                        projectSaved = false
                    };
                }

                throw new ArgumentException("Unknown tia_manage_library action: " + action);
            }
            finally
            {
                if (openedGlobal != null)
                {
                    try { openedGlobal.Close(); } catch { }
                }
            }
        }

        private IMasterCopySource ResolveMasterCopySource(string sourceKind, string targetId, string sourceName)
        {
            if (sourceKind == "device")
            {
                return project!.Devices.Find(sourceName)
                    ?? throw new ArgumentException("Device not found: " + sourceName);
            }
            if (string.IsNullOrWhiteSpace(targetId))
                throw new ArgumentException("sourceTargetId (plcId) is required for sourceKind=" + sourceKind);
            var software = (PlcSoftware)FindPlcReference(targetId).Software;
            if (sourceKind == "plc_block")
            {
                var blk = FindBlockRecursive(software.BlockGroup, sourceName, 0)
                    ?? throw new ArgumentException("PLC block not found: " + sourceName);
                return blk as IMasterCopySource
                    ?? throw new NotSupportedException("PLC block type cannot be copied as a MasterCopy: " + blk.GetType().Name);
            }
            if (sourceKind == "plc_type")
            {
                return FindTypeRecursive(software.TypeGroup, sourceName, 0)
                    ?? throw new ArgumentException("PLC type not found: " + sourceName);
            }
            if (sourceKind == "plc_tag_table")
            {
                return FindTagTableRecursive(software.TagTableGroup, sourceName, 0)
                    ?? throw new ArgumentException("PLC tag table not found: " + sourceName);
            }
            if (sourceKind == "technology_object")
            {
                return software.TechnologicalObjectGroup.TechnologicalObjects.Find(sourceName)
                    ?? throw new ArgumentException("Technology object not found: " + sourceName);
            }
            if (sourceKind == "software_unit")
            {
                var up = software.GetService<PlcUnitProvider>()
                    ?? throw new NotSupportedException("PlcUnitProvider is unavailable.");
                return up.UnitGroup.Units.Find(sourceName)
                    ?? throw new ArgumentException("Software Unit not found: " + sourceName);
            }
            throw new ArgumentException("Unsupported sourceKind: " + sourceKind);
        }

        private static PlcBlock? FindBlockRecursive(PlcBlockGroup grp, string name, int depth)
        {
            if (depth > 32) return null;
            var hit = grp.Blocks.Find(name);
            if (hit != null) return hit;
            foreach (var g in grp.Groups)
            {
                var sub = FindBlockRecursive(g, name, depth + 1);
                if (sub != null) return sub;
            }
            return null;
        }

        private static PlcType? FindTypeRecursive(PlcTypeGroup grp, string name, int depth)
        {
            if (depth > 32) return null;
            var hit = grp.Types.Find(name);
            if (hit != null) return hit;
            foreach (var g in grp.Groups)
            {
                var sub = FindTypeRecursive(g, name, depth + 1);
                if (sub != null) return sub;
            }
            return null;
        }

        private static PlcTagTable? FindTagTableRecursive(PlcTagTableGroup grp, string name, int depth)
        {
            if (depth > 32) return null;
            var hit = grp.TagTables.Find(name);
            if (hit != null) return hit;
            foreach (var g in grp.Groups)
            {
                var sub = FindTagTableRecursive(g, name, depth + 1);
                if (sub != null) return sub;
            }
            return null;
        }

        private static MasterCopyComposition EnsureMasterCopyFolder(MasterCopySystemFolder root, string folderPath)
        {
            MasterCopyUserFolderComposition folders = root.Folders;
            MasterCopyComposition copies = root.MasterCopies;
            if (string.IsNullOrWhiteSpace(folderPath)) return copies;
            foreach (string seg in folderPath.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!ValidSimpleName(seg)) throw new ArgumentException("Invalid MasterCopy folder segment: " + seg);
                var next = folders.Find(seg) ?? folders.Create(seg);
                folders = next.Folders;
                copies = next.MasterCopies;
            }
            return copies;
        }

        private static ILibraryTypeOrFolderSelection ResolveLibraryTypeOrFolder(ILibrary library, string typePath)
        {
            string[] segs = (typePath ?? "").Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length == 0 || !string.Equals(segs[0], "Types", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("typePath must start with 'Types' (e.g. 'Types' or 'Types/Standard/FB_Motor').");
            if (segs.Length == 1) return library.TypeFolder;

            LibraryTypeUserFolderComposition folders = library.TypeFolder.Folders;
            LibraryTypeComposition types = library.TypeFolder.Types;
            LibraryTypeUserFolder? lastFolder = null;
            for (int i = 1; i < segs.Length; i++)
            {
                bool isLast = i == segs.Length - 1;
                var f = folders.Find(segs[i]);
                if (f != null)
                {
                    lastFolder = f;
                    folders = f.Folders;
                    types = f.Types;
                    if (isLast) return f;
                }
                else if (isLast)
                {
                    var t = types.Find(segs[i]);
                    if (t != null) return t;
                    throw new ArgumentException("Library type or folder not found: " + typePath);
                }
                else
                {
                    throw new ArgumentException("Library type folder not found: " + segs[i]);
                }
            }
            return lastFolder ?? (ILibraryTypeOrFolderSelection)library.TypeFolder;
        }

        private static object[] FlattenUpdateCheckMessages(UpdateCheckResultMessageComposition root, int maxMessages, out int total)
        {
            var items = new List<object>();
            int count = 0;
            void Walk(UpdateCheckResultMessageComposition comp, int depth)
            {
                if (depth > 16) return;
                foreach (var m in comp)
                {
                    count++;
                    if (items.Count < maxMessages)
                    {
                        var parts = m.MessageParts?.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                        items.Add(new { depth, description = m.Description, parts });
                    }
                    if (m.Messages != null) Walk(m.Messages, depth + 1);
                }
            }
            Walk(root, 0);
            total = count;
            return items.ToArray();
        }

        /// <summary>
        /// 受控在线连接、只读在线/离线程序对比与严格锁定 S7-PLCSIM 接口的受控仿真下载。
        /// </summary>
        public object OnlineAndSimulation(string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            if (op == "list_interfaces")
            {
                string plcId = StrProp(args, "plcId");
                SoftwareReference swRef = string.IsNullOrWhiteSpace(plcId)
                    ? (SoftwareCatalog.Discover(project!).FirstOrDefault(s => s.Family == "plc")
                        ?? throw new InvalidOperationException("No PLC target found in project."))
                    : FindPlcReference(plcId);
                var online = swRef.Owner.GetService<OnlineProvider>()
                    ?? throw new NotSupportedException("OnlineProvider is unavailable on target CPU.");

                var modes = new List<object>();
                foreach (var mode in online.Configuration.Modes)
                {
                    var pcs = new List<object>();
                    foreach (var pc in mode.PcInterfaces)
                    {
                        bool isPlcsim = IsPlcsimInterfaceName(pc.Name);
                        pcs.Add(new
                        {
                            name = pc.Name,
                            number = pc.Number,
                            isPlcsimInterface = isPlcsim,
                            targetInterfaces = pc.TargetInterfaces.Select(t => t.Name).Take(32).ToArray(),
                            subnets = pc.Subnets.Select(s => s.Name).Take(32).ToArray(),
                            addresses = pc.Addresses.Select(a => new { a.Name, a.Address }).Take(32).ToArray()
                        });
                    }
                    modes.Add(new { mode = mode.Name, pcInterfaces = pcs.ToArray() });
                }
                return new
                {
                    ok = true,
                    action = op,
                    plcId = swRef.Id,
                    currentOnlineState = online.State.ToString(),
                    isConfigured = online.Configuration.IsConfigured,
                    modes = modes.ToArray(),
                    readOnly = true
                };
            }

            string targetPlcId = StrProp(args, "plcId", required: true);
            var reference = FindPlcReference(targetPlcId);
            var software = (PlcSoftware)reference.Software;
            var onlineProvider = reference.Owner.GetService<OnlineProvider>()
                ?? throw new NotSupportedException("OnlineProvider is unavailable on target CPU.");

            if (op == "online_status")
            {
                return new
                {
                    ok = true,
                    action = op,
                    plcId = targetPlcId,
                    deviceItem = reference.Owner.Name,
                    onlineState = onlineProvider.State.ToString(),
                    isConfigured = onlineProvider.Configuration.IsConfigured,
                    simulationDuringBlockCompilationEnabled = project!.IsSimulationDuringBlockCompilationEnabled,
                    readOnly = true
                };
            }

            if (op == "compare_online")
            {
                int maxNodes = IntProp(args, "maxNodes", fallback: 250);
                if (maxNodes < 1 || maxNodes > 1000) maxNodes = 250;
                bool autoConnect = BoolProp(args, "autoConnect", false);
                bool wentOnlineHere = false;

                try
                {
                    if (onlineProvider.State != OnlineState.Online)
                    {
                        if (!autoConnect)
                            throw new InvalidOperationException("PLC is currently " + onlineProvider.State + ". Connect online in TIA or pass autoConnect=true with modeName and pcInterfaceName.");

                        string modeName = StrProp(args, "modeName", fallback: "PN/IE");
                        string pcName = StrProp(args, "pcInterfaceName", required: true);
                        string targetIfName = StrProp(args, "targetInterfaceName");
                        string subnetName = StrProp(args, "subnetName");

                        IConfiguration cfg = ResolveConnectionTarget(onlineProvider.Configuration, modeName, pcName, targetIfName, subnetName, out string resolvedSummary);
                        if (cfg is ConfigurationTargetInterface cti)
                            onlineProvider.Configuration.ApplyConfiguration(cti);
                        else if (cfg is ConfigurationAddress ca)
                            onlineProvider.Configuration.ApplyConfiguration(ca);

                        var stateAfter = onlineProvider.GoOnline();
                        if (stateAfter != OnlineState.Online)
                            throw new InvalidOperationException("GoOnline did not reach Online state (actual: " + stateAfter + ", target: " + resolvedSummary + ").");
                        wentOnlineHere = true;
                    }

                    var cmp = software.CompareToOnline();
                    return new
                    {
                        ok = true,
                        action = op,
                        plcId = targetPlcId,
                        wentOnlineTemporarily = wentOnlineHere,
                        comparison = FlattenCompareElement(cmp.RootElement, maxNodes),
                        readOnly = true
                    };
                }
                finally
                {
                    if (wentOnlineHere)
                    {
                        try { onlineProvider.GoOffline(); } catch { }
                    }
                }
            }

            if (op == "download_plcsim")
            {
                // 工业红线：绝对禁止向安全 PLC / F-CPU 或真实物理网卡下载！
                RequireDeviceAndChildrenNotSafety(reference.Owner, "tia_online_and_simulation:download_plcsim");
                string modeName = StrProp(args, "modeName", fallback: "PN/IE").Trim();
                string pcName = StrProp(args, "pcInterfaceName", required: true).Trim();
                string targetIfName = StrProp(args, "targetInterfaceName").Trim();
                string subnetName = StrProp(args, "subnetName").Trim();
                string optRaw = StrProp(args, "downloadOptions", fallback: "Software").Trim();
                bool startAfter = BoolProp(args, "startAfterDownload", true);
                bool overwriteTargetLanguages = PlcsimLanguagePolicy.ReadConsent(args);

                if (!IsPlcsimInterfaceName(pcName))
                    throw new UnauthorizedAccessException("Safety barrier: tia_online_and_simulation(download_plcsim) strictly allows only PLCSIM interfaces (pcInterfaceName must contain 'PLCSIM'). Real physical PLC download via MCP is prohibited.");

                DownloadOptions dlOpt;
                if (string.Equals(optRaw, "Software", StringComparison.OrdinalIgnoreCase)) dlOpt = DownloadOptions.Software;
                else if (string.Equals(optRaw, "Hardware", StringComparison.OrdinalIgnoreCase)) dlOpt = DownloadOptions.Hardware;
                else if (string.Equals(optRaw, "HardwareAndSoftware", StringComparison.OrdinalIgnoreCase)) dlOpt = DownloadOptions.Hardware | DownloadOptions.Software;
                else throw new ArgumentException("downloadOptions must be Software, Hardware, or HardwareAndSoftware.");

                if (!project!.IsSimulationDuringBlockCompilationEnabled)
                    throw new InvalidOperationException("Project has IsSimulationDuringBlockCompilationEnabled=false. Enable simulation compilation support before downloading to PLCSIM.");

                var downloadProvider = reference.Owner.GetService<DownloadProvider>()
                    ?? throw new NotSupportedException("DownloadProvider is unavailable on target CPU.");

                IConfiguration targetConfig = ResolveConnectionTarget(downloadProvider.Configuration, modeName, pcName, targetIfName, subnetName, out string resolvedSummary);
                if (overwriteTargetLanguages)
                {
                    // Never authorize an overwrite based on a partial interface name or a fallback address.
                    if (!(targetConfig is ConfigurationTargetInterface target) ||
                        !(target.Parent is ConfigurationPcInterface pc))
                        throw new UnauthorizedAccessException("Language overwrite requires a direct PLCSIM target interface.");
                    PlcsimLanguagePolicy.RequireDirectSimulator(modeName, pcName, targetIfName, subnetName,
                        pc.Name, pc.Number, target.Name);
                }

                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        plcId = targetPlcId,
                        resolvedConnection = resolvedSummary,
                        downloadOptions = dlOpt.ToString(),
                        startAfterDownload = startAfter,
                        overwriteTargetLanguages,
                        simulationCompileEnabled = true,
                        safetyBarrierPassed = true,
                        plcsimOnlyEnforced = true
                    };
                }

                RequireProjectWrite();
                var configuredSteps = new List<string>();
                string? passwordBlockReason = null;

                void PreConfig(DownloadConfiguration cfg)
                {
                    if (cfg is DownloadPasswordConfiguration)
                    {
                        passwordBlockReason = "Target requires password authentication (" + cfg.GetType().Name + "): " + cfg.Message;
                        configuredSteps.Add("BLOCKED:" + passwordBlockReason);
                        return;
                    }
                    if (cfg is StopModules sm)
                    {
                        sm.CurrentSelection = StopModulesSelections.StopAll;
                        configuredSteps.Add("StopModules=StopAll");
                    }
                    else if (cfg is ConsistentBlocksDownload cbd)
                    {
                        cbd.CurrentSelection = ConsistentBlocksDownloadSelections.ConsistentDownload;
                        configuredSteps.Add("ConsistentBlocksDownload=ConsistentDownload");
                    }
                    else if (cfg is AllBlocksDownload abd)
                    {
                        abd.CurrentSelection = AllBlocksDownloadSelections.DownloadAllBlocks;
                        configuredSteps.Add("AllBlocksDownload=DownloadAllBlocks");
                    }
                    else if (cfg is AlarmTextLibrariesDownload atd)
                    {
                        atd.CurrentSelection = AlarmTextLibrariesDownloadSelections.ConsistentDownload;
                        configuredSteps.Add("AlarmTextLibrariesDownload=ConsistentDownload");
                    }
                    else if (cfg is OverwriteTargetLanguages languages)
                    {
                        if (!overwriteTargetLanguages)
                            throw new InvalidOperationException("PLCSIM requires a target language overwrite. Confirm the dedicated simulator, then preview and retry with overwriteTargetLanguages=true.");
                        languages.Checked = true;
                        configuredSteps.Add("OverwriteTargetLanguages=true");
                    }
                    else if (cfg is OverwriteSystemData osd)
                    {
                        osd.CurrentSelection = OverwriteSystemDataSelections.Overwrite;
                        configuredSteps.Add("OverwriteSystemData=Overwrite");
                    }
                    else if (cfg is DifferentTargetConfiguration dtc)
                    {
                        dtc.CurrentSelection = DifferentTargetConfigurationSelections.AcceptAll;
                        configuredSteps.Add("DifferentTargetConfiguration=AcceptAll");
                    }
                    else if (cfg is ActiveTestCanBeAborted ata)
                    {
                        ata.CurrentSelection = ActiveTestCanBeAbortedSelections.AcceptAll;
                        configuredSteps.Add("ActiveTestCanBeAborted=AcceptAll");
                    }
                    else if (cfg is CheckBeforeDownload chk)
                    {
                        chk.Checked = true;
                        configuredSteps.Add("CheckBeforeDownload=true");
                    }
                    else
                    {
                        configuredSteps.Add("Observed:" + cfg.GetType().Name + ":" + cfg.Message);
                    }
                }

                void PostConfig(DownloadConfiguration cfg)
                {
                    if (cfg is StartModules start)
                    {
                        start.CurrentSelection = startAfter ? StartModulesSelections.StartModule : StartModulesSelections.NoAction;
                        configuredSteps.Add("StartModules=" + start.CurrentSelection);
                    }
                    else
                    {
                        configuredSteps.Add("PostObserved:" + cfg.GetType().Name + ":" + cfg.Message);
                    }
                }

                DownloadResult dlResult;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP download to PLCSIM"))
                {
                    dlResult = downloadProvider.Download(targetConfig, PreConfig, PostConfig, dlOpt);
                }

                var flatMessages = new List<object>();
                void CollectDlMessages(DownloadResultMessageComposition msgs, int depth)
                {
                    if (depth > 12 || flatMessages.Count >= 200) return;
                    foreach (var m in msgs)
                    {
                        if (flatMessages.Count < 200)
                        {
                            flatMessages.Add(new
                            {
                                depth,
                                state = m.State.ToString(),
                                message = m.Message,
                                errorCount = m.ErrorCount,
                                warningCount = m.WarningCount,
                                dateTime = m.DateTime
                            });
                        }
                        if (m.Messages != null) CollectDlMessages(m.Messages, depth + 1);
                    }
                }
                CollectDlMessages(dlResult.Messages, 0);

                return new
                {
                    ok = dlResult.State != DownloadResultState.Error && passwordBlockReason == null,
                    action = op,
                    plcId = targetPlcId,
                    resolvedConnection = resolvedSummary,
                    downloadOptions = dlOpt.ToString(),
                    overwriteTargetLanguages,
                    state = dlResult.State.ToString(),
                    errorCount = dlResult.ErrorCount,
                    warningCount = dlResult.WarningCount,
                    passwordBlockReason,
                    configuredSteps = configuredSteps.ToArray(),
                    messages = flatMessages.ToArray(),
                    projectSaved = false
                };
            }

            throw new ArgumentException("Unknown tia_online_and_simulation action: " + action);
        }

        private static bool IsPlcsimInterfaceName(string? name) =>
            !string.IsNullOrWhiteSpace(name) && name!.IndexOf("PLCSIM", StringComparison.OrdinalIgnoreCase) >= 0;

        private static IConfiguration ResolveConnectionTarget(
            ConnectionConfiguration conn, string modeName, string pcInterfaceName, string targetInterfaceName, string subnetName, out string summary)
        {
            var mode = conn.Modes.Find(modeName)
                ?? conn.Modes.FirstOrDefault(m => string.Equals(m.Name, modeName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException("Connection mode not found: " + modeName);

            var pc = mode.PcInterfaces.FirstOrDefault(p => string.Equals(p.Name, pcInterfaceName, StringComparison.OrdinalIgnoreCase))
                ?? mode.PcInterfaces.FirstOrDefault(p => p.Name.IndexOf(pcInterfaceName, StringComparison.OrdinalIgnoreCase) >= 0)
                ?? throw new ArgumentException("PC interface not found under mode '" + mode.Name + "': " + pcInterfaceName);

            if (!string.IsNullOrWhiteSpace(subnetName))
            {
                var sub = pc.Subnets.FirstOrDefault(s => string.Equals(s.Name, subnetName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException("Configuration subnet not found: " + subnetName);
                var addr = sub.Addresses.FirstOrDefault();
                if (addr != null)
                {
                    summary = mode.Name + " / " + pc.Name + " / Subnet:" + sub.Name + " / " + addr.Address;
                    return addr;
                }
            }

            ConfigurationTargetInterface? targetIf = null;
            if (!string.IsNullOrWhiteSpace(targetInterfaceName))
            {
                targetIf = pc.TargetInterfaces.FirstOrDefault(t => string.Equals(t.Name, targetInterfaceName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException("Target interface not found: " + targetInterfaceName);
            }
            else
            {
                targetIf = pc.TargetInterfaces.FirstOrDefault();
            }

            if (targetIf != null)
            {
                summary = mode.Name + " / " + pc.Name + " / Target:" + targetIf.Name;
                return targetIf;
            }

            var fallbackAddr = pc.Addresses.FirstOrDefault()
                ?? throw new InvalidOperationException("No target interface or address available on PC interface: " + pc.Name);
            summary = mode.Name + " / " + pc.Name + " / Address:" + fallbackAddr.Address;
            return fallbackAddr;
        }
    }
}
