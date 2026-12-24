#if V16_COMBINED
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SiemensMCPServer.Mcp
{
    internal sealed partial class McpTools
    {
        [McpServerTool(Name = "tia_read_plcsim_table", ReadOnly = true, Destructive = false, OpenWorld = false,
            UseStructuredContent = true, OutputSchemaType = typeof(ToolPayload))]
        [Description("Read two snapshots from the already-open S7-PLCSIM V16 SIM table on this desktop. Specify the PLCSIM project-view PID (Siemens.Automation.Portal.exe under S7-PLCSIM V16/Bin), full .sim16 file path, 1–64 exact name/address pairs as tagsJson and intervalMs (100–5000). Example tagsJson: {\"BenchCode\":\"%MW110\",\"BenchTick\":\"%MW112\"}. Requires RUN. Never opens a project, starts a CPU, writes values or downloads. UI samples do not attest CPU identity or safety.")]
        public Task<CallToolResult> ReadPlcsimTable(int processId, string projectPath, string tagsJson, int intervalMs,
            IProgress<ProgressNotificationValue> progress, CancellationToken token) =>
            Result(progress, () => Task.Run(() => PlcsimTable.Read(processId, projectPath, tagsJson, intervalMs, token), token));
    }

    internal static class PlcsimTable
    {
        // PLCSIM exposes the SIM editor through the native UIA client. Keep the COM slots
        // in UIAutomationClient.h order. No input, invoke, value-set or focus interfaces.
        [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAutomation
        {
            void Slot0(); void Slot1(); void Slot2();
            IElement ElementFromHandle(IntPtr handle);
            void Slot4(); void Slot5(); void Slot6(); void Slot7(); void Slot8(); void Slot9();
            void Slot10(); void Slot11(); void Slot12(); void Slot13(); void Slot14(); void Slot15();
            void Slot16(); void Slot17();
            ICondition CreateTrueCondition();
            void Slot19();
            ICondition CreatePropertyCondition(int property, [MarshalAs(UnmanagedType.Struct)] object value);
        }

        [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICondition { }

        [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IElement
        {
            void Slot0(); void Slot1();
            IElement? FindFirst(int scope, ICondition condition);
            IElements FindAll(int scope, ICondition condition);
            void Slot4(); void Slot5(); void Slot6();
            [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int property);
        }

        [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IElements
        {
            int Length { get; }
            IElement GetElement(int index);
        }

        private const int Descendants = 4, ProcessId = 30002, Name = 30005, Enabled = 30010,
            AutomationId = 30011, Offscreen = 30022, Value = 30045;
        private static readonly SemaphoreSlim Reader = new SemaphoreSlim(1, 1);

        internal static object Read(int pid, string file, string tagsJson, int interval, CancellationToken token)
        {
            if (interval < 100 || interval > 5000 || pid <= 0 || file == null || file.Length > 512 ||
                file.Length < 10 || file[1] != ':' || file[2] != '\\' || file.Substring(2).Contains(':') ||
                !file.EndsWith(".sim16", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                throw new ArgumentException("Expected a local open .sim16 project, explicit PID and intervalMs in 100..5000.");
            file = Path.GetFullPath(file);
            if (tagsJson == null || tagsJson.Length > 16384) throw new ArgumentException("Invalid tag selection.");
            using var doc = JsonDocument.Parse(tagsJson, new JsonDocumentOptions { MaxDepth = 3 });
            var requested = new Dictionary<string, string>(StringComparer.Ordinal);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected a name-to-address object.");
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var address = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
                if (p.Name.Length < 1 || p.Name.Length > 128 || p.Name.Any(char.IsControl) ||
                    string.IsNullOrWhiteSpace(address) || address!.Length > 128 || address.Any(char.IsControl) ||
                    requested.Count >= 64 || requested.ContainsKey(p.Name))
                    throw new ArgumentException("Invalid or duplicate SIM table selection.");
                requested.Add(p.Name, address);
            }
            if (requested.Count == 0) throw new ArgumentException("Specify at least one tag.");
            if (!Reader.Wait(0, token)) throw new InvalidOperationException("A SIM table read is already in progress.");
            try
            {
                using var process = Process.GetProcessById(pid);
                string exe = process.MainModule.FileName;
                if (!exe.EndsWith(@"\S7-PLCSIM V16\Bin\Siemens.Automation.Portal.exe", StringComparison.OrdinalIgnoreCase) ||
                    process.SessionId != Process.GetCurrentProcess().SessionId)
                    throw new InvalidOperationException("Expected a local S7-PLCSIM V16 project-view process.");
                var h = process.MainWindowHandle;
                if (h == IntPtr.Zero) throw new InvalidOperationException("No visible PLCSIM project view.");
                var client = (IAutomation)Activator.CreateInstance(Type.GetTypeFromCLSID(
                    new Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E"), true));
                var window = client.ElementFromHandle(h);
                // The UIA name may be ADWorkbench. Only the Win32 title identifies the project.
                var suffix = "  -  " + file.Substring(0, file.Length - ".sim16".Length);
                void CheckWindow()
                {
                    process.Refresh();
                    if (process.HasExited || process.MainWindowHandle != h || !Equals(window.GetCurrentPropertyValue(ProcessId), pid) || !Equals(window.GetCurrentPropertyValue(Enabled), true) ||
                        !process.MainWindowTitle.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("The PLCSIM window or project does not match the requested .sim16 file.");
                    var stop = window.FindFirst(Descendants, client.CreatePropertyCondition(Name, "Execute.StopCPU_StopCPU"));
                    if (stop == null || !Equals(stop.GetCurrentPropertyValue(Enabled), true) || !Equals(stop.GetCurrentPropertyValue(ProcessId), pid))
                        throw new InvalidOperationException("PLCSIM CPU not running or RUN state unavailable.");
                }

                Dictionary<string, string[]> Snapshot()
                {
                    token.ThrowIfCancellationRequested();
                    CheckWindow();
                    var tables = window.FindAll(Descendants, client.CreatePropertyCondition(AutomationId, "SimTableEditor"));
                    if (tables.Length != 1 || !Equals(tables.GetElement(0).GetCurrentPropertyValue(ProcessId), pid) ||
                        !Equals(tables.GetElement(0).GetCurrentPropertyValue(Offscreen), false))
                        throw new InvalidOperationException("Open exactly one visible SIM table.");
                    var cells = tables.GetElement(0).FindAll(Descendants, client.CreateTrueCondition());
                    int count = cells.Length;
                    if (count > 8192) throw new InvalidOperationException("Use a smaller SIM table.");
                    var rows = new Dictionary<int, Dictionary<string, string>>();
                    for (var index = 0; index < count; index++)
                    {
                        var cell = cells.GetElement(index);
                        token.ThrowIfCancellationRequested();
                        var key = (cell.GetCurrentPropertyValue(Name) as string ?? "").Split(':');
                        if (key.Length != 2 || !int.TryParse(key[0], out int i) ||
                            !(key[1] == "Name" || key[1] == "Monitor" || key[1] == "Address")) continue;
                        if (!Equals(cell.GetCurrentPropertyValue(ProcessId), pid)) throw new InvalidOperationException("Unexpected SIM table cell owner.");
                        if (!rows.TryGetValue(i, out var row)) rows[i] = row = new Dictionary<string, string>();
                        if (row.ContainsKey(key[1])) throw new InvalidOperationException("Ambiguous SIM table cell.");
                        row.Add(key[1], cell.GetCurrentPropertyValue(Value) as string ?? "");
                    }
                    var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
                    foreach (var row in rows.Values)
                    {
                        if (!row.TryGetValue("Name", out var name)) continue;
                        int at = name.IndexOf("Text=", StringComparison.Ordinal);
                        if (at >= 0) name = name.Substring(at + 5);
                        name = name.Trim('"');
                        if (!requested.TryGetValue(name, out var addr)) continue;
                        if (result.ContainsKey(name) || !row.TryGetValue("Address", out var actual) || actual != addr)
                            throw new InvalidOperationException("Duplicate SIM tag or wrong_address: " + name);
                        if (!row.TryGetValue("Monitor", out var value) || string.IsNullOrWhiteSpace(value) || value.Length > 512)
                            throw new InvalidOperationException("missing_sample: " + name);
                        result.Add(name, new[] { addr, value });
                    }
                    foreach (string tag in requested.Keys)
                        if (!result.ContainsKey(tag)) throw new InvalidOperationException("missing_tag: " + tag);
                    CheckWindow();
                    return result;
                }
                var first = Snapshot();
                var a = DateTime.UtcNow;
                if (token.WaitHandle.WaitOne(interval)) token.ThrowIfCancellationRequested();
                var second = Snapshot();
                return new { readOnly = true, processId = pid, projectPath = file, runIndicated = true, source = "S7-PLCSIM V16 SIM table",
                    capturedUtc = new[] { a, DateTime.UtcNow }, samples = new[] { first, second }, cpuIdentityVerified = false,
                    scope = "Non-atomic UI observations. Verify the selected virtual CPU, test ID and counter separately." };
            }
            finally { Reader.Release(); }
        }
    }
}
#endif
