using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Cax;
using Siemens.Engineering.Compare;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.Library;
using Siemens.Engineering.Library.MasterCopies;
using Siemens.Engineering.Library.Types;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Alarm;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.OpcUa;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.TechnologicalObjects;
using Siemens.Engineering.SW.Types;
using Siemens.Engineering.SW.Units;
using Siemens.Engineering.SW.WatchAndForceTables;
using Siemens.Engineering.VersionControl;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mcp
{
    /// <summary>
    /// 博途 V16 工业级工程扩展接口：硬件与 PROFINET 组态、CAx(EPLAN) 同步、高级 PLC 子系统巡检、
    /// 调试监控表生成、企业库实例化、原生 Compare 对比与 VCI Git 工作区同步。
    /// </summary>
    internal interface IIndustrialEngineeringSession
    {
        object ConfigureHardware(string action, string argumentsJson, bool dryRun);
        object CaxTransfer(string action, string deviceName, string amlPath, string expectedSha256, string importOption);
        object InspectPlcAdvanced(string plcId, string[]? sections, int maxParametersPerObject);
        object CreateWatchTable(string plcId, string tableName, string groupPath, string entriesJson, string culture, bool overwrite, bool dryRun);
        object InstantiateLibraryItem(string libraryPath, string itemPath, string destinationKind, string targetId, string targetGroup, string newName);
        object CompareAndVci(string action, string argumentsJson);
    }

    internal sealed partial class McpTools
    {
        [McpServerTool(Name = "tia_configure_hardware", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("配置 V16 硬件与 PROFINET/PROFIBUS 网络。action 支持 add_device、plug_module、set_address、create_subnet、connect_subnet（传入 argumentsJson，支持 dryRun=true 只读预检）。需 --allow-writes，受 ReadOnlyProjectPaths、SafetyGuard 与事务保护，不自动保存。")]
        public Task<CallToolResult> ConfigureHardware(
            string action,
            [Description("按 action 传 JSON 对象：add_device{typeIdentifier,deviceName,itemName?}；plug_module{deviceName,parentItemName?,typeIdentifier,moduleName,positionNumber}；set_address{deviceName,itemName,ioType:'Input'|'Output',startAddress}；create_subnet{subnetName,typeIdentifier?:'System:Subnet.Ethernet'}；connect_subnet{deviceName,interfaceName?,subnetName,ipAddress?,subnetMask?,pnDeviceName?,createIoSystemName?,ioSystemName?}。")] string argumentsJson,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IIndustrialEngineeringSession)s).ConfigureHardware(action, argumentsJson, dryRun), token, writes: !dryRun));

        [McpServerTool(Name = "tia_cax_transfer", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("执行博途 V16 CAx / EPLAN AutomationML (.aml) 硬件组态双向同步。action='export' 导出整站（deviceName 留空）或指定设备至本地产物目录；action='import' 校验本地 .aml（可选 expectedSha256）后在事务内导入，importOption 支持 MoveToParkingLot/RetainTiaDevice/OverwriteTiaDevice。导入需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> CaxTransfer(
            string action,
            string deviceName,
            string amlPath,
            string expectedSha256,
            string importOption,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IIndustrialEngineeringSession)s).CaxTransfer(action, deviceName, amlPath, expectedSha256, importOption), token, writes: string.Equals(action, "import", StringComparison.OrdinalIgnoreCase)));

        [McpServerTool(Name = "plc_inspect_advanced", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("只读巡检 PLC 高级工程子系统：softwareUnits（软件单元与关系）、watchTables（监控表与强制表只读清单）、technologyObjects（工艺对象 TO 与参数）、opcUa（OPC UA 服务器接口）与 alarms（PLC 报警服务可用性）。sections 留空返回全部模块。")]
        public Task<CallToolResult> InspectPlcAdvanced(
            string plcId,
            string[]? sections,
            int maxParametersPerObject,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IIndustrialEngineeringSession)s).InspectPlcAdvanced(plcId, sections, maxParametersPerObject), token));

        [McpServerTool(Name = "plc_create_watch_table", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("按条目清单生成 V16 调试监控表（PlcWatchTable）SimaticML XML 并可选导入到 Offline PLC 指定分组（严禁操作强制表）。entriesJson 为 [{kind:'tag'|'comment',name,address,displayFormat,comment}]。dryRun=true 仅预览 XML；实际导入需 --allow-writes 且不自动保存。")]
        public Task<CallToolResult> CreateWatchTable(
            string plcId,
            string tableName,
            string groupPath,
            string entriesJson,
            string culture,
            bool overwrite,
            bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IIndustrialEngineeringSession)s).CreateWatchTable(plcId, tableName, groupPath, entriesJson, culture, overwrite, dryRun), token, writes: !dryRun));

        [McpServerTool(Name = "tia_instantiate_library_item", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("从当前项目库（libraryPath 留空）或本地只读全局库（.al16）按路径实例化 MasterCopy 或最新 TypeVersion 到目标 PLC 块组/类型组/变量表组或工程设备列表。destinationKind 支持 plc_block、plc_type、plc_tag_table、device。受 --allow-writes、SafetyGuard 与事务保护，不自动保存。")]
        public Task<CallToolResult> InstantiateLibraryItem(
            string libraryPath,
            string itemPath,
            string destinationKind,
            string targetId,
            string targetGroup,
            string newName,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IIndustrialEngineeringSession)s).InstantiateLibraryItem(libraryPath, itemPath, destinationKind, targetId, targetGroup, newName), token, writes: true));

        [McpServerTool(Name = "tia_compare_and_vci", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("执行博途原生语义对比与 VCI（Version Control Interface）Git 工作区同步。action 支持 compare_plcs（双 PLC 块语义对比，只读）、compare_devices（双设备硬件对比，只读）、vci_list（列出工作区与映射同步状态，只读）、vci_export（工程导出至 VCI 目录）、vci_import（从 VCI 目录受控导入，需 --allow-writes 且受 SafetyGuard 保护）。")]
        public Task<CallToolResult> CompareAndVci(
            string action,
            string argumentsJson,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(s => ((IIndustrialEngineeringSession)s).CompareAndVci(action, argumentsJson), token,
                writes: string.Equals(action, "vci_import", StringComparison.OrdinalIgnoreCase) || string.Equals(action, "vci_export", StringComparison.OrdinalIgnoreCase)));
    }

    internal sealed partial class HmiSession : IIndustrialEngineeringSession
    {
        private const long MaxCaxFileBytes = 64L * 1024 * 1024;

        private static JsonElement ParseJsonObject(string? json, string paramName)
        {
            if (string.IsNullOrWhiteSpace(json)) return ExtensionWire.Json(new { });
            using var doc = JsonDocument.Parse(json!, JsonDefaults.DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new ArgumentException(paramName + " must be a JSON object.");
            return doc.RootElement.Clone();
        }

        private static string StrProp(JsonElement obj, string name, bool required = false, string fallback = "")
        {
            if (obj.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.String)
            {
                string s = val.GetString() ?? "";
                if (!required || !string.IsNullOrWhiteSpace(s)) return s;
            }
            if (required) throw new ArgumentException("Missing required string property: " + name);
            return fallback;
        }

        private static int IntProp(JsonElement obj, string name, bool required = false, int fallback = 0)
        {
            if (obj.TryGetProperty(name, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int n))
                return n;
            if (required) throw new ArgumentException("Missing required integer property: " + name);
            return fallback;
        }

        private static bool ValidSimpleName(string? value, int maxLen = 128) =>
            !string.IsNullOrWhiteSpace(value) && value!.Length <= maxLen && !value.Any(c => char.IsControl(c) || "\\/:*?\"<>|".IndexOf(c) >= 0);

        private static DeviceItem? FindDeviceItemByName(HardwareObject root, string targetName, int depth = 0)
        {
            if (depth > 32) return null;
            foreach (var item in root.DeviceItems)
            {
                if (string.Equals(item.Name, targetName, StringComparison.OrdinalIgnoreCase)) return item;
                var nested = FindDeviceItemByName(item, targetName, depth + 1);
                if (nested != null) return nested;
            }
            return null;
        }

        private static IEnumerable<DeviceItem> FlattenDeviceItems(HardwareObject root, int depth = 0)
        {
            if (depth > 32) yield break;
            foreach (var item in root.DeviceItems)
            {
                yield return item;
                foreach (var child in FlattenDeviceItems(item, depth + 1))
                    yield return child;
            }
        }

        private static string ComputeFileSha256(string path)
        {
            using var stream = File.OpenRead(path);
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>
        /// 硬件与 PROFINET/PROFIBUS 网络组态操作。
        /// </summary>
        public object ConfigureHardware(string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            if (!dryRun) RequireProjectWrite();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            switch (op)
            {
                case "add_device":
                {
                    string typeId = StrProp(args, "typeIdentifier", required: true);
                    string deviceName = StrProp(args, "deviceName", required: true);
                    string itemName = StrProp(args, "itemName", fallback: deviceName);
                    if (!ValidSimpleName(deviceName) || !ValidSimpleName(itemName))
                        throw new ArgumentException("Invalid deviceName or itemName.");
                    if (!typeId.StartsWith("OrderNumber:", StringComparison.Ordinal) && !typeId.StartsWith("GSD:", StringComparison.Ordinal))
                        throw new ArgumentException("typeIdentifier must start with 'OrderNumber:' or 'GSD:'.");
                    if (!dryRun) RequireWriteTarget("", deviceName);
                    if (project!.Devices.Find(deviceName) != null)
                        throw new InvalidOperationException("Device already exists: " + deviceName);
                    if (dryRun)
                        return new { dryRun = true, action = op, typeIdentifier = typeId, deviceName, itemName, projectChanged = false };

                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP add_device"))
                    using (var tx = exclusive.Transaction(project, "Add hardware device"))
                    {
                        var created = project.Devices.CreateWithItem(typeId, itemName, deviceName);
                        SafetyGuard.RequireNotSafety(created, "tia_configure_hardware:add_device");
                        foreach (var child in FlattenDeviceItems(created))
                            SafetyGuard.RequireNotSafety(child, "tia_configure_hardware:add_device");
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Hardware transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    hmis = HmiCatalog.Discover(project, includeUnified: true);
                    InvalidateSoftwareCatalog();
                    return new { ok = true, action = op, deviceName, hardware = ReadConfiguredHardware(project, deviceName), projectSaved = false };
                }

                case "plug_module":
                {
                    string deviceName = StrProp(args, "deviceName", required: true);
                    string parentItemName = StrProp(args, "parentItemName");
                    string typeId = StrProp(args, "typeIdentifier", required: true);
                    string moduleName = StrProp(args, "moduleName", required: true);
                    int slot = IntProp(args, "positionNumber", required: true);
                    if (slot < 0 || slot > 256) throw new ArgumentException("positionNumber must be 0..256.");
                    if (!ValidSimpleName(moduleName)) throw new ArgumentException("Invalid moduleName.");
                    if (!dryRun) RequireWriteTarget(deviceName, moduleName);

                    var device = project!.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                    SafetyGuard.RequireNotSafety(device, "tia_configure_hardware:plug_module");
                    HardwareObject host = string.IsNullOrWhiteSpace(parentItemName)
                        ? (HardwareObject?)FlattenDeviceItems(device).FirstOrDefault(i => i.CanPlugNew(typeId, moduleName, slot))
                          ?? (device.CanPlugNew(typeId, moduleName, slot) ? device : null)
                          ?? throw new InvalidOperationException("No rack/carrier on device accepts this module at slot " + slot + ".")
                        : (HardwareObject?)FindDeviceItemByName(device, parentItemName)
                          ?? throw new ArgumentException("Parent device item not found: " + parentItemName);

                    bool canPlug = host.CanPlugNew(typeId, moduleName, slot);
                    if (dryRun)
                        return new { dryRun = true, action = op, deviceName, hostName = host.Name, typeIdentifier = typeId, moduleName, positionNumber = slot, canPlugNew = canPlug, projectChanged = false };
                    if (!canPlug)
                        throw new InvalidOperationException("Target slot " + slot + " on '" + host.Name + "' cannot plug " + typeId + ".");

                    long[] hwIds;
                    object[] addrs;
                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP plug_module"))
                    using (var tx = exclusive.Transaction(project, "Plug hardware module"))
                    {
                        var plugged = host.PlugNew(typeId, moduleName, slot);
                        SafetyGuard.RequireNotSafety(plugged, "tia_configure_hardware:plug_module");
                        hwIds = plugged.HwIdentifiers.Select(h => h.Identifier).ToArray();
                        addrs = plugged.Addresses.Select(a => (object)new { io = a.IoType.ToString(), start = a.StartAddress, length = a.Length }).ToArray();
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Hardware transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    return new { ok = true, action = op, deviceName, hostName = host.Name, moduleName, positionNumber = slot, hwIdentifiers = hwIds, addresses = addrs, projectSaved = false };
                }

                case "set_address":
                {
                    string deviceName = StrProp(args, "deviceName", required: true);
                    string itemName = StrProp(args, "itemName", required: true);
                    string ioType = StrProp(args, "ioType", required: true);
                    int startAddress = IntProp(args, "startAddress", required: true);
                    if (startAddress < 0 || startAddress > 65535) throw new ArgumentException("startAddress must be 0..65535.");
                    if (!dryRun) RequireWriteTarget(deviceName, itemName);

                    var device = project!.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                    var item = FindDeviceItemByName(device, itemName) ?? throw new ArgumentException("Device item not found: " + itemName);
                    SafetyGuard.RequireNotSafety(item, "tia_configure_hardware:set_address");
                    var targetAddr = item.Addresses.FirstOrDefault(a => string.Equals(a.IoType.ToString(), ioType, StringComparison.OrdinalIgnoreCase))
                        ?? throw new ArgumentException("Address with ioType='" + ioType + "' not found on " + itemName + ".");
                    int before = targetAddr.StartAddress;
                    if (dryRun)
                        return new { dryRun = true, action = op, deviceName, itemName, ioType = targetAddr.IoType.ToString(), beforeStartAddress = before, newStartAddress = startAddress, length = targetAddr.Length, projectChanged = false };

                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP set_address"))
                    using (var tx = exclusive.Transaction(project, "Modify hardware I/O address"))
                    {
                        targetAddr.SetAttribute("StartAddress", startAddress);
                        if (targetAddr.StartAddress != startAddress)
                            throw new InvalidOperationException("StartAddress readback did not match requested value.");
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Hardware transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    return new { ok = true, action = op, deviceName, itemName, ioType = targetAddr.IoType.ToString(), beforeStartAddress = before, startAddress = targetAddr.StartAddress, length = targetAddr.Length, projectSaved = false };
                }

                case "create_subnet":
                {
                    string subnetName = StrProp(args, "subnetName", required: true);
                    string typeId = StrProp(args, "typeIdentifier", fallback: "System:Subnet.Ethernet");
                    if (!ValidSimpleName(subnetName)) throw new ArgumentException("Invalid subnetName.");
                    if (!dryRun) RequireWriteTarget("", subnetName);
                    if (project!.Subnets.Find(subnetName) != null)
                        throw new InvalidOperationException("Subnet already exists: " + subnetName);
                    if (dryRun)
                        return new { dryRun = true, action = op, subnetName, typeIdentifier = typeId, projectChanged = false };

                    Subnet created;
                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP create_subnet"))
                    using (var tx = exclusive.Transaction(project, "Create network subnet"))
                    {
                        created = project.Subnets.Create(typeId, subnetName);
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Subnet transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    return new { ok = true, action = op, subnetName = created.Name, typeIdentifier = created.TypeIdentifier, netType = created.NetType.ToString(), projectSaved = false };
                }

                case "connect_subnet":
                {
                    string deviceName = StrProp(args, "deviceName", required: true);
                    string interfaceName = StrProp(args, "interfaceName");
                    string subnetName = StrProp(args, "subnetName", required: true);
                    string ipAddress = StrProp(args, "ipAddress");
                    string subnetMask = StrProp(args, "subnetMask");
                    string pnDeviceName = StrProp(args, "pnDeviceName");
                    string createIoSystemName = StrProp(args, "createIoSystemName");
                    string ioSystemName = StrProp(args, "ioSystemName");

                    if (!string.IsNullOrEmpty(ipAddress) && !IPAddress.TryParse(ipAddress, out _))
                        throw new ArgumentException("Invalid IPv4 ipAddress: " + ipAddress);
                    if (!string.IsNullOrEmpty(subnetMask) && !IPAddress.TryParse(subnetMask, out _))
                        throw new ArgumentException("Invalid IPv4 subnetMask: " + subnetMask);
                    if (!dryRun) RequireWriteTarget(deviceName, subnetName);

                    var device = project!.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                    var netItem = FlattenDeviceItems(device)
                        .FirstOrDefault(i => i.GetService<NetworkInterface>() != null &&
                            (string.IsNullOrEmpty(interfaceName) || string.Equals(i.Name, interfaceName, StringComparison.OrdinalIgnoreCase)))
                        ?? throw new ArgumentException("NetworkInterface not found on device: " + deviceName);
                    var netIf = netItem.GetService<NetworkInterface>()!;
                    var node = netIf.Nodes.FirstOrDefault() ?? throw new InvalidOperationException("No network Node exposed on interface: " + netItem.Name);
                    var existingSubnet = project.Subnets.Find(subnetName);

                    if (dryRun)
                        return new {
                            dryRun = true, action = op, deviceName, interfaceItem = netItem.Name, nodeName = node.Name,
                            subnetName, subnetExists = existingSubnet != null, ipAddress, subnetMask, pnDeviceName,
                            createIoSystemName, ioSystemName, projectChanged = false
                        };

                    using (var exclusive = portal!.ExclusiveAccess("TIA MCP connect_subnet"))
                    using (var tx = exclusive.Transaction(project, "Connect interface to subnet"))
                    {
                        var subnet = project.Subnets.Find(subnetName) ?? project.Subnets.Create("System:Subnet.Ethernet", subnetName);
                        if (node.ConnectedSubnet == null || !string.Equals(node.ConnectedSubnet.Name, subnet.Name, StringComparison.OrdinalIgnoreCase))
                            node.ConnectToSubnet(subnet);
                        if (!string.IsNullOrEmpty(ipAddress)) node.SetAttribute("Address", ipAddress);
                        if (!string.IsNullOrEmpty(subnetMask)) node.SetAttribute("SubnetMask", subnetMask);
                        if (!string.IsNullOrEmpty(pnDeviceName)) node.SetAttribute("PnDeviceName", pnDeviceName);

                        if (!string.IsNullOrEmpty(createIoSystemName))
                        {
                            var ctrl = netIf.IoControllers.FirstOrDefault() ?? throw new InvalidOperationException("Interface has no IoController to create IoSystem.");
                            if (ctrl.IoSystem == null) ctrl.CreateIoSystem(createIoSystemName);
                        }
                        if (!string.IsNullOrEmpty(ioSystemName))
                        {
                            var targetIoSys = subnet.IoSystems.FirstOrDefault(io => string.Equals(io.Name, ioSystemName, StringComparison.OrdinalIgnoreCase))
                                ?? throw new ArgumentException("IoSystem not found on subnet: " + ioSystemName);
                            var conn = netIf.IoConnectors.FirstOrDefault() ?? throw new InvalidOperationException("Interface has no IoConnector to attach to IoSystem.");
                            conn.ConnectToIoSystem(targetIoSys);
                        }
                        if (exclusive.IsCancellationRequested || !tx.CanCommit)
                            throw new InvalidOperationException("Network transaction cannot commit.");
                        tx.CommitOnDispose();
                    }
                    return new { ok = true, action = op, deviceName, interfaceItem = netItem.Name, subnetName, ipAddress, subnetMask, pnDeviceName, projectSaved = false };
                }

                default:
                    throw new ArgumentException("Unknown tia_configure_hardware action: " + action);
            }
        }

        /// <summary>
        /// CAx / EPLAN AutomationML (.aml) 硬件组态双向导入导出。
        /// </summary>
        public object CaxTransfer(string action, string deviceName, string amlPath, string expectedSha256, string importOption)
        {
            CheckProject();
            var cax = project!.GetService<CaxProvider>() ?? throw new NotSupportedException("CaxProvider is unavailable in this TIA installation.");
            string op = (action ?? "").Trim().ToLowerInvariant();

            if (op == "export")
            {
                string dir = Path.Combine(artifactRoot, "cax-exports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var outAml = new FileInfo(Path.Combine(dir, string.IsNullOrWhiteSpace(deviceName) ? "project.aml" : "device.aml"));
                var outLog = new FileInfo(Path.Combine(dir, "cax-export.log"));
                bool ok;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP CAx export"))
                {
                    if (string.IsNullOrWhiteSpace(deviceName))
                    {
                        ok = cax.Export(project, outAml, outLog);
                    }
                    else
                    {
                        var device = project.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                        ok = cax.Export(device, outAml, outLog);
                    }
                }
                string logText = outLog.Exists ? File.ReadAllText(outLog.FullName, Encoding.UTF8) : "";
                if (logText.Length > 4096) logText = logText.Substring(0, 4096);
                return new
                {
                    ok,
                    action = "export",
                    deviceName,
                    amlPath = outAml.FullName,
                    exists = outAml.Exists,
                    bytes = outAml.Exists ? outAml.Length : 0,
                    sha256 = outAml.Exists ? ComputeFileSha256(outAml.FullName) : null,
                    logPath = outLog.FullName,
                    logPreview = logText,
                    projectChanged = false
                };
            }

            if (op == "import")
            {
                RequireProjectWrite();
                if (string.IsNullOrWhiteSpace(amlPath) || !Path.IsPathRooted(amlPath))
                    throw new ArgumentException("Supply an absolute local .aml file path.");
                var file = new FileInfo(Path.GetFullPath(amlPath));
                if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaxCaxFileBytes)
                    throw new InvalidDataException("AML file is missing, is a reparse point, or exceeds 64 MiB.");
                string actualSha = ComputeFileSha256(file.FullName);
                if (!string.IsNullOrWhiteSpace(expectedSha256) && !string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("AML file SHA-256 mismatch (actual: " + actualSha + ").");

                CaxImportOptions parsedOpt = CaxImportOptions.RetainTiaDevice;
                if (!string.IsNullOrWhiteSpace(importOption))
                {
                    if (!Enum.TryParse(importOption.Trim(), ignoreCase: true, out parsedOpt))
                        throw new ArgumentException("importOption must be MoveToParkingLot, RetainTiaDevice or OverwriteTiaDevice.");
                }
                if (parsedOpt == CaxImportOptions.OverwriteTiaDevice)
                    safeguards().Require(GuardedOperation.Overwrite, mcp: true);

                string dir = Path.Combine(artifactRoot, "cax-imports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var logFile = new FileInfo(Path.Combine(dir, "cax-import.log"));
                bool ok;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP CAx import"))
                using (var tx = exclusive.Transaction(project, "Import CAx AML"))
                {
                    ok = cax.Import(file, logFile, parsedOpt);
                    if (!ok || exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("CAx import did not succeed or cannot commit; inspect " + logFile.FullName);
                    tx.CommitOnDispose();
                }
                hmis = HmiCatalog.Discover(project, includeUnified: true);
                InvalidateSoftwareCatalog();
                string logText = logFile.Exists ? File.ReadAllText(logFile.FullName, Encoding.UTF8) : "";
                if (logText.Length > 4096) logText = logText.Substring(0, 4096);
                return new { ok, action = "import", amlPath = file.FullName, sha256 = actualSha, importOption = parsedOpt.ToString(), logPath = logFile.FullName, logPreview = logText, projectSaved = false };
            }

            throw new ArgumentException("CAx action must be 'export' or 'import'.");
        }

        /// <summary>
        /// 只读巡检高级 PLC 工程对象：Software Units、Watch/Force Tables、工艺对象 TO、OPC UA 接口与 PLC 报警服务。
        /// </summary>
        public object InspectPlcAdvanced(string plcId, string[]? sections, int maxParametersPerObject)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            var wanted = sections == null || sections.Length == 0
                ? new HashSet<string>(new[] { "softwareUnits", "watchTables", "technologyObjects", "opcUa", "alarms" }, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(sections.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);
            int maxParams = maxParametersPerObject <= 0 ? 40 : Math.Min(maxParametersPerObject, 200);

            object? softwareUnits = null;
            if (wanted.Contains("softwareUnits"))
            {
                var unitProvider = software.GetService<PlcUnitProvider>();
                if (unitProvider == null)
                {
                    softwareUnits = new { supported = false, units = Array.Empty<object>() };
                }
                else
                {
                    var units = new List<object>();
                    foreach (var unit in unitProvider.UnitGroup.Units)
                    {
                        var blocks = new List<object>();
                        CollectBlockSummaries(unit.BlockGroup, "", blocks, 0);
                        var tags = new List<string>();
                        CollectTagTableNames(unit.TagTableGroup, "", tags, 0);
                        var types = new List<string>();
                        CollectTypeNames(unit.TypeGroup, "", types, 0);
                        var relations = unit.Relations.Select(r => new { relatedObject = r.RelatedObject, relationType = r.RelationType.ToString() }).ToArray();
                        units.Add(new
                        {
                            name = unit.Name,
                            author = unit.Author,
                            blockCount = blocks.Count,
                            blocks = blocks.Take(128).ToArray(),
                            tagTables = tags.Take(128).ToArray(),
                            types = types.Take(128).ToArray(),
                            relations
                        });
                    }
                    softwareUnits = new { supported = true, count = units.Count, units = units.ToArray() };
                }
            }

            object? watchTables = null;
            if (wanted.Contains("watchTables"))
            {
                var wList = new List<object>();
                var fList = new List<object>();
                void ScanWatchGroup(PlcWatchTableComposition wtComp, PlcForceTableComposition ftComp, PlcWatchAndForceTableUserGroupComposition subGroups, string prefix, int depth)
                {
                    if (depth > 32) return;
                    foreach (var wt in wtComp)
                        wList.Add(new { group = prefix, name = wt.Name, isConsistent = wt.IsConsistent, commentEntries = wt.Entries.Count });
                    foreach (var ft in ftComp)
                        fList.Add(new { group = prefix, name = ft.Name, readOnlyNotice = "ForceTable is strictly read-only via MCP." });
                    foreach (var g in subGroups)
                        ScanWatchGroup(g.WatchTables, g.ForceTables, g.Groups, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, depth + 1);
                }
                var rootGroup = software.WatchAndForceTableGroup;
                ScanWatchGroup(rootGroup.WatchTables, rootGroup.ForceTables, rootGroup.Groups, "", 0);
                watchTables = new { watchTableCount = wList.Count, forceTableCount = fList.Count, watchTables = wList.Take(256).ToArray(), forceTables = fList.Take(64).ToArray() };
            }

            object? technologyObjects = null;
            if (wanted.Contains("technologyObjects"))
            {
                var toList = new List<object>();
                foreach (var to in software.TechnologicalObjectGroup.TechnologicalObjects)
                {
                    var parameters = new List<object>();
                    int pCount = to.Parameters.Count;
                    foreach (var p in to.Parameters)
                    {
                        if (parameters.Count >= maxParams) break;
                        parameters.Add(new { name = p.Name, value = Convert.ToString(p.Value, CultureInfo.InvariantCulture) });
                    }
                    toList.Add(new
                    {
                        name = to.Name,
                        number = to.Number,
                        instanceOfName = to.InstanceOfName,
                        systemLibElement = to.OfSystemLibElement,
                        systemLibVersion = to.OfSystemLibVersion?.ToString(),
                        isConsistent = to.IsConsistent,
                        isKnowHowProtected = to.IsKnowHowProtected,
                        parameterCount = pCount,
                        parametersTruncated = pCount > maxParams,
                        parameters = parameters.ToArray()
                    });
                }
                technologyObjects = new { count = toList.Count, items = toList.Take(128).ToArray() };
            }

            object? opcUa = null;
            if (wanted.Contains("opcUa"))
            {
                var opcProvider = software.GetService<OpcUaProvider>();
                if (opcProvider == null)
                {
                    opcUa = new { supported = false };
                }
                else
                {
                    var sig = opcProvider.CommunicationGroup.ServerInterfaceGroup;
                    opcUa = new
                    {
                        supported = true,
                        serverInterfaces = sig.ServerInterfaces.Select(s => new { s.Name, s.Enabled, s.Author, lastModified = s.LastModified }).ToArray(),
                        simaticInterfaces = sig.SimaticInterfaces.Select(s => new { s.Name, s.Author, lastModified = s.LastModified }).ToArray(),
                        referenceNamespaces = sig.ReferenceNamespaces.Select(r => new { r.Name }).ToArray()
                    };
                }
            }

            object? alarms = null;
            if (wanted.Contains("alarms"))
            {
                var alarmText = software.GetService<PlcAlarmTextProvider>();
                var alarmList = software.GetService<PlcAlarmTextListProvider>();
                alarms = new
                {
                    alarmTextProviderAvailable = alarmText != null,
                    alarmTextListProviderAvailable = alarmList != null,
                    note = "PLC 报警文本可通过项目文本多语言工作流与 PlcAlarmTextProvider XLSX 导出核验。"
                };
            }

            return new
            {
                plcId,
                plcName = software.Name,
                readOnly = true,
                projectChanged = false,
                softwareUnits,
                watchTables,
                technologyObjects,
                opcUa,
                alarms
            };
        }

        private static void CollectBlockSummaries(PlcBlockGroup group, string prefix, List<object> output, int depth)
        {
            if (depth > 32 || output.Count >= 512) return;
            foreach (var b in group.Blocks)
            {
                if (output.Count >= 512) return;
                output.Add(new
                {
                    group = prefix,
                    name = b.Name,
                    number = b.Number,
                    language = b.ProgrammingLanguage.ToString(),
                    isConsistent = b.IsConsistent,
                    isKnowHowProtected = b.IsKnowHowProtected,
                    safetyProtected = SafetyGuard.IsSafetyObject(b, out _)
                });
            }
            foreach (var g in group.Groups)
                CollectBlockSummaries(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, output, depth + 1);
        }

        private static void CollectTagTableNames(PlcTagTableGroup group, string prefix, List<string> output, int depth)
        {
            if (depth > 32 || output.Count >= 512) return;
            foreach (var t in group.TagTables) output.Add(prefix.Length == 0 ? t.Name : prefix + "/" + t.Name);
            foreach (var g in group.Groups) CollectTagTableNames(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, output, depth + 1);
        }

        private static void CollectTypeNames(PlcTypeGroup group, string prefix, List<string> output, int depth)
        {
            if (depth > 32 || output.Count >= 512) return;
            foreach (var t in group.Types) output.Add(prefix.Length == 0 ? t.Name : prefix + "/" + t.Name);
            foreach (var g in group.Groups) CollectTypeNames(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, output, depth + 1);
        }

        /// <summary>
        /// 自动生成并导入 V16 调试监控表（PlcWatchTable）；严禁操作强制表。
        /// </summary>
        public object CreateWatchTable(string plcId, string tableName, string groupPath, string entriesJson, string culture, bool overwrite, bool dryRun)
        {
            CheckProject();
            var reference = FindPlcReference(plcId);
            var entries = JsonSerializer.Deserialize<LadV16WatchTable.WatchEntry[]>(entriesJson ?? "[]", ExtensionWire.Options)
                ?? throw new ArgumentException("entriesJson must be a valid JSON array of watch entries.");
            var (xml, sha, tagCount, commentCount) = LadV16WatchTable.BuildXml(tableName, entries, culture);

            if (dryRun)
            {
                return new
                {
                    dryRun = true,
                    plcId,
                    tableName = tableName.Trim(),
                    groupPath = groupPath ?? "",
                    tagEntries = tagCount,
                    commentEntries = commentCount,
                    sha256 = sha,
                    xml,
                    projectChanged = false
                };
            }

            RequireOfflineIfPlc(plcId);
            RequireWriteTarget(groupPath ?? "", tableName.Trim(), explicitGroup: string.IsNullOrWhiteSpace(groupPath) ? null : groupPath.Trim('/'));
            if (overwrite) safeguards().Require(GuardedOperation.Overwrite, mcp: true);

            var software = (PlcSoftware)reference.Software;
            string stageDir = Path.Combine(artifactRoot, "watch-tables", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageDir);
            string xmlPath = Path.Combine(stageDir, tableName.Trim() + ".xml");
            File.WriteAllText(xmlPath, xml, new UTF8Encoding(false));

            using (var exclusive = portal!.ExclusiveAccess("TIA MCP import watch table"))
            using (var tx = exclusive.Transaction(project!, "Import PLC watch table"))
            {
                PlcWatchTableComposition targetTables = software.WatchAndForceTableGroup.WatchTables;
                PlcWatchAndForceTableUserGroupComposition subGroups = software.WatchAndForceTableGroup.Groups;
                if (!string.IsNullOrWhiteSpace(groupPath))
                {
                    foreach (string seg in groupPath.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!ValidSimpleName(seg)) throw new ArgumentException("Invalid watch table group segment: " + seg);
                        var next = subGroups.Find(seg) ?? subGroups.Create(seg);
                        targetTables = next.WatchTables;
                        subGroups = next.Groups;
                    }
                }
                targetTables.Import(new FileInfo(xmlPath), overwrite ? ImportOptions.Override : ImportOptions.None);
                var readback = targetTables.Find(tableName.Trim())
                    ?? throw new InvalidOperationException("Imported watch table could not be read back.");
                if (exclusive.IsCancellationRequested || !tx.CanCommit)
                    throw new InvalidOperationException("Watch table transaction cannot commit.");
                tx.CommitOnDispose();
                return new
                {
                    ok = true,
                    plcId,
                    tableName = readback.Name,
                    groupPath = groupPath ?? "",
                    tagEntries = tagCount,
                    commentEntries = commentCount,
                    sha256 = sha,
                    artifactPath = xmlPath,
                    projectSaved = false
                };
            }
        }

        /// <summary>
        /// 从项目库或只读全局库（.al16）实例化 MasterCopy 或最新 TypeVersion 到目标 PLC 或工程设备。
        /// </summary>
        public object InstantiateLibraryItem(string libraryPath, string itemPath, string destinationKind, string targetId, string targetGroup, string newName)
        {
            CheckProject();
            RequireProjectWrite();
            if (string.IsNullOrWhiteSpace(itemPath)) throw new ArgumentException("itemPath is required.");
            string dest = (destinationKind ?? "").Trim().ToLowerInvariant();
            if (dest != "plc_block" && dest != "plc_type" && dest != "plc_tag_table" && dest != "device")
                throw new ArgumentException("destinationKind must be plc_block, plc_type, plc_tag_table, or device.");
            if (!string.IsNullOrWhiteSpace(newName) && !ValidSimpleName(newName))
                throw new ArgumentException("Invalid newName.");

            UserGlobalLibrary? openedGlobal = null;
            try
            {
                ILibrary library;
                if (string.IsNullOrWhiteSpace(libraryPath))
                {
                    library = project!.ProjectLibrary;
                }
                else
                {
                    if (!Path.IsPathRooted(libraryPath) || !string.Equals(Path.GetExtension(libraryPath), ".al16", StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("Supply an absolute .al16 global library file path, or empty string for ProjectLibrary.");
                    var libFile = new FileInfo(Path.GetFullPath(libraryPath));
                    if (!libFile.Exists || (libFile.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw new FileNotFoundException("Global library .al16 file not found or invalid.", libFile.FullName);
                    openedGlobal = portal!.GlobalLibraries.Open(libFile, OpenMode.ReadOnly);
                    library = openedGlobal;
                }

                object foundItem = ResolveLibraryItem(library, itemPath);
                string defaultLeaf = itemPath.Trim('/').Split('/').Last();
                string effectiveName = string.IsNullOrWhiteSpace(newName) ? defaultLeaf : newName.Trim();
                RequireWriteTarget(targetGroup ?? "", effectiveName, explicitGroup: string.IsNullOrWhiteSpace(targetGroup) ? null : targetGroup.Trim('/'));

                PlcSoftware? software = null;
                if (dest != "device")
                {
                    RequireOfflineIfPlc(targetId);
                    software = (PlcSoftware)FindPlcReference(targetId).Software;
                }

                object created;
                string createdName;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP instantiate library item"))
                using (var tx = exclusive.Transaction(project!, "Instantiate library item"))
                {
                    if (dest == "device")
                    {
                        var mc = foundItem as MasterCopy ?? throw new NotSupportedException("Device instantiation requires a MasterCopy.");
                        var dev = project!.Devices.CreateFrom(mc);
                        SafetyGuard.RequireNotSafety(dev, "tia_instantiate_library_item:device");
                        foreach (var child in FlattenDeviceItems(dev))
                            SafetyGuard.RequireNotSafety(child, "tia_instantiate_library_item:device");
                        if (!string.IsNullOrWhiteSpace(newName)) dev.Name = newName.Trim();
                        RequireWriteTarget("", dev.Name);
                        created = dev;
                        createdName = dev.Name;
                    }
                    else if (dest == "plc_block")
                    {
                        PlcBlockGroup grp = EnsureBlockGroup(software!.BlockGroup, targetGroup);
                        PlcBlock blk = foundItem is MasterCopy mc
                            ? grp.Blocks.CreateFrom(mc)
                            : foundItem is CodeBlockLibraryTypeVersion tv
                                ? grp.Blocks.CreateFrom(tv)
                                : throw new NotSupportedException("Target library item is neither a MasterCopy nor a CodeBlockLibraryTypeVersion.");
                        SafetyGuard.RequireNotSafety(blk, "tia_instantiate_library_item:plc_block");
                        if (!string.IsNullOrWhiteSpace(newName)) blk.Name = newName.Trim();
                        RequireWriteTarget(targetGroup ?? "", blk.Name, explicitGroup: string.IsNullOrWhiteSpace(targetGroup) ? null : targetGroup.Trim('/'));
                        created = blk;
                        createdName = blk.Name;
                    }
                    else if (dest == "plc_type")
                    {
                        PlcTypeGroup grp = EnsureTypeGroup(software!.TypeGroup, targetGroup);
                        PlcType tp = foundItem is MasterCopy mc
                            ? grp.Types.CreateFrom(mc)
                            : foundItem is PlcTypeLibraryTypeVersion tv
                                ? grp.Types.CreateFrom(tv)
                                : throw new NotSupportedException("Target library item is neither a MasterCopy nor a PlcTypeLibraryTypeVersion.");
                        SafetyGuard.RequireNotSafety(tp, "tia_instantiate_library_item:plc_type");
                        if (!string.IsNullOrWhiteSpace(newName)) tp.Name = newName.Trim();
                        RequireWriteTarget(targetGroup ?? "", tp.Name, explicitGroup: string.IsNullOrWhiteSpace(targetGroup) ? null : targetGroup.Trim('/'));
                        created = tp;
                        createdName = tp.Name;
                    }
                    else
                    {
                        PlcTagTableGroup grp = EnsureTagTableGroup(software!.TagTableGroup, targetGroup);
                        var mc = foundItem as MasterCopy ?? throw new NotSupportedException("TagTable instantiation requires a MasterCopy.");
                        var table = grp.TagTables.CreateFrom(mc);
                        SafetyGuard.RequireNotSafety(table, "tia_instantiate_library_item:plc_tag_table");
                        if (!string.IsNullOrWhiteSpace(newName)) table.SetAttribute("Name", newName.Trim());
                        RequireWriteTarget(targetGroup ?? "", table.Name, explicitGroup: string.IsNullOrWhiteSpace(targetGroup) ? null : targetGroup.Trim('/'));
                        created = table;
                        createdName = table.Name;
                    }

                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Library instantiation transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                if (dest == "device") { hmis = HmiCatalog.Discover(project!, includeUnified: true); InvalidateSoftwareCatalog(); }
                return new
                {
                    ok = true,
                    sourceLibrary = string.IsNullOrWhiteSpace(libraryPath) ? "ProjectLibrary" : Path.GetFullPath(libraryPath),
                    itemPath,
                    destinationKind = dest,
                    targetId,
                    targetGroup = targetGroup ?? "",
                    createdName,
                    createdType = created.GetType().FullName,
                    projectSaved = false
                };
            }
            finally
            {
                if (openedGlobal != null)
                {
                    try { openedGlobal.Close(); } catch { }
                }
            }
        }

        private static object ResolveLibraryItem(ILibrary library, string itemPath)
        {
            string[] segs = itemPath.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length < 2)
                throw new ArgumentException("itemPath must start with 'MasterCopies/...' or 'Types/...'.");

            if (string.Equals(segs[0], "MasterCopies", StringComparison.OrdinalIgnoreCase))
            {
                MasterCopyUserFolderComposition folders = library.MasterCopyFolder.Folders;
                MasterCopyComposition copies = library.MasterCopyFolder.MasterCopies;
                for (int i = 1; i < segs.Length - 1; i++)
                {
                    var folder = folders.Find(segs[i]) ?? throw new ArgumentException("Library MasterCopy folder not found: " + segs[i]);
                    folders = folder.Folders;
                    copies = folder.MasterCopies;
                }
                return copies.Find(segs[segs.Length - 1]) ?? throw new ArgumentException("MasterCopy not found: " + itemPath);
            }
            if (string.Equals(segs[0], "Types", StringComparison.OrdinalIgnoreCase))
            {
                LibraryTypeUserFolderComposition folders = library.TypeFolder.Folders;
                LibraryTypeComposition types = library.TypeFolder.Types;
                for (int i = 1; i < segs.Length - 1; i++)
                {
                    var folder = folders.Find(segs[i]) ?? throw new ArgumentException("Library Type folder not found: " + segs[i]);
                    folders = folder.Folders;
                    types = folder.Types;
                }
                var libType = types.Find(segs[segs.Length - 1]) ?? throw new ArgumentException("LibraryType not found: " + itemPath);
                var version = libType.Versions.OrderByDescending(v => v.VersionNumber).FirstOrDefault()
                    ?? throw new InvalidOperationException("LibraryType has no available versions: " + itemPath);
                return version;
            }
            throw new ArgumentException("itemPath must start with 'MasterCopies/' or 'Types/'.");
        }

        private static PlcBlockGroup EnsureBlockGroup(PlcBlockGroup root, string? path)
        {
            var current = root;
            if (string.IsNullOrWhiteSpace(path)) return current;
            foreach (string seg in path!.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!ValidSimpleName(seg)) throw new ArgumentException("Invalid PLC block group: " + seg);
                current = current.Groups.Find(seg) ?? current.Groups.Create(seg);
            }
            return current;
        }

        private static PlcTypeGroup EnsureTypeGroup(PlcTypeGroup root, string? path)
        {
            var current = root;
            if (string.IsNullOrWhiteSpace(path)) return current;
            foreach (string seg in path!.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!ValidSimpleName(seg)) throw new ArgumentException("Invalid PLC type group: " + seg);
                current = current.Groups.Find(seg) ?? current.Groups.Create(seg);
            }
            return current;
        }

        private static PlcTagTableGroup EnsureTagTableGroup(PlcTagTableGroup root, string? path)
        {
            var current = root;
            if (string.IsNullOrWhiteSpace(path)) return current;
            foreach (string seg in path!.Trim('/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!ValidSimpleName(seg)) throw new ArgumentException("Invalid PLC tag table group: " + seg);
                current = current.Groups.Find(seg) ?? current.Groups.Create(seg);
            }
            return current;
        }

        /// <summary>
        /// 博途原生 Compare 语义比对与 VCI（Version Control Interface）Git 工作区同步。
        /// </summary>
        public object CompareAndVci(string action, string argumentsJson)
        {
            CheckProject();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            if (op == "compare_plcs")
            {
                string leftId = StrProp(args, "leftPlcId", required: true);
                string rightId = StrProp(args, "rightPlcId", required: true);
                int maxNodes = IntProp(args, "maxNodes", fallback: 200);
                if (maxNodes < 1 || maxNodes > 1000) maxNodes = 200;
                var left = (PlcSoftware)FindPlcReference(leftId).Software;
                var right = (PlcSoftware)FindPlcReference(rightId).Software;
                var result = left.CompareTo(right);
                return new
                {
                    ok = true,
                    action = op,
                    leftPlcId = leftId,
                    rightPlcId = rightId,
                    comparison = FlattenCompareElement(result.RootElement, maxNodes),
                    readOnly = true
                };
            }

            if (op == "compare_devices")
            {
                string leftName = StrProp(args, "leftDeviceName", required: true);
                string rightName = StrProp(args, "rightDeviceName", required: true);
                int maxNodes = IntProp(args, "maxNodes", fallback: 200);
                if (maxNodes < 1 || maxNodes > 1000) maxNodes = 200;
                var left = project!.Devices.Find(leftName) ?? throw new ArgumentException("Left device not found: " + leftName);
                var right = project.Devices.Find(rightName) ?? throw new ArgumentException("Right device not found: " + rightName);
                var result = left.CompareTo(right);
                return new
                {
                    ok = true,
                    action = op,
                    leftDeviceName = leftName,
                    rightDeviceName = rightName,
                    comparison = FlattenCompareElement(result.RootElement, maxNodes),
                    readOnly = true
                };
            }

            var vci = project!.GetService<VersionControlInterface>()
                ?? throw new NotSupportedException("VersionControlInterface (VCI) is unavailable in this project/TIA installation.");

            if (op == "vci_list")
            {
                string filterWs = StrProp(args, "workspaceName");
                var workspaces = new List<object>();
                void ScanWsGroup(WorkspaceGroup wg, string prefix, int depth)
                {
                    if (depth > 16) return;
                    foreach (var ws in wg.Workspaces)
                    {
                        if (!string.IsNullOrEmpty(filterWs) && !string.Equals(ws.Name, filterWs, StringComparison.OrdinalIgnoreCase)) continue;
                        var mappings = new List<object>();
                        foreach (var map in ws.Mappings)
                        {
                            var sync = map.GetService<IndividualObjectSynchronizationStatus>();
                            string state = "Unknown";
                            try
                            {
                                sync?.UpdateStatus();
                                var status = sync?.GetStatus();
                                if (status != null) state = status.CompareState.ToString();
                            }
                            catch { }
                            string linkedName = Convert.ToString(map.LinkedProjectObject?.GetType().GetProperty("Name")?.GetValue(map.LinkedProjectObject, null)) ?? "";
                            mappings.Add(new
                            {
                                relativeWorkspacePath = map.RelativeWorkspacePath,
                                linkedObjectName = linkedName,
                                linkedObjectType = map.LinkedProjectObject?.GetType().Name,
                                safetyProtected = SafetyGuard.IsSafetyObject(map.LinkedProjectObject, out _),
                                compareState = state
                            });
                        }
                        workspaces.Add(new
                        {
                            group = prefix,
                            name = ws.Name,
                            rootPath = ws.RootPath?.FullName,
                            mappingCount = mappings.Count,
                            mappings = mappings.Take(256).ToArray()
                        });
                    }
                    foreach (var sub in wg.Groups)
                        ScanWsGroup(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }
                ScanWsGroup(vci.WorkspaceGroup, "", 0);
                return new { ok = true, action = op, workspaceCount = workspaces.Count, workspaces = workspaces.ToArray(), readOnly = true };
            }

            if (op == "vci_export" || op == "vci_import")
            {
                string wsName = StrProp(args, "workspaceName", required: true);
                string relPath = StrProp(args, "relativeWorkspacePath");
                bool isImport = op == "vci_import";
                if (isImport) RequireProjectWrite();

                var ws = FindWorkspaceByName(vci.WorkspaceGroup, wsName, 0)
                    ?? throw new ArgumentException("VCI workspace not found: " + wsName);
                var targets = ws.Mappings
                    .Where(m => string.IsNullOrEmpty(relPath) || string.Equals(m.RelativeWorkspacePath, relPath, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (targets.Length == 0)
                    throw new ArgumentException("No VCI mapping matched workspace='" + wsName + "' path='" + relPath + "'.");

                var synced = new List<object>();
                var skipped = new List<object>();
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP " + op))
                {
                    if (isImport)
                    {
                        using (var tx = exclusive.Transaction(project, "VCI import to project"))
                        {
                            foreach (var map in targets)
                            {
                                string linkedName = Convert.ToString(map.LinkedProjectObject?.GetType().GetProperty("Name")?.GetValue(map.LinkedProjectObject, null)) ?? map.RelativeWorkspacePath;
                                if (SafetyGuard.IsSafetyObject(map.LinkedProjectObject, out string sReason))
                                {
                                    skipped.Add(new { map.RelativeWorkspacePath, linkedName, reason = "safety-protected:" + sReason });
                                    continue;
                                }
                                RequireWriteTarget(map.RelativeWorkspacePath, linkedName);
                                var sync = map.GetService<IndividualObjectSynchronizationStatus>()
                                    ?? throw new NotSupportedException("VCI mapping lacks synchronization service: " + map.RelativeWorkspacePath);
                                sync.Synchronize(SynchronizationMode.WorkspaceToProject);
                                synced.Add(new { map.RelativeWorkspacePath, linkedName, mode = "WorkspaceToProject" });
                            }
                            if (exclusive.IsCancellationRequested || !tx.CanCommit)
                                throw new InvalidOperationException("VCI import transaction cannot commit.");
                            tx.CommitOnDispose();
                        }
                    }
                    else
                    {
                        foreach (var map in targets)
                        {
                            var sync = map.GetService<IndividualObjectSynchronizationStatus>();
                            if (sync == null) { skipped.Add(new { map.RelativeWorkspacePath, reason = "no-sync-service" }); continue; }
                            sync.Synchronize(SynchronizationMode.ProjectToWorkspace);
                            synced.Add(new { map.RelativeWorkspacePath, mode = "ProjectToWorkspace" });
                        }
                    }
                }
                return new { ok = true, action = op, workspaceName = ws.Name, rootPath = ws.RootPath?.FullName, syncedCount = synced.Count, skippedCount = skipped.Count, synced, skipped, projectSaved = false };
            }

            throw new ArgumentException("Unknown tia_compare_and_vci action: " + action);
        }

        private static Workspace? FindWorkspaceByName(WorkspaceGroup group, string name, int depth)
        {
            if (depth > 16) return null;
            var hit = group.Workspaces.Find(name);
            if (hit != null) return hit;
            foreach (var sub in group.Groups)
            {
                var nested = FindWorkspaceByName(sub, name, depth + 1);
                if (nested != null) return nested;
            }
            return null;
        }

        private static object FlattenCompareElement(CompareResultElement root, int maxNodes)
        {
            var items = new List<object>();
            int total = 0;
            void Visit(CompareResultElement el, string path, int depth)
            {
                if (depth > 32) return;
                total++;
                string label = !string.IsNullOrEmpty(el.LeftName) ? el.LeftName : el.RightName;
                string cur = path.Length == 0 ? label : path + "/" + label;
                if (items.Count < maxNodes)
                {
                    items.Add(new
                    {
                        path = cur,
                        leftName = el.LeftName,
                        rightName = el.RightName,
                        result = el.ComparisonResult.ToString(),
                        detail = el.DetailedInformation
                    });
                }
                foreach (var child in el.Elements)
                    Visit(child, cur, depth + 1);
            }
            Visit(root, "", 0);
            return new { totalNodes = total, truncated = total > maxNodes, items = items.ToArray() };
        }
    }
}
