# V1.2.0 · V16 CPU 验证记录 / CPU validation

[简体中文](../../README.md) · [English](../../README.en.md) · [JSON](cpu-matrix.json) · [LAD FC101](../../scripts/fixtures/v16/field/cpu/CheckNetwork.xml) · [SCL Main](../../scripts/fixtures/v16/field/cpu/Main.scl)

| 结果 / Outcome | S7-1200 | S7-1500 | Total |
| --- | ---: | ---: | ---: |
| 已识别订货号 / Order numbers | 40 | 51 | 91 |
| 整站编译和重开 / Station compile and reopen | 34 | 26 | 60 |
| 仿真运行与回读 / Simulated RUN and readback | 13 | 26 | 39 |
| 仅工程，旧固件 / Engineering only, older firmware | 21 | 0 | 21 |
| 安全型受限 / Failsafe restriction | 6 | 22 | 28 |
| 冗余组态未通过 / Incomplete redundancy configuration | 0 | 3 | 3 |

## 范围与判定 / Scope and criteria

从本机 TIA Portal V16 的 Openness 目录枚举 `6ES7 21…` 和 `6ES7 51…`，排除 ET 200SP。91 个订货号对应 343 个目录固件组合，每个订货号选本机目录中的最高固件建一个隔离工程。同型号的电源与输出变体单独计数。其他固件显示 `catalog_only`，不会继承实测结果。范围不含 SIPLUS、其他硬件包、其他博途版本及现场设备。

Local V16 Openness catalog snapshot for `6ES7 21…` and `6ES7 51…`, excluding ET 200SP. The 91 order numbers have 343 catalog entries across firmware versions. Each row uses the highest listed firmware for that order number. Other versions remain `catalog_only`. The bench covers one standard logic program per target. It provides no assurance for physical I/O, communications, safety, redundancy, motion, MFP applications or scan timing.

- **TIA Portal V16** · 在新工程中建立 3 个 M 区变量，导入 LAD FC101，生成 SCL 主程序，整站编译后保存、重开、回读程序和变量表。已通过的行均为 0 个编译错误。警告来自测试站未配置的 CPU 保护级别及适用机型的显示屏密码。不要把样例的保护设置用于生产。
- **Engineering** · Three memory tags, a LAD function and a generated SCL main block were compiled in a new project for each order number. Passing rows had zero station errors and were saved, reopened and exported. Warnings refer to CPU protection and display password settings on these isolated stations.
- **能力检查 / Capability probes** · 另建临时工程，用 SCL 分别声明 `LInt`、`WString`、`WChar`，并读最后一个有效 M 字节和下一字节的第 0 位。每个通过编译的订货号有 5 项独立探针。期望被拒绝的输入必须收到对应的原生诊断。Each accepted CPU has five separate probes. The M column is the byte count. A word or double word must fit in full. `null` means unmeasured. Detailed type and address results are in `probes`.
- **S7-PLCSIM V16** · 只使用本机 `PLCSIM 1 X1`。采用标准 LAD 串联触点，主程序每扫描周期分别调用 `(TRUE, TRUE)` 和 `(TRUE, FALSE)`。`BenchPass` 必须为真。下载的程序须返回对应编号并读到两次不同的计数，计数按 20000 回绕。表中编号可与 JSON 的 `observation` 对照。
- **Simulation** · Each simulated load targeted only the local virtual interface and had zero download errors and warnings. The two-input AND had to accept the first pair and reject the second. Two observations had to match the expected program ID, show `BenchPass = TRUE` and differ in the modulo-20000 scan counter. RUN alone was insufficient. The counter values provide evidence of execution, not a timing measurement.
- **MCP** · 在 1211C V4.4、1511-1 PN V2.8 与 1513pro-2 PN V2.8 的独立工程上验证自动识别、预览、写入、编译、保存和重开。其余型号使用 V16 Openness 验证工程，可仿真的型号另用 PLCSIM。Offline checks also consumed the 60 sets of exported LAD, Main XML, PLC tags and SCL source. The three MCP write round trips are a subset of the matrix.

| Tag | Address | Type | 用途 / Meaning |
| --- | --- | --- | --- |
| `BenchCode` | `%MW110` | Int | 表中程序编号 / program ID |
| `BenchTick` | `%MW112` | Int | 循环计数 / scan counter |
| `BenchPass` | `%M114.0` | Bool | 两次调用均符合预期 / both checks matched |

示例 Main 使用编号 7101。复测时只在新的隔离工程中使用对应行的编号。The supplied Main uses ID 7101. Substitute the corresponding ID only in a fresh isolated test project.

### PLCSIM 启动选项 / Startup selection

**1513pro-2 PN 与 1516pro-2 PN** 选择 `S7-1500` 时，博途报告虚拟目标与离线模块不兼容。保留原项目、CPU 订货号和固件，分别使用全新的 `ET 200SP` 虚拟实例，两款均完成下载和运行回读。该选项仅表示仿真器的启动档位，工程内的 CPU 仍是 pro。未验证独立 ET 200SP CPU 产品线。

The generic `S7-1500` virtual target rejected both pro projects. Fresh instances started with the `ET 200SP` option accepted those same projects and passed the logic checks. Use `simulationProfile` for the simulator selector and `typeIdentifier` for the actual project. The CPU model and firmware were unchanged. These observations apply to the two listed pro order numbers only.

### 限制 / Limits

- `firmware_ineligible` · V2.2、V3.0 的 S7-1200 仅做工程验证。V16 的标准 S7-1200 仿真范围是 V4.0 至 V4.4。See [Siemens S7-PLCSIM V16, Hardware and firmware support](https://support.industry.siemens.com/cs/attachments/109773149/S7-PLCSIMenUS_en-US.pdf#page=11).
- `failsafe` · 本机 V16 Openness 拒绝编译这些故障安全站，未关闭安全功能。The installed Openness API refused failsafe station compilation. No inference is made about manual simulation of a configured safety project.
- `redundant` · 自动创建的 R/H 站缺少 MRP 网络组态，R 系统还报告 X1 拓扑错误。The generated R/H stations lacked the required network and topology configuration. These rows did not pass station compilation.
- `—` · 未测或不适用。No run or no applicable result. `passed` covers only the sample on the selected firmware. Check the actual candidate in an isolated project before use.

## S7-1200

| 型号 / CPU | 订货号 / Order number | FW | 工程 / Engineering | 警告 / Warnings | M bytes | PLCSIM | 启动选项 / Profile | ID |
| --- | --- | --- | --- | ---: | ---: | --- | --- | ---: |
| CPU 1211C DC/DC/DC | `6ES7 211-1AD30-0XB0` | V2.2 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1211C DC/DC/DC | `6ES7 211-1AE31-0XB0` | V3.0 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1211C DC/DC/DC | `6ES7 211-1AE40-0XB0` | V4.4 | passed | 1 | 4096 | passed | S7-1200 | 7101 |
| CPU 1211C AC/DC/Rly | `6ES7 211-1BD30-0XB0` | V2.2 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1211C AC/DC/Rly | `6ES7 211-1BE31-0XB0` | V3.0 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1211C AC/DC/Rly | `6ES7 211-1BE40-0XB0` | V4.4 | passed | 1 | 4096 | passed | S7-1200 | 7102 |
| CPU 1211C DC/DC/Rly | `6ES7 211-1HD30-0XB0` | V2.2 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1211C DC/DC/Rly | `6ES7 211-1HE31-0XB0` | V3.0 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1211C DC/DC/Rly | `6ES7 211-1HE40-0XB0` | V4.4 | passed | 1 | 4096 | passed | S7-1200 | 7103 |
| CPU 1212C DC/DC/DC | `6ES7 212-1AD30-0XB0` | V2.2 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1212C DC/DC/DC | `6ES7 212-1AE31-0XB0` | V3.0 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1212C DC/DC/DC | `6ES7 212-1AE40-0XB0` | V4.4 | passed | 1 | 4096 | passed | S7-1200 | 7104 |
| CPU 1212FC DC/DC/DC | `6ES7 212-1AF40-0XB0` | V4.4 | failsafe | — | — | not_run | — | — |
| CPU 1212C AC/DC/Rly | `6ES7 212-1BD30-0XB0` | V2.2 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1212C AC/DC/Rly | `6ES7 212-1BE31-0XB0` | V3.0 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1212C AC/DC/Rly | `6ES7 212-1BE40-0XB0` | V4.4 | passed | 1 | 4096 | passed | S7-1200 | 7105 |
| CPU 1212C DC/DC/Rly | `6ES7 212-1HD30-0XB0` | V2.2 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1212C DC/DC/Rly | `6ES7 212-1HE31-0XB0` | V3.0 | passed | 0 | 4096 | firmware_ineligible | — | — |
| CPU 1212C DC/DC/Rly | `6ES7 212-1HE40-0XB0` | V4.4 | passed | 1 | 4096 | passed | S7-1200 | 7106 |
| CPU 1212FC DC/DC/RLY | `6ES7 212-1HF40-0XB0` | V4.4 | failsafe | — | — | not_run | — | — |
| CPU 1214C DC/DC/DC | `6ES7 214-1AE30-0XB0` | V2.2 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1214FC DC/DC/DC | `6ES7 214-1AF40-0XB0` | V4.4 | failsafe | — | — | not_run | — | — |
| CPU 1214C DC/DC/DC | `6ES7 214-1AG31-0XB0` | V3.0 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1214C DC/DC/DC | `6ES7 214-1AG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7107 |
| CPU 1214C AC/DC/Rly | `6ES7 214-1BE30-0XB0` | V2.2 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1214C AC/DC/Rly | `6ES7 214-1BG31-0XB0` | V3.0 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1214C AC/DC/Rly | `6ES7 214-1BG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7108 |
| CPU 1214C DC/DC/Rly | `6ES7 214-1HE30-0XB0` | V2.2 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1214FC DC/DC/RLY | `6ES7 214-1HF40-0XB0` | V4.4 | failsafe | — | — | not_run | — | — |
| CPU 1214C DC/DC/Rly | `6ES7 214-1HG31-0XB0` | V3.0 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1214C DC/DC/Rly | `6ES7 214-1HG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7109 |
| CPU 1215FC DC/DC/DC | `6ES7 215-1AF40-0XB0` | V4.4 | failsafe | — | — | not_run | — | — |
| CPU 1215C DC/DC/DC | `6ES7 215-1AG31-0XB0` | V3.0 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1215C DC/DC/DC | `6ES7 215-1AG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7110 |
| CPU 1215C AC/DC/Rly | `6ES7 215-1BG31-0XB0` | V3.0 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1215C AC/DC/Rly | `6ES7 215-1BG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7111 |
| CPU 1215FC DC/DC/RLY | `6ES7 215-1HF40-0XB0` | V4.4 | failsafe | — | — | not_run | — | — |
| CPU 1215C DC/DC/Rly | `6ES7 215-1HG31-0XB0` | V3.0 | passed | 0 | 8192 | firmware_ineligible | — | — |
| CPU 1215C DC/DC/Rly | `6ES7 215-1HG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7112 |
| CPU 1217C DC/DC/DC | `6ES7 217-1AG40-0XB0` | V4.4 | passed | 1 | 8192 | passed | S7-1200 | 7113 |

## S7-1500

| 型号 / CPU | 订货号 / Order number | FW | 工程 / Engineering | 警告 / Warnings | M bytes | PLCSIM | 启动选项 / Profile | ID |
| --- | --- | --- | --- | ---: | ---: | --- | --- | ---: |
| CPU 1511-1 PN | `6ES7 511-1AK00-0AB0` | V1.8 | passed | 2 | 16384 | passed | S7-1500 | 7130 |
| CPU 1511-1 PN | `6ES7 511-1AK01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7131 |
| CPU 1511-1 PN | `6ES7 511-1AK02-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7114 |
| CPU 1511C-1 PN | `6ES7 511-1CK00-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7132 |
| CPU 1511C-1 PN | `6ES7 511-1CK01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7115 |
| CPU 1511F-1 PN | `6ES7 511-1FK00-0AB0` | V1.8 | failsafe | — | — | not_run | — | — |
| CPU 1511F-1 PN | `6ES7 511-1FK01-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1511F-1 PN | `6ES7 511-1FK02-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1511T-1 PN | `6ES7 511-1TK01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7116 |
| CPU 1511TF-1 PN | `6ES7 511-1UK01-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1512C-1 PN | `6ES7 512-1CK00-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7133 |
| CPU 1512C-1 PN | `6ES7 512-1CK01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7117 |
| CPU 1513-1 PN | `6ES7 513-1AL00-0AB0` | V1.8 | passed | 2 | 16384 | passed | S7-1500 | 7134 |
| CPU 1513-1 PN | `6ES7 513-1AL01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7135 |
| CPU 1513-1 PN | `6ES7 513-1AL02-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7118 |
| CPU 1513F-1 PN | `6ES7 513-1FL00-0AB0` | V1.8 | failsafe | — | — | not_run | — | — |
| CPU 1513F-1 PN | `6ES7 513-1FL01-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1513F-1 PN | `6ES7 513-1FL02-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1513R-1 PN | `6ES7 513-1RL00-0AB0` | V2.8 | redundant | 4 | — | not_run | — | — |
| CPU 1513pro F-2 PN | `6ES7 513-2GL00-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1513pro-2 PN | `6ES7 513-2PL00-0AB0` | V2.8 | passed | 1 | 16384 | passed | ET 200SP | 7174 |
| CPU 1515-2 PN | `6ES7 515-2AM00-0AB0` | V1.8 | passed | 2 | 16384 | passed | S7-1500 | 7136 |
| CPU 1515-2 PN | `6ES7 515-2AM01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7137 |
| CPU 1515-2 PN | `6ES7 515-2AM02-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7120 |
| CPU 1515F-2 PN | `6ES7 515-2FM00-0AB0` | V1.8 | failsafe | — | — | not_run | — | — |
| CPU 1515F-2 PN | `6ES7 515-2FM01-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1515F-2 PN | `6ES7 515-2FM02-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1515R-2 PN | `6ES7 515-2RM00-0AB0` | V2.8 | redundant | 4 | — | not_run | — | — |
| CPU 1515T-2 PN | `6ES7 515-2TM01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7121 |
| CPU 1515TF-2 PN | `6ES7 515-2UM01-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1516pro F-2 PN | `6ES7 516-2GN00-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1516pro-2 PN | `6ES7 516-2PN00-0AB0` | V2.8 | passed | 1 | 16384 | passed | ET 200SP | 7179 |
| CPU 1516-3 PN/DP | `6ES7 516-3AN00-0AB0` | V1.8 | passed | 2 | 16384 | passed | S7-1500 | 7138 |
| CPU 1516-3 PN/DP | `6ES7 516-3AN01-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7139 |
| CPU 1516-3 PN/DP | `6ES7 516-3AN02-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7123 |
| CPU 1516F-3 PN/DP | `6ES7 516-3FN00-0AB0` | V1.8 | failsafe | — | — | not_run | — | — |
| CPU 1516F-3 PN/DP | `6ES7 516-3FN01-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1516F-3 PN/DP | `6ES7 516-3FN02-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1516T-3 PN/DP | `6ES7 516-3TN00-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7124 |
| CPU 1516TF-3 PN/DP | `6ES7 516-3UN00-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1517-3 PN/DP | `6ES7 517-3AP00-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7125 |
| CPU 1517F-3 PN/DP | `6ES7 517-3FP00-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1517H-3 PN | `6ES7 517-3HP00-0AB0` | V2.8 | redundant | 4 | — | not_run | — | — |
| CPU 1517T-3 PN/DP | `6ES7 517-3TP00-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7126 |
| CPU 1517TF-3 PN/DP | `6ES7 517-3UP00-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1518-4 PN/DP | `6ES7 518-4AP00-0AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7127 |
| CPU 1518-4 PN/DP | `6ES7 518-4AP00-3AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7128 |
| CPU 1518-4 PN/DP MFP | `6ES7 518-4AX00-1AB0` | V2.8 | passed | 2 | 16384 | passed | S7-1500 | 7129 |
| CPU 1518F-4 PN/DP | `6ES7 518-4FP00-0AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1518F-4 PN/DP | `6ES7 518-4FP00-3AB0` | V2.8 | failsafe | — | — | not_run | — | — |
| CPU 1518F-4 PN/DP MFP | `6ES7 518-4FX00-1AB0` | V2.8 | failsafe | — | — | not_run | — | — |
