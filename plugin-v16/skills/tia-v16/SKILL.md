---
name: tia-v16
description: 使用博途 V16 MCP 分析或生成西门子 PLC 的 LAD、FBD、SCL 和 WinCC 画面、变量表，检查交叉引用与地址冲突，或在 TIA Portal V16 工程副本中预览、编译、保存和回读。
---

先检查当前插件实际提供的工具，保持同一 MCP 会话。不要自行切换权限、启动第二个后端或下载到控制器。

- 离线模式先调用 `siemens_offline_catalog`，使用 `siemens_offline_describe` 获取操作的输入格式。调用 `siemens_offline_analyze` 时把输入对象序列化一次，作为 `input` 字符串传入。只处理用户提供的内容。说明候选文件、未解析的引用、缺失网络及尚未原生编译的项目。
- 生成 PLC 程序前确认目标 CPU。原生从 `plc_list_targets` 返回的所选 PLC 的 `cpu.typeIdentifier` 读取订货号与固件，单设备也可把 `tia_read_device_hardware` 的结果传给 `check_cpu_compatibility_v16` 的 `hardware`。离线用 `cpu_catalog_v16` 查询，不能用站名、系列或最新固件代替实机型号。将完整标识传给支持 `targetCpu` 的操作，检查 `cpuReview`。遇到 `blocked` 先处理限制，未提供标识时说明未按型号检查。`catalog_only` 没有该固件的实测结果。`requires_native_compile` 仍需在相同型号和固件的副本上编译，已有仿真记录只适用于样例。
- V16 原生插件用 `tia_read_extension`，传 `module="plc"`、操作名和序列化一次的 `argumentsJson`。离线模式仍按离线目录调用。先用 `plan_plcsim_v16` 区分原型号仿真、独立逻辑对照、F 型只读和范围外目标。用 `diagnose_plcsim_v16` 传 `stage` 和脱敏原始错误，不自动重试下载。
- `logic_only` 必须保留原型号工程及其编译记录。经用户确认后用 `logicOnlyTarget` 和普通代码再次检查，在独立工程建站并比对输入、程序、地址和输出。禁止把 V4.4 对照结果写为旧款原机仿真通过。
- `f_read_only` 只读硬件的 `failSafeActivation` 和已确认的普通块。将 `plc_read_resource` 的普通块 XML 交给 `review_f_standard_v16`。未知激活状态不能视为关闭。禁止改 F 组态、生成或导入到 F 站、尝试整站编译或下载。只比对独立、已授权的观测，明确记录未运行的部分。
- `tia_read_plcsim_table` 要求已在同一桌面打开的唯一 SIM 表、项目视图 PID、绝对 .sim16 路径和准确的名称到地址映射。先确认独立虚拟实例，不能根据表值推断 CPU 身份。七变量样例用 `verify_plcsim_readback_v16` 复核，其他用例用 `verify_plcsim_cases_v16`。详情见插件内 `v16/validation-1.3.0.md`。
- 规划仿真时核对 `cpu.simulationProfile`，不要从系列名猜测启动选项，也不要替换工程中的实际 CPU。可以给 `check_cpu_compatibility_v16` 传入 `simulationProfile` 核对记录。未验证时保留未知状态。
- 工程审查和基线对比续页使用 `page.nextOffset` 与 `expectedSelectionSha256`。每页总数不累加。逐站检查程序体、受保护对象和上传缺口。基线长明细按设备、路径、规则与 `detailOffset` 收齐。
- 以当前目录为准。点表按 PLC 和版本分组，Excel 使用 `read_io_workbook_v16`，保留行号并收集所有页。核对 `io_table_audit_v16` 的 `verdict`、`coverage`、`counts` 和 `page`，不能只看 `consistent`。同名冲突先核对输入版本。HMI 检查 `candidateAvailable` 与 `skipPage`，不要导入没有候选内容的结果。核对目标工程已启用的 culture。符号变量和数组元素需要能解析 PLC 符号的集成连接，独立屏只有已核实的绝对地址时可选 Absolute，禁止猜测 DB 偏移。
- 用户明确授权在专用 S7-PLCSIM V16 实例上测试时，先核对虚拟目标。S7-1500 V1.8 首次下载可能要求覆盖目标语言。默认不允许覆盖。仅确认该授权后，在 `tia_online_and_simulation` 的 `download_plcsim` 预览和执行中，才将 `argumentsJson` 内的 `overwriteTargetLanguages` 设为布尔值 `true`。只支持 `PN/IE`、`PLCSIM` 接口 1、显式目标 `1 X1`，不指定子网。核对 `configuredSteps`。不得向实体控制器下载。
- 比较同名块用 `compare_lad_networks_v16`，按网络位置对照，另查接口变化。用 `replay_lad_trace_v16` 解释导出的布尔采样，缺值保持未知。用 `verify_plcsim_cases_v16` 比对独立观测，禁止把期望值当作实测值。以上操作不证明已运行仿真或现场设备。
- 原生模式先调用 `siemens_list_workflows`，根据当前任务选择 PLC、HMI、工程文本或库指引。用返回的版本和 SHA-256 调用 `siemens_read_workflow` 及相关参考资料。只操作用户指定的工程和对象，先确认路径、设备、离线状态和已有授权。
- 写入前保留原件，在隔离副本中预览，核对影响范围与指纹。不要更改安全对象、绕过保护或重复执行状态未明的写入。编译、保存和重开回读分开核对。静态分析和编译成功不能证明实际设备行为。

- 先核对 `v16Adaptation` 与当前操作 schema。读 Excel 时按页对齐 `tags` 与 `sourceRows`，多 PLC 点表与 HMI 生成须核对 `plcId`。分片上传先查 `pendingUploads` 与 `interruptedUploads`。只在确定要放弃这次替换时用 `cancel_upload` 保留上一版。分页按返回的下一位置继续。支持时带上 `expectedRevision` 或 `expectedSelectionSha256`，摘要变化就从首页重取。
- 大表用 `xmlChunkIndex=0` 开始，后续带 `expectedXmlSha256`。按片号原样拼接 `xmlChunk.text` 并按 UTF-8 校验整表 SHA-256，禁止导入单片。设备组按 `watchPage.nextIndex` 收齐监控表。旧工程先检查 `namingMode="legacy"` 的兼容性和顺控启动沿差异。详见 `v16/ux-fixes.md`。
- 重命名先核对 `blockedReasons`、同名站点、受保护对象及证据缺口。批量建表不能替代重命名。HMI 的 PLC 符号应核对变量表内 `ControllerTag`，另查画面影响。遇到 `hmi_start_screen_missing` 时给出 `recoveryActions`，由工程人员指定起始画面。
- 编译后检查 `projectModified` 和 `saveRequiredBeforeDetach`。WinCC 编译也可能将副本标记为已修改。在保存已获授权的情况下，使用回执中的完整 `projectPath` 作为 `tia_save_project` 的 `expectedProjectPath`，确认 `projectSaved` 后再调用 `tia_detach`。未获保存授权时保持会话并报告，不丢弃改动。
