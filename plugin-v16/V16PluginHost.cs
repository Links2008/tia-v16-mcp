using System;
using System.IO;
using System.Reflection;

namespace SiemensMCPServer.Mcp
{
    // Isolate the plugin's binding redirects from the Windows PowerShell host.
    public sealed class V16PluginEntry : MarshalByRefObject
    {
        public int Start(string apiDirectory, string[] args)
        {
            if (args == null || args.Length < 1 || args.Length > 2 || args[0] != "--tia-version=V16" ||
                (args.Length == 2 && args[1] != "--allow-writes"))
                throw new ArgumentException("Expected V16 native options only.");
            if (!Path.IsPathRooted(apiDirectory) || !apiDirectory.EndsWith(@"\PublicAPI\V16", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Expected the installed V16 PublicAPI directory.");
            Environment.SetEnvironmentVariable("SIEMENS_MCP_V16_API_DIRECTORY", apiDirectory);
            // Resolve both APIs in the isolated AppDomain before loading the server.
            var files = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "Siemens.Engineering", "Siemens.Engineering.Hmi" })
            {
                string file = Path.Combine(apiDirectory, name + ".dll");
                var identity = AssemblyName.GetAssemblyName(file);
                if (identity.Name != name || identity.Version.Major != 16 ||
                    BitConverter.ToString(identity.GetPublicKeyToken()) != "D2-9E-C8-9B-AC-04-8F-84")
                    throw new InvalidDataException("Unexpected V16 assembly: " + name);
                files.Add(identity.FullName, file);
            }
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                string file;
                return files.TryGetValue(e.Name, out file) ? Assembly.LoadFrom(file) : null;
            };
            foreach (string file in files.Values) Assembly.LoadFrom(file);
            return AppDomain.CurrentDomain.ExecuteAssembly(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SiemensMCPServer.Mcp.exe"), args);
        }
    }
}
