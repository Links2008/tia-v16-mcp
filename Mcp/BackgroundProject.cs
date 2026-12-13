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
        object FindModuleTypes(string partialTypeIdentifier);
        object ReadDeviceHardware(string deviceName);
        bool CheckDetach();
    }

    internal sealed partial class McpTools
    {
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
            void Visit(HardwareObject parent, int depth)
            {
                if (depth > 32) throw new InvalidOperationException("Device tree exceeds 32 levels.");
                foreach (var item in parent.DeviceItems)
                {
                    var network = item.GetService<NetworkInterface>();
                    rows += 1 + item.Addresses.Count + (network?.Nodes.Count ?? 0);
                    if (rows > 1000) throw new InvalidOperationException("Hardware snapshot exceeds 1000 rows.");
                    items.Add(new {
                        item.Name, item.TypeIdentifier, depth,
                        addresses = item.Addresses.Select(a => new { io = a.IoType.ToString(), start = a.StartAddress, length = a.Length }).ToArray(),
                        interfaces = network?.Nodes.Select(n => new { n.Name, kind = n.NodeType.ToString(), subnet = n.ConnectedSubnet?.Name }).ToArray() ?? Array.Empty<object>()
                    });
                    Visit(item, depth + 1);
                }
            }
            Visit(device, 0);
            return new { deviceName = device.Name, items, projectChanged = false, onlineAccess = false };
        }

        public bool CheckDetach()
        {
            if (ownsPortal && project != null && project.IsModified)
                throw new InvalidOperationException("Save the background project before detaching. Unsaved work would be lost.");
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

            var root = Path.Combine(artifactRoot, "projects", Guid.NewGuid().ToString("N"));
            var expected = Path.Combine(root, projectName, projectName + ".ap16");
            safeguards().RequireProject(expected);
            try
            {
                portal = new TiaPortal(TiaPortalMode.WithoutUserInterface);
                ownsPortal = true;
                processId = portal.GetCurrentProcess().Id;
                project = portal.Projects.Create(Directory.CreateDirectory(root), projectName);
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
                throw;
            }
        }
    }
}
