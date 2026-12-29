using System;
using System.Linq;
using System.Text.Json;
using SiemensMCPServer.Mcp;

namespace SiemensMCPServer.Extensions
{
    internal static class FeatureOperations
    {
        private static ExtensionOperation Op(string name, string description, string route, bool preview, object schema, string snapshotKind = "") => new ExtensionOperation {
            Name = name, Description = description, Route = route, Preview = preview, InputSchema = LadV16Cpu.IsGenerator(name) ? LadV16Cpu.WithTarget(ExtensionWire.Json(schema)) : ExtensionWire.Json(schema), SnapshotKind = snapshotKind
        };
        // Build the large, immutable schemas once per process, only for modules actually used.
        private static readonly Lazy<ExtensionOperation[]> Project = new Lazy<ExtensionOperation[]>(() => BuildCatalog("project"));
        private static readonly Lazy<ExtensionOperation[]> Comfort = new Lazy<ExtensionOperation[]>(() => BuildCatalog("comfort"));
        private static readonly Lazy<ExtensionOperation[]> Unified = new Lazy<ExtensionOperation[]>(() => BuildCatalog("unified"));
        private static readonly Lazy<ExtensionOperation[]> Plc = new Lazy<ExtensionOperation[]>(() => BuildCatalog("plc"));
        private static ExtensionOperation[] Catalog(string module)
        {
            switch (module)
            {
                case "project": return Project.Value;
                case "comfort": return Comfort.Value;
                case "unified": return Unified.Value;
                case "plc": return Plc.Value;
                default: throw new ArgumentException("Unknown bundled extension module.");
            }
        }
        public static ExtensionOperation[] Describe(string module) => Catalog(module).Select(op => op.Copy()).ToArray();
        private static ExtensionOperation[] BuildCatalog(string module)
        {
            object xmlSchema = new { type = "object", required = new[] { "xml", "editable" }, properties = new { xml = new { type = "string" }, editable = new { type = "boolean" } } };
            switch (module)
            {
                case "project": return new[] {
                    Op("read_translation_units", "Extract native project-text comments/descriptions/captions by language, category and object path, with exact selections, missing-translation filtering and snapshot fingerprints. Existing active language pairs only; no automatic translation.", "projectRead", false, ProjectTranslationOperations.Schema(false), "projectTexts"),
                    Op("edit_project_texts", "Preview exact existing translation updates in native User Texts schema 1.3; preserves IDs, metadata, substitutions and other rows. Source updates require explicit opt-in. Requires host 0.12.0+; native import and full text-snapshot readback use the projectTexts route.", "projectTexts", true, ProjectTranslationOperations.Schema(true)),
                    Op("list_project_languages", "List already-active project cultures and editing/reference language flags. Requires the exact attached project path; never activates a language.", "projectRead", false, ProjectTextOperations.Schema("list_project_languages"), "projectLanguages"),
                    Op("read_project_texts", "Export native project texts for two explicit active cultures to retained XLSX, then read bounded cells/sheets. Fresh export per call; includes headers/metadata, with no translation-column inference or import.", "projectRead", false, ProjectTextOperations.Schema("read_project_texts"), "projectTexts"),
                    Op("find_in_project_texts", "Export project-text XLSX and search decoded cells/cached formula values for literal text. Includes hidden sheets, headers and metadata. Never evaluates formulas, opens external links, edits or imports the workbook.", "projectRead", false, ProjectTextOperations.Schema("find_in_project_texts"), "projectTexts"),
                    Op("list_libraries", "List the attached project library and already-open global libraries with exact IDs and bounded metadata. Does not open, upgrade or save libraries.", "projectRead", false, LibraryInspectionOperations.Schema(false), "libraryCatalog"),
                    Op("browse_library", "Browse one returned library/path: folders, types, versions or master-copy content descriptions. Read-only metadata; no instance creation, dependency traversal or library updates.", "projectRead", false, LibraryInspectionOperations.Schema(true), "libraryCatalog") };
                case "comfort": return new[] {
                    Op("inspect_template_v16", "检查 V16 经典 HMI 画面/标签表模板和来源声明；不连接博途，设备真实性与原生验收仍待确认。", "local", false, ComfortV16Package.Schema("inspect_template_v16")),
                    Op("build_screen_package_v16", "根据 V16 原生模板生成新的精智屏画面和变量包；检查版本、尺寸、名称编号冲突及绑定。仅返回候选内容，不导入、不编译。", "local", false, ComfortV16Package.Schema("build_screen_package_v16")),
                    Op("analyze_script_triggers", "Inventory supplied classic VBScript call candidates, literal tag dependencies and native Script/VBScript event links with acquisition metadata and exact source hashes/locators. Reports configured-handler pressure and unproven reconciliation/clear paths; never executes scripts or establishes scheduler/deployed runtime behavior.", "local", false, SiemensMCPServer.Analysis.HmiScriptAnalysis.Schema()),
                    Op("import_controller_declarations", "Import read-only Rockwell L5X or PLCopen XML declarations with source hashes; inspect paged symbols, types and members. No manually built symbol list, native import or network/controller access.", "local", false, HmiAnalysisOperations.Schema("import_controller_declarations")),
                    Op("analyze_hmi_references", "Trace supplied project classic HMI resources through screen/control/event/animation tag links into mapped controller declarations. Reports exact source paths, missing/ambiguous/opaque references and hashes. Large export folders use the companion analysis command.", "local", false, HmiAnalysisOperations.Schema("analyze_hmi_references")),
                    Op("validate_hmi_bindings", "Validate HMI bindings against imported controller scopes/members/types/array bounds/aliases and explicit connection mappings. Static declaration evidence only; native connection partners and runtime are not established.", "local", false, HmiAnalysisOperations.Schema("validate_hmi_bindings")),
                    Op("reference_impact", "Report affected HMI objects for proposed tag/connection/binding/controller-symbol changes against an expected analysis hash; follows aliases and nested members. Does not edit or apply changes.", "local", false, HmiAnalysisOperations.Schema("reference_impact")),
                    Op("inspect_behaviors", "Inspect bounded exported event/animation prototypes and exact external Owner/Control link targets, with owner-subtree paging. Supplied XML only; native acceptance remains separate.", "local", false, BehaviorSchema(false)),
                    Op("inspect_references", "Inspect exported classic LinkList references, exact symbolic names and owning controls. Native-ID and unsupported roles are inspection-only; supplied XML only, with bounded pages and exact owner/type filters.", "local", false, ReferenceSchema(false)),
                    Op("rebind_references", "Change exact existing symbolic Tag, ControllerTag and Connection names with per-link fingerprints and old values. Preserves native quoting verbatim; does not verify target existence/types or rewrite scripts. Requires host 0.10.4+ native-reference contract.", "classicXml", true, ReferenceSchema(true), "classicReferences"),
                    Op("inspect_screen_items", "Inspect exact exported classic screen control prototypes, fingerprints and existing destination containers. Reports clone eligibility and standalone removal references; supplied XML only.", "local", false, ScreenItemSchema(false)),
                    Op("change_screen_items", "Clone/remove exported classic controls or groups within one screen. Requires explicit names for all copied controls, remaps native IDs and guards retained references. Uses host 0.10.4+ native-reference contract.", "classicXml", true, ScreenItemSchema(true), "classicReferences"),
                    Op("inspect_screen_texts", "Inspect/filter bounded multilingual classic screen text runs, retaining exact field fingerprints, cultures, run indexes and formatting. Supplied XML only; dynamic or unknown markup is inspection-only.", "local", false, ScreenTextSchema(false)),
                    Op("edit_screen_texts", "Edit exact static text runs or existing empty slots in classic screen captions, including multiple styled runs. Requires host 0.10.4+ native-reference and whitespace-preserving readback.", "classicXml", true, ScreenTextSchema(true), "classicReferences"),
                    Op("inspect_screen_layout", "Inspect bounded stored geometry of classic XML screen items and return exact selection paths/bounds. Supplied XML only; no attachment or native acceptance claim.", "local", false, LayoutSchema(false)),
                    Op("inspect_screen_drawing", "Inspect a supplied classic screen XML with nested groups, ordered/filterable layers, and optional explicit PNG/JPEG attachments. Returns an inert SVG preview and bounded drawing diagnostics.", "local", false, DrawingSchema()),
                    Op("arrange_screen_items", "Move, align, distribute equal gaps, resize or grid selected classic screen items. Grid preserves sizes, checks canvas bounds and fixed obstacles, and can choose fitting columns automatically. Uses exact selections and resource fingerprint.", "classicXml", true, LayoutSchema(true), "classicReferences"),
                    Op("build_screen_package", "Build a sidecar-free classic screen/tag import bundle from native XML prototypes and a supplied PLC symbol manifest. Offline only; writes no files and does not establish native acceptance.", "local", false, ComfortPackage.Schema(true)),
                    Op("validate_package_bindings", "Check screen-to-HMI-tag references and symbolic PLC connection/type declarations in supplied XML. Offline only; no native connection partner verification.", "local", false, ComfortPackage.Schema(false)),
                    Op("validate_native_text_list", "Validate original XML declaration/encoding/BOM bytes and V15.1 or V16 classic TextLists metadata. Set targetVersion explicitly. This operation does not import or compile.", "local", false, ClassicTextListValidation.Schema("validate_native_text_list")),
                    Op("validate_text_list_delta", "Validate the exact reviewed text-list addition/update/removal plan, baseline/candidate hashes and all unselected/default/language content. Optional explicit blank-other-new-translations policy and supplied native export readback comparison. Offline only.", "local", false, ClassicTextListValidation.Schema("validate_text_list_delta")),
                    Op("validate_text_list_bindings", "Validate exact exported screen LinkList/TextList bindings against an explicit list inventory and optional expected control/link paths. Compare a supplied unchanged screen in full. Never infer canonical versus _1 names; no runtime/script lookup.", "local", false, ClassicTextListEvidence.Schema(false)),
                    Op("validate_text_list_workflow", "Build a source/candidate/readback and native apply/compile/save evidence receipt for exact project/PID/HMI/list identities. Compare compile diagnostics with an optional baseline; missing stages remain not-run. Validates caller-supplied evidence only; never performs or retries native jobs.", "local", false, ClassicTextListEvidence.Schema(true)),
                    Op("inspect_xml", "Inspect supplied classic XML without attaching to TIA.", "local", false, xmlSchema),
                    Op("edit_xml", "Edit existing scalar XML fields in the selected native resource.", "classicXml", true, new { type = "object", required = new[] { "edits" }, properties = new { edits = new { type = "array", items = new { type = "object", required = new[] { "xPath", "expectedValue", "newValue" }, properties = new { xPath = new { type = "string" }, expectedValue = new { type = "string" }, newValue = new { type = "string" } } } } } }, "classicReferences"),
                    Op("change_behaviors", "Clone/remove frozen native event/animation prototypes. Clone owner types must match; explicit same-type Owner/Control maps may retarget external native links. Combined removals guard retained references; scalar edits preserve identity metadata.", "classicXml", true, BehaviorSchema(true), "classicReferences"),
                    Op("edit_text_list", "Transform supplied classic text-list translations, preserving literal CR/LF text. Requires host 0.14.1+.", "internalText", true, new { type = "object" }, "literalTextV1"),
                    Op("change_text_list", "Transform supplied classic text-list structure, preserving literal CR/LF text. Requires host 0.14.1+.", "internalText", true, new { type = "object" }, "literalTextV1") };
                case "unified": return new[] {
                    Op("edit_object", "Edit supported static fields/captions of a selected Unified screen/item. arguments: screenPath, itemPath, edits.", "unifiedObject", true, new { type = "object", required = new[] { "screenPath", "itemPath", "edits" } }),
                    Op("edit_text_list", "Transform a supplied paired-YAML text-list document.", "internal", true, new { type = "object" }) };
                case "plc": return new[] {
                    Op("trace_lad_v16", "只读追踪所提供 V16 LAD 块的符号读写位置和保守依赖，返回未知区域；不依赖 V16 原生交叉引用服务。", "local", false, LadV16AnalysisOperations.Schema("trace_lad_v16")),
                    Op("diagnose_lad_v16", "依据指纹匹配的 V16 LAD 和显式布尔采样解释常开/常闭、串并联条件；缺项、锁存、多写入与未知指令单独报告，不执行 PLC 扫描。", "local", false, LadV16AnalysisOperations.Schema("diagnose_lad_v16")),
                    Op("change_impact_lad_v16", "只读比较两版 LAD 块，追踪已知依赖及所提供的 HMI 静态绑定，给出尚未执行的复测建议；不证明运行安全或完整工程覆盖。", "local", false, LadV16AnalysisOperations.Schema("change_impact_lad_v16")),
                    Op("static_cross_references_v16", "Read-only V16 export cross references for LAD, SCL, PLC tags, DB, UDT and classic HMI. Supply resources with deviceId/path/xml. Explicit mappings join HMI connections to PLCs. No live access.", "local", false, LadV16CrossReferences.Schema()),
                    Op("xref_session_v16", "Stateful read-only sharded/incremental V16 cross-reference index for large projects (10 MiB+ / hundreds of blocks). Actions: create, ingest, ingest_chunk, cancel_upload, remove, query, impact (BFS caller/callee/HMI impact graph), summary (multi-writers & unresolved calls), close. Pure in-memory, no filesystem or live access.", "local", false, LadV16CrossReferenceSession.Schema()),
                    Op("production_safety_audit_v16", "生产级只读静态安全门禁：检测多写冲突、Slice 位片写覆盖、安全块边界、孤儿置位、S7-GRAPH 死步、绝对地址硬编码、缺失网络标题与 HMI 绑定断链，可选输出可打印 HTML 验收报告。", "local", false, LadV16ProductionAudit.Schema()),
                    Op("plan_plcsim_v16", "规划原机或 V4.4 独立逻辑回归，检查双目标静态约束。", "local", false, LadV16Cpu.SimulationSchema("plan_plcsim_v16")),
                    Op("diagnose_plcsim_v16", "按固件、阶段和真实报错分类仿真失败原因。", "local", false, LadV16Cpu.SimulationSchema("diagnose_plcsim_v16")),
                    Op("review_f_standard_v16", "只读分析 F-CPU 的普通程序块，不授权写入或安全程序验证。", "local", false, LadV16Cpu.SimulationSchema("review_f_standard_v16")),
                    Op("verify_plcsim_readback_v16", "核对七变量样例的两份独立 SIM 表监控值，区分替代站和安全型只读观测。", "local", false, LadV16Cpu.SimulationSchema("verify_plcsim_readback_v16")),
                    Op("cpu_catalog_v16", "按系列、型号或订货号检索 V16 CPU、固件和逐项验证结果。", "local", false, LadV16Cpu.CatalogSchema()),
                    Op("check_cpu_compatibility_v16", "按完整 CPU 订货号与固件或硬件快照检查候选源代码、PLC XML 的已知限制。通过静态检查后仍需原生编译。", "local", false, LadV16Cpu.CheckSchema()),
                    Op("read_io_workbook_v16", "从 XLSX 内容提取点表，按工作表、表头行与列字母选择，保留原行号。", "local", false, LadV16Workbook.Schema()),
                    Op("compare_lad_networks_v16", "比较同名 V16 程序块的网络、接线及简单串联梯形图，返回可离线审阅的 HTML。", "local", false, LadV16NetworkReview.Schema()),
                    Op("replay_lad_trace_v16", "按毫秒时间轴复核提供的现场或仿真布尔 CSV，逐帧解释输出条件，不连接控制器。", "local", false, LadV16TraceReplay.Schema()),
                    Op("verify_plcsim_cases_v16", "按用例序号核对预期值与导出的 PLCSIM 结果，区分缺测、偏差和通过。", "local", false, LadV16CaseReview.Schema()),
                    Op("io_table_audit_v16", "电气 I/O 点表 CSV 与博途 PLC 变量表、程序引用及 HMI 绑定三方一致性核验（纯内存只读）。", "local", false, LadV16ProductionTools.IoSchema()),
                    Op("baseline_drift_audit_v16", "现场导出程序与受控基线防篡改语义风险比对：检出安全块变更、常闭互锁删减、新增绝对地址写入与时间/常量设定值篡改。", "local", false, LadV16ProductionTools.DriftSchema()),
                    Op("build_watch_table_v16", "按监控变量与分段注释清单生成标准 V16 SimaticML 调试监控表（PlcWatchTable）候选 XML（纯内存只读，严禁生成强制表）。", "local", false, LadV16WatchTable.Schema()),
                    Op("hardware_network_audit_v16", "硬件组态、PROFINET 设备名/子网 IP 与过程映像 I/O 地址冲突静态审计（支持 tia_read_device_hardware JSON 与 CAx .aml XML，纯内存只读，可选 HTML 报告）。", "local", false, LadV16HardwareAudit.Schema()),
                    Op("lint_scl_v16", "毫秒级离线预检 SCL/DB/UDT/OB 源码：拦截注释与字符串未闭合、块/声明段/控制流配对缺失、C 风格运算符（==/!=/&&/||）与漏分号，并输出多文件依赖拓扑排序与循环依赖警告。", "local", false, LadV16SclLinter.Schema()),
                    Op("compile_lad_dsl_v16", "零模板结构化 JSON 逻辑 DSL → 标准 V16 FlgNet/v4 SimaticML XML 编译器（支持 FC/FB/OB、接口声明、串并联触点、边沿、比较器、SR/RS、Move、算术、TON/TOF/TP/TONR、CTU/CTD 与块调用，内置 LadV16Document 结构自检）。", "local", false, LadV16DslCompiler.Schema()),
                    Op("build_tag_table_v16", "按 CSV 点表或 JSON 变量/用户常量清单生成标准 V16 SimaticML 变量表（PlcTagTable）候选 XML，自动拦截重复符号与跨位宽物理地址重叠（严禁生成安全变量表）。", "local", false, LadV16TagTableBuilder.Schema()),
                    Op("expand_plc_template_v16", "工业 PLC 数据驱动脚手架与模板展开器：支持 state_machine（顺控状态机）、device_array（多设备 UDT+多重背景 FB+DB+变量表+监控表）、io_mapping（DI/DO/AI/AO 映射）、alarm_matrix（报警矩阵）、sil_testbench（PLCSIM 自动测试台）与 custom_template 批量展开。", "local", false, LadV16Scaffolder.Schema()),
                    Op("decompile_lad_to_scl_v16", "离线将 V16 LAD/FBD（FlgNet/v4）SimaticML XML 转换为带网络标题注释的紧凑可读 SCL 代码草稿。压缩率按字符长度计算，须检查 incompleteNetworks 并在博途中复核。", "local", false, LadV16Decompiler.Schema()),
                    Op("build_hmi_from_plc_v16", "PLC → WinCC Comfort/Advanced HMI 自动化联动构造器：从 GlobalDB / PlcTagTable（或 xref_session_v16 会话）一键生成标准 V16 Hmi.Tag.TagTable XML 与离散报警建议清单，自动拦截安全变量。", "local", false, LadV16HmiBridgeBuilder.Schema()),
                    Op("generate_plc_docs_v16", "基于导出资源或 xref_session_v16 会话一键生成可交付的 Markdown + 可打印 HTML 工程技术说明书（含 Mermaid 块调用架构图、块清单、I/O 点表、DB 数据字典与 HMI 绑定矩阵）。", "local", false, LadV16DocGenerator.Schema()),
                    Op("plan_symbol_refactor_v16", "全仓跨 PLC + HMI 符号安全重命名规划器：基于静态交叉引用精准定位全部读写与 HMI 绑定变更点，自动跳过同名局部变量并拦截安全块与命名冲突。", "local", false, LadV16SymbolRefactor.Schema()),
                    Op("inspect_lad_v16", "读取 V16 LAD 原生模板中的网络、符号和指令支持情况；未知指令仅作检查。", "local", false, LadV16Operations.Schema("inspect_lad_v16")),
                    Op("build_lad_v16", "从 V16 LAD 模板选取和组合网络，生成新块并修改符号、常量及实例名；保持模板拓扑，返回候选 XML，尚未经过博途编译。", "local", false, LadV16Operations.Schema("build_lad_v16")),
                    Op("edit_lad_v16", "按完整模板摘要和精确旧值修改 V16 LAD 网络；保留未选择网络，不执行原生导入或编译。", "local", false, LadV16Operations.Schema("edit_lad_v16")),
                    Op("read_source", "Export readable native SCL/STL/DB/UDT source to local artifacts and return bounded text. Explicit PLC/path and verified Offline state required; does not generate blocks or import a source into the project.", "plcRead", false, PlcInspectionOperations.Schema("read_source"), "source"),
                    Op("find_in_source", "Search a native readable-source snapshot for literal text, with line/column/context results and file hash. Same native export and Offline limits as read_source; no LAD/FBD translation.", "plcRead", false, PlcInspectionOperations.Schema("find_in_source"), "source"),
                    Op("cross_references", "Read bounded native cross-reference source/reference/location rows for one PLC object. Requires Offline state and an API exposing CrossReferenceService (present in inspected V18/V19, absent in V15.1/V16/V17). No native handles leave the broker.", "plcRead", false, PlcInspectionOperations.Schema("cross_references"), "crossReferences"),
                    Op("prepare_source", "Validate exact SCL/STL/DB/UDT source. arguments: name, language, code, allowBlockReplacement. Preview uses an offline PLC root.", "plcSource", true, SourceSchema()),
                    Op("inspect_source", "检查 SCL/STL/DB/UDT 源文件名称、长度和语言，保留源代码。此操作不检查语法、不编译、不生成原生块。", "local", false, SourceSchema()) };
                default: throw new ArgumentException("Unknown bundled extension module.");
            }
        }
        public static JsonElement Execute(string module, string operation, JsonElement input)
        {
            var descriptor = Catalog(module).FirstOrDefault(o => o.Name == operation) ?? throw new ArgumentException("Unknown extension operation.");
            if (input.ValueKind != JsonValueKind.Object) throw new ArgumentException("Extension input must be a JSON object.");
            try { return ExecuteCore(module, operation, input); }
            catch (JsonException ex) when (operation.EndsWith("_v16", StringComparison.Ordinal))
            {
                var args = input.TryGetProperty("arguments", out var nested) ? nested : input;
                throw new JsonException(ExtensionArguments.Explain(operation, args, descriptor.InputSchema, ex));
            }
        }
        private static JsonElement ExecuteCore(string module, string operation, JsonElement input)
        {
            if (module == "project" && new[] { "read_translation_units", "edit_project_texts" }.Contains(operation)) return ProjectTranslationOperations.Execute(operation, input);
            if (module == "project") return operation == "list_libraries" || operation == "browse_library"
                ? LibraryInspectionOperations.Execute(operation, input) : ProjectTextOperations.Execute(operation, input);
            JsonElement args = input.TryGetProperty("arguments", out var nested) ? nested : input;
            if (module == "plc" && (operation == "plan_plcsim_v16" ||
                operation == "diagnose_plcsim_v16" ||
                operation == "review_f_standard_v16" ||
                operation == "verify_plcsim_readback_v16"))
                return LadV16Cpu.Simulation(operation, args);
            if (module == "plc" && operation == "cpu_catalog_v16") return LadV16Cpu.Catalog(args);
            if (module == "plc" && operation == "check_cpu_compatibility_v16") return LadV16Cpu.Check(args);
            if (module == "plc" && operation == "static_cross_references_v16") return LadV16CrossReferences.Run(args);
            if (module == "plc" && operation == "xref_session_v16") return LadV16CrossReferenceSession.Run(args);
            if (module == "plc" && operation == "production_safety_audit_v16") return LadV16ProductionAudit.Run(args);
            if (module == "plc" && operation == "read_io_workbook_v16") return LadV16Workbook.Run(args);
            if (module == "plc" && operation == "compare_lad_networks_v16") return LadV16NetworkReview.Run(args);
            if (module == "plc" && operation == "replay_lad_trace_v16") return LadV16TraceReplay.Run(args);
            if (module == "plc" && operation == "verify_plcsim_cases_v16") return LadV16CaseReview.Run(args);
            if (module == "plc" && operation == "io_table_audit_v16") return LadV16ProductionTools.RunIoAudit(args);
            if (module == "plc" && operation == "baseline_drift_audit_v16") return LadV16ProductionTools.RunBaselineDrift(args);
            if (module == "plc" && operation == "build_watch_table_v16") return LadV16XmlChunks.Generate(args, LadV16WatchTable.Run);
            if (module == "plc" && operation == "hardware_network_audit_v16") return ExtensionWire.Json(LadV16HardwareAudit.Audit(args));
            if (module == "plc" && operation == "lint_scl_v16") return LadV16Cpu.Generate(operation, args, LadV16SclLinter.Run);
            if (module == "plc" && operation == "compile_lad_dsl_v16") return LadV16Cpu.Generate(operation, args, LadV16DslCompiler.Run);
            if (module == "plc" && operation == "build_tag_table_v16") return LadV16XmlChunks.Generate(args,
                clean => LadV16Cpu.Generate(operation, clean, LadV16TagTableBuilder.Run));
            if (module == "plc" && operation == "expand_plc_template_v16") return LadV16Scaffolder.Deliver(args);
            if (module == "plc" && operation == "decompile_lad_to_scl_v16") return LadV16Decompiler.Run(args);
            if (module == "plc" && operation == "build_hmi_from_plc_v16") return LadV16XmlChunks.Generate(args, LadV16HmiBridgeBuilder.Run);
            if (module == "plc" && operation == "generate_plc_docs_v16") return LadV16DocGenerator.Run(args);
            if (module == "plc" && operation == "plan_symbol_refactor_v16") return LadV16SymbolRefactor.Run(args);
            if (module == "plc" && LadV16AnalysisOperations.Supports(operation)) return LadV16AnalysisOperations.Run(operation, args);
            if (module == "comfort" && (operation == "inspect_template_v16" || operation == "build_screen_package_v16")) return ComfortV16Package.Run(operation, args);
            if (module == "plc" && operation == "inspect_lad_v16") return LadV16Operations.Run(operation, args);
            if (module == "plc" && (operation == "build_lad_v16" || operation == "edit_lad_v16"))
                return LadV16Cpu.Generate(operation, args, clean => LadV16Operations.Run(operation, clean));
            if (module == "comfort")
            {
                if (operation == "analyze_script_triggers") return SiemensMCPServer.Analysis.HmiScriptAnalysis.Execute(args);
                if (operation == "validate_native_text_list") return ExtensionWire.Json(ClassicTextListValidation.Bytes(ExtensionWire.Parse<ClassicByteValidation>(args)));
                if (operation == "validate_text_list_delta") return ClassicTextListValidation.Delta(ExtensionWire.Parse<ClassicDeltaValidation>(args));
                if (operation == "validate_text_list_bindings") return ExtensionWire.Json(ClassicTextListEvidence.Bindings(ExtensionWire.Parse<TextListBindingEvidence>(args)));
                if (operation == "validate_text_list_workflow") return ExtensionWire.Json(ClassicTextListEvidence.Workflow(ExtensionWire.Parse<TextListWorkflowEvidence>(args)));
                if (new[] { "import_controller_declarations", "analyze_hmi_references", "validate_hmi_bindings", "reference_impact" }.Contains(operation))
                    return HmiAnalysisOperations.Execute(operation, args);
                if (operation == "inspect_behaviors")
                {
                    var request = ExtensionWire.Parse<ClassicBehaviorInspection>(args);
                    RequireScreenXml(request.Xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(request.Xml).InspectBehaviors(request));
                }
                if (operation == "inspect_references")
                {
                    var request = ExtensionWire.Parse<ClassicReferenceInspection>(args);
                    RequireScreenXml(request.Xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(request.Xml).ReferenceCatalog(request));
                }
                if (operation == "rebind_references")
                {
                    string xml = input.GetProperty("snapshot").GetString()!;
                    RequireScreenXml(xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(xml).RebindReferences(ExtensionWire.Parse<ClassicReferenceRequest>(args)));
                }
                if (operation == "inspect_screen_items")
                {
                    var request = ExtensionWire.Parse<ClassicScreenItemInspection>(args);
                    RequireScreenXml(request.Xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(request.Xml).ScreenItemCatalog(request));
                }
                if (operation == "change_screen_items")
                {
                    string xml = input.GetProperty("snapshot").GetString()!;
                    RequireScreenXml(xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(xml).ChangeScreenItems(ExtensionWire.Parse<ClassicScreenItemRequest>(args)));
                }
                if (operation == "inspect_screen_texts")
                {
                    var request = ExtensionWire.Parse<ClassicScreenTextInspection>(args);
                    RequireScreenXml(request.Xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(request.Xml).ScreenTextCatalog(request));
                }
                if (operation == "edit_screen_texts")
                {
                    string xml = input.GetProperty("snapshot").GetString()!;
                    RequireScreenXml(xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(xml).EditScreenTexts(ExtensionWire.Parse<ClassicScreenTextRequest>(args)));
                }
                if (operation == "inspect_screen_layout")
                {
                    var request = ExtensionWire.Parse<ClassicLayoutInspection>(args);
                    RequireScreenXml(request.Xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(request.Xml).LayoutCatalog(request.Offset, request.MaxItems));
                }
                if (operation == "inspect_screen_drawing")
                {
                    var inspection = ExtensionWire.Parse<ClassicDrawingInspection>(input);
                    RequireScreenXml(inspection.Xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(inspection.Xml).InspectDrawing(inspection.Culture, TextListDocument.Hash(inspection.Xml), inspection.LayerXPath, inspection.Attachments));
                }
                if (operation == "arrange_screen_items")
                {
                    string xml = input.GetProperty("snapshot").GetString()!;
                    RequireScreenXml(xml);
                    return ExtensionWire.Json(new ClassicXmlDocument(xml).ArrangeLayout(ExtensionWire.Parse<ClassicLayoutRequest>(args)));
                }
                if (operation == "build_screen_package") return ExtensionWire.Json(ComfortPackage.Build(ExtensionWire.Parse<ComfortPackageSpec>(args)));
                if (operation == "validate_package_bindings") return ExtensionWire.Json(ComfortPackage.ValidateBindings(ExtensionWire.Parse<ComfortBindingInput>(args)));
                if (operation == "inspect_xml")
                {
                    var doc = new ClassicXmlDocument(args.GetProperty("xml").GetString()!);
                    bool editable = args.GetProperty("editable").GetBoolean();
                    return ExtensionWire.Json(new { doc.Name, doc.NativeType, scalarCatalog = doc.Catalog(editable), behaviorCatalog = doc.BehaviorCatalog(editable) });
                }
                if (operation == "edit_xml" || operation == "change_behaviors")
                {
                    string snapshot = input.GetProperty("snapshot").GetString()!; RequireScreenXml(snapshot);
                    var doc = new ClassicXmlDocument(snapshot);
                    string xml = operation == "edit_xml" ? doc.Edit(ExtensionWire.Parse<ClassicXmlEdit[]>(args.GetProperty("edits")))
                        : doc.ChangeReviewedBehaviors(ExtensionWire.Parse<ClassicBehaviorOperation[]>(args.GetProperty("changes")));
                    return ExtensionWire.Json(new { candidateXml = xml, changes = args });
                }
                if (operation == "change_text_list")
                {
                    var before = new TextListDocument(input.GetProperty("snapshot").GetString()!);
                    var after = before.ChangeStructure(ExtensionWire.Parse<ClassicTextListChange[]>(args.GetProperty("changes")), ExtensionWire.Parse<string[]>(args.GetProperty("activeCultures")));
                    return ExtensionWire.Json(new { candidate = after.Serialize() });
                }
            }
            if (operation == "edit_text_list")
            {
                var before = TextListDocuments.Parse(input.GetProperty("snapshot").GetString()!);
                var after = before.Edit(ExtensionWire.Parse<TextEdit[]>(args.GetProperty("edits")));
                return ExtensionWire.Json(new { candidate = after.Serialize() });
            }
            if (module == "unified" && operation == "edit_object")
            {
                var before = ExtensionWire.Parse<UnifiedObjectState>(input.GetProperty("snapshot"));
                var after = before.Edit(ExtensionWire.Parse<UnifiedEdit[]>(args.GetProperty("edits")));
                return ExtensionWire.Json(new { state = after, changes = args });
            }
            if (module == "plc")
            {
                if (operation == "read_source" || operation == "find_in_source" || operation == "cross_references") return PlcInspectionOperations.Execute(operation, input);
                var source = ExtensionWire.Parse<PlcSourceInput>(args);
                source.Validate(operation != "inspect_source"); return ExtensionWire.Json(new { source, fileName = source.FileName });
            }
            throw new ArgumentException("Unsupported extension operation.");
        }
        private static object SourceSchema() => new { type = "object", additionalProperties = false,
            required = new[] { "name", "language", "code", "allowBlockReplacement" }, properties = new {
                name = new { type = "string", minLength = 1, maxLength = 128 },
                language = new { type = "string", @enum = new[] { "SCL", "STL", "DB", "UDT" } },
                code = new { type = "string", minLength = 1, maxLength = 4194304 },
                allowBlockReplacement = new { type = "boolean", description = "原生生成可能替换同名块，调用者必须明确此范围；离线检查本身不替换任何块。" } } };
        private static void RequireScreenXml(string xml)
        {
            if (xml == null || xml.Length == 0 || xml.Length > 16 * 1024 * 1024) throw new ArgumentException("Supply native screen XML within the 16 MiB limit.");
        }
        private static object BehaviorSchema(bool edit)
        {
            if (!edit) return new { type = "object", additionalProperties = false, required = new[] { "xml" }, properties = new {
                xml = new { type = "string", minLength = 1, maxLength = 16777216 }, rootXPath = new { type = "string", maxLength = 4096 },
                offset = new { type = "integer", minimum = 0, maximum = 5000 }, maxItems = new { type = "integer", minimum = 1, maximum = 200 } } };
            return new { type = "object", additionalProperties = false, required = new[] { "changes" }, properties = new {
                changes = new { type = "array", minItems = 1, maxItems = 100, items = new { type = "object", additionalProperties = false,
                    required = new[] { "action", "xPath", "expectedFingerprint" }, properties = new {
                        action = new { type = "string", @enum = new[] { "clone", "remove" } }, xPath = new { type = "string", maxLength = 4096 },
                        expectedFingerprint = new { type = "string", pattern = "^[0-9a-f]{64}$" }, destinationXPath = new { type = "string", maxLength = 4096 },
                        edits = new { type = "array", maxItems = 100, items = new { type = "object", required = new[] { "xPath", "expectedValue", "newValue" }, properties = new {
                            xPath = new { type = "string", maxLength = 4096 }, expectedValue = new { type = "string", maxLength = 4096 }, newValue = new { type = "string", maxLength = 4096 } } } },
                        referenceTargets = new { type = "array", maxItems = 50, items = new { type = "object", additionalProperties = false,
                            required = new[] { "xPath", "expectedTargetXPath", "newTargetXPath" }, properties = new {
                                xPath = new { type = "string", maxLength = 4096 }, expectedTargetXPath = new { type = "string", maxLength = 4096 }, newTargetXPath = new { type = "string", maxLength = 4096 } } } } } } } } };
        }
        private static object ReferenceSchema(bool edit)
        {
            if (!edit) return new { type = "object", additionalProperties = false, required = new[] { "xml" }, properties = new {
                xml = new { type = "string", minLength = 1, maxLength = 16777216 }, rootXPath = new { type = "string", maxLength = 4096 },
                linkType = new { type = "string", maxLength = 128 }, offset = new { type = "integer", minimum = 0, maximum = 5000 }, maxItems = new { type = "integer", minimum = 1, maximum = 200 } } };
            return new { type = "object", additionalProperties = false, required = new[] { "edits" }, properties = new {
                edits = new { type = "array", minItems = 1, maxItems = 200, items = new { type = "object", additionalProperties = false, required = new[] { "selection", "newName" }, properties = new {
                    selection = new { type = "object", additionalProperties = false, required = new[] { "xPath", "expectedFingerprint", "expectedName" }, properties = new {
                        xPath = new { type = "string", minLength = 1, maxLength = 4096 }, expectedFingerprint = new { type = "string", pattern = "^[0-9a-f]{64}$" },
                        expectedName = new { type = "string", minLength = 1, maxLength = 4096 } } }, newName = new { type = "string", minLength = 1, maxLength = 4096 } } } } } };
        }
        private static object ScreenTextSchema(bool edit)
        {
            if (!edit) return new { type = "object", additionalProperties = false, required = new[] { "xml" }, properties = new {
                xml = new { type = "string", minLength = 1, maxLength = 16777216 }, offset = new { type = "integer", minimum = 0, maximum = 20000 },
                maxRuns = new { type = "integer", minimum = 1, maximum = 200 }, maxCharacters = new { type = "integer", minimum = 1, maximum = 4096 },
                culture = new { type = "string", maxLength = 128 }, query = new { type = "string", maxLength = 256 }, caseSensitive = new { type = "boolean" } } };
            return new { type = "object", additionalProperties = false, required = new[] { "edits" }, properties = new {
                edits = new { type = "array", minItems = 1, maxItems = 200, items = new { type = "object", additionalProperties = false, required = new[] { "selection", "newText" }, properties = new {
                    selection = new { type = "object", additionalProperties = false, required = new[] { "xPath", "culture", "expectedTextFingerprint", "runIndex", "expectedText" }, properties = new {
                        xPath = new { type = "string", minLength = 1, maxLength = 4096 }, culture = new { type = "string", minLength = 1, maxLength = 128 },
                        expectedTextFingerprint = new { type = "string", pattern = "^[0-9a-f]{64}$" }, runIndex = new { type = "integer", minimum = 0, maximum = 19999 },
                        expectedText = new { type = "string", maxLength = 4096 } } }, newText = new { type = "string", maxLength = 4096 } } } } } };
        }
        private static object ScreenItemSchema(bool edit)
        {
            if (!edit) return new { type = "object", additionalProperties = false, required = new[] { "xml" }, properties = new {
                xml = new { type = "string", minLength = 1, maxLength = 16777216 }, rootXPath = new { type = "string", maxLength = 4096 },
                offset = new { type = "integer", minimum = 0, maximum = 2000 }, maxItems = new { type = "integer", minimum = 1, maximum = 200 } } };
            var selection = new { type = "object", additionalProperties = false, required = new[] { "xPath", "expectedFingerprint" }, properties = new {
                xPath = new { type = "string", minLength = 1, maxLength = 4096 }, expectedFingerprint = new { type = "string", pattern = "^[0-9a-f]{64}$" } } };
            var edits = new { type = "array", maxItems = 100, items = new { type = "object", additionalProperties = false, required = new[] { "xPath", "expectedValue", "newValue" }, properties = new {
                xPath = new { type = "string", maxLength = 4096 }, expectedValue = new { type = "string", maxLength = 4096 }, newValue = new { type = "string", maxLength = 4096 } } } };
            return new { type = "object", additionalProperties = false, required = new[] { "changes" }, properties = new {
                changes = new { type = "array", minItems = 1, maxItems = 50, items = new { type = "object", additionalProperties = false, required = new[] { "action", "selection" }, properties = new {
                    action = new { type = "string", @enum = new[] { "clone", "remove" } }, selection,
                    destinationXPath = new { type = "string", maxLength = 4096 },
                    names = new { type = "array", minItems = 1, maxItems = 500, items = new { type = "object", additionalProperties = false, required = new[] { "sourceXPath", "newName" }, properties = new {
                        sourceXPath = new { type = "string", maxLength = 4096 }, newName = new { type = "string", minLength = 1, maxLength = 128 } } } }, edits },
                    oneOf = new object[] { new { properties = new { action = new { @enum = new[] { "clone" } } }, required = new[] { "destinationXPath", "names" } },
                        new { properties = new { action = new { @enum = new[] { "remove" } } }, not = new { anyOf = new[] { new { required = new[] { "destinationXPath" } }, new { required = new[] { "names" } }, new { required = new[] { "edits" } } } } } } } } } };
        }
        private static object LayoutSchema(bool arrange)
        {
            if (!arrange) return new { type = "object", additionalProperties = false, required = new[] { "xml" }, properties = new {
                xml = new { type = "string", minLength = 1, maxLength = 16777216 }, offset = new { type = "integer", minimum = 0, maximum = 10000 }, maxItems = new { type = "integer", minimum = 1, maximum = 200 } } };
            var bounds = new { type = "object", additionalProperties = false, required = new[] { "left", "top", "width", "height" }, properties = new {
                left = new { type = "integer", minimum = -1000000, maximum = 1000000 }, top = new { type = "integer", minimum = -1000000, maximum = 1000000 },
                width = new { type = "integer", minimum = 0, maximum = 1000000 }, height = new { type = "integer", minimum = 0, maximum = 1000000 } } };
            return new { type = "object", additionalProperties = false, required = new[] { "action", "items" }, properties = new {
                action = new { type = "string", @enum = new[] { "move", "align", "distribute", "resize", "grid" } },
                items = new { type = "array", minItems = 1, maxItems = 100, items = new { type = "object", additionalProperties = false,
                    required = new[] { "xPath", "expectedBounds" }, properties = new { xPath = new { type = "string", maxLength = 4096 }, expectedBounds = bounds } } },
                deltaX = new { type = "integer", minimum = -1000000, maximum = 1000000 }, deltaY = new { type = "integer", minimum = -1000000, maximum = 1000000 },
                width = new { type = "integer", minimum = 0, maximum = 1000000 }, height = new { type = "integer", minimum = 0, maximum = 1000000 },
                alignment = new { type = "string", @enum = new[] { "left", "right", "horizontalCenter", "top", "bottom", "verticalCenter" } },
                axis = new { type = "string", @enum = new[] { "horizontal", "vertical" } }, anchorXPath = new { type = "string", maxLength = 4096 }, grid = ClassicGridSpec.Schema() },
                oneOf = new object[] {
                    new { properties = new { action = new { @enum = new[] { "move" } } }, required = new[] { "deltaX", "deltaY" } },
                    new { properties = new { action = new { @enum = new[] { "align" } } }, required = new[] { "alignment", "anchorXPath" } },
                    new { properties = new { action = new { @enum = new[] { "distribute" } } }, required = new[] { "axis" } },
                    new { properties = new { action = new { @enum = new[] { "resize" } } }, anyOf = new[] { new { required = new[] { "width" } }, new { required = new[] { "height" } } } },
                    new { properties = new { action = new { @enum = new[] { "grid" } } }, required = new[] { "grid" } } } };
        }
        private static object DrawingSchema() => new
        {
            type = "object", additionalProperties = false, required = new[] { "xml" }, properties = new
            {
                xml = new { type = "string", minLength = 1, maxLength = 16777216 },
                culture = new { type = "string", minLength = 1, maxLength = 128, @default = "zh-CN" },
                layerXPath = new { type = "string", minLength = 1, maxLength = 4096, description = "使用上次预览返回的精确图层路径。" },
                attachments = new { type = "array", maxItems = ClassicDrawingAttachments.MaxCount, items = new {
                    type = "object", additionalProperties = false, required = new[] { "path", "base64" }, properties = new {
                        path = new { type = "string", minLength = 1, maxLength = ClassicDrawingAttachments.MaxPathLength },
                        base64 = new { type = "string", minLength = 1, maxLength = ClassicDrawingAttachments.MaxBase64Length }
                    } } }
            }
        };
        public static void SelfTest(string module)
        {
            Describe(module);
            if (module == "comfort") new ClassicXmlDocument("<Document><Hmi.Screen.Screen><AttributeList><Name>Probe</Name></AttributeList></Hmi.Screen.Screen></Document>").Catalog(true);
            if (module == "unified" && UnifiedTextCodec.Replace("", "probe").Length == 0) throw new InvalidOperationException("Unified self-test failed.");
            if (module == "plc") new PlcSourceInput { Name = "Probe", Language = "SCL", Code = "// probe", AllowBlockReplacement = true }.Validate();
        }
    }
}
