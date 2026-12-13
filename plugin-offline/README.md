# SiemensMCPServer direct offline profile

This standalone plugin analyzes caller-supplied exported content. It has three direct tools: `siemens_offline_catalog`, `siemens_offline_describe` and `siemens_offline_analyze`. Read the catalog and the exact operation schema first.

Supported operations cover classic HMI references, controller declarations (Rockwell L5X and PLCopen XML), binding validation, impact reports, screen/control/event/animation inspection, package/text-list validation and classic/Unified text-list translations. Supply serialized content, not file paths. Native workflow receipts are caller-supplied evidence; the server cannot establish their native acceptance.

`siemens_offline_analyze` takes `operation` and `input`, both strings. The operation's `inputSchema` returned by `siemens_offline_describe` describes the object **inside** `input`. Serialize that object once, for example `input: JSON.stringify({ analysis: { resources: [...] }, view: "references", maxItems: 1 })`. The server parses that string once; arrays, scalars, an extra `arguments` envelope and a JSON string containing another JSON string are rejected. Catalog and describe responses expose `inputContract` to distinguish the wire string from the decoded object.

Example MCP `tools/call` arguments for a small exported screen:

```json
{
  "operation": "analyze_hmi_references",
  "input": "{\"analysis\":{\"resources\":[{\"path\":\"Screens/minimal.xml\",\"xml\":\"<Document><Engineering version='V15.1'/><Hmi.Screen.Screen ID='0'><AttributeList><Name>Overview</Name></AttributeList></Hmi.Screen.Screen></Document>\"}]},\"view\":\"references\",\"maxItems\":1}"
}
```

`path` in a supplied resource is a logical source label; the server does not open it. A `Document` with no classic HMI resource still fails resource validation after input decoding.

## HMI 画面预览

将导出的经典 Comfort 画面 XML 交给 [HMI 技能](skills/edit-hmi-text/SKILL.md)，例如「预览这张画面，标出越界和重叠，并给我 SVG」。操作为 `inspect_screen_drawing`。先读取当前目录和参数说明，再把 `xml`、可选 `culture` 和明确提供的 `attachments` 一次序列化进 `input`。

首次结果包含 `layers`、`sourceSha256`、诊断和 `previewAvailable`。单独查看图层时，提交同一画面并将该层返回的 `xPath` 传给 `layerXPath`。仅在 `previewAvailable` 为真时交付返回的 SVG，像素验收另行记录实际渲染结果。

### 工业 HMI 参考

- **西门子 HMI Template Suite V16 是画面主参考。** 按目标面板分辨率核对标题、状态、导航与操作区。800×480 示例以同尺寸模板作为评审基准。 [V16 模板指南](https://cache.industry.siemens.com/dl/files/767/91174767/att_1096385/v1/91174767_HMITemplateSuite_V16_DOC_V3_en.pdf) · [模板库说明](https://support.industry.siemens.com/cs/attachments/91174767/91174767_HMITemplateSuite_DOC_V5_en.pdf)
- **西门子 SiVArc 用作模板生成参考。** 先明确模板、目标面板和生成规则，再核对生成候选及其变量绑定。离线操作以本机目录中的 `inspect_template_v16`、`build_screen_package_v16` 和 `validate_hmi_bindings` 参数说明为准。 [SiVArc 系统手册](https://support.industry.siemens.com/cs/attachments/109755214/SiVArc_en-US.pdf) · [SiVArc V16 Update 1](https://cache.industry.siemens.com/dl/files/967/109772967/att_1015563/v1/ReadmeSiVArcV16Update1_enUS.pdf)
- **Rockwell PlantPAx 面板用作操作和诊断参考。** 设备的操作入口、许可与联锁、诊断和报警分别核对，命令与实际反馈分别识别。 [PlantPAx 画面与库指南](https://literature.rockwellautomation.com/idc/groups/literature/documents/rm/proces-rm200_-en-p.pdf) · [设备面板手册](https://literature.rockwellautomation.com/idc/groups/literature/documents/rm/proces-rm203_-en-p.pdf)
- **Ignition Perspective 用作数据质量提示参考。** 把数据未收到、陈旧或质量异常与设备停止、运行和故障分开记录。状态判断需要独立的模拟回放或运行证据。 [Ignition 数据质量与叠加提示](https://docs.inductiveautomation.com/docs/8.3/platform/tags/quality-codes-and-overlays)

PlantPAx 与 Ignition 提供验收方法。博途工程和设备兼容性以 WinCC V16 原生验收为准。

This profile cannot attach to TIA, discover native processes, access controllers, modify projects, start feature workers, run executables, read/write files or start/connect to a shared host. It accepts no startup options (apart from `--version`), loads no settings files and uses no environment variable to select a different profile. Native write flags, TIA version, artifact/extension roots, recipes and shared-host resource variables cannot enable those routes. The separate engineering package retains those capabilities and its own acceptance requirements.

The package contains the Siemens plugin and four scoped skills. It has no Python, Node, framework wheel, shell wrapper, manager service or vendor assembly. Windows x64 and the .NET 8 x64 runtime are required. The apphost runs the managed assembly in its own process.

The apphost uses the Windows executable subsystem and inherited standard handles for MCP. It does not open a GUI. This prevents Windows from allocating a console host before the application can install its process Job. A bare Windows-subsystem fixture checks byte-preserving stdio and actual process creation identities; packaged MCP behavior remains a separate runtime gate.

The distributed template retains the documented `${PLUGIN_ROOT}` placeholder ([OpenAI desktop plugin configuration](https://developers.openai.com/plugins/deploy/desktop-only)); published connections use the [stable app-owned launcher](../docs/STABLE-LAUNCHER.md), not a disposable cache path. The installer verifies the template then stages derived standalone plugin metadata with an absolute stable command/cwd. The package environment disables diagnostics/profiling/dumps and clears runtime startup hooks/additional dependencies. Host application configuration defaults are disabled; GUI/native settings and shared-host environment variables are never loaded by this backend. The launcher reads only its fixed app-owned deployment/ownership records and selected runtime closure.

Containment is mandatory before MCP starts: a private Windows Job permits one process and 512 MiB committed memory. Four sessions per user/logon session are admitted through retained named Mutexes before SDK startup; crash/exit releases capacity through kernel teardown. A retained parent handle is checked against the root creation time; parent death exits the root. Stdio EOF stops the host, with a five-second final drain limit. Startup failure exits without an MCP listener. No caller-owned or shared process is terminated or adopted. There are no app-launched resources requiring manager orphan cleanup.

Input is capped at 8 MiB per wire frame and 4 MiB of UTF-8 for the decoded `input` string, including surrounding whitespace and JSON escapes within that string. The outer MCP JSON string escaping counts toward the separate wire limit. Malformed JSON, non-object roots and duplicate keys are rejected before an operation runs. Replies are capped at 1 MiB; analysis uses two slots and returns busy when full. Existing operation paging and content checks also apply. These limits are fixed for this profile and cannot be widened through GUI settings or environment variables.

Build a distinct immutable package with `build/Build-OfflinePlugin.ps1`. It compiles and packages without running an MCP server or exporting a live tool catalog. Use `InstallMcp.cmd -Package <zip> -NoPause` after review to select retained bytes and stage the standalone plugin without starting a server or editing host settings. New offline packages redirect normal `scripts/Install-CodexPlugin.ps1 -Package <zip>` installation through that stable route. `-PrepareOnly` still verifies/extracts without registration or selection. Publish the host binding separately through a serialized writer; do not enable an unresolved duplicate or edit immutable cache files.

Source, fixture and package checks establish only those layers. A disposable MCP initialization/EOF/owner-death canary and separate Codex plugin loading check are still needed before deployment acceptance. Native engineering is outside this profile.

The `Offline.Tests` project sends actual JSON-RPC bytes through the MCP SDK's stream transport and production tool dispatch without starting the product executable or using a session slot. `scripts/test_offline_protocol.py <path-to-offline-exe>` separately tests a supplied executable's stdio and EOF; it requires one free offline session slot and never stops existing sessions. See [build and test commands](../docs/BUILDING.md#tests).

The live operation catalog includes [classic script/trigger inventory](../docs/SCRIPT-TRIGGER-ANALYSIS.md): literal access/call candidates, registrations/acquisition fields, source locators and conservative diagnostics. Missing scheduler/deployment remains unknown; counts are not rates or proven overflow. [Runtime monitoring](../docs/RUNTIME-TAG-MONITORING.md) is a feasibility proposal, not an available tool.
