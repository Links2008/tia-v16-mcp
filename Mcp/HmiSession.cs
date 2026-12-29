using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.Hmi;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mcp
{
    // All methods run on the runtime's single STA thread. No UI objects are required.
    internal sealed partial class HmiSession : IHmiSession, ITextListBackend, ITextListStagingEvidence, IUnifiedBackend, IEngineeringBackend, IClassicResourceBackend, IHmiGenerationSession
    {
        private TiaPortal? portal;
        private bool ownsPortal;
        private Project? project;
        private string? projectPath;
        private IList<HmiReference> hmis = new List<HmiReference>();
        private List<SoftwareReference>? cachedSoftwareCatalog;
        private Project? cachedSoftwareCatalogProject;
        private TextListWorkflow? workflow;
        private UnifiedEditWorkflow? unifiedWorkflow;
        private EngineeringWorkflow? engineeringWorkflow;
        private ClassicXmlWorkflow? classicXmlWorkflow;
        private ProjectTranslationWorkflow? projectTranslationWorkflow;
        private readonly string artifactRoot;
        private readonly IFeatureEngine features;
        private readonly Func<SafeguardSettings> safeguards;
        private int? processId;
        private string? attachmentResource;
        private object? textListImportStaging;
        private NativeStagingReport? textListExportStaging;
        public object? TextListImportStaging => textListImportStaging;
        public object? TextListExportStaging => textListExportStaging;

        public HmiSession(string artifactRoot, IFeatureEngine features, Func<SafeguardSettings>? safeguards = null) { this.artifactRoot = artifactRoot; this.features = features; this.safeguards = safeguards ?? (() => new SafeguardSettings()); }

        public object ListProcesses()
        {
            return TiaPortal.GetProcesses().Select(p => new { processId = p.Id, projectPath = p.ProjectPath?.FullName }).ToArray();
        }

        public object ApiCapabilities() { return UnifiedNative.ApiCapabilities(); }

        public object ListScreens(string hmiId)
        {
            object software = FindUnifiedSoftware(hmiId);
            return new { hmiId, family = "unified", screens = UnifiedNative.Screens(software).Select(s => new { screenPath = s.Path, name = s.Name }).ToArray() };
        }

        public object ListScreenItems(string hmiId, string screenPath)
        {
            object screen = UnifiedNative.FindScreen(FindUnifiedSoftware(hmiId), screenPath);
            return new { hmiId, screenPath, items = UnifiedNative.Items(screen).Select(i => new { itemPath = i.Path, name = i.Name, nativeType = i.Native.GetType().FullName }).ToArray() };
        }

        public object ReadUnifiedObject(string hmiId, string screenPath, string itemPath)
        {
            var state = ReadUnified(hmiId, screenPath, itemPath);
            return new { fingerprint = state.Fingerprint, state };
        }

        public UnifiedObjectState ReadUnified(string hmiId, string screenPath, string itemPath)
        {
            object target = UnifiedNative.FindObject(FindUnifiedSoftware(hmiId), screenPath, itemPath);
            return UnifiedNative.Read(target, hmiId, screenPath, itemPath);
        }

        public object PreviewUnified(string hmiId, string screenPath, string itemPath, string expectedFingerprint, UnifiedEdit[] edits)
        {
            RequireWriteTarget(screenPath, itemPath);
            return unifiedWorkflow!.Preview(hmiId, screenPath, itemPath, expectedFingerprint, edits);
        }

        public object ApplyUnified(string planId, string candidateSha256)
        {
            RequireProjectWrite();
            return unifiedWorkflow!.Apply(planId, candidateSha256);
        }

        public void WriteUnified(UnifiedObjectState before, UnifiedObjectState candidate)
        {
            RequireWriteTarget(before.ScreenPath, before.ItemPath);
            using (var exclusive = portal!.ExclusiveAccess("Codex Unified screen edit"))
            {
                RequireWriteTarget(before.ScreenPath, before.ItemPath);
                object native = UnifiedNative.FindObject(FindUnifiedSoftware(before.HmiId), before.ScreenPath, before.ItemPath);
                var current = UnifiedNative.Read(native, before.HmiId, before.ScreenPath, before.ItemPath);
                if (current.Fingerprint != before.Fingerprint) throw new InvalidOperationException("Unified object changed since preview. Read it again.");
                using (var transaction = exclusive.Transaction(project!, "Edit Unified screen object"))
                {
                    UnifiedNative.WriteChanged(native, current, candidate);
                    var readback = UnifiedNative.Read(native, before.HmiId, before.ScreenPath, before.ItemPath);
                    if (readback.Fingerprint != candidate.Fingerprint) throw new InvalidOperationException("Unified native readback differs from the preview. The transaction was not committed.");
                    if (exclusive.IsCancellationRequested || !transaction.CanCommit) throw new InvalidOperationException("Unified transaction cancelled or cannot commit.");
                    transaction.CommitOnDispose();
                }
            }
        }

        public object Attach(int pid, string expectedProjectPath)
        {
            if (ownsPortal) throw new InvalidOperationException("Save and detach the background project before attaching to another process.");
            if (string.IsNullOrWhiteSpace(expectedProjectPath) || !Path.IsPathRooted(expectedProjectPath))
                throw new ArgumentException("Supply the absolute project path returned by tia_list_processes.");
            string expected = Path.GetFullPath(expectedProjectPath);
            safeguards().RequireProject(expected);
            var selected = TiaPortal.GetProcesses().SingleOrDefault(p => p.Id == pid);
            if (selected == null || selected.ProjectPath == null || !SamePath(selected.ProjectPath.FullName, expected))
                throw new InvalidOperationException("Process ID and expected project path do not match a running project.");
            Dispose();
            try
            {
                attachmentResource = ResourceOwnership.Current.Begin("User-owned TIA Portal attachment", attached: true);
                ResourceOwnership.Current.Bind(attachmentResource, pid);
                ResourceOwnership.Current.Barrier(attachmentResource, "User-owned TIA may contain unsaved or uncertain engineering work. This is a report-only attachment; never terminate it.");
                portal = selected.Attach();
                if (portal.Projects.Count != 1) throw new InvalidOperationException("Exactly one open project is required.");
                project = portal.Projects[0];
                if (project.Path == null || !SamePath(project.Path.FullName, expected))
                    throw new InvalidOperationException("The project changed during attach.");
                projectPath = expected; processId = pid;
                hmis = HmiCatalog.Discover(project, includeUnified: true);
                ResetWorkflows();
                return Status();
            }
            catch { Dispose(); throw; }
        }

        public object Status()
        {
            if (project != null) CheckProject();
            return new { attached = project != null, processId, projectPath, projectModified = project?.IsModified,
                projectReadOnly = projectPath != null && safeguards().IsReadOnlyProject(projectPath),
                textListWorkflow = workflow?.Status(),
                softwareOwnership = project == null ? "not-attached" : ownsPortal ? "session-owned" : "attached-user-owned",
                nativeApplicationLaunchedByThisSession = ownsPortal, closeNativeApplicationOnDispose = ownsPortal,
                plcTargets = project == null ? Array.Empty<object>() : SoftwareCatalog.Discover(project).Where(s => s.Family == "plc")
                    .Select(s => (object)new { plcId = s.Id, label = s.Label, name = s.Software.Name }).ToArray(),
                hmis = hmis.Select(h => new { hmiId = h.Id, label = h.Label, name = h.Software.Name, family = h.Family,
                    capabilities = new { textListEditing = h.Family == "classic" || UnifiedTextListNative.Supports(h.Software.GetType()),
                        engineeringObjectTools = true,
                        unifiedScreenEditing = h.Family == "unified" && UnifiedNative.CanInspect(h.Software) } }).ToArray() };
        }

        public object ListTextLists(string hmiId)
        {
            var reference = FindReference(hmiId);
            if (reference.Family == "unified") return new { hmiId, family = "unified", textLists = UnifiedTextListNative.Names(reference.Software) };
            dynamic target = FindClassicHmi(hmiId);
            var names = new List<string>();
            foreach (dynamic list in target.TextLists) names.Add((string)list.Name);
            return new { hmiId, textLists = names.OrderBy(n => n, StringComparer.Ordinal).ToArray() };
        }

        public object Read(string hmiId, string listName)
        {
            var document = TextListDocuments.Parse(ReadTextList(hmiId, listName));
            return new { hmiId, listName, fingerprint = document.Fingerprint, values = document.Read(), nativeImportScope = document.NativeImportScope,
                structure = (document as TextListDocument)?.Structure(), nativeExport = document is TextListDocument ? textListExportStaging : null,
                activeProjectCultures = project!.LanguageSettings.ActiveLanguages.Select(l => l.Culture.Name).ToArray() };
        }

        public object Preview(string hmiId, string listName, string expectedFingerprint, TextEdit[] edits)
        {
            RequireWriteTarget("", listName);
            return workflow!.Preview(hmiId, listName, expectedFingerprint, edits);
        }

        public object Apply(string planId, string candidateSha256)
        {
            RequireProjectWrite();
            return workflow!.Apply(planId, candidateSha256);
        }

        public object PreviewClassicTextStructure(string hmiId, string listName, string expectedFingerprint, ClassicTextListChange[] changes)
        {
            RequireWriteTarget("", listName);
            FindClassicHmi(hmiId);
            TextListDocument.RequireNativeStructureSupport(typeof(Project).Assembly.GetName().Version, changes);
            return workflow!.PreviewStructure(hmiId, listName, expectedFingerprint, changes, project!.LanguageSettings.ActiveLanguages.Select(l => l.Culture.Name).ToArray());
        }

        public string ReadTextList(string hmiId, string listName)
        {
            var reference = FindReference(hmiId);
            if (reference.Family == "unified") return UnifiedTextListNative.Export(reference.Software, listName, artifactRoot);
            dynamic list = FindTextList(hmiId, listName);
            string evidence = Path.Combine(artifactRoot, "text-list-exports", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(evidence);
            using var stage = NativeXmlStage.Create("export.xml");
            textListExportStaging = stage.Report; stage.Report.EvidenceDirectory = evidence;
            try
            {
                stage.Report.State = "export-dispatched"; stage.Report.NativeDispatched = true;
                list.Export(new FileInfo(stage.Report.NativePath), ExportOptions.WithDefaults);
                stage.Report.NativeCallReturned = true;
                byte[] bytes = stage.Read(); File.WriteAllBytes(Path.Combine(evidence, "native.xml"), bytes);
                stage.Report.State = "export-returned";
                return NativeXmlValidation.Read(bytes);
            }
            catch (Exception ex) { stage.Report.State = "export-unverified"; stage.Report.Error = ex.GetBaseException().Message; throw; }
            finally { stage.Dispose(); File.WriteAllText(Path.Combine(evidence, "staging.json"), System.Text.Json.JsonSerializer.Serialize(stage.Report, JsonDefaults.Options), new UTF8Encoding(false)); }
        }

        public void ImportTextList(string hmiId, string listName, string expectedFingerprint, string candidateXml)
        {
            RequireWriteTarget("", listName);
            if (FindReference(hmiId).Family == "unified")
            {
                ImportUnifiedTextList(hmiId, listName, expectedFingerprint, candidateXml);
                return;
            }
            var target = FindClassicHmi(hmiId);
            var candidate = new TextListDocument(candidateXml);
            if (candidate.Name != listName) throw new InvalidOperationException("Candidate text-list name does not match the target.");
            byte[] candidateBytes = new UTF8Encoding(false, true).GetBytes(candidateXml);
            string profile = NativeXmlValidation.ClassicProfile(typeof(Project).Assembly.GetName().Version);
            var preflight = NativeXmlValidation.Analyze(candidateBytes, profile, profile.Length != 0);
            textListImportStaging = new NativeStagingReport { State = preflight.CanPublish ? "staging-preparation; not-dispatched" : "preflight-failed", Preflight = preflight };
            preflight.RequirePassed();
            string evidence = Path.Combine(artifactRoot, "text-list-imports", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(evidence);
            using var stage = NativeXmlStage.Create("import.xml");
            textListImportStaging = stage.Report; stage.Report.EvidenceDirectory = evidence;
            try
            {
                stage.Write(candidateBytes, profile, profile.Length != 0);
                using (var exclusive = portal!.ExclusiveAccess("Codex HMI text-list edit"))
                {
                    CheckProject();
                    TextListWorkflow.RequireFingerprint(new TextListDocument(ReadTextList(hmiId, listName)), expectedFingerprint);
                    using (var transaction = exclusive.Transaction(project!, "Update HMI text list " + listName))
                    {
                        dynamic native = target;
                        stage.Verify(candidateBytes); stage.Report.NativeDispatched = true; stage.Report.State = "import-dispatched";
                        native.TextLists.Import(new FileInfo(stage.Report.NativePath), ImportOptions.Override);
                        stage.Report.NativeCallReturned = true;
                        var readback = new TextListDocument(ReadTextList(hmiId, listName));
                        if (readback.Fingerprint != candidate.Fingerprint)
                            throw new InvalidOperationException("Native import readback differs from the preview. The transaction was not committed.");
                        if (exclusive.IsCancellationRequested || !transaction.CanCommit)
                            throw new InvalidOperationException("Native transaction was cancelled or cannot commit.");
                        transaction.CommitOnDispose();
                    }
                }
                stage.Report.State = "committed-native-readback-matched";
            }
            catch (Exception ex) { stage.Report.State = stage.Report.NativeDispatched ? "native-outcome-needs-inspection" : "not-dispatched"; stage.Report.Error = ex.GetBaseException().Message; throw; }
            finally { stage.Dispose(); File.WriteAllText(Path.Combine(evidence, "staging.json"), System.Text.Json.JsonSerializer.Serialize(stage.Report, JsonDefaults.Options), new UTF8Encoding(false)); }
        }

        private void ImportUnifiedTextList(string hmiId, string listName, string expectedFingerprint, string snapshot)
        {
            var candidate = new UnifiedTextListDocument(snapshot);
            if (candidate.Name != listName) throw new InvalidOperationException("Candidate Unified list does not match the target.");
            using (var exclusive = portal!.ExclusiveAccess("Codex Unified text-list edit"))
            {
                CheckProject();
                object software = FindUnifiedSoftware(hmiId);
                var before = new UnifiedTextListDocument(ReadTextList(hmiId, listName));
                TextListWorkflow.RequireFingerprint(before, expectedFingerprint);
                if (before.Bundle.Configuration != candidate.Bundle.Configuration) throw new InvalidOperationException("Unified list configuration cannot be changed by this text-only workflow.");
                using (var transaction = exclusive.Transaction(project!, "Edit Unified text-list translations"))
                {
                    UnifiedTextListNative.Import(software, candidate, artifactRoot);
                    var readback = new UnifiedTextListDocument(ReadTextList(hmiId, listName));
                    if (readback.Fingerprint != candidate.Fingerprint) throw new InvalidOperationException("Unified paired-YAML native readback differs from the preview. The transaction was not committed.");
                    if (exclusive.IsCancellationRequested || !transaction.CanCommit) throw new InvalidOperationException("Unified transaction cancelled or cannot commit.");
                    transaction.CommitOnDispose();
                }
            }
        }

        public object Compile(string hmiId)
        {
            RequireProjectWrite();
            using (var exclusive = portal!.ExclusiveAccess("Codex HMI compile"))
            {
                var reference = FindReference(hmiId);
                var selection = CompileServiceResolver.Resolve(reference.Software, reference.Id, reference.Family == "unified",
                    CompileService, () => reference.CompileOwners);
                if (selection.OwnerFallback)
                {
                    // A native device compiler can include sibling PLC software. Keep
                    // the PLC offline policy even when compilation starts at an HMI.
                    foreach (var plc in SoftwareCatalog.Discover(project!).Where(s => s.Family == "plc"
                        && (s.Id == selection.Scope.Path || s.Id.StartsWith(selection.Scope.Path + "/", StringComparison.Ordinal))))
                        PlcPolicy.RequireOffline(OnlineStateOf(plc));
                }
                return CompileSelected(hmiId, selection, projectPath, processId);
            }
        }
        private static ICompilable CompileService(object target) => (target as IEngineeringServiceProvider)?.GetService<ICompilable>();
        private object CompileSoftware(string targetId, Siemens.Engineering.HW.Software target)
        {
            return CompileSelected(targetId, CompileServiceResolver.Resolve(target, targetId, false, CompileService, () => Array.Empty<CompileScope>()), projectPath, processId);
        }
        private object CompileSelected(string targetId, CompileSelection<ICompilable> selected, string? projectPath = null, int? processId = null)
        {
            CompilerResult result = selected.Service.Compile();
            var rows = new CompileMessages();
            AddMessages(result.Messages, rows);
            var messages = rows.Ordered();
            bool modified = project != null && project.IsModified;
            return new { targetId, projectPath, processId, projectModified = modified,
                saveRequiredBeforeDetach = ownsPortal && modified, toolVersion = AppRelease.Identity(typeof(HmiSession).Assembly), downloadPerformed = false, state = result.State.ToString(), errors = result.ErrorCount, warnings = result.WarningCount,
                diagnostics = rows.Important(), recoveryActions = rows.RecoveryActions(), messages, messagesTruncated = rows.Count > messages.Length, totalMessages = rows.Count, projectSaved = false,
                compileScope = new { kind = selected.Scope.Kind, path = selected.Scope.Path, nativeType = selected.Scope.Target.GetType().FullName,
                    ownerFallback = selected.OwnerFallback, includesOwningScope = selected.OwnerFallback } };
        }

        private static void AddMessages(IEnumerable<CompilerResultMessage> source, CompileMessages destination, string parentOwner = "")
        {
            foreach (var message in source)
            {
                var state = message.State.ToString();
                var description = message.Description;
                string owner = !string.IsNullOrWhiteSpace(message.Path) ? message.Path : parentOwner;
                int? lineNumber = PlcSourceVelocity.TryExtractCompilerLine(description);
                destination.Add(state, new { state, description, path = message.Path, owner, line = lineNumber, message.ErrorCount, message.WarningCount },
                    !string.IsNullOrWhiteSpace(description), description);
                string nextOwner = !string.IsNullOrWhiteSpace(message.Path)
                    ? message.Path
                    : (!string.IsNullOrWhiteSpace(description) && message.Messages.Count > 0 ? description : parentOwner);
                AddMessages(message.Messages, destination, nextOwner);
            }
        }

        public object Save(string expectedProjectPath)
        {
            RequireProjectWrite();
            if (!SamePath(expectedProjectPath, projectPath!)) throw new InvalidOperationException("Expected project path does not match the attached project.");
            using (var exclusive = portal!.ExclusiveAccess("Codex save project"))
            {
                RequireProjectWrite();
                project!.Save();
            }
            return new { projectPath, processId, projectSaved = true, downloadPerformed = false, toolVersion = AppRelease.Identity(typeof(HmiSession).Assembly) };
        }

        public object Archive(string expectedProjectPath)
        {
            CheckProject();
            RequireExpectedPath(expectedProjectPath);
            string directory = Path.Combine(artifactRoot, "project-archives", Guid.NewGuid().ToString("N"));
            string fileName = "project-backup.z" + Path.GetExtension(projectPath!).Substring(1);
            using (var exclusive = portal!.ExclusiveAccess("Codex archive saved project"))
            {
                CheckProject();
                if (project!.IsModified) throw new InvalidOperationException("Project has unsaved changes. Save within the user's authorization before archiving.");
                Directory.CreateDirectory(directory);
                // Reuse private physical short-directory ownership for binary output;
                // no XML read/write/validation is involved. Packaged Windows TEMP
                // can itself exceed V15.1's 143-character archive limit.
                using (var staging = NativeXmlStage.Create(fileName, maximumPath: 143))
                {
                    project.Archive(new DirectoryInfo(staging.NativeDirectory), fileName, ProjectArchivationMode.Compressed);
                    File.Move(staging.Report.NativePath, Path.Combine(directory, fileName));
                }
            }
            string path = Path.Combine(directory, fileName);
            if (!File.Exists(path)) throw new IOException("Siemens did not create the expected project archive: " + path);
            string hash;
            using (var stream = File.OpenRead(path))
            using (var sha = System.Security.Cryptography.SHA256.Create())
                hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            return new { projectPath, archivePath = path, sha256 = hash, bytes = new FileInfo(path).Length, projectSaved = false,
                scope = "Native compressed archive of the saved project; no save or project-location change." };
        }

        public object Reopen(string expectedProjectPath)
        {
            RequireProjectWrite();
            RequireExpectedPath(expectedProjectPath);
            string expected = projectPath!;
            using (var exclusive = portal!.ExclusiveAccess("Codex reopen saved project"))
            {
                RequireProjectWrite();
                if (project!.IsModified) throw new InvalidOperationException("Project has unsaved changes. Reopen refuses to discard them; save within the user's authorization first.");
                if (!File.Exists(expected)) throw new FileNotFoundException("The saved project file is missing.", expected);
                try
                {
                    // Invalidate every preview before closing, even if reopening fails.
                    workflow = null; unifiedWorkflow = null; engineeringWorkflow = null; classicXmlWorkflow = null; projectTranslationWorkflow = null; extensionPlans.Clear();
                    project.Close();
                    project = null;
                    if (portal.Projects.Count != 0) throw new InvalidOperationException("Another project is open; the saved project was not reopened.");
                    project = portal.Projects.Open(new FileInfo(expected));
                    CheckProject();
                    hmis = HmiCatalog.Discover(project, includeUnified: true);
                    ResetWorkflows();
                }
                catch
                {
                    // 若是后台私有无头 TIA 实例，彻底释放避免 ownsPortal 悬空锁死后续 Attach/Create/Retrieve；
                    // 若是附着的用户前台 TIA 实例，保持进程存活供人工核查后重新附着。
                    if (ownsPortal) Dispose();
                    else { project = null; projectPath = null; processId = null; hmis = new List<HmiReference>(); }
                    throw;
                }
            }
            return new { projectReopened = true, status = Status() };
        }

        private void RequireExpectedPath(string expectedProjectPath)
        {
            if (string.IsNullOrWhiteSpace(expectedProjectPath) || !Path.IsPathRooted(expectedProjectPath) || !SamePath(expectedProjectPath, projectPath!))
                throw new InvalidOperationException("Expected absolute project path does not match the attached project.");
        }

        private void InvalidateSoftwareCatalog()
        {
            cachedSoftwareCatalog = null;
            cachedSoftwareCatalogProject = null;
        }

        private List<SoftwareReference> DiscoverSoftwareCached(bool forceRefresh = false)
        {
            CheckProject();
            if (!forceRefresh && cachedSoftwareCatalog != null && ReferenceEquals(cachedSoftwareCatalogProject, project))
                return cachedSoftwareCatalog;
            cachedSoftwareCatalog = SoftwareCatalog.Discover(project!).ToList();
            cachedSoftwareCatalogProject = project;
            return cachedSoftwareCatalog;
        }

        private void ResetWorkflows()
        {
            InvalidateSoftwareCatalog();
            ClearContextCache();
            string sessionRoot = Path.Combine(artifactRoot, Guid.NewGuid().ToString("N"));
            workflow = new TextListWorkflow(this, Path.Combine(sessionRoot, "classic"), features, safeguards, identity: () => new {
                projectPath, processId, apiVersion = typeof(Project).Assembly.GetName().Version?.ToString(),
                toolVersion = AppRelease.Identity(typeof(HmiSession).Assembly), projectModifiedAtPreview = project?.IsModified },
                nativeValidation: bytes => {
                    Version api = typeof(Project).Assembly.GetName().Version;
                    string profile = NativeXmlValidation.ClassicProfile(api);
                    return NativeXmlValidation.Analyze(bytes, profile, profile.Length != 0);
                });
            unifiedWorkflow = new UnifiedEditWorkflow(this, Path.Combine(sessionRoot, "unified"), features, safeguards);
            engineeringWorkflow = new EngineeringWorkflow(this, Path.Combine(sessionRoot, "engineering"), safeguards);
            classicXmlWorkflow = new ClassicXmlWorkflow(this, Path.Combine(sessionRoot, "comfort-xml"), features, safeguards);
            projectTranslationWorkflow = new ProjectTranslationWorkflow(this, Path.Combine(sessionRoot, "project-texts"), features, safeguards);
            extensionPlans.Clear();
        }

        public void InvalidatePreviews() { if (project != null) ResetWorkflows(); else extensionPlans.Clear(); }

        private HmiReference FindReference(string hmiId)
        {
            CheckProject();
            // Rediscover to avoid trusting a cached device reference after a project edit.
            hmis = HmiCatalog.Discover(project!, includeUnified: true);
            var reference = hmis.SingleOrDefault(h => h.Id == hmiId);
            if (reference == null) throw new InvalidOperationException("HMI ID is not present in the attached project.");
            return reference;
        }

        private HmiTarget FindClassicHmi(string hmiId)
        {
            var reference = FindReference(hmiId);
            if (reference.Family != "classic") throw new NotSupportedException("This is a Unified HMI. The installed API has no supported classic XML text-list route. Use API capabilities and the Unified tools.");
            return reference.Target;
        }

        private object FindUnifiedSoftware(string hmiId)
        {
            var reference = FindReference(hmiId);
            if (reference.Family != "unified") throw new NotSupportedException("This operation requires a Unified HMI.");
            return reference.Software;
        }

        private object FindTextList(string hmiId, string listName)
        {
            dynamic target = FindClassicHmi(hmiId);
            object? match = null;
            foreach (dynamic list in target.TextLists)
                if (string.Equals((string)list.Name, listName, StringComparison.Ordinal))
                {
                    if (match != null) throw new InvalidOperationException("Ambiguous text-list name.");
                    match = list;
                }
            return match ?? throw new InvalidOperationException("Text list does not exist: " + listName);
        }

        private void CheckProject()
        {
            if (projectPath != null) safeguards().RequireProject(projectPath);
            if (portal == null || project == null || projectPath == null) throw new InvalidOperationException("Attach to a project first.");
            if (portal.Projects.Count != 1 || !portal.Projects[0].Equals(project) || project.Path == null || !SamePath(project.Path.FullName, projectPath))
                throw new InvalidOperationException("The attached project changed. Reattach before continuing.");
        }
        private void RequireProjectWrite()
        {
            CheckProject();
            safeguards().RequireProjectWrite(projectPath);
        }
        private void RequireWriteTarget(string? targetPath, string? objectName = null, string? explicitGroup = null)
        {
            CheckProject();
            safeguards().RequireWriteTarget(projectPath, targetPath, objectName, explicitGroup);
        }
        private static bool SamePath(string left, string right) { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }

        public void Dispose()
        {
            // Siemens disposes a portal created here, and only detaches from existing instances.
            ownsPortal = false;
            InvalidateSoftwareCatalog();
            ClearContextCache();
            workflow = null; unifiedWorkflow = null; engineeringWorkflow = null; classicXmlWorkflow = null; projectTranslationWorkflow = null; extensionPlans.Clear(); hmis = new List<HmiReference>(); project = null; projectPath = null; processId = null;
            if (portal != null) { portal.Dispose(); portal = null; }
            if (attachmentResource != null) { ResourceOwnership.Current.ReleaseAttachment(attachmentResource); attachmentResource = null; }
        }
    }
}
