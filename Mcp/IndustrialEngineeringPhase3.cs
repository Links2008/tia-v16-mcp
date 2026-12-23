using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.Hmi;
using Siemens.Engineering.Hmi.Communication;
using Siemens.Engineering.Hmi.Cycle;
using Siemens.Engineering.Hmi.RuntimeScripting;
using Siemens.Engineering.Hmi.Screen;
using Siemens.Engineering.Hmi.TextGraphicList;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.Security;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.Types;
using Siemens.Engineering.SW.Units;

namespace SiemensMCPServer.Mcp
{
    /// <summary>
    /// 博途 V16 第三批高阶原生工业能力接口（Phase E2）：
    /// 1. tia_configure_hardware_advanced：系统常量(Hw_ID)、通道参数、PROFINET 拓扑端口直连、MRP/IRT 域、I-Device 传输区、I/O 起始地址/过程映像 OB、仿真编译开关与安全/证书只读巡检；
    /// 2. plc_manage_blocks：批量块属性治理（Optimized/MemoryReserve/Header/块号）、整站/分组批量导源、空 FB 创建、DB 快照与 ProDiag 监控巡检；
    /// 3. hmi_inspect_and_manage：WinCC 经典面板连接、采集周期、弹窗、滑入画面、模板、VBScript 与图形列表全量巡检与 XML 导出。
    /// </summary>
    internal interface IIndustrialEngineeringPhase3Session
    {
        object ConfigureHardwareAdvanced(string action, string argumentsJson, bool dryRun);
        object ManagePlcBlocks(string plcId, string action, string argumentsJson, bool dryRun);
        object InspectAndManageHmi(string hmiId, string action, string argumentsJson);
    }

    internal sealed partial class McpTools
    {
        [McpServerTool(Name = "tia_configure_hardware_advanced", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("博途 V16 硬件与网络高阶治理：只读动作 read_system_constants（全站 Hw_SubModule/Hw_Device 硬件标识符常量）、inspect_hardware_advanced（通道/端口拓扑/I-Device 传输区/MRP 与 IRT 同步域/CPU 保护级别与证书只读审计/仿真开关状态）；受控写动作 set_simulation_support（开启/关闭仿真编译支持）、set_io_start_address（修改非安全模块 I/O 起始地址及可选过程映像 OB）、connect_ports / disconnect_ports（PROFINET 物理端口拓扑直连）、create_transfer_area（I-Device 传输区）与 set_device_attributes（CPU/模块非安全属性批量设置）。写操作需 --allow-writes、遵守 SafetyGuard 且不自动保存。")]
        public Task<CallToolResult> TiaConfigureHardwareAdvanced(
            [Description("操作类型：read_system_constants | inspect_hardware_advanced | set_simulation_support | set_io_start_address | connect_ports | disconnect_ports | create_transfer_area | set_device_attributes。")] string action,
            [Description("按 action 传 JSON 对象参数。")] string argumentsJson,
            [Description("写动作传 true 时仅预检目标对象与安全护栏，不修改工程。")] bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
        {
            string op = (action ?? "").Trim().ToLowerInvariant();
            bool isRead = op == "read_system_constants" || op == "inspect_hardware_advanced";
            return Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase3Session)s).ConfigureHardwareAdvanced(action, argumentsJson, dryRun),
                token,
                writes: !isRead && !dryRun));
        }

        [McpServerTool(Name = "plc_manage_blocks", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("博途 V16 块级工程批量治理：只读动作 export_all_sources（一键批量将 SCL/DB/UDT 块反向导出为可读源码目录）、inspect_supervisions（读取 FB ProDiag 监控与块头元数据）、export_interface_snapshot（导出 DB 接口快照 XML）；受控写动作 set_block_attributes（批量将非安全块切换 Optimized、设置 MemoryReserve/AutoNumber/Number/HeaderAuthor/HeaderVersion 等）与 create_empty_fb（原生快速创建标准空 FB）。写操作需 --allow-writes、验证 Offline、遵守 SafetyGuard 且不自动保存。")]
        public Task<CallToolResult> PlcManageBlocks(
            string plcId,
            [Description("操作类型：export_all_sources | inspect_supervisions | export_interface_snapshot | set_block_attributes | create_empty_fb。")] string action,
            [Description("按 action 传 JSON 对象参数。")] string argumentsJson,
            [Description("写动作传 true 时仅预检，不修改工程。")] bool dryRun,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
        {
            string op = (action ?? "").Trim().ToLowerInvariant();
            bool isRead = op == "export_all_sources" || op == "inspect_supervisions" || op == "export_interface_snapshot";
            return Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase3Session)s).ManagePlcBlocks(plcId, action, argumentsJson, dryRun),
                token,
                writes: !isRead && !dryRun));
        }

        [McpServerTool(Name = "hmi_inspect_and_manage", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("只读巡检与导出 WinCC Comfort/Advanced 经典面板扩展工程对象：action='inspect_overview' 一次性列出 Connections（通信连接）、Cycles（采集周期）、ScreenTemplates、ScreenPopups、ScreenSlideins、VBScripts、GraphicLists 与 TextLists；action='export_resource' 按 kind（connection|cycle|vbscript|popup|slidein|template|graphic_list）与 name 导出标准 V16 SimaticML XML 供离线分析。")]
        public Task<CallToolResult> HmiInspectAndManage(
            string hmiId,
            [Description("操作类型：inspect_overview | export_resource。")] string action,
            [Description("可选 JSON 参数：export_resource 需 {kind, name}。")] string argumentsJson,
            IProgress<ProgressNotificationValue> progress,
            CancellationToken token)
            => Result(progress, () => runtime.Invoke(
                s => ((IIndustrialEngineeringPhase3Session)s).InspectAndManageHmi(hmiId, action, argumentsJson),
                token));
    }

    internal sealed partial class HmiSession : IIndustrialEngineeringPhase3Session
    {
        private static readonly string[] ForbiddenHardwareAttrFragments =
        {
            "Failsafe", "FailSafe", "Safety", "Password", "Protection", "AccessLevel", "FSource", "FDestination", "FMonitoring", "FAddress", "F_", "F-", "Security", "Certificate", "PrivateKey", "Credential", "Authentication", "AccessControl", "Permit", "Profisafe", "Encryption", "Signature", "TLS"
        };

        /// <summary>
        /// 硬件深度巡检与高阶网络/通道/仿真开关配置。
        /// </summary>
        public object ConfigureHardwareAdvanced(string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();

            // 1. 只读：全站硬件系统常量读取（Hw_SubModule / Hw_Device / Local~PROFINET_interface_1 等）
            if (op == "read_system_constants")
            {
                string plcId = StrProp(args, "plcId", required: true).Trim();
                string unitName = StrProp(args, "unitName").Trim();
                string nameContains = StrProp(args, "nameContains").Trim();
                int maxItems = IntProp(args, "maxItems", fallback: 500);
                if (maxItems < 1 || maxItems > 2000) maxItems = 500;

                var reference = FindPlcReference(plcId);
                var software = (PlcSoftware)reference.Software;
                var scope = ResolvePlcScope(software, unitName);

                var constants = new List<object>();
                int totalSeen = 0;

                void ScanSysConsts(PlcTagTableGroup grp, string prefix, int depth)
                {
                    if (depth > 32) return;
                    foreach (var tt in grp.TagTables)
                    {
                        foreach (var sc in tt.SystemConstants)
                        {
                            if (!string.IsNullOrEmpty(nameContains) &&
                                sc.Name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0)
                                continue;
                            totalSeen++;
                            if (constants.Count < maxItems)
                            {
                                constants.Add(new
                                {
                                    table = tt.Name,
                                    group = prefix,
                                    name = sc.Name,
                                    dataType = sc.DataTypeName,
                                    value = sc.Value
                                });
                            }
                        }
                    }
                    foreach (var sub in grp.Groups)
                        ScanSysConsts(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }

                ScanSysConsts(scope.TagTables, "", 0);
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    scope = scope.ScopeLabel,
                    totalSystemConstants = totalSeen,
                    returnedCount = constants.Count,
                    truncated = totalSeen > maxItems,
                    systemConstants = constants.ToArray(),
                    readOnly = true
                };
            }

            // 2. 只读：深度硬件/通道/拓扑/传输区/MRP/同步域/CPU 保护与证书只读巡检
            if (op == "inspect_hardware_advanced")
            {
                string deviceFilter = StrProp(args, "deviceName").Trim();
                bool includeChannels = BoolProp(args, "includeChannels", true);

                var devSummaries = new List<object>();
                var mrpDomains = new List<object>();
                var syncDomains = new List<object>();

                foreach (var subnet in project!.Subnets)
                {
                    var mrpOwner = subnet.GetService<MrpDomainOwner>();
                    if (mrpOwner != null)
                    {
                        foreach (var d in mrpOwner.MrpDomains)
                        {
                            mrpDomains.Add(new
                            {
                                subnet = subnet.Name,
                                name = d.Name,
                                participantCount = d.DomainParticipants.Count
                            });
                        }
                    }
                    var syncOwner = subnet.GetService<SyncDomainOwner>();
                    if (syncOwner != null)
                    {
                        foreach (var s in syncOwner.SyncDomains)
                        {
                            syncDomains.Add(new
                            {
                                subnet = subnet.Name,
                                name = s.Name,
                                isDefault = s.IsDefault,
                                participantCount = s.DomainParticipants.Count
                            });
                        }
                    }
                }

                var certList = new List<object>();
                string? certificateReadError = null;
                var certMgr = project.GetService<LocalCertificateManager>();
                if (certMgr != null)
                {
                    try
                    {
                        foreach (var cert in certMgr.LocalCertificateStore.Certificates)
                        {
                            certList.Add(new
                            {
                                id = cert.Id,
                                subjectCommonName = cert.SubjectCommonName,
                                validUntilUtc = cert.ValidUntil.ToUniversalTime(),
                                expired = cert.ValidUntil.ToUniversalTime() < DateTime.UtcNow,
                                hasPrivateKey = cert.HasPrivateKey
                            });
                        }
                    }
                    catch (Exception ex) { certificateReadError = ex.Message; }
                }

                foreach (var dev in project.Devices)
                {
                    if (!string.IsNullOrEmpty(deviceFilter) &&
                        !string.Equals(dev.Name, deviceFilter, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var itemsOut = new List<object>();
                    foreach (var item in FlattenDeviceItems(dev))
                    {
                        var netIf = item.GetService<NetworkInterface>();
                        var accessLvl = item.GetService<PlcAccessLevelProvider>();
                        var modUpdater = item.GetService<ModuleDescriptionUpdater>();

                        object[]? portsOut = null;
                        object[]? transferAreasOut = null;
                        if (netIf != null)
                        {
                            portsOut = netIf.Ports.Select(p => (object)new
                            {
                                connectedCount = p.ConnectedPorts.Count,
                                connectedPorts = p.ConnectedPorts.Select(cp => (cp.Parent as DeviceItem)?.Name ?? cp.ToString()).ToArray()
                            }).ToArray();

                            transferAreasOut = netIf.TransferAreas.Select(ta => (object)new
                            {
                                name = ta.Name,
                                type = ta.Type.ToString(),
                                direction = ta.Direction.ToString(),
                                positionNumber = ta.PositionNumber,
                                localToPartnerLength = ta.LocalToPartnerLength,
                                partnerToLocalLength = ta.PartnerToLocalLength,
                                localAddresses = ta.LocalAddresses.Select(a => new { ioType = a.IoType.ToString(), startAddress = a.StartAddress, length = a.Length }).ToArray(),
                                partnerAddresses = ta.PartnerAddresses.Select(a => new { ioType = a.IoType.ToString(), startAddress = a.StartAddress, length = a.Length }).ToArray()
                            }).ToArray();
                        }

                        object[]? channelsOut = null;
                        if (includeChannels && item.Channels.Count > 0)
                        {
                            channelsOut = item.Channels.Take(64).Select(ch => (object)new
                            {
                                number = ch.Number,
                                ioType = ch.IoType.ToString(),
                                type = ch.Type.ToString()
                            }).ToArray();
                        }

                        bool hasInteresting = portsOut != null || transferAreasOut != null || channelsOut != null
                            || accessLvl != null || modUpdater != null || item.Addresses.Count > 0;
                        if (!hasInteresting) continue;

                        itemsOut.Add(new
                        {
                            name = item.Name,
                            positionNumber = item.PositionNumber,
                            classification = item.Classification.ToString(),
                            isSafety = SafetyGuard.IsSafetyObject(item, out _),
                            plcProtectionAccessLevel = accessLvl?.PlcProtectionAccessLevel.ToString(),
                            canUpdateModuleDescription = modUpdater?.CanUpdate,
                            addresses = item.Addresses.Select(a => new { ioType = a.IoType.ToString(), startAddress = a.StartAddress, length = a.Length }).ToArray(),
                            channelCount = item.Channels.Count,
                            channels = channelsOut,
                            ports = portsOut,
                            transferAreas = transferAreasOut
                        });
                    }

                    devSummaries.Add(new
                    {
                        deviceName = dev.Name,
                        isGsd = dev.IsGsd,
                        isSafety = SafetyGuard.IsSafetyObject(dev, out _),
                        itemCount = itemsOut.Count,
                        items = itemsOut.ToArray()
                    });
                }

                return new
                {
                    ok = true,
                    action = op,
                    simulationDuringBlockCompilationEnabled = project.IsSimulationDuringBlockCompilationEnabled,
                    deviceCount = devSummaries.Count,
                    devices = devSummaries.ToArray(),
                    mrpDomains = mrpDomains.ToArray(),
                    syncDomains = syncDomains.ToArray(),
                    certificates = certList.ToArray(),
                    certificateReadError,
                    certificateServiceAvailable = certMgr != null,
                    readOnly = true
                };
            }

            // 以下为受控写动作
            RequireProjectWrite();
            foreach (var plc in DiscoverSoftwareCached(true).Where(x => x.Family == "plc"))
            {
                PlcPolicy.RequireOffline(OnlineStateOf(plc));
                if (op == "set_simulation_support")
                    RequireDeviceAndChildrenNotSafety(plc.Owner, op);
            }

            // 3. 开启/关闭工程仿真编译标志（打通 tia_online_and_simulation 下载闭环）
            if (op == "set_simulation_support")
            {
                if (!args.TryGetProperty("enabled", out var enabledValue) ||
                    (enabledValue.ValueKind != JsonValueKind.True && enabledValue.ValueKind != JsonValueKind.False))
                    throw new ArgumentException("enabled must be an explicit boolean.");
                bool enabled = enabledValue.GetBoolean();
                bool before = project!.IsSimulationDuringBlockCompilationEnabled;
                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        before,
                        after = enabled,
                        projectChanged = false
                    };
                }
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP set_simulation_support"))
                using (var tx = exclusive.Transaction(project, "Set IsSimulationDuringBlockCompilationEnabled"))
                {
                    project.IsSimulationDuringBlockCompilationEnabled = enabled;
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                return new
                {
                    ok = true,
                    action = op,
                    before,
                    after = project.IsSimulationDuringBlockCompilationEnabled,
                    projectSaved = false
                };
            }

            // 4. 修改非安全模块 I/O 起始地址与可选过程映像分区 OB 绑定
            if (op == "set_io_start_address")
            {
                string deviceName = StrProp(args, "deviceName", required: true).Trim();
                string itemName = StrProp(args, "itemName", required: true).Trim();
                string ioTypeStr = StrProp(args, "ioType", fallback: "Input").Trim();
                int newStart = IntProp(args, "startAddress", required: true);
                int addressIndex = IntProp(args, "addressIndex", fallback: 0);
                string obName = StrProp(args, "processImageObName").Trim();
                string plcId = StrProp(args, "plcId").Trim();
                if (!ioTypeStr.Equals("Input", StringComparison.OrdinalIgnoreCase) && !ioTypeStr.Equals("Output", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("ioType must be Input or Output.");
                if (newStart < 0 || newStart > 65535) throw new ArgumentException("startAddress must be 0..65535.");

                var dev = project!.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                SafetyGuard.RequireNotSafety(dev, "tia_configure_hardware_advanced:set_io_start_address");
                var item = FindDeviceItemByName(dev, itemName) ?? throw new ArgumentException("DeviceItem not found: " + itemName);
                RequireDeviceAndChildrenNotSafety(item, "tia_configure_hardware_advanced:set_io_start_address");
                RequireWriteTarget("", deviceName);

                var matchingAddrs = item.Addresses
                    .Where(a => string.Equals(a.IoType.ToString(), ioTypeStr, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (addressIndex < 0 || addressIndex >= matchingAddrs.Count)
                    throw new ArgumentException($"Address index {addressIndex} not found for ioType={ioTypeStr} on {itemName} (count={matchingAddrs.Count}).");

                var targetAddr = matchingAddrs[addressIndex];
                int beforeStart = targetAddr.StartAddress;

                OB? targetOb = null;
                if (!string.IsNullOrEmpty(obName))
                {
                    if (string.IsNullOrEmpty(plcId)) throw new ArgumentException("plcId is required when processImageObName is set.");
                    var owner = FindPlcReference(plcId);
                    if (!string.Equals(FindParentDevice(owner.Owner)?.Name, dev.Name, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("The process image OB must belong to the addressed PLC.");
                    var plcSw = (PlcSoftware)owner.Software;
                    targetOb = FindBlockInScope(plcSw.BlockGroup, obName, out _) as OB
                        ?? throw new ArgumentException("OB not found: " + obName);
                }

                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        deviceName,
                        itemName,
                        ioType = targetAddr.IoType.ToString(),
                        length = targetAddr.Length,
                        beforeStartAddress = beforeStart,
                        afterStartAddress = newStart,
                        nativeRangeVerified = false,
                        processImageOb = targetOb?.Name,
                        projectChanged = false
                    };
                }

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP set_io_start_address"))
                using (var tx = exclusive.Transaction(project, "Update I/O start address"))
                {
                    targetAddr.StartAddress = newStart;
                    if (targetAddr.StartAddress != newStart) throw new InvalidOperationException("I/O address readback mismatch.");
                    if (targetOb != null) targetAddr.AssignProcessImageToOrganizationBlock(targetOb);
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                return new
                {
                    ok = true,
                    action = op,
                    deviceName,
                    itemName,
                    ioType = targetAddr.IoType.ToString(),
                    beforeStartAddress = beforeStart,
                    afterStartAddress = targetAddr.StartAddress,
                    length = targetAddr.Length,
                    processImageOb = targetOb?.Name,
                    projectSaved = false
                };
            }

            // 5. PROFINET 物理端口拓扑直连 / 断开
            if (op == "connect_ports" || op == "disconnect_ports")
            {
                string devA = StrProp(args, "deviceA", required: true).Trim();
                string portItemA = StrProp(args, "portItemA", required: true).Trim();
                string devB = StrProp(args, "deviceB", required: true).Trim();
                string portItemB = StrProp(args, "portItemB", required: true).Trim();

                var dA = project!.Devices.Find(devA) ?? throw new ArgumentException("deviceA not found: " + devA);
                var dB = project.Devices.Find(devB) ?? throw new ArgumentException("deviceB not found: " + devB);
                SafetyGuard.RequireNotSafety(dA, "tia_configure_hardware_advanced:" + op);
                SafetyGuard.RequireNotSafety(dB, "tia_configure_hardware_advanced:" + op);
                RequireWriteTarget("", devA);
                RequireWriteTarget("", devB);

                var itemA = FindDeviceItemByName(dA, portItemA) ?? throw new ArgumentException("portItemA not found: " + portItemA);
                var itemB = FindDeviceItemByName(dB, portItemB) ?? throw new ArgumentException("portItemB not found: " + portItemB);
                RequireDeviceAndChildrenNotSafety(itemA, op);
                RequireDeviceAndChildrenNotSafety(itemB, op);
                if (string.Equals(devA, devB, StringComparison.OrdinalIgnoreCase) && string.Equals(portItemA, portItemB, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Select two different ports.");
                var pA = itemA.GetService<NetworkPort>() ?? throw new NotSupportedException("NetworkPort service unavailable on " + portItemA);
                var pB = itemB.GetService<NetworkPort>() ?? throw new NotSupportedException("NetworkPort service unavailable on " + portItemB);

                if (dryRun)
                {
                    return new { ok = true, dryRun = true, action = op, deviceA = devA, portItemA, deviceB = devB, portItemB, projectChanged = false };
                }

                using (var exclusive = portal!.ExclusiveAccess("TIA MCP " + op))
                using (var tx = exclusive.Transaction(project, op + " " + devA + "/" + portItemA))
                {
                    if (op == "connect_ports") pA.ConnectToPort(pB);
                    else pA.DisconnectFromPort(pB);
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Topology transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                return new { ok = true, action = op, deviceA = devA, portItemA, deviceB = devB, portItemB, projectSaved = false };
            }

            // 6. I-Device 传输区创建
            if (op == "create_transfer_area")
            {
                string deviceName = StrProp(args, "deviceName", required: true).Trim();
                string interfaceItem = StrProp(args, "interfaceItem", required: true).Trim();
                string areaName = StrProp(args, "name", required: true).Trim();
                string areaTypeStr = StrProp(args, "type", fallback: "CD").Trim();
                int length = IntProp(args, "length", fallback: 0);
                if (!ValidSimpleName(areaName)) throw new ArgumentException("Invalid TransferArea name.");

                var dev = project!.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                SafetyGuard.RequireNotSafety(dev, "tia_configure_hardware_advanced:create_transfer_area");
                RequireWriteTarget("", deviceName);
                var ifaceItem = FindDeviceItemByName(dev, interfaceItem) ?? throw new ArgumentException("Interface item not found: " + interfaceItem);
                RequireDeviceAndChildrenNotSafety(ifaceItem, op);
                var netIf = ifaceItem.GetService<NetworkInterface>() ?? throw new NotSupportedException("NetworkInterface unavailable on " + interfaceItem);

                if (length < 0 || !string.Equals(areaTypeStr, "CD", StringComparison.OrdinalIgnoreCase) ||
                    !Enum.TryParse<TransferAreaType>(areaTypeStr, true, out var areaType))
                    throw new ArgumentException("Only non-safety CD with non-negative length is supported: " + areaTypeStr);

                if (dryRun)
                {
                    return new { ok = true, dryRun = true, action = op, deviceName, interfaceItem, name = areaName, type = areaType.ToString(), length, projectChanged = false };
                }

                TransferArea created;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP create_transfer_area"))
                using (var tx = exclusive.Transaction(project, "Create I-Device TransferArea " + areaName))
                {
                    created = netIf.TransferAreas.Create(areaName, areaType);
                    if (length > 0)
                    {
                        created.SetAttribute("LocalToPartnerLength", length);
                        if (created.LocalToPartnerLength != length)
                            throw new InvalidOperationException("Requested transfer length was not applied.");
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("TransferArea transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                return new
                {
                    ok = true,
                    action = op,
                    deviceName,
                    interfaceItem,
                    name = created.Name,
                    type = created.Type.ToString(),
                    direction = created.Direction.ToString(),
                    localToPartnerLength = created.LocalToPartnerLength,
                    partnerToLocalLength = created.PartnerToLocalLength,
                    projectSaved = false
                };
            }

            // 7. 设置非安全 CPU/模块/通道属性（黑名单严禁任何安全/密码/保护级别属性）
            if (op == "set_device_attributes")
            {
                string deviceName = StrProp(args, "deviceName", required: true).Trim();
                string itemName = StrProp(args, "itemName", required: true).Trim();
                int channelNumber = IntProp(args, "channelNumber", fallback: -1);
                if (!args.TryGetProperty("attributes", out var attrsEl) || attrsEl.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("attributes must be a non-empty JSON object.");

                var dev = project!.Devices.Find(deviceName) ?? throw new ArgumentException("Device not found: " + deviceName);
                SafetyGuard.RequireNotSafety(dev, "tia_configure_hardware_advanced:set_device_attributes");
                var item = FindDeviceItemByName(dev, itemName) ?? throw new ArgumentException("DeviceItem not found: " + itemName);
                RequireDeviceAndChildrenNotSafety(item, "tia_configure_hardware_advanced:set_device_attributes");
                RequireWriteTarget("", deviceName);

                var updates = new List<(string Key, object Value)>();
                foreach (var prop in attrsEl.EnumerateObject())
                {
                    if (channelNumber < -1 || string.IsNullOrWhiteSpace(prop.Name) || prop.Name != prop.Name.Trim() ||
                        updates.Any(u => string.Equals(u.Key, prop.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("Invalid channel or duplicate hardware attribute.");
                    if (ForbiddenHardwareAttrFragments.Any(f => prop.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0))
                        throw new ArgumentException("SafetyGuard blocks modifying protected/safety hardware attribute: " + prop.Name);
                    updates.Add((prop.Name, ConvertJsonScalar(prop.Value)));
                }
                if (updates.Count == 0 || updates.Count > 32)
                    throw new ArgumentException("Provide 1..32 hardware attributes to update.");

                Channel? targetChannel = null;
                if (channelNumber >= 0)
                {
                    targetChannel = item.Channels.FirstOrDefault(c => c.Number == channelNumber)
                        ?? throw new ArgumentException($"Channel {channelNumber} not found on {itemName}.");
                }

                var metadata = ((IEngineeringObject?)targetChannel ?? item).GetAttributeInfos();
                foreach (var update in updates)
                    if (!metadata.Any(info => info.Name == update.Key && (info.AccessMode & EngineeringAttributeAccessMode.Write) != 0))
                        throw new ArgumentException("Unknown or read-only hardware attribute: " + update.Key);
                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        deviceName,
                        itemName,
                        channelNumber = channelNumber >= 0 ? (int?)channelNumber : null,
                        attributeNames = updates.Select(u => u.Key).ToArray(),
                        projectChanged = false
                    };
                }

                var applied = new List<object>();
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP set_device_attributes"))
                using (var tx = exclusive.Transaction(project, "Set hardware attributes on " + itemName))
                {
                    foreach (var u in updates)
                    {
                        if (targetChannel != null) targetChannel.SetAttribute(u.Key, u.Value);
                        else item.SetAttribute(u.Key, u.Value);
                        applied.Add(new { name = u.Key, value = u.Value });
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Set hardware attributes transaction cannot commit.");
                    tx.CommitOnDispose();
                }

                return new
                {
                    ok = true,
                    action = op,
                    deviceName,
                    itemName,
                    channelNumber = channelNumber >= 0 ? (int?)channelNumber : null,
                    applied = applied.ToArray(),
                    projectSaved = false
                };
            }

            throw new ArgumentException("Unknown tia_configure_hardware_advanced action: " + action);
        }

        /// <summary>
        /// 块级批量工程治理：全站导源、ProDiag 监控巡检、DB 快照、批量属性优化与原生空 FB 创建。
        /// </summary>
        public object ManagePlcBlocks(string plcId, string action, string argumentsJson, bool dryRun)
        {
            CheckProject();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "").Trim().ToLowerInvariant();
            var reference = FindPlcReference(plcId);
            var software = (PlcSoftware)reference.Software;
            string unitName = StrProp(args, "unitName").Trim();
            var scope = ResolvePlcScope(software, unitName);

            // 1. 只读：批量反向导出整站/分组可读 SCL/DB/UDT 源码
            if (op == "export_all_sources")
            {
                RequireOfflineIfPlc(plcId);
                string groupPrefix = StrProp(args, "groupPrefix").Trim().Trim('/');
                bool includeTypes = BoolProp(args, "includeTypes", true);
                bool includeCombinedText = BoolProp(args, "includeCombinedText", false);
                int maxBlocks = IntProp(args, "maxBlocks", fallback: 256);
                if (maxBlocks < 1 || maxBlocks > 1000) throw new ArgumentOutOfRangeException("maxBlocks", "Expected 1..1000.");
                bool truncated = false;

                bool MatchesGrp(string g) => string.IsNullOrEmpty(groupPrefix)
                    || string.Equals(g, groupPrefix, StringComparison.OrdinalIgnoreCase)
                    || g.StartsWith(groupPrefix + "/", StringComparison.OrdinalIgnoreCase);

                var exportables = new List<(string Name, string Kind, string Group, string Ext, IGenerateSource Obj)>();
                var skipped = new List<object>();

                if (includeTypes)
                {
                    void WalkTypes(PlcTypeGroup grp, string prefix, int depth)
                    {
                        if (depth > 32) { truncated = true; return; }
                        foreach (var t in grp.Types)
                        {
                            if (exportables.Count >= maxBlocks) { truncated = true; return; }
                            if (!MatchesGrp(prefix)) continue;
                            if (t.IsKnowHowProtected || SafetyGuard.IsSafetyObject(t, out _)) { skipped.Add(new { name = t.Name, reason = "protected" }); continue; }
                            if (t is IGenerateSource gs) exportables.Add((t.Name, "UDT", prefix, ".udt", gs));
                        }
                        foreach (var sub in grp.Groups) WalkTypes(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                    }
                    WalkTypes(scope.Types, "", 0);
                }

                void WalkBlocks(PlcBlockGroup grp, string prefix, int depth)
                {
                    if (depth > 32) { truncated = true; return; }
                    foreach (var b in grp.Blocks)
                    {
                        if (exportables.Count >= maxBlocks) { truncated = true; return; }
                        if (!MatchesGrp(prefix)) continue;
                        if (b.IsKnowHowProtected || SafetyGuard.IsSafetyObject(b, out _)) { skipped.Add(new { name = b.Name, reason = "protected" }); continue; }
                        string lang = b.ProgrammingLanguage.ToString();
                        if ((lang == "SCL" || lang == "STL" || lang == "DB") && b is IGenerateSource gs)
                        {
                            string ext = lang == "DB" ? ".db" : lang == "STL" ? ".awl" : ".scl";
                            exportables.Add((b.Name, b.GetType().Name, prefix, ext, gs));
                        }
                        else
                        {
                            skipped.Add(new { name = b.Name, language = lang, reason = "non-text-language" });
                        }
                    }
                    foreach (var sub in grp.Groups) WalkBlocks(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }
                WalkBlocks(scope.Blocks, "", 0);

                string outDir = Path.Combine(artifactRoot, "plc-source-export", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(outDir);
                var exportedFiles = new List<object>();
                var combined = new StringBuilder();
                bool combinedSourceTruncated = false;

                int seq = 0;
                foreach (var item in exportables)
                {
                    seq++;
                    string safeName = string.Concat(item.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                    var fi = new FileInfo(Path.Combine(outDir, $"{seq:D3}_{safeName}{item.Ext}"));
                    scope.Sources.GenerateSource(new[] { item.Obj }, fi, GenerateOptions.None);
                    fi.Refresh();
                    exportedFiles.Add(new
                    {
                        name = item.Name,
                        kind = item.Kind,
                        group = item.Group,
                        file = fi.FullName,
                        bytes = fi.Length,
                        sha256 = ComputeFileSha256(fi.FullName)
                    });
                    if (includeCombinedText && !combinedSourceTruncated)
                    {
                        const int limit = 512 * 1024;
                        if (fi.Length > 4L * limit) { combinedSourceTruncated = true; continue; }
                        string content = File.ReadAllText(fi.FullName, Encoding.UTF8);
                        string heading = "// ===== " + item.Name + " (" + item.Kind + ") =====";
                        if (combined.Length + heading.Length + content.Length + 3 * Environment.NewLine.Length > limit)
                            combinedSourceTruncated = true;
                        else
                            combined.AppendLine(heading).AppendLine(content).AppendLine();
                    }
                }

                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    scope = scope.ScopeLabel,
                    artifactDirectory = outDir,
                    truncated,
                    combinedSourceTruncated,
                    skippedListTruncated = skipped.Count > 100,
                    exportedCount = exportedFiles.Count,
                    skippedCount = skipped.Count,
                    exported = exportedFiles.ToArray(),
                    skipped = skipped.Take(100).ToArray(),
                    combinedSource = includeCombinedText ? combined.ToString() : null,
                    readOnly = true
                };
            }

            // 2. 只读：ProDiag Supervision 与块头治理元数据巡检
            if (op == "inspect_supervisions")
            {
                int maxBlocks = IntProp(args, "maxBlocks", fallback: 256);
                if (maxBlocks < 1 || maxBlocks > 1000) throw new ArgumentOutOfRangeException("maxBlocks", "Expected 1..1000.");
                bool truncated = false;
                var rows = new List<object>();
                int totalSupervisions = 0;
                int supervisionReadFailures = 0;

                void Walk(PlcBlockGroup grp, string prefix, int depth)
                {
                    if (depth > 32) { truncated = true; return; }
                    foreach (var b in grp.Blocks)
                    {
                        if (rows.Count >= maxBlocks) { truncated = true; return; }
                        int? supCount = 0;
                        string? supervisionReadError = null;
                        string? memoryReserveReadError = null;
                        if (b is FB fb)
                        {
                            try { supCount = fb.Supervisions.Count; }
                            catch (Exception error)
                            {
                                supCount = null;
                                supervisionReadError = error.Message;
                                supervisionReadFailures++;
                            }
                        }
                        totalSupervisions += supCount ?? 0;
                        object? memReserve = null;
                        try { memReserve = b.GetAttribute("MemoryReserve"); }
                        catch (Exception error) { memoryReserveReadError = error.Message; }
                        rows.Add(new
                        {
                            name = b.Name,
                            kind = b.GetType().Name,
                            number = b.Number,
                            autoNumber = b.AutoNumber,
                            language = b.ProgrammingLanguage.ToString(),
                            memoryLayout = b.MemoryLayout.ToString(),
                            memoryReserve = memReserve,
                            headerAuthor = b.HeaderAuthor,
                            headerFamily = b.HeaderFamily,
                            headerVersion = b.HeaderVersion?.ToString(),
                            supervisionCount = supCount,
                            supervisionReadError,
                            memoryReserveReadError,
                            group = prefix,
                            isSafety = SafetyGuard.IsSafetyObject(b, out _)
                        });
                    }
                    foreach (var sub in grp.Groups) Walk(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }

                Walk(scope.Blocks, "", 0);
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    scope = scope.ScopeLabel,
                    blockCount = rows.Count,
                    truncated,
                    supervisionReadFailures,
                    knownSupervisions = totalSupervisions,
                    totalSupervisions = truncated || supervisionReadFailures != 0 ? (int?)null : totalSupervisions,
                    blocks = rows.ToArray(),
                    readOnly = true
                };
            }

            // 3. 只读：导出 DataBlock 的 InterfaceSnapshot 快照 XML
            if (op == "export_interface_snapshot")
            {
                RequireOfflineIfPlc(plcId);
                string blockName = StrProp(args, "blockName", required: true).Trim();
                var blk = FindBlockInScope(scope.Blocks, blockName, out string grpPath)
                    ?? throw new ArgumentException("DataBlock not found: " + blockName);
                if (!(blk is DataBlock)) throw new ArgumentException("Select a data block for an interface snapshot.");
                var snapshot = blk.GetService<InterfaceSnapshot>()
                    ?? throw new NotSupportedException("InterfaceSnapshot service is unavailable on block: " + blockName);

                string dir = Path.Combine(artifactRoot, "plc-interface-snapshots", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var fi = new FileInfo(Path.Combine(dir, "snapshot.xml"));
                snapshot.Export(fi, ExportOptions.None);
                string xml = File.ReadAllText(fi.FullName, Encoding.UTF8);
                return new
                {
                    ok = true,
                    action = op,
                    plcId,
                    blockName = blk.Name,
                    group = grpPath,
                    artifactPath = fi.FullName,
                    sha256 = TextListDocument.Hash(xml),
                    bytes = Encoding.UTF8.GetByteCount(xml),
                    xml = xml.Length <= 512 * 1024 ? xml : null,
                    xmlOmittedDueToSize = xml.Length > 512 * 1024,
                    readOnly = true
                };
            }

            // 以下为受控写动作
            RequireProjectWrite();
            RequireOfflineIfPlc(plcId);
            RequireDeviceAndChildrenNotSafety(reference.Owner, "plc_manage_blocks:" + op);

            // 4. 批量修改非安全块属性（MemoryLayout / AutoNumber / Number / MemoryReserve / Header*）
            if (op == "set_block_attributes")
            {
                if (!args.TryGetProperty("blockNames", out var namesEl) || namesEl.ValueKind != JsonValueKind.Array || namesEl.GetArrayLength() == 0)
                    throw new ArgumentException("blockNames must be a non-empty array of 1..64 block names.");
                if (namesEl.GetArrayLength() > 64) throw new ArgumentException("At most 64 blocks per set_block_attributes call.");

                string layoutStr = StrProp(args, "memoryLayout").Trim();
                bool hasAutoNum = args.TryGetProperty("autoNumber", out var anEl) && (anEl.ValueKind == JsonValueKind.True || anEl.ValueKind == JsonValueKind.False);
                bool autoNumVal = hasAutoNum && anEl.GetBoolean();
                bool hasNumber = args.TryGetProperty("number", out var numEl) && numEl.ValueKind == JsonValueKind.Number;
                int numberVal = hasNumber ? numEl.GetInt32() : 0;
                bool hasReserve = args.TryGetProperty("memoryReserve", out var resEl) && resEl.ValueKind == JsonValueKind.Number;
                int reserveVal = hasReserve ? resEl.GetInt32() : 0;
                string headerAuthor = StrProp(args, "headerAuthor");
                string headerFamily = StrProp(args, "headerFamily");
                string headerVersion = StrProp(args, "headerVersion");
                bool hasIecCheck = args.TryGetProperty("isIECCheckEnabled", out var iecEl) && (iecEl.ValueKind == JsonValueKind.True || iecEl.ValueKind == JsonValueKind.False);
                bool iecCheckVal = hasIecCheck && iecEl.GetBoolean();

                MemoryLayout? parsedLayout = null;
                if (!string.IsNullOrEmpty(layoutStr))
                {
                    if (!(layoutStr.Equals("Optimized", StringComparison.OrdinalIgnoreCase) || layoutStr.Equals("Standard", StringComparison.OrdinalIgnoreCase)) ||
                        !Enum.TryParse<MemoryLayout>(layoutStr, true, out var ml))
                        throw new ArgumentException("memoryLayout must be Optimized or Standard.");
                    parsedLayout = ml;
                }

                if (!parsedLayout.HasValue && !hasAutoNum && !hasNumber && !hasReserve && !hasIecCheck &&
                    headerAuthor.Length == 0 && headerFamily.Length == 0 && headerVersion.Length == 0)
                    throw new ArgumentException("Supply at least one supported block attribute.");
                if ((hasNumber && (numberVal < 1 || autoNumVal)) || reserveVal < 0 ||
                    (headerVersion.Length > 0 && !Version.TryParse(headerVersion, out _)))
                    throw new ArgumentException("Invalid block number, memory reserve or version.");
                bool changeHeader = headerAuthor.Length > 0 || headerFamily.Length > 0 || headerVersion.Length > 0 || hasIecCheck;
                if (changeHeader) safeguards().Require(GuardedOperation.Overwrite, mcp: true);
                var targets = new List<(PlcBlock Block, string Group)>();
                foreach (var nEl in namesEl.EnumerateArray())
                {
                    string bn = (nEl.GetString() ?? "").Trim();
                    if (bn.Length == 0 || targets.Any(t => string.Equals(t.Block.Name, bn, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException("Empty or duplicate block name.");
                    var blk = FindBlockInScope(scope.Blocks, bn, out string gPath)
                        ?? throw new ArgumentException("Block not found: " + bn);
                    SafetyGuard.RequireNotSafety(blk, "plc_manage_blocks:set_block_attributes");
                    if (blk.IsKnowHowProtected) throw new InvalidOperationException("Cannot modify Know-How protected block: " + bn);
                    RequireWriteTarget(gPath, blk.Name, explicitGroup: string.IsNullOrEmpty(gPath) ? null : gPath);
                    if (changeHeader && !blk.IsConsistent)
                        throw new InvalidOperationException("Compile the block before editing V16 header attributes: " + bn);
                    targets.Add((blk, gPath));
                }
                if (targets.Count == 0) throw new ArgumentException("No valid target blocks resolved.");
                if (hasNumber && targets.Count > 1) throw new ArgumentException("number can only be set for a single block at a time.");

                if (dryRun)
                {
                    return new
                    {
                        ok = true,
                        dryRun = true,
                        action = op,
                        plcId,
                        scope = scope.ScopeLabel,
                        targetCount = targets.Count,
                        targets = targets.Select(t => new { name = t.Block.Name, group = t.Group, currentLayout = t.Block.MemoryLayout.ToString(), currentNumber = t.Block.Number }).ToArray(),
                        projectChanged = false
                    };
                }

                var updated = new List<object>();
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP set_block_attributes"))
                using (var tx = exclusive.Transaction(project!, "Batch update PLC block attributes"))
                {
                    foreach (var (original, gPath) in targets)
                    {
                        var blk = original;
                        if (changeHeader)
                        {
                            // Header attributes are read-only via SetAttribute on V16. Edit the exported block inside the transaction.
                            var dir = Directory.CreateDirectory(Path.Combine(artifactRoot, "block-headers", Guid.NewGuid().ToString("N")));
                            var before = new FileInfo(Path.Combine(dir.FullName, "before.xml"));
                            var candidate = new FileInfo(Path.Combine(dir.FullName, "candidate.xml"));
                            string name = blk.Name;
                            blk.Export(before, ExportOptions.None);
                            var doc = TransferFiles.Xml(File.ReadAllText(before.FullName, Encoding.UTF8));
                            var attrs = doc.Root!.Elements().Single(e => e.Name.LocalName.StartsWith("SW.Blocks.", StringComparison.Ordinal)).Element("AttributeList")
                                ?? throw new InvalidDataException("Missing block attributes.");
                            if (headerAuthor.Length > 0) attrs.SetElementValue("HeaderAuthor", headerAuthor);
                            if (headerFamily.Length > 0) attrs.SetElementValue("HeaderFamily", headerFamily);
                            if (headerVersion.Length > 0) attrs.SetElementValue("HeaderVersion", headerVersion);
                            if (hasIecCheck) attrs.SetElementValue("IsIECCheckEnabled", iecCheckVal);
                            doc.Save(candidate.FullName, SaveOptions.DisableFormatting);
                            var group = EnsureBlockGroup(scope.Blocks, gPath);
                            group.Blocks.Import(candidate, ImportOptions.Override);
                            blk = group.Blocks.Find(name) ?? throw new InvalidOperationException("Block not found after header import.");
                            SafetyGuard.RequireNotSafety(blk, op);
                            if ((headerAuthor.Length > 0 && blk.HeaderAuthor != headerAuthor) ||
                                (headerFamily.Length > 0 && blk.HeaderFamily != headerFamily) ||
                                (headerVersion.Length > 0 && blk.HeaderVersion?.ToString() != headerVersion) ||
                                (hasIecCheck && !Equals(blk.GetAttribute("IsIECCheckEnabled"), iecCheckVal)))
                                throw new InvalidOperationException("Block header readback mismatch.");
                        }
                        if (parsedLayout.HasValue) blk.MemoryLayout = parsedLayout.Value;
                        if (hasAutoNum) blk.AutoNumber = autoNumVal;
                        if (hasNumber) { blk.AutoNumber = false; blk.Number = numberVal; }
                        if (hasReserve) blk.SetAttribute("MemoryReserve", reserveVal);
                        if ((hasReserve && Convert.ToInt32(blk.GetAttribute("MemoryReserve")) != reserveVal) ||
                            (hasNumber && blk.Number != numberVal) || (hasAutoNum && blk.AutoNumber != autoNumVal) ||
                            (parsedLayout.HasValue && blk.MemoryLayout != parsedLayout.Value))
                            throw new InvalidOperationException("Block attributes differ from the request.");
                        updated.Add(new { name = blk.Name, group = gPath, number = blk.Number, memoryLayout = blk.MemoryLayout.ToString() });
                    }
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("Block attributes transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                ClearContextCache();

                return new { ok = true, action = op, plcId, updatedCount = updated.Count, updated = updated.ToArray(), projectSaved = false };
            }

            // 5. 原生快速创建标准空 FB
            if (op == "create_empty_fb")
            {
                string fbName = StrProp(args, "name", required: true).Trim();
                string targetGroup = StrProp(args, "targetGroup").Trim().Trim('/');
                string langStr = StrProp(args, "programmingLanguage", fallback: "SCL").Trim().ToUpperInvariant();
                bool autoNum = BoolProp(args, "autoNumber", true);
                int number = IntProp(args, "number", fallback: 0);
                if (!ValidSimpleName(fbName)) throw new ArgumentException("Invalid FB name.");
                if (fbName.StartsWith("F_", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("SafetyGuard blocks creating F_ failsafe FB.");
                if (langStr != "SCL" && langStr != "LAD" && langStr != "FBD")
                    throw new ArgumentException("programmingLanguage must be SCL, LAD or FBD (failsafe languages forbidden).");
                RequireWriteTarget(targetGroup, fbName, explicitGroup: string.IsNullOrEmpty(targetGroup) ? null : targetGroup);

                if ((!autoNum && number < 1) || (autoNum && number != 0))
                    throw new ArgumentException("Specify a positive number only with autoNumber=false.");
                if (FindBlockInScope(scope.Blocks, fbName, out _) != null)
                    throw new ArgumentException("Block already exists: " + fbName);
                if (dryRun)
                {
                    return new { ok = true, dryRun = true, action = op, plcId, name = fbName, targetGroup, programmingLanguage = langStr, autoNumber = autoNum, number, projectChanged = false };
                }

                FB created;
                using (var exclusive = portal!.ExclusiveAccess("TIA MCP create_empty_fb"))
                using (var tx = exclusive.Transaction(project!, "Create empty FB " + fbName))
                {
                    var grp = EnsureBlockGroup(scope.Blocks, targetGroup);
                    // V16 CreateFB only creates ProDiag blocks. Import a minimal SimaticML FB without replacement.
                    var attributes = new XElement("AttributeList",
                        new XElement("AutoNumber", autoNum),
                        new XElement("MemoryLayout", "Optimized"),
                        new XElement("Name", fbName),
                        autoNum ? null : new XElement("Number", number),
                        new XElement("ProgrammingLanguage", langStr));
                    var unit = new XElement("SW.Blocks.CompileUnit", new XAttribute("ID", "1"),
                        new XAttribute("CompositionName", "CompileUnits"),
                        new XElement("AttributeList", new XElement("NetworkSource"), new XElement("ProgrammingLanguage", langStr)));
                    var xml = new XDocument(new XElement("Document", new XElement("Engineering", new XAttribute("version", "V16")),
                        new XElement("SW.Blocks.FB", new XAttribute("ID", "0"), attributes, new XElement("ObjectList", unit))));
                    var stage = Directory.CreateDirectory(Path.Combine(artifactRoot, "plc-fb-import", Guid.NewGuid().ToString("N")));
                    var file = new FileInfo(Path.Combine(stage.FullName, "blank.xml"));
                    xml.Save(file.FullName);
                    grp.Blocks.Import(file, ImportOptions.None);
                    created = grp.Blocks.Find(fbName) as FB ?? throw new InvalidOperationException("FB import did not create the requested block.");
                    if (created.ProgrammingLanguage.ToString() != langStr || (!autoNum && created.Number != number))
                        throw new InvalidOperationException("FB readback does not match the requested language or number.");
                    SafetyGuard.RequireNotSafety(created, "plc_manage_blocks:create_empty_fb");
                    if (exclusive.IsCancellationRequested || !tx.CanCommit)
                        throw new InvalidOperationException("CreateFB transaction cannot commit.");
                    tx.CommitOnDispose();
                }
                ClearContextCache();

                return new { ok = true, action = op, plcId, name = created.Name, number = created.Number, language = created.ProgrammingLanguage.ToString(), group = targetGroup, projectSaved = false };
            }

            throw new ArgumentException("Unknown plc_manage_blocks action: " + action);
        }

        /// <summary>
        /// 只读巡检与导出 WinCC Comfort/Advanced 经典面板扩展工程对象（连接、周期、弹窗、滑入、模板、脚本、图库）。
        /// </summary>
        public object InspectAndManageHmi(string hmiId, string action, string argumentsJson)
        {
            CheckProject();
            var args = ParseJsonObject(argumentsJson, "argumentsJson");
            string op = (action ?? "inspect_overview").Trim().ToLowerInvariant();
            var target = FindClassicHmi(hmiId);

            if (op == "inspect_overview")
            {
                var connections = target.Connections.Select(c => c.Name).ToArray();
                var cycles = target.Cycles.Select(c => c.Name).ToArray();
                var graphicLists = target.GraphicLists.Select(g => g.Name).ToArray();
                var textLists = target.TextLists.Select(t => t.Name).ToArray();

                var scripts = new List<string>();
                void WalkScripts(VBScriptFolder f, string prefix, int depth)
                {
                    if (depth > 16) return;
                    foreach (var s in f.VBScripts) scripts.Add(prefix.Length == 0 ? s.Name : prefix + "/" + s.Name);
                    foreach (var sub in f.Folders) WalkScripts(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }
                WalkScripts(target.VBScriptFolder, "", 0);

                var popups = new List<string>();
                void WalkPopups(ScreenPopupFolder f, string prefix, int depth)
                {
                    if (depth > 16) return;
                    foreach (var p in f.ScreenPopups) popups.Add(prefix.Length == 0 ? p.Name : prefix + "/" + p.Name);
                    foreach (var sub in f.Folders) WalkPopups(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }
                WalkPopups(target.ScreenPopupFolder, "", 0);

                var templates = new List<string>();
                void WalkTemplates(ScreenTemplateFolder f, string prefix, int depth)
                {
                    if (depth > 16) return;
                    foreach (var t in f.ScreenTemplates) templates.Add(prefix.Length == 0 ? t.Name : prefix + "/" + t.Name);
                    foreach (var sub in f.Folders) WalkTemplates(sub, prefix.Length == 0 ? sub.Name : prefix + "/" + sub.Name, depth + 1);
                }
                WalkTemplates(target.ScreenTemplateFolder, "", 0);

                var slideins = target.ScreenSlideinFolder.ScreenSlideins.Select(s => s.SlideinType.ToString()).ToArray();

                return new
                {
                    ok = true,
                    action = op,
                    hmiId,
                    hmiName = target.Name,
                    author = target.Author,
                    counts = new
                    {
                        connections = connections.Length,
                        cycles = cycles.Length,
                        vbScripts = scripts.Count,
                        popups = popups.Count,
                        templates = templates.Count,
                        slideins = slideins.Length,
                        graphicLists = graphicLists.Length,
                        textLists = textLists.Length
                    },
                    connections,
                    cycles,
                    vbScripts = scripts.ToArray(),
                    popups = popups.ToArray(),
                    templates = templates.ToArray(),
                    slideins,
                    graphicLists,
                    textLists,
                    readOnly = true
                };
            }

            if (op == "export_resource")
            {
                string kind = StrProp(args, "kind", required: true).Trim().ToLowerInvariant();
                string name = StrProp(args, "name", required: true).Trim();
                string dir = Path.Combine(artifactRoot, "hmi-resource-exports", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                var fi = new FileInfo(Path.Combine(dir, "resource.xml"));

                switch (kind)
                {
                    case "connection":
                    {
                        var conn = target.Connections.Find(name) ?? throw new ArgumentException("HMI Connection not found: " + name);
                        conn.Export(fi, ExportOptions.None);
                        break;
                    }
                    case "cycle":
                    {
                        var cyc = target.Cycles.Find(name) ?? throw new ArgumentException("HMI Cycle not found: " + name);
                        cyc.Export(fi, ExportOptions.None);
                        break;
                    }
                    case "graphic_list":
                    {
                        var gl = target.GraphicLists.Find(name) ?? throw new ArgumentException("HMI GraphicList not found: " + name);
                        gl.Export(fi, ExportOptions.None);
                        break;
                    }
                    case "vbscript":
                    {
                        var script = FindVbScript(target.VBScriptFolder, name, 0) ?? throw new ArgumentException("HMI VBScript not found: " + name);
                        script.Export(fi, ExportOptions.None);
                        break;
                    }
                    case "popup":
                    {
                        var pop = FindScreenPopup(target.ScreenPopupFolder, name, 0) ?? throw new ArgumentException("HMI ScreenPopup not found: " + name);
                        pop.Export(fi, ExportOptions.None);
                        break;
                    }
                    case "template":
                    {
                        var tpl = FindScreenTemplate(target.ScreenTemplateFolder, name, 0) ?? throw new ArgumentException("HMI ScreenTemplate not found: " + name);
                        tpl.Export(fi, ExportOptions.None);
                        break;
                    }
                    case "slidein":
                    {
                        if (!Enum.GetNames(typeof(SlideinType)).Contains(name, StringComparer.OrdinalIgnoreCase) || !Enum.TryParse<SlideinType>(name, true, out var slideinType))
                            throw new ArgumentException("HMI ScreenSlidein name must be Top, Bottom, Left, or Right: " + name);
                        var sl = target.ScreenSlideinFolder.ScreenSlideins.Find(slideinType) ?? throw new ArgumentException("HMI ScreenSlidein not found: " + name);
                        sl.Export(fi, ExportOptions.None);
                        break;
                    }
                    default:
                        throw new ArgumentException("kind must be connection, cycle, vbscript, popup, slidein, template, or graphic_list.");
                }

                string xml = File.ReadAllText(fi.FullName, Encoding.UTF8);
                if (xml.Length > 4 * 1024 * 1024)
                    throw new InvalidOperationException("Exported HMI resource exceeds 4 MiB.");

                return new
                {
                    ok = true,
                    action = op,
                    hmiId,
                    kind,
                    name,
                    artifactPath = fi.FullName,
                    sha256 = TextListDocument.Hash(xml),
                    bytes = Encoding.UTF8.GetByteCount(xml),
                    xml,
                    readOnly = true
                };
            }

            throw new ArgumentException("Unknown hmi_inspect_and_manage action: " + action);
        }

        private static VBScript? FindVbScript(VBScriptFolder f, string name, int depth)
        {
            if (depth > 16) return null;
            int slash = name.IndexOf('/');
            if (slash >= 0)
            {
                var child = f.Folders.Find(name.Substring(0, slash));
                return child == null ? null : FindVbScript(child, name.Substring(slash + 1), depth + 1);
            }
            var hit = f.VBScripts.Find(name);
            if (hit != null) return hit;
            foreach (var sub in f.Folders)
            {
                var r = FindVbScript(sub, name, depth + 1);
                if (r != null) return r;
            }
            return null;
        }

        private static ScreenPopup? FindScreenPopup(ScreenPopupFolder f, string name, int depth)
        {
            if (depth > 16) return null;
            int slash = name.IndexOf('/');
            if (slash >= 0)
            {
                var child = f.Folders.Find(name.Substring(0, slash));
                return child == null ? null : FindScreenPopup(child, name.Substring(slash + 1), depth + 1);
            }
            var hit = f.ScreenPopups.Find(name);
            if (hit != null) return hit;
            foreach (var sub in f.Folders)
            {
                var r = FindScreenPopup(sub, name, depth + 1);
                if (r != null) return r;
            }
            return null;
        }

        private static ScreenTemplate? FindScreenTemplate(ScreenTemplateFolder f, string name, int depth)
        {
            if (depth > 16) return null;
            int slash = name.IndexOf('/');
            if (slash >= 0)
            {
                var child = f.Folders.Find(name.Substring(0, slash));
                return child == null ? null : FindScreenTemplate(child, name.Substring(slash + 1), depth + 1);
            }
            var hit = f.ScreenTemplates.Find(name);
            if (hit != null) return hit;
            foreach (var sub in f.Folders)
            {
                var r = FindScreenTemplate(sub, name, depth + 1);
                if (r != null) return r;
            }
            return null;
        }

        private static object ConvertJsonScalar(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Number:
                    if (el.TryGetInt32(out int iv)) return iv;
                    if (el.TryGetInt64(out long lv)) return lv;
                    return el.GetDouble();
                case JsonValueKind.String:
                    return el.GetString() ?? "";
                default:
                    throw new ArgumentException("Hardware attribute values must be scalar boolean, number, or string.");
            }
        }
    }
}
