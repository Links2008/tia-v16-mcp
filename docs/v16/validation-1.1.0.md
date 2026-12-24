# v1.1.0 · 博途 V16 与 S7-PLCSIM V16 验收

[中文 README](../../README.md) · [English README](../../README.en.md) · [输入格式 / Input contracts](field-workflows.md)

## 复核实测数据 / Replay the captured data

先通过 `siemens_offline_catalog` 和 `siemens_offline_describe` 核对操作，再把下列文件的完整文本作为 `siemens_offline_analyze` 的 `input`。回放不会启动仿真器。`runtimeVerified=false` 表示离线核对器无法独立证明输入来源。

Each file contains one complete input object. Pass its text as `input` once. Replay checks the supplied data and does not start PLCSIM or attest the origin of observations.

| Operation | Captured input | Expected result |
| --- | --- | --- |
| `verify_plcsim_cases_v16` | [cases-input.json](../../scripts/fixtures/v16/field/cases-input.json) | `passed=true`, `checks=6`, `failed=0`, `missing=0` |
| `replay_lad_trace_v16` | [replay-input.json](../../scripts/fixtures/v16/field/replay-input.json) | 13 frames, 11 `blocked`, 2 `active`. Samples 4 and 7 are active. |

## 原生工程检查 / Engineering checks

使用合并版 MCP 的标准输入输出接口生成和分析数据。工程导入、编译、保存、重开、解档和导出通过本机 V16 Openness 完成。只操作隔离副本。

| 检查 | 实测结果 |
| --- | --- |
| 中文 XLSX → S7-1200 | 分两页读取第 2 至 4 行，导入 3 个 Bool 变量。重开和独立解档后，`%M180.0` 至 `%M180.2`、变量名和中文注释保留。四次 PLC 编译均为 0 错误、0 警告。 |
| 对账、交接文档 | 比较博途回读的声明、SCL 程序、WinCC 表和画面。完整样例返回 `matched_supplied_evidence`，缺少画面引用时返回 `incomplete`。另对导出副本注入冲突、跨站同名、越界下标，核对顺序、分页和误报。交接文档含读写位置、UID 和摘要。 |
| LAD 网络差异 | 两次导入同名 `CheckNetwork`。第二个触点从 `EnableTest` 改为 `SampleValid`。编译导出后识别出变化，重开与解档后相对改后版本均为 `unchanged`。 |
| 独立 WinCC Basic | 单独创建的连接名无法解析 PLC 符号。使用已知地址和 `Absolute` 导入并回读 3 个变量，三次编译均为 0 错误、0 警告。 |
| 集成 WinCC Basic | 使用 [S7-1200 教学工程副本](https://github.com/khoahoang265/s7-1200-lad-labs/tree/main/labs/01-alternating-lamp-timers) 中已有的 `HMI_Connection_4` 及 `en-US`。回读 3 个 PLC 变量、`DB_Line.Ready` 的第 1 和 3 号元素、`DB_Line.Station` 的第 0 和 3 号元素。输出域引用 `DB_Line.Station[0]`。导入、重开、独立解档后均为 0 错误。原画面 4 条 `Appearance was enabled without values` 警告数量和内容与导入前相同。 |

The combined MCP executable generated and checked data over stdio. Local V16 Openness handled project operations. We checked tag names, addresses, comments, LAD changes and HMI links after reopening and retrieving independent archives. The integrated sample retained four pre-existing appearance warnings. No third-party project is included.

## 虚拟 CPU / Virtual CPU

标准版 S7-PLCSIM V16 独立会话，仅使用 `PLCSIM 1 X1`。CPU 1511-1 PN V2.8。测试使用专用工程的临时驱动，单独导入 `permissive_monitor` 的诊断 FB、结果 DB、测试 FB、实例 DB 和测试 OB1。监控表包含 1 行分组注释和 6 行变量。编译和仿真下载均为 0 错误、0 警告。CPU 进入 RUN 后，先检查扫描计数变化和完成标志，再从 SIM 表取样。

| Ready | Available | AllPresent | FirstMissing |
| --- | --- | --- | --- |
| true | true | true | 0 |
| false | true | false | 1 |
| true | false | false | 2 |

OB1 将每个用例结果映射到一个测试字，值为 `FirstMissing` 加上 `AllPresent` 为真时的 100。实测为 100、1、2。另用一个字的低三位记录 `EnableTest`、`SampleValid` 和 `Accepted`，位权依次为 4、2、1。CSV 时间来自主机读数时刻。验证时还单独检查了缺值、矛盾观测和摘要不匹配。

The CPU ran the generated test bench in an isolated standard S7-PLCSIM V16 session. Compilation and the simulator download reported zero errors and warnings. The SIM table exposed a changing scan count, completion, three packed results and an independent three-bit LAD sample. Timestamps reflect host observations. The bundled fixed-sample simulator script alone does not reproduce this extended run.

未连接实体 PLC，未测试现场接线、真实面板通信、WinCC Runtime 或机器安全。其他博途版本不在验收范围内。

Physical controllers, field wiring, live panel communication, WinCC Runtime, machine safety and other TIA versions were outside this check.
