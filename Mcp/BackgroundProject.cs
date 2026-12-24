using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Siemens.Engineering;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.HW.Utilities;

namespace SiemensMCPServer.Mcp
{
    internal interface IBackgroundProject
    {
        object CreateOfflineProject(string projectName, string typeIdentifier);
        object RetrieveOfflineProject(string archivePath, string expectedSha256);
        object FindModuleTypes(string partialTypeIdentifier);
        object ReadDeviceHardware(string deviceName);
        bool CheckDetach();
    }

    internal sealed partial class McpTools
    {
        [McpServerTool(Name = "tia_retrieve_offline_project", ReadOnly = false, Destructive = false,
            Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("Verify a trusted local V16 .zap16 archive and SHA-256, then retrieve and open a fresh isolated copy under the artifact root in a new headless TIA instance. Requires --allow-writes. Never opens the source project in place. Save before detaching.")]
        public Task<CallToolResult> RetrieveOfflineProject(string archivePath, string expectedSha256,
            IProgress<ProgressNotificationValue> progress, CancellationToken token) =>
            Result(progress, () => runtime.Invoke(s => ((IBackgroundProject)s).RetrieveOfflineProject(archivePath, expectedSha256), token, writes: true));

        [McpServerTool(Name = "tia_create_offline_project", ReadOnly = false, Destructive = false,
            Idempotent = false, OpenWorld = false, UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("Create a new V16 project in a unique folder under the artifact root using a dedicated TIA instance without UI. Supply a project name and one full OrderNumber: identifier or an empty identifier for an empty project. Requires --allow-writes. Save before detaching or exiting. Exiting closes this private instance and loses unsaved edits.")]
        public Task<CallToolResult> CreateOfflineProject(string projectName, string typeIdentifier,
            IProgress<ProgressNotificationValue> progress, CancellationToken token) =>
            Result(progress, () => runtime.Invoke(s => ((IBackgroundProject)s).CreateOfflineProject(projectName, typeIdentifier), token, writes: true));

        [McpServerTool(Name = "tia_read_device_hardware", ReadOnly = true, OpenWorld = false,
            UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("Read configured addresses and subnet membership from a top-level device in the open V16 project. Use the device name, or an empty string for a project with one top-level device. Returns Openness values, including diagnostic rows. Does not connect to a PLC.")]
        public Task<CallToolResult> ReadDeviceHardware(string deviceName,
            IProgress<ProgressNotificationValue> progress, CancellationToken token) =>
            Result(progress, () => runtime.Invoke(s => ((IBackgroundProject)s).ReadDeviceHardware(deviceName), token));

        [McpServerTool(Name = "tia_find_module_types", ReadOnly = true, OpenWorld = false,
            UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("Look up available native hardware catalog versions in the current project by partial type identifier, for example OrderNumber:6ES7 214-1AG40-0XB0.")]
        public Task<CallToolResult> FindModuleTypes(string partialTypeIdentifier,
            IProgress<ProgressNotificationValue> progress, CancellationToken token) =>
            Result(progress, () => runtime.Invoke(s => ((IBackgroundProject)s).FindModuleTypes(partialTypeIdentifier), token));
    }

    internal sealed partial class HmiSession : IBackgroundProject
    {
        public object ReadDeviceHardware(string deviceName)
        {
            CheckProject();
            return ReadConfiguredHardware(project!, deviceName);
        }

        internal static object ReadConfiguredHardware(Project project, string deviceName)
        {
            if (deviceName == null || deviceName.Length > 256 || deviceName.Any(char.IsControl))
                throw new ArgumentException("Use a device name or an empty string.");
            if (deviceName.Length == 0 && project.Devices.Count != 1)
                throw new ArgumentException("Specify one top-level device by name.");
            var device = deviceName.Length == 0 ? project.Devices[0] : project.Devices.Find(deviceName)
                ?? throw new ArgumentException("Top-level device not found.");
            var items = new List<object>();
            int rows = 0;
            static string? TryAttr(IEngineeringObject obj, string attr)
            {
                try { return Convert.ToString(obj.GetAttribute(attr), System.Globalization.CultureInfo.InvariantCulture); }
                catch { return null; }
            }
            void Visit(HardwareObject parent, int depth)
            {
                if (depth > 32) throw new InvalidOperationException("Device tree exceeds 32 levels.");
                foreach (var item in parent.DeviceItems)
                {
                    var network = item.GetService<NetworkInterface>();
                    rows += 1 + item.Addresses.Count + (network?.Nodes.Count ?? 0);
                    if (rows > 2000) throw new InvalidOperationException("Hardware snapshot exceeds 2000 rows.");
                    long[] hwIds = item.HwIdentifiers.Select(h => h.Identifier).ToArray();
                    string[] ioSystems = network == null
                        ? Array.Empty<string>()
                        : network.IoControllers.Select(c => c.IoSystem?.Name)
                            .Concat(network.IoConnectors.Select(c => c.ConnectedToIoSystem?.Name))
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Select(s => s!)
                            .ToArray();
                    items.Add(new {
                        item.Name, item.TypeIdentifier, depth,
                        positionNumber = item.PositionNumber,
                        classification = item.Classification.ToString(),
#if V16_COMBINED
                        failSafeActivation = item.Classification.ToString() == "CPU" &&
                            bool.TryParse(TryAttr(item, "Failsafe_FCapabilityActivated"), out var enabled) ? (bool?)enabled : null,
                        cpu = item.Classification.ToString() == "CPU"
                            ? SiemensMCPServer.Extensions.LadV16Cpu.Identify(item.TypeIdentifier ?? "", TryAttr(item, "TypeName") ?? "") : null,
#endif
                        hwIdentifiers = hwIds,
                        addresses = item.Addresses.Select(a => new { io = a.IoType.ToString(), start = a.StartAddress, length = a.Length }).ToArray(),
                        interfaces = network?.Nodes.Select(n => new {
                            n.Name, kind = n.NodeType.ToString(), subnet = n.ConnectedSubnet?.Name,
                            ipAddress = TryAttr(n, "Address"),
                            subnetMask = TryAttr(n, "SubnetMask"),
                            pnDeviceName = TryAttr(n, "PnDeviceName")
                        }).ToArray() ?? Array.Empty<object>(),
                        ioSystems
                    });
                    Visit(item, depth + 1);
                }
            }
            Visit(device, 0);
            var subnets = project.Subnets.Select(s => new {
                s.Name, typeIdentifier = s.TypeIdentifier, netType = s.NetType.ToString(),
                ioSystems = s.IoSystems.Select(io => new { io.Name, io.Number }).ToArray()
            }).ToArray();
            return new {
                deviceName = device.Name,
                deviceHwIdentifiers = device.HwIdentifiers.Select(h => h.Identifier).ToArray(),
                simulationDuringBlockCompilationEnabled = project.IsSimulationDuringBlockCompilationEnabled,
                projectSubnets = subnets,
                items, projectChanged = false, onlineAccess = false
            };
        }

        public bool CheckDetach()
        {
            if (ownsPortal && project != null && project.IsModified)
                throw new InvalidOperationException("Save the background project before detaching. Compilation can mark a copy modified. Review tia_get_status, then use tia_save_project with the approved expectedProjectPath. No changes were discarded.");
            return ownsPortal;
        }

        public object FindModuleTypes(string partialTypeIdentifier)
        {
            CheckProject();
            if (string.IsNullOrWhiteSpace(partialTypeIdentifier) || partialTypeIdentifier.Length > 256 || partialTypeIdentifier.Any(char.IsControl))
                throw new ArgumentException("Supply a bounded partial type identifier.");
            var provider = project!.HwUtilities.Find("ModuleInformationProvider") as ModuleInformationProvider
                ?? throw new NotSupportedException("ModuleInformationProvider is unavailable.");
            return new { partialTypeIdentifier, typeIdentifiers = provider.FindModuleTypes(partialTypeIdentifier) };
        }

        public object RetrieveOfflineProject(string archivePath, string expectedSha256)
        {
            if (portal != null) throw new InvalidOperationException("Detach the current session first.");
            if (typeof(Project).Assembly.GetName().Version.Major != 16) throw new NotSupportedException("Requires V16.");
            var guard = safeguards();
            if (!guard.AllowReopen || guard.RequiredProjectPath.Length != 0)
                throw new InvalidOperationException("A new isolated project is outside the allowed project scope.");
            long maxArchiveBytes = (long)guard.MaxTiaArchiveMiB * 1024L * 1024L;
            if (archivePath == null || !Regex.IsMatch(archivePath,@"\A[A-Za-z]:[\\/]") || archivePath.Substring(2).Contains(':') ||
                !string.Equals(Path.GetExtension(archivePath),".zap16",StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Supply a local absolute .zap16 archive path.");
            var input = new FileInfo(archivePath);
            if (input.Length > maxArchiveBytes || (input.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Unsupported archive size or link.");
            var root = new DirectoryInfo(Path.Combine(artifactRoot,"projects",Guid.NewGuid().ToString("N").Substring(0,16)));
            if (root.Exists) throw new IOException("Archive staging directory exists.");
            root.Create();
            var snapshot = Path.Combine(root.FullName,"input.zap16");
            var destination = new DirectoryInfo(Path.Combine(root.FullName,"restored"));
            bool staged = false;
            try
            {
                using (var from = input.OpenRead())
                using (var to = new FileStream(snapshot,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    staged = true;
                    if (from.Length > maxArchiveBytes) throw new InvalidDataException("Archive too large.");
                    from.CopyTo(to);
                }
                using (File.Open(snapshot,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    V16Archive.Verify(snapshot, expectedSha256, maxArchiveBytes);
                    if (destination.Exists) throw new IOException("Restore destination already exists.");
                    destination.Create();
                    portal = new TiaPortal(TiaPortalMode.WithoutUserInterface);
                    ownsPortal = true;
                    processId = portal.GetCurrentProcess().Id;
                    project = portal.Projects.Retrieve(new FileInfo(snapshot),destination);
                }
                projectPath = Path.GetFullPath(project.Path.FullName);
                if (!projectPath.StartsWith(destination.FullName+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) ||
                    !projectPath.EndsWith(".ap16",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected retrieved project path.");
                safeguards().RequireProject(projectPath);
                hmis = HmiCatalog.Discover(project,includeUnified:true);
                ResetWorkflows();
                return Status();
            }
            catch { Dispose(); throw; }
            finally { if (staged) { try { File.Delete(snapshot); } catch { /* 保留原始异常，避免临时文件清理覆盖主错误 */ } } }
        }

        public object CreateOfflineProject(string projectName, string typeIdentifier)
        {
            if (portal != null) throw new InvalidOperationException("Detach the current session before creating a new project.");
            if (typeof(Project).Assembly.GetName().Version.Major != 16)
                throw new NotSupportedException("Background project creation requires V16.");
            if (projectName == null || !Regex.IsMatch(projectName, @"\A[\p{L}_][\p{L}\p{Nd}_-]{0,47}\z") ||
                Regex.IsMatch(projectName, @"\A(CON|NUL|PRN|AUX|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new ArgumentException("Use 1–48 letters, digits, underscores or hyphens, starting with a letter or underscore.");
            if (typeIdentifier == null || typeIdentifier.Length > 256 || typeIdentifier.Any(char.IsControl) ||
                (typeIdentifier.Length != 0 && !typeIdentifier.StartsWith("OrderNumber:", StringComparison.Ordinal)))
                throw new ArgumentException("Supply a full OrderNumber: identifier or an empty string.");

            var root = Path.Combine(artifactRoot, "projects", Guid.NewGuid().ToString("N").Substring(0, 16));
            var expected = Path.Combine(root, projectName, projectName + ".ap16");
            safeguards().RequireProject(expected);
            bool createdRoot = false;
            try
            {
                portal = new TiaPortal(TiaPortalMode.WithoutUserInterface);
                ownsPortal = true;
                processId = portal.GetCurrentProcess().Id;
                // Openness validates DirectoryInfo.ToString(), which must retain the full path on .NET Framework.
                var rootDir = new DirectoryInfo(Path.GetFullPath(root));
                rootDir.Create();
                createdRoot = true;
                project = portal.Projects.Create(rootDir, projectName);
                projectPath = project.Path.FullName;
                if (!SamePath(expected, projectPath)) throw new InvalidOperationException("Unexpected project path after creation.");
                if (typeIdentifier.Length != 0)
                    project.Devices.CreateWithItem(typeIdentifier, null, null);
                hmis = HmiCatalog.Discover(project, includeUnified: true);
                ResetWorkflows();
                return Status();
            }
            catch
            {
                Dispose();
                if (createdRoot && Directory.Exists(root))
                {
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
                    }
                    catch { /* 保留主异常，忽略空目录清理失败 */ }
                }
                throw;
            }
        }
    }
}
