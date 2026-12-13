using System.Text.Json;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed partial class MockSession
    {
        public object ReadPlcExtension(string operation, string kind, JsonElement arguments) => throw Unsupported();
        public object ReadProjectExtension(string operation, string kind, JsonElement arguments) => throw Unsupported();
        public object ReadUnifiedObject(string hmiId, string screenPath, string itemPath) => throw Unsupported();
        public object PreviewUnified(string hmiId, string screenPath, string itemPath, string expectedFingerprint, UnifiedEdit[] edits) => throw Unsupported();
        public object ApplyUnified(string planId, string candidateSha256) => throw Unsupported();
        public object ListTextLists(string hmiId) => throw Unsupported();
        public object Read(string hmiId, string listName) => throw Unsupported();
        public object Preview(string hmiId, string listName, string expectedFingerprint, TextEdit[] edits) => throw Unsupported();
        public object PreviewClassicTextStructure(string hmiId, string listName, string expectedFingerprint, ClassicTextListChange[] changes) => throw Unsupported();
        public object Apply(string planId, string candidateSha256) => throw Unsupported();
        public void ValidateCreation(EngineeringSnapshot state, string type, CreationArgument[] args) => throw Unsupported();
    }
}
