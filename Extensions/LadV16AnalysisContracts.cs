using System;
using System.Linq;
using System.Text.Json.Serialization;
using SiemensMCPServer.Analysis;

namespace SiemensMCPServer.Extensions
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal class LadV16Symbol
    {
        public string Scope { get; set; } = "GlobalVariable";
        [JsonRequired] public string[] Components { get; set; } = Array.Empty<string>();
        internal void Validate()
        {
            if (Scope != "GlobalVariable" && Scope != "LocalVariable" || Components == null || Components.Length == 0 || Components.Length > 32)
                throw new ArgumentException("符号需要 GlobalVariable/LocalVariable 和 1..32 个原生名称分段。");
            foreach (string value in Components) LadV16Document.Name(value);
        }
        internal string Key(string owner) => Scope + "\n" + (Scope == "LocalVariable" ? owner : "") + "\n" + string.Join("\u001f", Components);
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16Sample : LadV16Symbol { [JsonRequired] public bool Value { get; set; } }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16DiagnosticInput
    {
        [JsonRequired] public string Xml { get; set; } = "";
        [JsonRequired] public string ExpectedSha256 { get; set; } = "";
        [JsonRequired] public LadV16Symbol Target { get; set; } = null!;
        public LadV16Sample[] Snapshot { get; set; } = Array.Empty<LadV16Sample>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16TraceInput
    {
        [JsonRequired] public string Xml { get; set; } = "";
        [JsonRequired] public string ExpectedSha256 { get; set; } = "";
        [JsonRequired] public LadV16Symbol Target { get; set; } = null!;
        public int MaxDepth { get; set; } = 4;
        public int MaxItems { get; set; } = 100;
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16BlockInput
    {
        [JsonRequired] public string Id { get; set; } = "";
        [JsonRequired] public string Xml { get; set; } = "";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16ImpactInput
    {
        [JsonRequired] public string ControllerId { get; set; } = "";
        [JsonRequired] public LadV16BlockInput[] Before { get; set; } = Array.Empty<LadV16BlockInput>();
        [JsonRequired] public LadV16BlockInput[] After { get; set; } = Array.Empty<LadV16BlockInput>();
        public HmiAnalysisInput? Hmi { get; set; }
        public int Offset { get; set; }
        public int MaxItems { get; set; } = 100;
    }
}
