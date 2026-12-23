using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SiemensMCPServer.Extensions
{
    /// <summary>
    /// 博途 V16 硬件组态、PROFINET 网络与过程映像 I/O 地址静态审计引擎（纯内存、只读，离线与原生通用）。
    /// 支持两种输入：原生 tia_read_device_hardware JSON 快照数组，或 CAx/EPLAN AutomationML (.aml) 文本。
    /// </summary>
    internal static class LadV16HardwareAudit
    {
        private const int MaxInputDevices = 256;
        private const int MaxInputModules = 8192;
        private const int MaxAmlChars = 16 * 1024 * 1024;
        private static readonly Regex PnLabelPattern = new Regex(@"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
        private static readonly Regex PnReservedPortPattern = new Regex(@"^port-\d{3}(?:-\d{5})?$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));
        private static readonly Regex SafetyHardwarePattern = new Regex(
            @"(?:(?:^|[^A-Za-z0-9])(?:1[25]\d{2}F[C]?|F-(?:CPU|DI|DQ|AI|AQ|RO|RQ|PM|TM|CM|Switch))(?=$|[^A-Za-z0-9])|Fail[\s_-]?safe|6ES7\s*(?:136|526)-|6ES7\s*(?:51\d|21\d)-\d[A-Z]*F)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));

        internal static object Schema() => new
        {
            type = "object",
            additionalProperties = false,
            properties = new
            {
                devices = new
                {
                    type = "array",
                    maxItems = MaxInputDevices,
                    description = "硬件设备快照数组（直接兼容 tia_read_device_hardware 的输出对象）。",
                    items = new { type = "object" }
                },
                amlXml = new
                {
                    type = "string",
                    maxLength = MaxAmlChars,
                    description = "可选：博途 V16 或 EPLAN 导出的 CAx AutomationML (.aml) XML 原文。"
                },
                strictPnNaming = new
                {
                    type = "boolean",
                    @default = true,
                    description = "是否严格按 IEC 61158 / RFC 1123 校验 PROFINET 设备名规范（小写字母/数字/短横线，禁止保留前缀）。"
                },
                checkSimulationFlag = new
                {
                    type = "boolean",
                    @default = true,
                    description = "是否在仿真编译标志为 false 时提示 simulation_compile_disabled。"
                },
                maxIssues = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = 1000,
                    @default = 200,
                    description = "返回问题条目的最大数量（1-1000）。"
                },
                includePlans = new
                {
                    type = "boolean",
                    @default = true,
                    description = "是否返回完整的 ipPlan 与 ioAddressMap 规划清单（超大型站点可设为 false 防止触发 1 MiB 离线响应上限）。"
                },
                maxPlanItems = new
                {
                    type = "integer",
                    minimum = 1,
                    maximum = 5000,
                    @default = 500,
                    description = "ipPlan 与 ioAddressMap 各自最多返回的条目数（1-5000，默认 500）。"
                },
                includeHtmlReport = new
                {
                    type = "boolean",
                    @default = false,
                    description = "是否生成自包含可打印 HTML 硬件与网络审计报告。"
                },
                reportCulture = new
                {
                    type = "string",
                    maxLength = 32,
                    @default = "zh-CN",
                    description = "HTML 报告语言（zh-CN 或 en）。"
                }
            }
        };

        private sealed class ParsedDevice
        {
            public string DeviceName { get; set; } = "";
            public bool? SimulationEnabled { get; set; }
            public List<ParsedModule> Modules { get; } = new List<ParsedModule>();
        }

        private sealed class ParsedModule
        {
            public string DeviceName { get; set; } = "";
            public string Name { get; set; } = "";
            public string TypeIdentifier { get; set; } = "";
            public int Depth { get; set; }
            public int? PositionNumber { get; set; }
            public string ParentKey { get; set; } = "";
            public string Classification { get; set; } = "";
            public List<long> HwIdentifiers { get; } = new List<long>();
            public List<ParsedIoRange> Addresses { get; } = new List<ParsedIoRange>();
            public List<ParsedInterface> Interfaces { get; } = new List<ParsedInterface>();
            public List<string> IoSystems { get; } = new List<string>();
        }

        private sealed class ParsedIoRange
        {
            public string DeviceName { get; set; } = "";
            public string ModuleName { get; set; } = "";
            public string IoDomain { get; set; } = "";
            public string Direction { get; set; } = ""; // Input / Output
            public int Start { get; set; }
            public int Length { get; set; }
            public int End => Start + Math.Max(1, Length) - 1;
        }

        private sealed class ParsedInterface
        {
            public string DeviceName { get; set; } = "";
            public string ModuleName { get; set; } = "";
            public string Name { get; set; } = "";
            public string Kind { get; set; } = "";
            public string Subnet { get; set; } = "";
            public string IpAddress { get; set; } = "";
            public string SubnetMask { get; set; } = "";
            public string PnDeviceName { get; set; } = "";
            public List<string> IoSystems { get; } = new List<string>();
        }

        private sealed class AuditIssue
        {
            public string Severity { get; set; } = "info"; // error / warning / info
            public string Code { get; set; } = "";
            public string Device { get; set; } = "";
            public string Module { get; set; } = "";
            public string ConflictWith { get; set; } = "";
            public string Detail { get; set; } = "";
            public string Recommendation { get; set; } = "";
        }

        /// <summary>
        /// 执行硬件组态、PROFINET 与过程映像 I/O 地址冲突静态审计。
        /// </summary>
        internal static object Audit(JsonElement args)
        {
            if (args.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("hardware_network_audit_v16 requires a JSON object.");

            bool strictPnNaming = ReadBool(args, "strictPnNaming", true);
            bool checkSimFlag = ReadBool(args, "checkSimulationFlag", true);
            int maxIssues = ReadInt(args, "maxIssues", 200);
            if (maxIssues < 1 || maxIssues > 1000) maxIssues = 200;
            bool includePlans = ReadBool(args, "includePlans", true);
            int maxPlanItems = ReadInt(args, "maxPlanItems", 500);
            if (maxPlanItems < 1 || maxPlanItems > 5000) maxPlanItems = 500;
            bool includeHtml = ReadBool(args, "includeHtmlReport", false);
            string reportCulture = ReadString(args, "reportCulture", "zh-CN");

            var devices = new List<ParsedDevice>();
            bool hasDevices = args.TryGetProperty("devices", out JsonElement devArr) && devArr.ValueKind == JsonValueKind.Array;
            string amlXml = ReadString(args, "amlXml", "");
            bool hasAml = !string.IsNullOrWhiteSpace(amlXml);

            if (!hasDevices && !hasAml)
                throw new ArgumentException("Supply at least one of 'devices' (hardware snapshot array) or 'amlXml' (CAx AutomationML XML).");

            if (hasDevices)
            {
                if (devArr.GetArrayLength() > MaxInputDevices)
                    throw new ArgumentException("devices exceeds maximum allowed count (" + MaxInputDevices + ").");
                foreach (var devEl in devArr.EnumerateArray())
                {
                    if (devEl.ValueKind != JsonValueKind.Object)
                        throw new ArgumentException("Each entry in 'devices' must be a JSON object.");
                    devices.Add(ParseDeviceSnapshot(devEl));
                }
            }

            if (hasAml)
            {
                if (amlXml.Length > MaxAmlChars)
                    throw new ArgumentException("amlXml exceeds maximum allowed length.");
                devices.AddRange(ParseAmlDevices(amlXml));
            }

            int totalModules = devices.Sum(d => d.Modules.Count);
            if (totalModules > MaxInputModules)
                throw new ArgumentException("Total module count exceeds limit (" + MaxInputModules + ").");

            var issues = new List<AuditIssue>();
            var allInterfaces = new List<ParsedInterface>();
            var allIoRanges = new List<ParsedIoRange>();

            // 1. 单设备内部巡检：仿真标志、安全硬件提示、同级槽位冲突、收集接口与 I/O 地址
            foreach (var dev in devices)
            {
                if (checkSimFlag && dev.SimulationEnabled.HasValue && !dev.SimulationEnabled.Value)
                {
                    issues.Add(new AuditIssue
                    {
                        Severity = "info",
                        Code = "simulation_compile_disabled",
                        Device = dev.DeviceName,
                        Detail = "工程未启用“块编译时支持仿真”(IsSimulationDuringBlockCompilationEnabled=false)。",
                        Recommendation = "如需使用 S7-PLCSIM / PLCSIM Advanced 仿真测试，请在编译下载前开启该选项。"
                    });
                }

                // 确定该设备所属的 IO System（若多个取排序后的组合，若无则独立域为 device:<name>）
                var devIoSystems = dev.Modules
                    .SelectMany(m => m.IoSystems)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string ioDomain = devIoSystems.Count > 0
                    ? "iosystem:" + devIoSystems[0]
                    : "device:" + dev.DeviceName;

                // 槽位冲突检测（仅针对显式非负槽位且属于同一父级深度且类型为硬件模块项，排除逻辑子接口）
                var slotOwners = new Dictionary<string, ParsedModule>(StringComparer.OrdinalIgnoreCase);

                foreach (var mod in dev.Modules)
                {
                    if (IsSafetyModule(mod))
                    {
                        issues.Add(new AuditIssue
                        {
                            Severity = "info",
                            Code = "safety_hardware_present",
                            Device = dev.DeviceName,
                            Module = mod.Name,
                            Detail = string.Format(CultureInfo.InvariantCulture, "检测到安全相关硬件模块 '{0}' ({1})。", mod.Name, mod.TypeIdentifier),
                            Recommendation = "安全硬件与 F 程序受 SafetyGuard 严格只读保护，任何安全变更必须在博途原生安全视图中人工审核完成。"
                        });
                    }

                    if (mod.PositionNumber.HasValue && mod.PositionNumber.Value >= 0 && IsPhysicalSlotCandidate(mod))
                    {
                        string slotKey = mod.ParentKey + "|d=" + mod.Depth + "|pos=" + mod.PositionNumber.Value;
                        if (slotOwners.TryGetValue(slotKey, out ParsedModule? existing))
                        {
                            issues.Add(new AuditIssue
                            {
                                Severity = "error",
                                Code = "duplicate_slot_position",
                                Device = dev.DeviceName,
                                Module = mod.Name,
                                ConflictWith = existing.Name,
                                Detail = string.Format(CultureInfo.InvariantCulture, "设备 '{0}' 同一机架层级槽位 {1} 被模块 '{2}' 与 '{3}' 重复占用。", dev.DeviceName, mod.PositionNumber.Value, existing.Name, mod.Name),
                                Recommendation = "检查机架槽位号（PositionNumber）分配，为冲突模块分配独立槽位。"
                            });
                        }
                        else
                        {
                            slotOwners[slotKey] = mod;
                        }
                    }

                    foreach (var addr in mod.Addresses)
                    {
                        if (addr.Length <= 0) continue;
                        addr.DeviceName = dev.DeviceName;
                        addr.ModuleName = mod.Name;
                        addr.IoDomain = ioDomain;
                        allIoRanges.Add(addr);
                    }

                    foreach (var iface in mod.Interfaces)
                    {
                        iface.DeviceName = dev.DeviceName;
                        iface.ModuleName = mod.Name;
                        if (iface.IoSystems.Count == 0 && mod.IoSystems.Count > 0)
                            iface.IoSystems.AddRange(mod.IoSystems);
                        allInterfaces.Add(iface);
                    }
                }
            }

            // 2. I/O 过程映像地址区间重叠检测（按 IoDomain + Direction 分组排序扫描）
            CheckIoOverlaps(allIoRanges, issues);

            // 3. IPv4 合法性、重复 IP、同子网跨网段检测
            CheckIpAndSubnets(allInterfaces, issues);

            // 4. PROFINET 设备名合法性与重复检测
            CheckProfinetNames(allInterfaces, strictPnNaming, issues);

            int errorCount = issues.Count(i => i.Severity == "error");
            int warningCount = issues.Count(i => i.Severity == "warning");
            int infoCount = issues.Count(i => i.Severity == "info");
            string verdict = errorCount > 0 ? "fail" : (warningCount > 0 ? "pass_with_warnings" : "pass");

            var byCode = issues
                .GroupBy(i => i.Code, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

            var limitedIssues = issues.Take(maxIssues).Select(i => new
            {
                severity = i.Severity,
                code = i.Code,
                device = i.Device,
                module = i.Module,
                conflictWith = i.ConflictWith,
                detail = i.Detail,
                recommendation = i.Recommendation
            }).ToArray();

            var ipPlan = allInterfaces
                .Where(i => !string.IsNullOrWhiteSpace(i.IpAddress) || !string.IsNullOrWhiteSpace(i.PnDeviceName) || !string.IsNullOrWhiteSpace(i.Subnet))
                .OrderBy(i => i.Subnet ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => ParseIpSortable(i.IpAddress))
                .ThenBy(i => i.DeviceName, StringComparer.OrdinalIgnoreCase)
                .Select(i => new
                {
                    device = i.DeviceName,
                    module = i.ModuleName,
                    interfaceName = i.Name,
                    kind = i.Kind,
                    subnet = i.Subnet,
                    ipAddress = i.IpAddress,
                    subnetMask = i.SubnetMask,
                    pnDeviceName = i.PnDeviceName,
                    ioSystems = i.IoSystems.ToArray()
                }).ToArray();

            var ioAddressMap = allIoRanges
                .OrderBy(r => r.IoDomain, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Direction, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Start)
                .ThenBy(r => r.End)
                .Select(r => new
                {
                    ioDomain = r.IoDomain,
                    direction = r.Direction,
                    startByte = r.Start,
                    lengthBytes = r.Length,
                    endByte = r.End,
                    notation = (r.Direction.StartsWith("I", StringComparison.OrdinalIgnoreCase) ? "IB" : "QB") + r.Start + (r.Length > 1 ? (".." + r.End) : ""),
                    device = r.DeviceName,
                    module = r.ModuleName
                }).ToArray();

            string canonicalForHash = JsonSerializer.Serialize(new { devices = devices.Select(d => d.DeviceName).ToArray(), ipPlan, ioAddressMap, totalIssues = issues.Count });
            string analysisSha256 = Sha256Hex(canonicalForHash);

            string? htmlReport = includeHtml
                ? BuildHtmlReport(verdict, devices.Count, totalModules, allInterfaces.Count, allIoRanges.Count, errorCount, warningCount, infoCount, issues, ipPlan, ioAddressMap, reportCulture)
                : null;

            var ipPlanOut = includePlans ? ipPlan.Take(maxPlanItems).ToArray() : Array.Empty<object>();
            var ioAddressMapOut = includePlans ? ioAddressMap.Take(maxPlanItems).ToArray() : Array.Empty<object>();

            return new
            {
                analysisSha256,
                staticAnalysisOnly = true,
                nativeCompileVerified = false,
                verdict,
                summary = new
                {
                    deviceCount = devices.Count,
                    moduleCount = totalModules,
                    interfaceCount = allInterfaces.Count,
                    ioRangeCount = allIoRanges.Count,
                    errorCount,
                    warningCount,
                    infoCount,
                    totalIssues = issues.Count,
                    truncated = issues.Count > maxIssues,
                    ipPlanTotal = ipPlan.Length,
                    ipPlanTruncated = !includePlans ? ipPlan.Length > 0 : ipPlan.Length > maxPlanItems,
                    ioAddressMapTotal = ioAddressMap.Length,
                    ioAddressMapTruncated = !includePlans ? ioAddressMap.Length > 0 : ioAddressMap.Length > maxPlanItems,
                    byCode
                },
                issues = limitedIssues,
                ipPlan = ipPlanOut,
                ioAddressMap = ioAddressMapOut,
                htmlReport
            };
        }

        private static ParsedDevice ParseDeviceSnapshot(JsonElement devEl)
        {
            var dev = new ParsedDevice
            {
                DeviceName = ReadString(devEl, "deviceName", ReadString(devEl, "name", "UnnamedDevice"))
            };
            if (devEl.TryGetProperty("simulationDuringBlockCompilationEnabled", out JsonElement simEl) &&
                (simEl.ValueKind == JsonValueKind.True || simEl.ValueKind == JsonValueKind.False))
            {
                dev.SimulationEnabled = simEl.GetBoolean();
            }

            // 利用深度栈追踪每个节点的父级路径，用于精确区分不同机架/模块的槽位命名空间
            var parentStack = new List<string>();
            if (devEl.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var itemEl in itemsEl.EnumerateArray())
                {
                    if (itemEl.ValueKind != JsonValueKind.Object) continue;
                    string modName = ReadString(itemEl, "name", ReadString(itemEl, "Name", ""));
                    int depth = ReadInt(itemEl, "depth", 0);
                    if (depth < 0) depth = 0;
                    while (parentStack.Count > depth) parentStack.RemoveAt(parentStack.Count - 1);
                    string parentKey = parentStack.Count == 0 ? dev.DeviceName : string.Join("/", parentStack);
                    parentStack.Add(modName);

                    var mod = new ParsedModule
                    {
                        DeviceName = dev.DeviceName,
                        Name = modName,
                        TypeIdentifier = ReadString(itemEl, "typeIdentifier", ReadString(itemEl, "TypeIdentifier", "")),
                        Depth = depth,
                        ParentKey = parentKey,
                        Classification = ReadString(itemEl, "classification", "")
                    };
                    if (TryReadInt(itemEl, "positionNumber", out int pos))
                        mod.PositionNumber = pos;

                    if (itemEl.TryGetProperty("hwIdentifiers", out JsonElement hwEl) && hwEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var h in hwEl.EnumerateArray())
                            if (h.ValueKind == JsonValueKind.Number && h.TryGetInt64(out long id))
                                mod.HwIdentifiers.Add(id);
                    }

                    if (itemEl.TryGetProperty("ioSystems", out JsonElement iosEl) && iosEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var s in iosEl.EnumerateArray())
                            if (s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString()))
                                mod.IoSystems.Add(s.GetString()!.Trim());
                    }

                    if (itemEl.TryGetProperty("addresses", out JsonElement addrEl) && addrEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in addrEl.EnumerateArray())
                        {
                            if (a.ValueKind != JsonValueKind.Object) continue;
                            string io = NormalizeIoDirection(ReadString(a, "io", ReadString(a, "ioType", "")));
                            if (io.Length == 0) continue;
                            int start = ReadInt(a, "start", ReadInt(a, "startAddress", -1));
                            int length = ReadInt(a, "length", 0);
                            if (start >= 0 && length > 0)
                            {
                                mod.Addresses.Add(new ParsedIoRange { Direction = io, Start = start, Length = length });
                            }
                        }
                    }

                    if (itemEl.TryGetProperty("interfaces", out JsonElement ifEl) && ifEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var f in ifEl.EnumerateArray())
                        {
                            if (f.ValueKind != JsonValueKind.Object) continue;
                            var pi = new ParsedInterface
                            {
                                Name = ReadString(f, "name", ReadString(f, "Name", "")),
                                Kind = ReadString(f, "kind", ""),
                                Subnet = ReadString(f, "subnet", ""),
                                IpAddress = ReadString(f, "ipAddress", ""),
                                SubnetMask = ReadString(f, "subnetMask", ""),
                                PnDeviceName = ReadString(f, "pnDeviceName", "")
                            };
                            mod.Interfaces.Add(pi);
                        }
                    }

                    dev.Modules.Add(mod);
                }
            }
            return dev;
        }

        private static List<ParsedDevice> ParseAmlDevices(string amlXml)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = MaxAmlChars
            };
            XDocument doc;
            using (var sr = new StringReader(amlXml))
            using (var xr = XmlReader.Create(sr, settings))
            {
                doc = XDocument.Load(xr, LoadOptions.None);
            }

            var result = new List<ParsedDevice>();
            var root = doc.Root ?? throw new InvalidDataException("Empty AutomationML XML.");
            // 定位所有设备级 InternalElement（具备 Device 角色或顶层 InstanceHierarchy 下的节点）
            var hierarchies = root.Descendants().Where(e => e.Name.LocalName == "InstanceHierarchy").ToList();
            IEnumerable<XElement> topElements = hierarchies.Count > 0
                ? hierarchies.SelectMany(h => h.Elements().Where(e => e.Name.LocalName == "InternalElement"))
                : root.Elements().Where(e => e.Name.LocalName == "InternalElement");

            foreach (var devEl in topElements)
            {
                string devName = (string?)devEl.Attribute("Name") ?? "AmlDevice";
                var dev = new ParsedDevice { DeviceName = devName };
                WalkAmlElement(devEl, dev, devName, 0);
                result.Add(dev);
            }
            return result;
        }

        private static void WalkAmlElement(XElement el, ParsedDevice dev, string parentKey, int depth)
        {
            if (depth > 24 || dev.Modules.Count >= MaxInputModules) return;
            string name = (string?)el.Attribute("Name") ?? "Element";
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in el.Elements().Where(x => x.Name.LocalName == "Attribute"))
            {
                string aName = (string?)a.Attribute("Name") ?? "";
                string aVal = a.Elements().FirstOrDefault(x => x.Name.LocalName == "Value")?.Value?.Trim() ?? "";
                if (aName.Length > 0 && aVal.Length > 0 && !attrs.ContainsKey(aName))
                    attrs[aName] = aVal;

                // 递归一层嵌套属性（例如 Address / IPAddress / StartAddress）
                foreach (var sub in a.Elements().Where(x => x.Name.LocalName == "Attribute"))
                {
                    string subName = (string?)sub.Attribute("Name") ?? "";
                    string subVal = sub.Elements().FirstOrDefault(x => x.Name.LocalName == "Value")?.Value?.Trim() ?? "";
                    if (subName.Length > 0 && subVal.Length > 0)
                    {
                        string composed = aName + "." + subName;
                        if (!attrs.ContainsKey(composed)) attrs[composed] = subVal;
                        if (!attrs.ContainsKey(subName)) attrs[subName] = subVal;
                    }
                }
            }

            string typeId = FirstAttr(attrs, "TypeIdentifier", "OrderNumber", "TypeName");
            string classification = FirstAttr(attrs, "Classification", "Role");
            var mod = new ParsedModule
            {
                DeviceName = dev.DeviceName,
                Name = name,
                TypeIdentifier = typeId,
                Depth = depth,
                ParentKey = parentKey,
                Classification = classification
            };

            string posText = FirstAttr(attrs, "PositionNumber", "SlotNumber", "Position");
            if (int.TryParse(posText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pos))
                mod.PositionNumber = pos;

            string ioSys = FirstAttr(attrs, "IoSystem", "PROFINETIoSystem", "ConnectedToIoSystem");
            if (ioSys.Length > 0) mod.IoSystems.Add(ioSys);

            // 解析 I/O 地址属性（兼容 InputStartAddress/InputLength、OutputStartAddress/OutputLength 及通用 StartAddress/Length/IoType）
            TryAddAmlIo(attrs, "Input", "InputStartAddress", "InputLength", mod);
            TryAddAmlIo(attrs, "Output", "OutputStartAddress", "OutputLength", mod);
            string genericIo = NormalizeIoDirection(FirstAttr(attrs, "IoType", "Direction"));
            if (genericIo.Length > 0)
                TryAddAmlIo(attrs, genericIo, "StartAddress", "Length", mod);

            string ip = FirstAttr(attrs, "NetworkAddress", "IPAddress", "Address");
            string mask = FirstAttr(attrs, "SubnetMask", "NetworkMask");
            string pnName = FirstAttr(attrs, "PnDeviceName", "PROFINETDeviceName", "DeviceName");
            string subnet = FirstAttr(attrs, "Subnet", "ConnectedSubnet", "SubnetName");
            if (ip.Length > 0 || pnName.Length > 0 || subnet.Length > 0)
            {
                mod.Interfaces.Add(new ParsedInterface
                {
                    Name = name,
                    Kind = "Ethernet",
                    Subnet = subnet,
                    IpAddress = ip,
                    SubnetMask = mask,
                    PnDeviceName = pnName
                });
            }

            if (depth > 0 || mod.Addresses.Count > 0 || mod.Interfaces.Count > 0 || !string.IsNullOrEmpty(mod.TypeIdentifier))
                dev.Modules.Add(mod);

            string nextParent = parentKey + "/" + name;
            foreach (var child in el.Elements().Where(x => x.Name.LocalName == "InternalElement"))
                WalkAmlElement(child, dev, nextParent, depth + 1);
        }

        private static void TryAddAmlIo(Dictionary<string, string> attrs, string dir, string startKey, string lenKey, ParsedModule mod)
        {
            if (attrs.TryGetValue(startKey, out string? sText) &&
                int.TryParse(sText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start) && start >= 0)
            {
                int len = 1;
                if (attrs.TryGetValue(lenKey, out string? lText) &&
                    int.TryParse(lText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLen) && parsedLen > 0)
                {
                    len = parsedLen;
                }
                mod.Addresses.Add(new ParsedIoRange { Direction = dir, Start = start, Length = len });
            }
        }

        private static void CheckIoOverlaps(List<ParsedIoRange> ranges, List<AuditIssue> issues)
        {
            var groups = ranges.GroupBy(r => r.IoDomain + "|" + r.Direction, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                var ordered = group.OrderBy(r => r.Start).ThenBy(r => r.End).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    var cur = ordered[i];
                    for (int j = i + 1; j < ordered.Count; j++)
                    {
                        var next = ordered[j];
                        if (next.Start > cur.End) break;
                        string prefix = cur.Direction.StartsWith("I", StringComparison.OrdinalIgnoreCase) ? "IB" : "QB";
                        issues.Add(new AuditIssue
                        {
                            Severity = "error",
                            Code = "io_address_overlap",
                            Device = cur.DeviceName,
                            Module = cur.ModuleName,
                            ConflictWith = next.DeviceName + "/" + next.ModuleName,
                            Detail = string.Format(CultureInfo.InvariantCulture,
                                "过程映像 {0} 地址区间重叠（域 {1}）：{2}/{3} 占用 {4}{5}..{6}，与 {7}/{8} 的 {4}{9}..{10} 冲突。",
                                cur.Direction, cur.IoDomain, cur.DeviceName, cur.ModuleName, prefix, cur.Start, cur.End,
                                next.DeviceName, next.ModuleName, next.Start, next.End),
                            Recommendation = "使用 tia_configure_hardware(action='set_address') 调整其中一个模块的起始地址，确保同方向 I/O 字节区间互不重叠。"
                        });
                    }
                }
            }
        }

        private static void CheckIpAndSubnets(List<ParsedInterface> interfaces, List<AuditIssue> issues)
        {
            var ipOwners = new Dictionary<string, ParsedInterface>(StringComparer.OrdinalIgnoreCase);
            var subnetRef = new Dictionary<string, (uint Network, uint Mask, string MaskStr, ParsedInterface First)>(StringComparer.OrdinalIgnoreCase);

            foreach (var iface in interfaces)
            {
                string ipStr = (iface.IpAddress ?? "").Trim();
                string maskStr = (iface.SubnetMask ?? "").Trim();
                if (ipStr.Length == 0 || ipStr == "0.0.0.0") continue;

                if (!TryParseIpv4(ipStr, out uint ipVal))
                {
                    issues.Add(new AuditIssue
                    {
                        Severity = "error",
                        Code = "invalid_ip_or_mask",
                        Device = iface.DeviceName,
                        Module = iface.ModuleName,
                        Detail = string.Format(CultureInfo.InvariantCulture, "网口 '{0}' 的 IP 地址 '{1}' 不是合法 IPv4 格式。", iface.Name, ipStr),
                        Recommendation = "修正为有效的点分十进制 IPv4 地址。"
                    });
                    continue;
                }

                // 重复 IP 检测（同子网优先，全局非空也冲突）
                string ipKey = (string.IsNullOrWhiteSpace(iface.Subnet) ? "*" : iface.Subnet.Trim()) + "|" + ipStr;
                if (ipOwners.TryGetValue(ipKey, out ParsedInterface? dup))
                {
                    issues.Add(new AuditIssue
                    {
                        Severity = "error",
                        Code = "duplicate_ip_address",
                        Device = iface.DeviceName,
                        Module = iface.ModuleName,
                        ConflictWith = dup.DeviceName + "/" + dup.ModuleName + " (" + dup.Name + ")",
                        Detail = string.Format(CultureInfo.InvariantCulture, "IP 地址 {0} 在子网 '{1}' 中重复分配给 '{2}/{3}' 与 '{4}/{5}'。",
                            ipStr, string.IsNullOrWhiteSpace(iface.Subnet) ? "未指定" : iface.Subnet,
                            dup.DeviceName, dup.ModuleName, iface.DeviceName, iface.ModuleName),
                        Recommendation = "为冲突网口分配唯一 IPv4 地址。"
                    });
                }
                else
                {
                    ipOwners[ipKey] = iface;
                }

                if (maskStr.Length > 0 && maskStr != "0.0.0.0")
                {
                    if (!TryParseIpv4(maskStr, out uint maskVal) || !IsContiguousMask(maskVal))
                    {
                        issues.Add(new AuditIssue
                        {
                            Severity = "error",
                            Code = "invalid_ip_or_mask",
                            Device = iface.DeviceName,
                            Module = iface.ModuleName,
                            Detail = string.Format(CultureInfo.InvariantCulture, "网口 '{0}' 的子网掩码 '{1}' 非法（不是连续高位掩码）。", iface.Name, maskStr),
                            Recommendation = "修正为标准 CIDR 子网掩码（例如 255.255.255.0）。"
                        });
                        continue;
                    }

                    uint hostBits = ipVal & ~maskVal;
                    uint hostMax = ~maskVal;
                    if (hostMax > 1 && (hostBits == 0 || hostBits == hostMax))
                    {
                        issues.Add(new AuditIssue
                        {
                            Severity = "error",
                            Code = "invalid_ip_or_mask",
                            Device = iface.DeviceName,
                            Module = iface.ModuleName,
                            Detail = string.Format(CultureInfo.InvariantCulture, "网口 '{0}' 的 IP {1} / {2} 为网络地址或广播地址，不能用作主机地址。", iface.Name, ipStr, maskStr),
                            Recommendation = "改用该子网内有效的主机 IP 地址。"
                        });
                    }

                    if (!string.IsNullOrWhiteSpace(iface.Subnet))
                    {
                        string subKey = iface.Subnet.Trim();
                        uint network = ipVal & maskVal;
                        if (subnetRef.TryGetValue(subKey, out var baseline))
                        {
                            if (baseline.Mask != maskVal || baseline.Network != network)
                            {
                                issues.Add(new AuditIssue
                                {
                                    Severity = "error",
                                    Code = "subnet_mismatch",
                                    Device = iface.DeviceName,
                                    Module = iface.ModuleName,
                                    ConflictWith = baseline.First.DeviceName + "/" + baseline.First.ModuleName + " (" + baseline.First.IpAddress + "/" + baseline.MaskStr + ")",
                                    Detail = string.Format(CultureInfo.InvariantCulture,
                                        "同一子网 '{0}' 内网段不一致：'{1}/{2}' ({3}/{4}) 与基准节点 '{5}/{6}' ({7}/{8}) 不在同网段。",
                                        subKey, iface.DeviceName, iface.ModuleName, ipStr, maskStr,
                                        baseline.First.DeviceName, baseline.First.ModuleName, baseline.First.IpAddress, baseline.MaskStr),
                                    Recommendation = "统一同一 PROFINET/工业以太网子网下所有节点的网段与子网掩码。"
                                });
                            }
                        }
                        else
                        {
                            subnetRef[subKey] = (network, maskVal, maskStr, iface);
                        }
                    }
                }
            }
        }

        private static void CheckProfinetNames(List<ParsedInterface> interfaces, bool strictPnNaming, List<AuditIssue> issues)
        {
            var pnOwners = new Dictionary<string, ParsedInterface>(StringComparer.OrdinalIgnoreCase);

            foreach (var iface in interfaces)
            {
                string pn = (iface.PnDeviceName ?? "").Trim();
                if (pn.Length == 0) continue;

                string scope = iface.IoSystems.Count > 0
                    ? "iosys:" + iface.IoSystems[0]
                    : (!string.IsNullOrWhiteSpace(iface.Subnet) ? "sub:" + iface.Subnet.Trim() : "global");
                string dupKey = scope + "|" + pn;

                if (pnOwners.TryGetValue(dupKey, out ParsedInterface? existing))
                {
                    issues.Add(new AuditIssue
                    {
                        Severity = "error",
                        Code = "duplicate_pn_device_name",
                        Device = iface.DeviceName,
                        Module = iface.ModuleName,
                        ConflictWith = existing.DeviceName + "/" + existing.ModuleName,
                        Detail = string.Format(CultureInfo.InvariantCulture, "PROFINET 设备名 '{0}' 在作用域 '{1}' 内重复。", pn, scope),
                        Recommendation = "确保同一 PROFINET 子网 / IO System 中每个节点的 PnDeviceName 全局唯一。"
                    });
                }
                else
                {
                    pnOwners[dupKey] = iface;
                }

                if (strictPnNaming && !ValidateProfinetDeviceName(pn, out string reason))
                {
                    issues.Add(new AuditIssue
                    {
                        Severity = "error",
                        Code = "invalid_pn_device_name",
                        Device = iface.DeviceName,
                        Module = iface.ModuleName,
                        Detail = string.Format(CultureInfo.InvariantCulture, "PROFINET 设备名 '{0}' 不符合 IEC 61158 / RFC 1123 规范：{1}", pn, reason),
                        Recommendation = "仅使用小写英文字母、数字、短横线(-)与点(.)，单段 1-63 字符、总长不超过 127 字符，不以短横线起止且不使用 port-nnn 保留标签。"
                    });
                }
            }
        }

        internal static bool ValidateProfinetDeviceName(string name, out string reason)
        {
            reason = "";
            if (string.IsNullOrEmpty(name)) { reason = "名称为空"; return false; }
            if (name.Length > 127) { reason = "总长度超过 127 字符"; return false; }
            if (TryParseIpv4(name, out _)) { reason = "不能使用 IPv4 地址形式作为 PROFINET 设备名"; return false; }
            if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal))
            {
                reason = "不能以点(.)开头或结尾";
                return false;
            }
            string[] labels = name.Split('.');
            foreach (string label in labels)
            {
                if (label.Length == 0 || label.Length > 63)
                {
                    reason = "存在空标签或单段长度超过 63 字符";
                    return false;
                }
                if (!PnLabelPattern.IsMatch(label))
                {
                    reason = "包含非法字符（仅允许小写 a-z、0-9 和中间短横线 -）";
                    return false;
                }
                if (PnReservedPortPattern.IsMatch(label))
                {
                    reason = "使用了 PROFINET 保留标签前缀 port-xxx";
                    return false;
                }
            }
            return true;
        }

        private static bool IsPhysicalSlotCandidate(ParsedModule mod)
        {
            string cls = (mod.Classification ?? "").Trim();
            if (cls.Equals("Interface", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Port", StringComparison.OrdinalIgnoreCase) ||
                cls.Equals("Submodule", StringComparison.OrdinalIgnoreCase))
                return false;
            // 若仅有网口没有 TypeIdentifier 且非根模块，通常为 CPU 内置网口子项
            if (string.IsNullOrEmpty(mod.TypeIdentifier) && mod.Interfaces.Count > 0 && mod.Addresses.Count == 0)
                return false;
            return true;
        }

        private static bool IsSafetyModule(ParsedModule mod)
        {
            return SafetyHardwarePattern.IsMatch(mod.Name ?? "") ||
                   SafetyHardwarePattern.IsMatch(mod.TypeIdentifier ?? "") ||
                   (mod.Classification != null && mod.Classification.IndexOf("Safety", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string NormalizeIoDirection(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Equals("Input", StringComparison.OrdinalIgnoreCase) || s.Equals("I", StringComparison.OrdinalIgnoreCase)) return "Input";
            if (s.Equals("Output", StringComparison.OrdinalIgnoreCase) || s.Equals("Q", StringComparison.OrdinalIgnoreCase)) return "Output";
            return "";
        }

        private static bool TryParseIpv4(string text, out uint value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Trim().Split('.');
            if (parts.Length != 4) return false;
            uint acc = 0;
            foreach (string p in parts)
            {
                if (p.Length == 0 || p.Length > 3) return false;
                if (!byte.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out byte b)) return false;
                acc = (acc << 8) | b;
            }
            value = acc;
            return true;
        }

        private static bool IsContiguousMask(uint mask)
        {
            if (mask == 0) return false;
            uint inverted = ~mask;
            return (inverted & (inverted + 1)) == 0;
        }

        private static ulong ParseIpSortable(string? ip) =>
            TryParseIpv4(ip ?? "", out uint v) ? v : ulong.MaxValue;

        private static string FirstAttr(Dictionary<string, string> attrs, params string[] keys)
        {
            foreach (string k in keys)
                if (attrs.TryGetValue(k, out string? v) && !string.IsNullOrWhiteSpace(v))
                    return v.Trim();
            return "";
        }

        private static bool ReadBool(JsonElement obj, string name, bool fallback)
        {
            if (!obj.TryGetProperty(name, out JsonElement el)) return fallback;
            if (el.ValueKind == JsonValueKind.True) return true;
            if (el.ValueKind == JsonValueKind.False) return false;
            return fallback;
        }

        private static int ReadInt(JsonElement obj, string name, int fallback) =>
            TryReadInt(obj, name, out int v) ? v : fallback;

        private static bool TryReadInt(JsonElement obj, string name, out int value)
        {
            value = 0;
            if (!obj.TryGetProperty(name, out JsonElement el)) return false;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)) return true;
            return false;
        }

        private static string ReadString(JsonElement obj, string name, string fallback)
        {
            if (!obj.TryGetProperty(name, out JsonElement el)) return fallback;
            return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? fallback) : fallback;
        }

        private static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static string HtmlEsc(string? s) => WebUtility.HtmlEncode(s ?? "");

        private static string BuildHtmlReport(
            string verdict, int devices, int modules, int interfaces, int ioRanges,
            int errors, int warnings, int infos,
            List<AuditIssue> issues, object[] ipPlan, object[] ioMap, string culture)
        {
            bool en = culture != null && culture.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html><html lang=\"" + (en ? "en" : "zh-CN") + "\"><head><meta charset=\"utf-8\">");
            sb.AppendLine("<title>" + (en ? "TIA V16 Hardware &amp; Network Static Audit" : "博途 V16 硬件与 PROFINET 静态审计报告") + "</title>");
            sb.AppendLine("<style>body{font-family:Segoe UI,Microsoft YaHei,sans-serif;margin:24px;color:#1f2937}h1{font-size:20px}table{border-collapse:collapse;width:100%;margin:12px 0;font-size:13px}th,td{border:1px solid #d1d5db;padding:6px 8px;text-align:left}th{background:#f3f4f6}.err{color:#b91c1c;font-weight:600}.warn{color:#b45309;font-weight:600}.info{color:#1d4ed8}</style></head><body>");
            sb.AppendLine("<h1>" + (en ? "TIA Portal V16 Hardware &amp; Network Audit Report" : "博途 V16 硬件组态、PROFINET 与 I/O 地址静态审计报告") + "</h1>");
            sb.AppendLine("<p>" + (en ? "Verdict: " : "判定结论：") + "<strong>" + HtmlEsc(verdict) + "</strong> | "
                + (en ? "Devices: " : "设备数：") + devices + " | "
                + (en ? "Modules: " : "模块数：") + modules + " | "
                + (en ? "Interfaces: " : "网口数：") + interfaces + " | "
                + (en ? "I/O Ranges: " : "I/O 区间：") + ioRanges + " | "
                + "Error: " + errors + ", Warning: " + warnings + ", Info: " + infos + "</p>");

            sb.AppendLine("<h2>" + (en ? "Findings" : "审计发现") + "</h2><table><thead><tr><th>"
                + (en ? "Severity" : "级别") + "</th><th>" + (en ? "Code" : "规则编码") + "</th><th>"
                + (en ? "Target" : "设备/模块") + "</th><th>" + (en ? "Detail" : "详情") + "</th><th>"
                + (en ? "Recommendation" : "建议") + "</th></tr></thead><tbody>");
            foreach (var it in issues.Take(500))
            {
                string cls = it.Severity == "error" ? "err" : (it.Severity == "warning" ? "warn" : "info");
                sb.AppendLine("<tr><td class=\"" + cls + "\">" + HtmlEsc(it.Severity) + "</td><td>" + HtmlEsc(it.Code)
                    + "</td><td>" + HtmlEsc(it.Device + (string.IsNullOrEmpty(it.Module) ? "" : "/" + it.Module))
                    + "</td><td>" + HtmlEsc(it.Detail) + "</td><td>" + HtmlEsc(it.Recommendation) + "</td></tr>");
            }
            if (issues.Count == 0)
            {
                sb.AppendLine("<tr><td colspan=\"5\">" + (en ? "No conflicts detected." : "未发现地址、槽位或网络冲突。") + "</td></tr>");
            }
            sb.AppendLine("</tbody></table></body></html>");
            return sb.ToString();
        }
    }
}
