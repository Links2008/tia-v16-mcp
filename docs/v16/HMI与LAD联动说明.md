# HMI写入、LAD扫描与反馈（0.11.0）

`tia_verify_coupled_scenarios` 把已配置的模拟HMI click事件与一个受支持的LAD块接在同一组PLC变量上。HMI命令进入LAD读取状态，PLC线圈结果刷新到对应HMI标签，并可用于下一次按钮使能判断。

参数为 `plcId`、`hmiId`、读取返回的LAD块 `path`、当前 `expectedContentVersion` 和JSON字符串 `scenariosJson`。需要先配置并应用HMI事件，回放本身不需要写入权限，不改工程、保存文件或设备。

## 每步顺序

1. 按 `advanceMs` 推进虚拟毫秒，应用明确PLC输入与连接状态。
2. 连接正常时，从PLC当前变量刷新HMI缓存。
3. 执行可选click：按原白名单、使能、活动画面与连接规则判定；成功写入同时进入PLC命令变量。
4. 按导出网络顺序运行 `scans` 次LAD扫描，每个时态实例每扫描计算一次。
5. 连接正常时刷新HMI反馈；断连时保留缓存并标为 `stale`。
6. 独立核对PLC输出、HMI缓存、反馈质量、当前画面、事件结果和实例Q/ET/CV或QU/QD/CV。

同一步多次扫描不增加虚拟时间。点击在当前时间才发生；例如先推进100 ms再点击启动，计时器从此时开始，不能把前面的100 ms算作已经启动。时间跳跃中不推断隐藏输入变化或扫描。

断连只影响HMI通信，不暂停PLC模型。恢复连接后先刷新，再判断按钮使能；不会自动重发断连时被拒绝的点击，也不自动清除PLC命令。

## 规格

顶层：`name`、`feedbackTags`、`scenarios`，可选 `forbidPlc` 与 `forbidHmi`。反馈标签须至少一个，绑定所选LAD写出的只读PLC输出。

每场景明确 `name/category/initialScreen/connectionAvailable/resetInstances=true/initialPlcState/initialHmiValues/steps`，覆盖normal、abnormal、recovery。PLC初值须包含所选LAD全部变量，HMI初值须包含事件与反馈涉及的全部标签。初始连接正常时，两边的绑定值须一致；断连时允许明确提供旧缓存。

PLC值格式：`{"components":["Permit"],"value":true}`；HMI值格式：`{"tag":"Motor_Run","value":false}`。

每步须有：

- `name/advanceMs/scans`，可选 `connectionAvailable`。
- `inputs` 只能注入所选LAD引用的明确PLC输入点；不能注入HMI命令或PLC输出。
- 可选 `click:{screenPath,button}`；省略或null表示只扫描，预期结果为 `no_event`。
- `expectPlc` 覆盖全部PLC线圈输出，`expectHmi` 覆盖全部受测HMI标签。
- `expectScreen/expectOutcome/expectQuality`。质量为 `good` 或 `stale`；点击结果沿用ok、screen_not_active、connection_unavailable、button_disabled。
- `expectInstances` 核对所有时态实例；无时态的布尔块使用空数组。

不接受HMI `observations` 字段。反馈只从PLC模型获得，不能用外部观察值伪造成功。每场景独立复位时态实例；不隐式继承上一场景的末态。

## 支持与保护

首批联动变量限BOOL，支持现有Contact/O/普通及取反Coil和TON/TOF/TP(TIME)、CTU/CTD/CTUD(INT)固定预设模型。ET/CV仍作为实例观察，不直接映射到HMI数值标签。原独立HMI回放的INT能力保持。

HMI命令必须是所选LAD实际读取且未被PLC线圈写入的白名单变量；PLC输出由PLC独占写入。拒绝PLC输入点写入、双重写入者、别名/重叠地址、未知变量、未知指令和动态预设。所选HMI标签必须绑定到该LAD引用的BOOL符号，不把块外变量当作已运行状态。

保留3～16场景、总256步骤、4096扫描、4096断言、20000次模型求值、每步1～100扫描、每场景至多一天虚拟时间及1 MiB规格/4 MiB结果限制。全部规格先校验再执行。

PLC禁止组合在初始状态及每次扫描后检查；HMI禁止组合在初始缓存及每步反馈后检查。任何不符都停止后续步骤/场景，标记 `not_run`。这些检查不认证一个扫描或事件内部的瞬态。

## 版本、交接与兼容

联动结果使用 `hmi-lad-coupled-replay-v1`、引擎 `hmi-lad-bool-time-v1`，绑定完整工程版本、LAD原文摘要、HMI程序与资源摘要以及规格摘要。逐步保留事件前HMI缓存、实际写入、虚拟时间、PLC/HMI检查、反馈质量和实例检查。

含联动证据的交接包使用v4，最多共存6类同版本记录：PLC/HMI诊断、保存、独立PLC场景、独立HMI场景和联动场景。接收端从归档工程重放并比对完整联动结果，返回 `coupledScenarioReplayVerified`；没有联动记录时明确 `coupledScenarioVerification=not-run`。修改结果后重算清单不能替代重放。

旧独立PLC/HMI接口及v1/v2/v3交接包保持兼容；联动记录须使用0.11.0或支持v4的接收端。

## 配套案例与未验收项

案例为 `HmiCommand AND Permit → TON(100ms) → MotorRun`，HMI Command、Enable、Motor_Run分别绑定命令、PLC许可和运行反馈。20步覆盖启动、99/100ms边界、反馈使能按钮、许可中断、故障停止、断连扫描、缓存过期、重连刷新和再次启动；同一步重复扫描不加速计时。

运行包附程序XML、事件定义、完整场景、结果、示例工程JSON和联合交接包。仅证明给定受限模型与独立预期一致；未做WinCC原生事件、真实通信、画面渲染、PLCSIM或设备验收，不认证实际PLC扫描周期或计时精度。
