using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SiemensMCPServer.Mcp
{
    internal interface ICoupledScenarioSession
    {
        object VerifyCoupledScenarios(string plcId,string hmiId,string path,string expectedContentVersion,string scenariosJson);
    }
    internal interface IHmiInteractionSession
    {
        object ReadHmiInteractions(string hmiId);
        object PreviewHmiInteractions(string hmiId,string expectedContentVersion,string programJson,bool replaceExisting);
        object ApplyHmiInteractions(string planId,string candidateSha256);
        object VerifyHmiScenarios(string hmiId,string expectedContentVersion,string scenariosJson);
    }
    internal interface IHmiGenerationSession
    {
        object PreviewHmiGeneration(string hmiId,string expectedContentVersion,string specificationJson);
    }
    internal interface IScenarioSession
    {
        object VerifyScenarios(string plcId,string path,string expectedContentVersion,string scenariosJson);
    }
    internal interface IHandoverSession
    {
        object ExportHandover(string expectedProjectPath);
        object VerifyHandover(string archivePath, string expectedArchiveSha256, bool compareCurrentProject);
    }
    // 原生和模拟后端共享工具契约，具体运行环境由宿主显式选择。
    internal interface IMcpRuntime : IDisposable
    {
        Task<object> ListExtensions(CancellationToken token);
        Task<object> ReloadExtensions(string module, CancellationToken token);
        Task<object> ReadExtension(string module, string operation, string argumentsJson, CancellationToken token);
        Task<object> PreviewExtension(string module, string operation, string targetId, string path, string fingerprint, string argumentsJson, CancellationToken token);
        Task<object> Versions(CancellationToken token);
        Task<object> PrepareClassicBundle(string sourceDirectory, string[] categories, ClassicFolderName[] folderNames, CancellationToken token, bool repairXmlDeclaration = false, string targetVersion = "V15.1", string[]? selectedTextLists = null);
        Task<object> SelectVersion(string version, CancellationToken token);
        Task<object> Invoke(Func<IHmiSession, object> operation, CancellationToken token, bool writes = false, [CallerMemberName] string operationName = "");
        Task<object> Detach(CancellationToken token);
    }

    internal interface IHmiSession : IDisposable
    {
        void InvalidatePreviews();
        object PreviewExtension(string module, string operation, string targetId, string path, string fingerprint, JsonElement arguments);
        object ApplyExtension(string id, string hash);
        object ReadPlcExtension(string operation, string kind, JsonElement arguments);
        object ReadProjectExtension(string operation, string kind, JsonElement arguments);
        object ListProcesses();
        object ApiCapabilities();
        object ListScreens(string hmiId);
        object ListScreenItems(string hmiId, string screenPath);
        object ReadUnifiedObject(string hmiId, string screenPath, string itemPath);
        object PreviewUnified(string hmiId, string screenPath, string itemPath, string expectedFingerprint, UnifiedEdit[] edits);
        object ApplyUnified(string planId, string candidateSha256);
        object ReadEngineeringObject(string hmiId, string path);
        object ExportEngineeringObject(string hmiId, string path);
        object PreviewEngineering(string action, string hmiId, string path, string fingerprint, EngineeringEdit[]? edits, string nativeType, CreationArgument[]? arguments, string sourceDirectory, bool overwrite);
        object ApplyEngineeringPlan(string planId, string candidateSha256);
        object PreviewEngineeringBatch(EngineeringBatchItem[] items);
        object ReadClassicXml(string hmiId, string path);
        object PreviewClassicXml(string hmiId, string path, string fingerprint, ClassicXmlEdit[] edits);
        object PreviewClassicBehaviors(string hmiId, string path, string fingerprint, ClassicBehaviorChange[] changes);
        object ApplyClassicXml(string planId, string candidateSha256);
        object ListPlcs();
        object ReadPlcObject(string plcId, string path);
        object ReadPlcResource(string plcId, string path);
        object ExportPlcObjects(string plcId, string path);
        object PreviewPlc(string action, string plcId, string path, string fingerprint, EngineeringEdit[]? edits, string nativeType, CreationArgument[]? arguments, string sourceDirectory, bool overwrite);
        object PreviewPlcXmlImport(string plcId, string path, string fingerprint, string candidateXml, bool overwrite);
        object PreviewPlcSource(string plcId, string fingerprint, string name, string language, string code, bool allowBlockReplacement);
        object CompilePlc(string plcId);
        object Attach(int processId, string expectedProjectPath);
        object Status();
        object ListTextLists(string hmiId);
        object Read(string hmiId, string listName);
        object Preview(string hmiId, string listName, string expectedFingerprint, TextEdit[] edits);
        object PreviewClassicTextStructure(string hmiId, string listName, string expectedFingerprint, ClassicTextListChange[] changes);
        object Apply(string planId, string candidateSha256);
        object Compile(string hmiId);
        object Save(string expectedProjectPath);
        object Archive(string expectedProjectPath);
        object Reopen(string expectedProjectPath);
    }
}
