# V16 · 49 个订货号的验证记录 / 49 order numbers

[逐站记录与读数 / Per-station evidence](validation-1.3.0.json) · [V16 CPU catalog](cpu-matrix.json) · [39 direct runs in v1.2.1](plcsim-1.2.1.json)

2026-12-24，在隔离的 Windows x64 本机工程内，使用 TIA Portal V16、S7-PLCSIM V16 和 Codex 原生插件 `1.3.0-local.3-write-ps`。站点准备和原型号编译通过 V16 Openness 完成。插件恢复 8 份归档，按硬件记录核对了 49 个完整订货号和选定固件，读取了 98 个普通块。两个批次的替代机从建站、生成、编译、下载到回读均经插件调用。两次读数由不同于程序生成器的监控表读取工具取得，另有独立脚本复读同一张表。

The bench used isolated projects on Windows x64. V16 Openness prepared and compiled the source stations. The native Codex plugin retrieved eight archives, checked all 49 hardware identities, and read 98 standard blocks. For the two sets of V4.4 projects, the plugin created the stations, generated and compiled the program, downloaded to PLCSIM, and sampled the SIM table. A second UI reader checked the same table independently.

## 使用方法 / Workflow

1. `plc_list_targets` → `cpu.typeIdentifier`。用 `tia_read_device_hardware` 再核对 CPU、固件及 `failSafeActivation`。空值表示未知。Match the exact order number and firmware. A missing activation flag means unknown.
2. 原生调用 `tia_read_extension`，模块为 `plc`，将操作输入序列化一次放入 `argumentsJson`。离线调用 `siemens_offline_analyze`，将同一输入序列化一次放入 `input`。Use the same operation names and input objects for both transports. Only the native tool can read a live table.
3. 用 `plan_plcsim_v16` 选择 `direct`、`logic_only`、`f_read_only` 或 `unavailable`。规划只读。For `logic_only`, inspect the proposed target and keep both projects separate. A plan never compiles or downloads a project.
4. 诊断用 `diagnose_plcsim_v16`，传入 `typeIdentifier`、阶段 `stage` 和已去除敏感信息的 `message`。Stages are `setup`, `compile`, `download`, `run` and `readback`. Findings suggest next checks. They never retry an action.

### 旧款 S7-1200 / Legacy S7-1200

[西门子 S7-PLCSIM V16 帮助 §2.5.1](https://cache.industry.siemens.com/dl/files/149/109773149/att_1003038/v1/S7-PLCSIMenUS_en-US.pdf#page=11) 列出的标准 S7-1200 仿真固件范围为 V4.0 至 V4.4。保留旧款 CPU，在副本内先做原型号编译。下列 21 个原型号均完成整站编译、保存和重开，均未向原型号仿真器下载。12 个同名 V4.4 目标独立复用，共执行 21 次逻辑对照。

All 21 original CPUs compiled, saved and reopened. Their selected firmware is outside the V16 simulator range. Each row records a separate run on one of 12 matching V4.4 targets. Only the sample logic is compared. Hardware, timing, I/O, communications, motion and safety remain outside the claim.

第一次规划只传 `typeIdentifier`。确认候选后，才在独立副本使用第二次预检的结果。For example, send the following to `plan_plcsim_v16` after confirming the target.

```json
{
  "typeIdentifier": "OrderNumber:6ES7 211-1AD30-0XB0/V2.2",
  "logicOnlyTarget": "OrderNumber:6ES7 211-1AE40-0XB0/V4.4",
  "code": "x := %M114.1;"
}
```

用 [CheckNetwork.xml](../../scripts/fixtures/v16/field/cpu/CheckNetwork.xml) 与 [Main-logic.scl](../../scripts/fixtures/v16/field/cpu/Main-logic.scl) 重建测试时，先核对表内 7 个 M 区地址空闲，每组在两份程序中使用相同的独立编号。只在已授权的空白测试工程使用。Use the same unique code for both projects. The LAD function returns `EnableTest AND SampleValid`. The SCL OB calls it with `00 / 01 / 10 / 11`. Both snapshots must yield `0001`, a true pass bit, the correct program ID, all seven exact addresses, and differing scan counts modulo 20000. The four cases per program give 84 cases, checked twice for 168 output comparisons.

| 原型号 / Source | 订货号 / Order no. | FW | 独立 V4.4 目标 / Target | 编号 / ID | 计数 / Scans | 输出 / Bits |
| --- | --- | --- | --- | ---: | --- | --- |
| CPU 1211C DC/DC/DC | `6ES7 211-1AD30-0XB0` | V2.2 | `6ES7 211-1AE40-0XB0` | 13040 | 6046 → 5963 | `0001` × 2 |
| CPU 1211C DC/DC/DC | `6ES7 211-1AE31-0XB0` | V3.0 | `6ES7 211-1AE40-0XB0` | 13041 | 10634 → 9035 | `0001` × 2 |
| CPU 1211C AC/DC/Rly | `6ES7 211-1BD30-0XB0` | V2.2 | `6ES7 211-1BE40-0XB0` | 13042 | 8814 → 6802 | `0001` × 2 |
| CPU 1211C AC/DC/Rly | `6ES7 211-1BE31-0XB0` | V3.0 | `6ES7 211-1BE40-0XB0` | 13043 | 13807 → 16120 | `0001` × 2 |
| CPU 1211C DC/DC/Rly | `6ES7 211-1HD30-0XB0` | V2.2 | `6ES7 211-1HE40-0XB0` | 13044 | 14135 → 268 | `0001` × 2 |
| CPU 1211C DC/DC/Rly | `6ES7 211-1HE31-0XB0` | V3.0 | `6ES7 211-1HE40-0XB0` | 13045 | 19695 → 19330 | `0001` × 2 |
| CPU 1212C DC/DC/DC | `6ES7 212-1AD30-0XB0` | V2.2 | `6ES7 212-1AE40-0XB0` | 13046 | 6061 → 16367 | `0001` × 2 |
| CPU 1212C DC/DC/DC | `6ES7 212-1AE31-0XB0` | V3.0 | `6ES7 212-1AE40-0XB0` | 13047 | 4146 → 11077 | `0001` × 2 |
| CPU 1212C AC/DC/Rly | `6ES7 212-1BD30-0XB0` | V2.2 | `6ES7 212-1BE40-0XB0` | 13048 | 145 → 364 | `0001` × 2 |
| CPU 1212C AC/DC/Rly | `6ES7 212-1BE31-0XB0` | V3.0 | `6ES7 212-1BE40-0XB0` | 13049 | 8938 → 7949 | `0001` × 2 |
| CPU 1212C DC/DC/Rly | `6ES7 212-1HD30-0XB0` | V2.2 | `6ES7 212-1HE40-0XB0` | 13050 | 16569 → 15463 | `0001` × 2 |
| CPU 1212C DC/DC/Rly | `6ES7 212-1HE31-0XB0` | V3.0 | `6ES7 212-1HE40-0XB0` | 13051 | 10090 → 2624 | `0001` × 2 |
| CPU 1214C DC/DC/DC | `6ES7 214-1AE30-0XB0` | V2.2 | `6ES7 214-1AG40-0XB0` | 13052 | 10707 → 9910 | `0001` × 2 |
| CPU 1214C DC/DC/DC | `6ES7 214-1AG31-0XB0` | V3.0 | `6ES7 214-1AG40-0XB0` | 13053 | 8568 → 8522 | `0001` × 2 |
| CPU 1214C AC/DC/Rly | `6ES7 214-1BE30-0XB0` | V2.2 | `6ES7 214-1BG40-0XB0` | 13054 | 15667 → 1606 | `0001` × 2 |
| CPU 1214C AC/DC/Rly | `6ES7 214-1BG31-0XB0` | V3.0 | `6ES7 214-1BG40-0XB0` | 13055 | 10588 → 13649 | `0001` × 2 |
| CPU 1214C DC/DC/Rly | `6ES7 214-1HE30-0XB0` | V2.2 | `6ES7 214-1HG40-0XB0` | 13056 | 9117 → 13947 | `0001` × 2 |
| CPU 1214C DC/DC/Rly | `6ES7 214-1HG31-0XB0` | V3.0 | `6ES7 214-1HG40-0XB0` | 13057 | 2059 → 1537 | `0001` × 2 |
| CPU 1215C DC/DC/DC | `6ES7 215-1AG31-0XB0` | V3.0 | `6ES7 215-1AG40-0XB0` | 13058 | 795 → 12725 | `0001` × 2 |
| CPU 1215C AC/DC/Rly | `6ES7 215-1BG31-0XB0` | V3.0 | `6ES7 215-1BG40-0XB0` | 13059 | 6217 → 6435 | `0001` × 2 |
| CPU 1215C DC/DC/Rly | `6ES7 215-1HG31-0XB0` | V3.0 | `6ES7 215-1HG40-0XB0` | 13060 | 1980 → 2631 | `0001` × 2 |

### 监控表 / SIM table

在同一桌面打开唯一一张 SIM 表，启动已确认的独立虚拟 CPU，先核对项目视图进程与文件。以下为 `tia_read_plcsim_table` 参数示例。Replace the example PID with the PLCSIM **project view** PID and supply the absolute path of the open .sim16 file. Select exact tag names and addresses. The example uses two Int and five Bool markers. The tool reads twice, without writing, opening a project or starting a CPU.

```json
{
  "processId": 12345,
  "projectPath": "D:\\Lab\\BenchV16\\BenchV16.sim16",
  "tagsJson": "{\"BenchCode\":\"%MW110\",\"BenchTick\":\"%MW112\",\"BenchPass\":\"%M114.0\",\"Bench00\":\"%M114.1\",\"Bench01\":\"%M114.2\",\"Bench10\":\"%M114.3\",\"Bench11\":\"%M114.4\"}",
  "intervalMs": 350
}
```

将返回的 `samples` 连同 `typeIdentifier`、实际仿真目标 `observedTypeIdentifier` 和 `expectedCode` 交给 `verify_plcsim_readback_v16`。表格读取是非原子的，间隔为两次读取之间的等待时间。程序编号和计数用来发现串站、旧值或停滞，CPU 身份需单独核实。实测拒绝了错误地址、缺失变量和错误进程。其他程序可按各自的变量映射读取，再用 `verify_plcsim_cases_v16` 核对独立观测。

Use the fixed seven-marker verifier only for this fixture. For other programs, use a custom map and compare actual observations with `verify_plcsim_cases_v16`. UI snapshots are non-atomic. Check target identity independently. Comparing supplied data alone cannot establish that PLCSIM ran.

### 安全型 / F-CPUs

以下 28 台保留原安全组态。对每台普通 LAD FC 和 SCL OB 分别编译，56 次均为零错误。Openness 整站编译全部返回 `Compiling a failsafe device by openness is not supported.`。插件从归档恢复后识别到 F 功能启用，读取普通块结构、符号及调用，拒绝错误 CPU 的真实样本。分别拦截源码生成预览和仿真下载预览，复核指纹不变。未对 F 站下载、启动或读取运行值，未验证安全程序。

On all 28 stations F capability stayed active. Both ordinary blocks compiled individually with zero errors. V16 Openness rejected whole-station compilation on every F station. This result concerns that interface. It does not establish whether a given F station can run in PLCSIM. The plugin rejected a real sample from a different CPU and blocked both previews on every station. The project fingerprints remained unchanged. There was no F-station runtime test or safety validation.

将 `plc_read_resource` 已确认普通块的 `xml` 与实际 `typeIdentifier` 传给 `review_f_standard_v16`。检查 `verdict`、`issues`、`structure.calledBlocks`、`structure.parts` 及 `structure.components`。每类最多列出 128 个不同名称。仅在已有工程师编译并已授权运行的独立仿真项目中比对普通观测。Use only confirmed ordinary code. Never change safety protection to obtain observations. [TIA Portal Openness V16 manual](https://cache.industry.siemens.com/dl/files/802/109773802/att_1007204/v1/TIAPortalOpenness_en-US.pdf?download=true#page=129).

| 型号 / Model | 订货号 / Order no. | FW | 普通块编译 / Standard blocks | 保护拦截 / Blocked previews | F 仿真 / F run |
| --- | --- | --- | ---: | ---: | --- |
| CPU 1212FC DC/DC/DC | `6ES7 212-1AF40-0XB0` | V4.4 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1212FC DC/DC/RLY | `6ES7 212-1HF40-0XB0` | V4.4 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1214FC DC/DC/DC | `6ES7 214-1AF40-0XB0` | V4.4 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1214FC DC/DC/RLY | `6ES7 214-1HF40-0XB0` | V4.4 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1215FC DC/DC/DC | `6ES7 215-1AF40-0XB0` | V4.4 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1215FC DC/DC/RLY | `6ES7 215-1HF40-0XB0` | V4.4 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1511F-1 PN | `6ES7 511-1FK00-0AB0` | V1.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1511F-1 PN | `6ES7 511-1FK01-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1511F-1 PN | `6ES7 511-1FK02-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1511TF-1 PN | `6ES7 511-1UK01-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1513F-1 PN | `6ES7 513-1FL00-0AB0` | V1.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1513F-1 PN | `6ES7 513-1FL01-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1513F-1 PN | `6ES7 513-1FL02-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1513pro F-2 PN | `6ES7 513-2GL00-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1515F-2 PN | `6ES7 515-2FM00-0AB0` | V1.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1515F-2 PN | `6ES7 515-2FM01-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1515F-2 PN | `6ES7 515-2FM02-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1515TF-2 PN | `6ES7 515-2UM01-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1516pro F-2 PN | `6ES7 516-2GN00-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1516F-3 PN/DP | `6ES7 516-3FN00-0AB0` | V1.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1516F-3 PN/DP | `6ES7 516-3FN01-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1516F-3 PN/DP | `6ES7 516-3FN02-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1516TF-3 PN/DP | `6ES7 516-3UN00-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1517F-3 PN/DP | `6ES7 517-3FP00-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1517TF-3 PN/DP | `6ES7 517-3UP00-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1518F-4 PN/DP | `6ES7 518-4FP00-0AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1518F-4 PN/DP | `6ES7 518-4FP00-3AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |
| CPU 1518F-4 PN/DP MFP | `6ES7 518-4FX00-1AB0` | V2.8 | 2/2 | 2/2 | 未运行 / Not run |

3 个 R/H 订货号本版未做开发或测试。No physical PLC, safety function or redundant system was tested.
