using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;

namespace SiemensMCPServer.Mcp
{
    internal sealed partial class HmiSession
    {
        private void ExportSourceBaseline(EngineeringPlan plan, string directory, bool after)
        {
            var id = plan.Before.TargetId;
            var input = PlcSourceFiles.Read(Path.Combine(plan.Directory, "candidate-files"));
            var scope = SourceScope.Parse(input.Language, input.Code);
            bool initial = plan.SourceBlock == null;
            if (!initial && (scope == null || scope.Name != plan.SourceBlock))
                throw new InvalidOperationException("Source scope no longer matches the preview.");
            if (scope == null || typeof(Project).Assembly.GetName().Version.Major != 16)
            {
                ExportEngineering(id, "", directory, true);
                return;
            }
            RequireOfflineIfPlc(id);
            var software = (PlcSoftware)FindPlcReference(id).Software;
            var pass = new ExportPass();
            var members = new List<string>();
            var skipped = new List<string>();
            PlcBlock? target = null;
            void Visit(PlcBlockGroup group, string prefix, int depth)
            {
                if (depth > 64 || members.Count + group.Blocks.Count + group.Groups.Count > 20000)
                    throw new InvalidOperationException("Block inventory exceeds inspection limits.");
                pass.CountEnumerations(2);
                foreach (var block in group.Blocks)
                {
                    string name = block.Name;
                    string key = prefix + Uri.EscapeDataString(name);
                    bool isSafety = SafetyGuard.IsSafetyObject(block, out _);
                    bool locked = block.IsKnowHowProtected || isSafety;
                    if (isSafety && string.Equals(name, scope.Name, StringComparison.OrdinalIgnoreCase))
                        SafetyGuard.RequireNotSafety(block, "plc_generate_source");
                    if (scope.CheckBlock(name, locked, depth != 0))
                    {
                        if (target != null) throw new InvalidOperationException("Multiple matching blocks.");
                        target = block;
                    }
                    if (locked) skipped.Add(key);
                    if (block != target) members.Add(key + ":" + block.GetType().Name + ":" + block.Number + ":" + locked);
                }
                foreach (var child in group.Groups)
                {
                    string path = prefix + Uri.EscapeDataString(child.Name) + "/";
                    members.Add(path);
                    if (members.Count > 20000) throw new InvalidOperationException("Block inventory exceeds inspection limits.");
                    Visit(child, path, depth + 1);
                }
            }
            Visit(software.BlockGroup, "", 0);
            var sources = software.ExternalSourceGroup.ExternalSources;
            pass.CountEnumerations(1);
            var names = sources.Select(s => s.Name).OrderBy(n => n,StringComparer.Ordinal).ToArray();
            if (names.Length > 20000 || names.Count(n => string.Equals(n,input.Name,StringComparison.OrdinalIgnoreCase)) != (after ? 1 : 0))
                throw new InvalidOperationException("External source identity changed.");
            if (target != null && (!(target is FC) || target.ProgrammingLanguage.ToString() != "SCL" || (!after && !target.IsConsistent)))
                throw new InvalidOperationException("Expected a readable, consistent root SCL function.");
            if (after && target == null) throw new InvalidOperationException("Generated function missing.");
            string inventory = SourceScope.InventoryHash(members,names.Where(n => !string.Equals(n,input.Name,StringComparison.OrdinalIgnoreCase)));
            if (!initial && (inventory != plan.SourceInventory ||
                ((!after || plan.SourceBlockNumber.HasValue) && target?.Number != plan.SourceBlockNumber)))
                throw new InvalidOperationException("Block or external source inventory changed. Inspect the project and preview again.");
            Directory.CreateDirectory(directory);
            var entries = new List<object>();
            if (target is FC fc)
            {
                if (!after)
                {
                    // Never suppress a failed native export or use a metadata-only target backup.
                    TransferNative.Export(fc, Path.Combine(directory,"target"));
                    pass.NativeExports++;
                    var xml = TransferFiles.Xml(NativeXmlValidation.Read(File.ReadAllBytes(Path.Combine(directory,"target","payload.xml"))));
                    if (!scope.MatchesInterface(xml))
                    {
                        if (!initial) throw new InvalidOperationException("Target interface changed since preview.");
                        // Move this pass's evidence outside the complete baseline.
                        Directory.Move(directory,directory + ".scope-check");
                        ExportEngineering(id, "", directory, true);
                        return;
                    }
                }
                else
                {
                    // V16 cannot export inconsistent, not-yet-compiled FCs as XML.
                    software.ExternalSourceGroup.GenerateSource(new IGenerateSource[] { fc },
                        new FileInfo(Path.Combine(directory,"readback.scl")),GenerateOptions.None);
                    pass.NativeExports++;
                    var actual = SourceScope.Parse("SCL",PlcInspectionFiles.Read(directory,"readback.scl").Text);
                    if (actual == null || actual.Signature != scope.Signature || actual.Body != scope.Body)
                        throw new InvalidOperationException("Generated SCL differs from the candidate. Transaction not committed.");
                }
                entries.Add(new { name = fc.Name, number = fc.Number, format = after ? "SCL" : "XML" });
            }
            members.Sort(StringComparer.Ordinal);
            skipped.Sort(StringComparer.Ordinal);
            File.WriteAllText(Path.Combine(directory,"export-index.json"),JsonSerializer.Serialize(new {
                format = "v16-single-fc-v1", targetId = id, block = scope.Name, members, externalSources = names,
                skippedProtected = skipped, entries, failures = Array.Empty<object>()
            }, JsonDefaults.Options),new UTF8Encoding(false));
            WriteMetrics(directory,pass,TransferFiles.Inventory(directory));
            if (initial)
            {
                plan.SourceBlock = scope.Name;
                plan.SourceBlockNumber = target?.Number;
                plan.SourceInventory = inventory;
            }
        }
    }
}
