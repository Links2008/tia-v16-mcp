using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Extensions;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Mock
{
    internal sealed partial class MockSession
    {
        private sealed class MockDiagnostic
        {
            public string Severity { get; set; } = "Error";
            public string Target { get; set; } = "";
            public string Description { get; set; } = "";
            public string ErrorCode { get; set; } = "MOCK-STRUCTURE";
        }
        public object CompilePlc(string plcId) { RequirePlc(plcId); return CompileMock(plcId); }
        public object Compile(string hmiId) { RequireHmi(hmiId); return CompileMock(hmiId); }
        private object CompileMock(string target)
        {
            lock (stateGate)
            {
                Target(target); var elapsed = Stopwatch.StartNew(); var messages = new List<MockDiagnostic>();
                var resources = project.Resources.Where(r => r.TargetId == target).ToArray();
                if (target == "PLC_1")
                {
                    var symbols = new HashSet<string>(StringComparer.Ordinal);
                    try { foreach (var declaration in PlcSymbols()) symbols.Add(declaration.Symbol); }
                    catch (Exception ex) { messages.Add(new MockDiagnostic { Target = MockSamples.PlcTags, Description = ex.Message }); }
                    foreach (var resource in resources.Where(r => Parent(r.Path) == MockSamples.PlcBlocks))
                    {
                        try
                        {
                            if (resource.Format == "scl")
                            {
                                var parsed = MockProjectImports.Source(resource.Content);
                                if (parsed.Name != resource.Name || parsed.NativeType != resource.NativeType) throw new ArgumentException("SCL 声明与模拟资源身份不一致。");
                            }
                            else
                            {
                                var report = JsonSerializer.SerializeToElement(new LadV16Document(resource.Content).Inspect(), JsonDefaults.Options);
                                foreach (var network in report.GetProperty("networks").EnumerateArray())
                                {
                                    foreach (var unknown in network.GetProperty("unknownParts").EnumerateArray()) messages.Add(new MockDiagnostic { Target = resource.Path, ErrorCode = "MOCK-UNSUPPORTED", Description = "模拟校验不支持指令: " + unknown.GetString() });
                                    foreach (var symbol in network.GetProperty("symbols").EnumerateArray().Where(s => s.GetProperty("scope").GetString() == "GlobalVariable"))
                                    {
                                        string name = string.Join(".", symbol.GetProperty("components").EnumerateArray().Select(c => c.GetString()));
                                        if (!symbols.Contains(name)) messages.Add(new MockDiagnostic { Target = resource.Path, ErrorCode = "MOCK-SYMBOL", Description = "模拟 PLC 标签表未声明: " + name });
                                    }
                                }
                            }
                        }
                        catch (Exception ex) { messages.Add(new MockDiagnostic { Target = resource.Path, Description = ex.Message }); }
                    }
                }
                else ValidateHmi(resources, messages);
                int errors = messages.Count(m => m.Severity == "Error");
                var next = project.Copy(); bool flagsChanged = false;
                foreach (var resource in next.Resources.Where(r => r.TargetId == target))
                {
                    bool consistent = errors == 0; flagsChanged |= resource.IsConsistent != consistent; resource.IsConsistent = consistent;
                }
                if (flagsChanged) { next.Revision = checked(project.Revision + 1); next.Validate(); project = next; modified = true; }
                elapsed.Stop();
                var result = new { targetId = target, state = errors == 0 ? "Success" : "Error", errors, warnings = 0, messages, durationMilliseconds = elapsed.Elapsed.TotalMilliseconds,
                    simulation = true, nativeCompileVerified = false, executionVerified = false, validationScope = "模拟 XML/声明边界/绑定结构检查；未运行 Siemens 编译器，也不执行 SCL 或 PLC 扫描。" };
                RememberEvidence("compile",target,result);return result;
            }
        }
        private ComfortPlcSymbol[] PlcSymbols()
        {
            var result = new List<ComfortPlcSymbol>();
            foreach (var table in project.Resources.Where(r => r.TargetId == "PLC_1" && Parent(r.Path) == MockSamples.PlcTags))
            {
                foreach (var tag in XmlRoot(table).Descendants("SW.Tags.PlcTag"))
                {
                    string? name = tag.Element("AttributeList")?.Element("Name")?.Value;
                    string? type = tag.Element("AttributeList")?.Element("DataType")?.Value;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(type)) throw new ArgumentException("模拟 PLC 标签缺少名称或类型。");
                    result.Add(new ComfortPlcSymbol { Connection = "PLC_Connection", Symbol = name, DataType = type });
                }
            }
            if (result.Count > 10000 || result.GroupBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1)) throw new ArgumentException("模拟 PLC 标签重名或超过数量限制。");
            return result.ToArray();
        }
        private void ValidateHmi(MockProjectResource[] resources, List<MockDiagnostic> messages)
        {
            var panel = project.Panel;
            foreach (var resource in resources)
            {
                try { MockProjectImports.ValidateStoredResource(resource, panel); ComfortV16Package.ValidateProjectResource(resource.Content, panel.Width, panel.Height, simulateGroups: true); }
                catch (Exception ex) { messages.Add(new MockDiagnostic { Target = resource.Path, ErrorCode = "MOCK-HMI-STRUCTURE", Description = ex.Message }); }
            }
            try
            {
                MockProjectImports.ValidateScreenNumbers(resources);
                var validation = ComfortPackage.ValidateProjectBindings(new ComfortBindingInput { ResourceXml = resources.Select(r => r.Content).ToArray(), PlcSymbols = PlcSymbols() });
                foreach (string error in validation.Errors) messages.Add(new MockDiagnostic { Target = "HMI_1", ErrorCode = "MOCK-HMI-BINDING", Description = error });
                if(project.HmiInteractions!=null)MockHmiInteractionModel.Build(project,project.HmiInteractions);
            }
            catch (Exception ex) { messages.Add(new MockDiagnostic { Target = "HMI_1", Description = ex.Message }); }
        }
    }
}
