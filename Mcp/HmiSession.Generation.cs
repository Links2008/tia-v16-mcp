using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.Hmi.Screen;
using Siemens.Engineering.Hmi.Tag;
using SiemensMCPServer.Extensions;

namespace SiemensMCPServer.Mcp
{
    internal sealed partial class HmiSession
    {
        [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
        private sealed class NativeGenerationSpec
        {
            public NativeGenerationSpec() { }
            [JsonRequired] public ComfortGenerationResource[] Resources { get; set; } = Array.Empty<ComfortGenerationResource>();
            public ComfortPlcSymbol[] PlcSymbols { get; set; } = Array.Empty<ComfortPlcSymbol>();
            public string? Culture { get; set; }
        }

        public object PreviewHmiGeneration(string hmiId, string expectedContentVersion, string specificationJson)
        {
            if (typeof(Project).Assembly.GetName().Version.Major != 16)
                throw new NotSupportedException("原生画面生成当前使用 V16 经典 WinCC XML 模板。");
            if (specificationJson == null || Encoding.UTF8.GetByteCount(specificationJson) > 1024 * 1024)
                throw new ArgumentException("绘制规格必须是最多 1 MiB 的 JSON。");
            var spec = JsonSerializer.Deserialize<NativeGenerationSpec>(specificationJson, JsonDefaults.Options);
            if (spec?.Resources == null || spec.Resources.Length < 1 || spec.Resources.Length > 50 ||
                spec.Resources.Any(r => r == null || string.IsNullOrWhiteSpace(r.TemplatePath) || r.TemplatePath.Length > 4096))
                throw new ArgumentException("需要 1..50 个明确的同一目标 HMI 模板路径。");

            RequireProjectWrite();
            using (portal!.ExclusiveAccess("Preview classic WinCC screen generation"))
            {
                var target = FindClassicHmi(hmiId);
                if (ReadEngineering(hmiId, "").Fingerprint != expectedContentVersion)
                    throw new InvalidOperationException("当前 HMI 与读取结果不符，请重新读取根对象。");

                string directory = Path.Combine(artifactRoot, "hmi-generated", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var exports = new Dictionary<object, string>();
                var pass = new ExportPass();
                long sourceBytes = 0;
                string Export(object node)
                {
                    if (exports.TryGetValue(node, out string xml)) return xml;
                    string resourceDirectory = Path.Combine(directory, "exports", exports.Count.ToString("D5", CultureInfo.InvariantCulture));
                    TransferNative.Export(node, resourceDirectory);
                    pass.NativeExports++;
                    var files = new DirectoryInfo(resourceDirectory).GetFiles("*", SearchOption.AllDirectories);
                    if (files.Length != 1 || !string.Equals(files[0].Extension, ".xml", StringComparison.OrdinalIgnoreCase))
                        throw new NotSupportedException("生成模板和参与绑定检查的标签表需要单个原生 XML 文件。");
                    sourceBytes += files[0].Length;
                    if (sourceBytes > 16 * 1024 * 1024) throw new InvalidOperationException("目标画面及标签清单的原生导出超过 16 MiB。");
                    var bytes = File.ReadAllBytes(files[0].FullName);
                    pass.Remember(node, bytes);
                    using (var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, true))
                        xml = reader.ReadToEnd();
                    exports.Add(node, xml);
                    return xml;
                }

                var requests = new List<ComfortResourceSpec>();
                foreach (var request in spec.Resources)
                {
                    object template = ResolveEngineering(hmiId, request.TemplatePath);
                    string kind = template is Screen ? "screen" : template is TagTable ? "tagTable" :
                        throw new ArgumentException("绘制模板必须选择当前 HMI 的一个画面或标签表。");
                    requests.Add(request.WithTemplate(kind, Export(template)));
                }

                var screenFolder = target.ScreenFolder;
                var tagFolder = target.TagFolder;
                var screens = EnumerateScreens(screenFolder.Screens, screenFolder.Folders).Take(10001).ToArray();
                var tables = EnumerateTagTables(tagFolder.TagTables, tagFolder.Folders).Take(501).ToArray();
                if (screens.Length > 10000 || tables.Length > 500)
                    throw new InvalidOperationException("目标画面或标签表清单超过绘制预览上限。");
                string canvas = requests.FirstOrDefault(r => r.Kind == "screen")?.TemplateXml ?? Export(screens.FirstOrDefault() ??
                    throw new InvalidOperationException("目标 HMI 需要一个已有画面以读取画布尺寸。"));
                XElement screenAttributes = GenerationScreenAttributes(canvas);
                var inventory = new ComfortV16Target
                {
                    DeviceType = hmiId,
                    Width = (int)screenAttributes.Element("Width")!,
                    Height = (int)screenAttributes.Element("Height")!,
                    ExistingScreens = screens.Select(s => new ComfortV16ExistingScreen
                    {
                        Name = s.Name, Number = ReadScreenNumber(s, Export)
                    }).ToArray(),
                    ExistingTagTables = tables.Select(t => t.Name).ToArray(),
                    ExistingTagNames = tables.SelectMany(t => t.Tags.Cast<Tag>()).Select(t => t.Name).ToArray()
                };
                var generated = ComfortV16Package.Build(new ComfortV16BuildInput
                {
                    TemplateDeviceType = inventory.DeviceType, Target = inventory,
                    Package = new ComfortPackageSpec { Resources = requests.ToArray(), PlcSymbols = spec.PlcSymbols }
                }, tables.Select(Export).ToArray());

                string packageDirectory = Path.Combine(directory, "package");
                Directory.CreateDirectory(packageDirectory);
                var filesToWrite = generated.GetProperty("files").Deserialize<ComfortPackageFile[]>(JsonDefaults.Options)!;
                string previewCulture = ClassicXmlDocument.ResolveDrawingCulture(
                    spec.Culture,
                    project!.LanguageSettings.ActiveLanguages.Select(l => l.Culture.Name));
                var drawings = new List<object>();
                foreach (var file in filesToWrite)
                {
                    string filePath = TransferBundle.SafePath(packageDirectory, file.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                    File.WriteAllText(filePath, file.Content, new UTF8Encoding(false));
                    if (!file.Path.EndsWith("/payload.xml", StringComparison.Ordinal) ||
                        TransferFiles.Xml(file.Content).Root?.Element("Hmi.Screen.Screen") == null) continue;
                    var drawing = JsonSerializer.SerializeToElement(
                        new ClassicXmlDocument(file.Content).InspectDrawing(previewCulture, file.Sha256), JsonDefaults.Options);
                    string? svgPath = null;
                    if (drawing.GetProperty("previewAvailable").GetBoolean())
                    {
                        svgPath = Path.Combine(directory, "screen-" + drawings.Count.ToString("D3", CultureInfo.InvariantCulture) + ".svg");
                        File.WriteAllText(svgPath, drawing.GetProperty("svg").GetString()!, new UTF8Encoding(false));
                    }
                    drawings.Add(new { xmlPath = filePath, xmlSha256 = file.Sha256, svgPath, issueCounts = drawing.GetProperty("issueCounts") });
                }

                CheckProject();
                var preview = JsonSerializer.SerializeToElement(engineeringWorkflow!.Preview("bundle", hmiId, "", expectedContentVersion,
                    sourceDirectory: packageDirectory, overwrite: false, exportBefore: (_, baseline) =>
                        ExportEngineeringPass(hmiId, "", baseline, true, pass)), JsonDefaults.Options);
                return new
                {
                    planId = preview.GetProperty("planId"), candidateSha256 = preview.GetProperty("candidateSha256"),
                    target = inventory, previewCulture, drawingPreviews = drawings, validation = generated.GetProperty("validation"),
                    nativePreview = preview, sourceDirectory = packageDirectory, simulation = false, nativeTemplateExported = true,
                    nativeCompileVerified = false, plcSymbolsNativeVerified = false, projectChanged = false, projectSaved = false
                };
            }
        }

        private static XElement GenerationScreenAttributes(string xml) =>
            TransferFiles.Xml(xml).Root?.Element("Hmi.Screen.Screen")?.Element("AttributeList") ??
            throw new InvalidDataException("原生画面 XML 缺少画面属性。");

        private static IEnumerable<Screen> EnumerateScreens(ScreenComposition screens, ScreenUserFolderComposition folders) =>
            screens.Cast<Screen>().Concat(folders.Cast<ScreenUserFolder>().SelectMany(folder => EnumerateScreens(folder.Screens, folder.Folders)));

        private static IEnumerable<TagTable> EnumerateTagTables(TagTableComposition tables, TagUserFolderComposition folders) =>
            tables.Cast<TagTable>().Concat(folders.Cast<TagUserFolder>().SelectMany(folder => EnumerateTagTables(folder.TagTables, folder.Folders)));
        private static uint ReadScreenNumber(Screen screen, Func<object, string> exportFallback)
        {
            // 优先直接读取 Openness 原生 Screen.Number 属性，避免对几十上百张已有画面执行 N 次全量 XML 导出。
            try
            {
                var prop = screen.GetType().GetProperty("Number");
                if (prop != null && prop.GetIndexParameters().Length == 0)
                {
                    object? val = prop.GetValue(screen, null);
                    if (val != null) return Convert.ToUInt32(val, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            catch { }
            return (uint)GenerationScreenAttributes(exportFallback(screen)).Element("Number")!;
        }
    }
}
