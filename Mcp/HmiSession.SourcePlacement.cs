using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Siemens.Engineering;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Types;

namespace SiemensMCPServer.Mcp
{
    internal sealed partial class HmiSession : ISourcePlacementSession
    {
        public object PreviewPlacedSource(string plcId, string fingerprint, string name, string language, string code,
            bool allowBlockReplacement, bool replaceExistingSource, bool cleanupSourceAfterGenerate, string targetGroup)
        {
            if (typeof(Project).Assembly.GetName().Version.Major != 16)
                throw new NotSupportedException("Source placement requires V16.");
            var placement = SourcePlacement.Create(language, code, replaceExistingSource, cleanupSourceAfterGenerate, targetGroup);
            return PreviewSourceCore(plcId, fingerprint, name, language, code, allowBlockReplacement, placement);
        }

        private static object ValidatePlacement(EngineeringPlan plan, PlcSoftware software, PlcSourceInput input)
        {
            var options = plan.Placement!;
            if (!options.Matches(input.Code)) throw new InvalidOperationException("Reviewed source changed.");
            var old = software.ExternalSourceGroup.ExternalSources.Find(input.Name);
            if ((old != null) != options.ReplaceExistingSource || old != null && old.Name != input.Name)
                throw new InvalidOperationException("Use replaceExistingSource only for an existing exact source name.");
            if (old != null)
            {
                // V16 exposes only Name. Retain the native identity on the owning STA, never serialize the handle.
                if (plan.OriginalSource == null) plan.OriginalSource = old;
                else if (!old.Equals(plan.OriginalSource)) throw new InvalidOperationException("External source identity changed.");
            }
            int count = 0;
            bool exists = false;
            void Check(string name, string group, object item, bool locked, bool consistent)
            {
                if (++count > 20000) throw new InvalidOperationException("Too many PLC objects.");
                if (!string.Equals(name, options.Name, StringComparison.OrdinalIgnoreCase)) return;
                SafetyGuard.RequireNotSafety(item, "plc_source_placement");
                if (exists || name != options.Name || group != options.TargetGroup || item.GetType().Name != options.Kind ||
                    locked || !consistent || item is PlcBlock block && options.Kind != "GlobalDB" && block.ProgrammingLanguage.ToString() != "SCL")
                    throw new InvalidOperationException("Target is protected, inconsistent, ambiguous, in another group or a different type.");
                exists = true;
            }
            string Child(string parent,string name)
            {
                if (++count > 20000 || name.Contains('/') || parent.Length > 4096) throw new InvalidOperationException("Unsafe group hierarchy.");
                return parent.Length == 0 ? name : parent + "/" + name;
            }
            void Blocks(PlcBlockGroup group,string path,int depth)
            {
                if (depth>64) throw new InvalidOperationException("Group nesting exceeds the inspection limit.");
                foreach (var b in group.Blocks) Check(b.Name,path,b,b.IsKnowHowProtected,b.IsConsistent);
                foreach (var g in group.Groups) Blocks(g,Child(path,g.Name),depth+1);
            }
            void Types(PlcTypeGroup group,string path,int depth)
            {
                if (depth>64) throw new InvalidOperationException("Group nesting exceeds the inspection limit.");
                foreach (var t in group.Types) Check(t.Name,path,t,t.IsKnowHowProtected,t.IsConsistent);
                foreach (var g in group.Groups) Types(g,Child(path,g.Name),depth+1);
            }
            if (options.Kind=="PlcStruct") Types(software.TypeGroup,"",0);
            else Blocks(software.BlockGroup,"",0);
            return new { input.Name, input.Language, input.Code, input.AllowBlockReplacement, options, targetExists = exists,
                externalSourceExists = old!=null, previousSourceContentReadable = false, createsMissingGroups = options.TargetGroup.Length>0 };
        }

        // V16 generates into the group of an existing same-name declaration. Reserve a new
        // declaration only inside the transaction. Never delete or move an existing block.
        private static void ReserveDeclaration(SourcePlacement o, string directory, PlcBlockGroup blocks, PlcTypeGroup types)
        {
            bool udt = o.Kind=="PlcStruct";
            var attrs = new XElement("AttributeList");
            var node = new XElement((udt ? "SW.Types." : "SW.Blocks.") + o.Kind,new XAttribute("ID","0"),attrs);
            if (udt)
            {
                XNamespace ns="http://www.siemens.com/automation/Openness/SW/Interface/v4";
                attrs.Add(new XElement("Interface",new XElement(ns+"Sections",new XElement(ns+"Section",
                    new XAttribute("Name","None"), new XElement(ns+"Member", new XAttribute("Name","Placeholder"),new XAttribute("Datatype","Bool"))))));
            }
            else
            {
                attrs.Add(new XElement("AutoNumber","true"),new XElement("MemoryLayout","Optimized"),
                    new XElement("ProgrammingLanguage",o.Kind=="GlobalDB" ? "DB" : "SCL"));
                if (o.Kind!="GlobalDB") node.Add(new XElement("ObjectList",new XElement("SW.Blocks.CompileUnit",
                    new XAttribute("ID","1"),new XAttribute("CompositionName","CompileUnits"),
                    new XElement("AttributeList",new XElement("NetworkSource"),new XElement("ProgrammingLanguage","SCL")))));
            }
            attrs.Add(new XElement("Name",o.Name));
            var path=new FileInfo(Path.Combine(directory,"reservation.xml"));
            new XDocument(new XElement("Document",new XElement("Engineering",new XAttribute("version","V16")),node)).Save(path.FullName);
            if (udt) types.Types.Import(path,ImportOptions.None);
            else blocks.Blocks.Import(path,ImportOptions.None);
        }

        private static object ApplyPlacement(EngineeringPlan plan, PlcSoftware software, PlcSourceInput input, string directory)
        {
            var o=plan.Placement!;
            PlcBlockGroup blocks=software.BlockGroup;
            PlcTypeGroup types=software.TypeGroup;
            bool udt=o.Kind=="PlcStruct";
            if (o.TargetGroup.Length!=0)
            {
                foreach (var segment in o.TargetGroup.Split('/'))
                {
                    if (udt) types=types.Groups.Find(segment) ?? types.Groups.Create(segment);
                    else blocks=blocks.Groups.Find(segment) ?? blocks.Groups.Create(segment);
                    if ((udt ? types.Name : blocks.Name)!=segment) throw new InvalidOperationException("Group name differs from the reviewed path.");
                }
                if (udt ? types.Types.Find(o.Name)==null : blocks.Blocks.Find(o.Name)==null)
                    ReserveDeclaration(o,plan.Directory,blocks,types);
            }
            var sources=software.ExternalSourceGroup.ExternalSources;
            if (o.ReplaceExistingSource) ((PlcExternalSource)plan.OriginalSource!).Delete();
            var native=sources.CreateFromFile(input.Name,Path.Combine(directory,input.FileName));
            if (native.Name!=input.Name) throw new InvalidOperationException("Source name changed.");
            var generated=native.GenerateBlocksFromSource(GenerateBlockOption.None);
            foreach (var g in generated) SafetyGuard.RequireNotSafety(g, "plc_source_placement");
            object target=udt ? (object)types.Types.Find(o.Name) : blocks.Blocks.Find(o.Name);
            SafetyGuard.RequireNotSafety(target, "plc_source_placement");
            if (generated.Count!=1 || !(target is IGenerateSource readable) || target.GetType().Name!=o.Kind ||
                !generated.First().Equals(target)) throw new InvalidOperationException("Unexpected generated object or destination.");
            var after=Directory.CreateDirectory(Path.Combine(plan.Directory,"after-export"));
            software.ExternalSourceGroup.GenerateSource(new[]{readable},new FileInfo(Path.Combine(after.FullName,input.FileName)),GenerateOptions.None);
            var readback=PlcInspectionFiles.Read(after.FullName,input.FileName);
            if (!o.Matches(readback.Text)) throw new InvalidOperationException("Native source changed beyond whitespace or line comments. Transaction not committed.");
            if (o.CleanupSourceAfterGenerate) native.Delete();
            var retained=sources.Find(input.Name);
            if (o.CleanupSourceAfterGenerate ? retained!=null : !native.Equals(retained))
                throw new InvalidOperationException("Unexpected external source after generation.");
            return new { sourceName=input.Name, generated=new[]{new { nativeType=target.GetType().FullName, name=o.Name }},
                o.TargetGroup, sourceRetained=retained!=null, sourceReplaced=o.ReplaceExistingSource,
                readback.FileSha256, projectSaved=false, compileRequired=true };
        }

        /// <summary>
        /// SourcePlacement 精准单目标基线：通过原生 Find O(1) 定位目标分组与目标对象，存在时仅导出该 1 个对象
        /// （支持 DB Reinit 风险分析与防并发改动），彻底消除 PreviewPlacedSource 退化为 2 次全 PLC 导出。
        /// </summary>
        private void ExportPlacedTargetBaseline(EngineeringPlan plan, string directory)
        {
            var o = plan.Placement!;
            var input = PlcSourceFiles.Read(Path.Combine(plan.Directory, "candidate-files"));
            var software = (PlcSoftware)FindPlcReference(plan.Before.TargetId).Software;
            Directory.CreateDirectory(directory);

            bool udt = o.Kind == "PlcStruct";
            bool groupExists = true;
            object? existing = null;
            if (udt)
            {
                PlcTypeGroup grp = software.TypeGroup;
                if (o.TargetGroup.Length > 0)
                {
                    foreach (string seg in o.TargetGroup.Split('/'))
                    {
                        var next = grp.Groups.Find(seg);
                        if (next == null) { groupExists = false; break; }
                        grp = next;
                    }
                }
                if (groupExists) existing = grp.Types.Find(o.Name);
            }
            else
            {
                PlcBlockGroup grp = software.BlockGroup;
                if (o.TargetGroup.Length > 0)
                {
                    foreach (string seg in o.TargetGroup.Split('/'))
                    {
                        var next = grp.Groups.Find(seg);
                        if (next == null) { groupExists = false; break; }
                        grp = next;
                    }
                }
                if (groupExists) existing = grp.Blocks.Find(o.Name);
            }

            bool exportedXml = false;
            if (existing != null && TransferNative.ExportMethod(existing) != null)
            {
                TransferNative.Export(existing, Path.Combine(directory, "target"));
                exportedXml = true;
            }
            bool extSourceExists = software.ExternalSourceGroup.ExternalSources.Find(input.Name) != null;
            File.WriteAllText(Path.Combine(directory, "placement-baseline.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    format = "v16-placement-single-v1",
                    targetId = plan.Before.TargetId,
                    kind = o.Kind,
                    name = o.Name,
                    targetGroup = o.TargetGroup,
                    groupExists,
                    targetExists = existing != null,
                    exportedXml,
                    externalSourceName = input.Name,
                    externalSourceExists = extSourceExists
                }, JsonDefaults.Options), new System.Text.UTF8Encoding(false));
        }
    }
}
