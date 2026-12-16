using System;
using System.Text.Json.Serialization;

namespace SiemensMCPServer.Extensions
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16InspectInput
    {
        [JsonRequired] public string Xml { get; set; } = "";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16BuildInput
    {
        [JsonRequired] public string Xml { get; set; } = "";
        [JsonRequired] public string ExpectedSha256 { get; set; } = "";
        [JsonRequired] public string Name { get; set; } = "";
        [JsonRequired] public int Number { get; set; }
        public LadDeclaration[] Declarations { get; set; } = Array.Empty<LadDeclaration>();
        public bool IncludeInspection { get; set; } = true;
        [JsonRequired] public LadV16NetworkChange[] Networks { get; set; } = Array.Empty<LadV16NetworkChange>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16EditInput
    {
        public LadDeclaration[] Declarations { get; set; } = Array.Empty<LadDeclaration>();
        public bool IncludeInspection { get; set; } = true;
        [JsonRequired] public string Xml { get; set; } = "";
        [JsonRequired] public string ExpectedSha256 { get; set; } = "";
        [JsonRequired] public LadV16NetworkChange[] Networks { get; set; } = Array.Empty<LadV16NetworkChange>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16NetworkChange
    {
        public LadIndex[] Indices { get; set; } = Array.Empty<LadIndex>();
        public LadText[] Texts { get; set; } = Array.Empty<LadText>();
        [JsonRequired] public string NetworkId { get; set; } = "";
        public LadV16SymbolChange[] Symbols { get; set; } = Array.Empty<LadV16SymbolChange>();
        public LadV16ConstantChange[] Constants { get; set; } = Array.Empty<LadV16ConstantChange>();
        public LadV16InstanceChange[] Instances { get; set; } = Array.Empty<LadV16InstanceChange>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadIndex
    {
        [JsonRequired] public string AccessUid { get; set; } = "";
        [JsonRequired] public int Component { get; set; }
        [JsonRequired] public int Dimension { get; set; }
        [JsonRequired] public int ExpectedValue { get; set; }
        [JsonRequired] public int Value { get; set; }
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadText
    {
        [JsonRequired] public string Field { get; set; } = "";
        [JsonRequired] public string Culture { get; set; } = "";
        [JsonRequired] public string ExpectedText { get; set; } = "";
        [JsonRequired] public string Text { get; set; } = "";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadDeclaration
    {
        [JsonRequired] public string Action { get; set; } = "";
        [JsonRequired] public string Section { get; set; } = "";
        [JsonRequired] public string Name { get; set; } = "";
        public string DataType { get; set; } = "";
        public string ExpectedDataType { get; set; } = "";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16SymbolChange
    {
        [JsonRequired] public string AccessUid { get; set; } = "";
        [JsonRequired] public string[] ExpectedComponents { get; set; } = Array.Empty<string>();
        [JsonRequired] public string[] Components { get; set; } = Array.Empty<string>();
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16ConstantChange
    {
        [JsonRequired] public string AccessUid { get; set; } = "";
        [JsonRequired] public string ExpectedValue { get; set; } = "";
        [JsonRequired] public string Value { get; set; } = "";
    }
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class LadV16InstanceChange
    {
        [JsonRequired] public string PartUid { get; set; } = "";
        [JsonRequired] public string[] ExpectedComponents { get; set; } = Array.Empty<string>();
        [JsonRequired] public string[] Components { get; set; } = Array.Empty<string>();
    }
}
