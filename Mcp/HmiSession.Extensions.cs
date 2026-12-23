using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mcp
{
    internal sealed partial class HmiSession
    {
        private readonly ExtensionPlanStore extensionPlans = new ExtensionPlanStore();
        public object PreviewExtension(string module, string operation, string targetId, string path, string fingerprint, JsonElement arguments)
        {
            RequireProjectWrite();
            var manager = features as ExtensionManager ?? throw new InvalidOperationException("Extension manager is unavailable.");
            var descriptor = manager.Operation(module, operation);
            if (!descriptor.Preview || descriptor.Route == "local" || descriptor.Route == "internal") throw new ArgumentException("This operation has no host preview route.");
            object preview;
            switch (descriptor.Route)
            {
                case "projectTexts":
                    if (module != "project" || targetId != "project" || path != "") throw new ArgumentException("Project-text previews require module=project, targetId=project and an empty path.");
                    preview = projectTranslationWorkflow!.Preview(fingerprint, ExtensionWire.Parse<ProjectTranslationEdits>(arguments));
                    break;
                case "classicXml":
                    RequireWriteTarget(path);
                    JsonElement generated = default;
                    preview = classicXmlWorkflow!.PreviewTransformed(targetId, path, fingerprint,
                        xml => { generated = manager.Execute(module, operation, new { snapshot = xml, arguments }); return generated.GetProperty("candidateXml").GetString()!; },
                        new Func<object>(() => new { module, operation, arguments, changes = generated.GetProperty("changes") }));
                    break;
                case "unifiedObject":
                    string screen = arguments.GetProperty("screenPath").GetString()!, item = arguments.GetProperty("itemPath").GetString()!;
                    if (path != screen) throw new ArgumentException("For Unified object previews, path must match arguments.screenPath.");
                    RequireWriteTarget(screen, item);
                    preview = unifiedWorkflow!.PreviewTransformed(targetId, screen, item, fingerprint,
                        state => ExtensionWire.Parse<UnifiedObjectState>(manager.Execute(module, operation, new { snapshot = state, arguments }).GetProperty("state")), new { module, operation, arguments });
                    break;
                case "plcSource":
                    FindPlcReference(targetId); RequireOfflineIfPlc(targetId);
                    if (path != "") throw new ArgumentException("PLC source generation requires an empty root path.");
                    if (!arguments.TryGetProperty("allowBlockReplacement", out var replacementScope) || replacementScope.ValueKind != JsonValueKind.True)
                        throw new ArgumentException("PLC source extensions require explicit allowBlockReplacement=true in the caller's arguments.");
                    var source = ExtensionWire.Parse<PlcSourceInput>(manager.Execute(module, operation, new { arguments }).GetProperty("source"));
                    SafetyGuard.RequireNotSafetySource(source.Code, "preview_extension:plcSource");
                    foreach (string declared in PlcSourceFiles.ExtractDeclaredNames(source.Code))
                        RequireWriteTarget("", declared);
                    string directory = Path.Combine(artifactRoot, "plc-source-candidates", Guid.NewGuid().ToString("N"));
                    PlcSourceFiles.Write(directory, source);
                    preview = PreviewPlc("source", targetId, "", fingerprint, null, "", null, directory, true);
                    break;
                default: throw new ArgumentException("Unsupported host route.");
            }
            var native = JsonSerializer.SerializeToElement(preview, JsonDefaults.Options);
            string id = native.GetProperty("planId").GetString()!, hash = native.GetProperty("candidateSha256").GetString()!;
            extensionPlans.Prune((pendingId, binding) => binding.Route == "classicXml" ? classicXmlWorkflow!.ContainsPlan(pendingId)
                : binding.Route == "unifiedObject" ? unifiedWorkflow!.ContainsPlan(pendingId)
                : binding.Route == "plcSource" ? engineeringWorkflow!.ContainsPlan(pendingId)
                : binding.Route == "projectTexts" && projectTranslationWorkflow!.ContainsPlan(pendingId));
            extensionPlans.Add(id, new ExtensionPlanBinding { Module = module, Generation = manager.Generation(module), Route = descriptor.Route, Hash = hash,
                ExpiresUtc = native.GetProperty("expiresUtc").GetDateTime() });
            return new { planId = id, candidateSha256 = hash, extension = manager.Identity(module), operation, nativePreview = native, projectSaved = false };
        }
        public object ApplyExtension(string id, string hash)
        {
            RequireProjectWrite();
            var manager = features as ExtensionManager ?? throw new InvalidOperationException("Extension manager is unavailable.");
            var plan = extensionPlans.Take(id, hash, manager.Generation);
            switch (plan.Route)
            {
                case "projectTexts": return projectTranslationWorkflow!.Apply(id, hash);
                case "classicXml": return ApplyClassicXml(id, hash);
                case "unifiedObject": return ApplyUnified(id, hash);
                case "plcSource": return ApplyEngineeringPlan(id, hash);
                default: throw new InvalidOperationException("Unknown extension plan route.");
            }
        }
    }
}
