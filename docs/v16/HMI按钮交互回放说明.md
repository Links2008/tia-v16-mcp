# HMI按钮、变量写入与切屏（0.10.0）

0.11.0新增独立的HMI/LAD联动入口，见《HMI与LAD联动说明》。本文继续描述旧独立HMI接口；其行为和结果格式保持。

模拟后端新增单次click事件、固定BOOL/INT值写入和已有画面切换。事件定义单独保存在模拟工程的 `hmiInteractions` 中，引用当前画面、按钮及HMI/PLC符号；它是明确的模拟程序，不是WinCC原生事件XML。

## 工具顺序

1. `hmi_read_interactions(hmiId)` 读取当前定义、配置状态、工程内容版本和程序摘要。
2. `hmi_preview_interactions(hmiId, expectedContentVersion, programJson, replaceExisting)` 校验并生成独立候选文件。已有定义须显式 `replaceExisting=true` 才能替换。
3. 核对候选和绑定后，以返回的 `planId/candidateSha256` 调用 `hmi_apply_interactions`。需要 `--allow-writes`；期限、工程版本、候选摘要、单次应用及保护继续生效。应用不自动保存或运行按钮。
4. `hmi_verify_scenarios(hmiId, expectedContentVersion, scenariosJson)` 执行正常/异常/恢复场景，记录证据；回放只改变临时运行状态，不改工程、保存文件或设备。
5. 诊断PLC/HMI、明确保存。交接时可同时收录PLC与HMI场景，接收端分别从归档模型重放。

## 事件定义

每个按钮仅一个click定义，先按声明顺序写值，最后可切换一次画面。以下片段使用配套示例已有的Operation/Second画面、Run按钮及Command/Enable标签：

```json
{
  "format": "mock-hmi-click-program-v1",
  "writableTags": ["Command"],
  "events": [{
    "screenPath": "p:ScreenFolder/p:Screens/n:Operation",
    "button": "Run",
    "event": "click",
    "enabledTag": "Enable",
    "actions": [
      {"kind": "writeTag", "tag": "Command", "value": true},
      {"kind": "showScreen", "screenPath": "p:ScreenFolder/p:Screens/n:Second"}
    ]
  }]
}
```

`enabledTag` 可省略或为空；指定时须为受测BOOL。`writeTag` 只能写白名单中的BOOL/INT；BOOL使用JSON布尔值，INT使用-32768～32767整数，不接受字符串或隐式类型转换。`showScreen` 必须最后且引用实际已有画面。按钮、画面、标签均从当前工程读取，不猜测路径。

本批使用PLC_Connection上的一对一静态符号绑定。拒绝PLC输入点写入、别名/物理地址重叠、未知/复杂类型以及关联画面中的原生事件、脚本式事件或动态行为。写入白名单是模拟许可，不认证原生PLC访问权限。

## 场景和异常

顶层 `name/scenarios/forbid`；必须包括normal、abnormal、recovery三类。每场景明确 `initialScreen`、`connectionAvailable`、`initialValues:[{tag,value}]` 和 `steps`。初值覆盖模型全部受测标签，每场景独立初始化。

步骤包含 `name/screenPath/button/expectScreen/expectOutcome/expectValues`；可提供 `connectionAvailable` 更新连接状态和 `observations:[{tag,value}]` 模拟外部只读值变化。禁止用observations注入白名单可写变量，以免制造通过结果。每步预期仍须覆盖全部受测标签。

结果码按以下顺序判定：

1. `screen_not_active`：按钮所属画面不是当前活动画面。
2. `connection_unavailable`：事件需要写PLC变量或读取使能标签，但模拟连接不可用。
3. `button_disabled`：使能标签为false。
4. `ok`：执行已验证的动作。

被拒绝事件不写变量、不切屏，之前的运行值保持；连接恢复不自动补发旧点击，需要再次点击。纯画面导航不依赖PLC，可离线执行。场景中的异常只有在结果码、变量值和画面都符合独立预期时才通过。

`forbid` 是变量组合数组，在初始状态和每次点击完成后检查。任何预期失配或禁止组合立即终止，后续步骤/场景标记 `not_run`。不认证一个事件内部动作之间的瞬态；这不是安全联锁证明。

## 版本、保存与交接

修改事件定义也改变完整工程 `contentVersion`，使之前的预览和验证记录失效。场景记录包含 `hmi-interaction-replay-v1`、引擎 `hmi-click-bool-int-v1`、事件程序摘要、源资源摘要、规格摘要、实际写入、切屏和检查结果。

未配置事件的旧工程保留原内容版本算法和序列化形状。含事件的新工程仍保存为 `.mock-tia.json`，新增字段对旧客户端不兼容，应使用0.10.0或支持该字段的版本。旧数据不会自动迁移或覆盖。

含事件的交接包使用v3，增加 `hmi-interactions.json`，最多保留PLC/HMI诊断、保存、PLC场景和HMI场景共5类同版本证据。接收端重放并比较完整HMI记录；单改观察值、程序或引擎标识后重算清单仍会被拒绝。没有HMI场景时明确 `hmiScenarioVerification=not-run`，完整性通过不等于交互验收通过。旧v1/v2包仍可核验。

## 限制与示例

每个事件定义最多64按钮、64受测标签、每按钮16动作，JSON至多1 MiB；每套3～16场景、总256步骤/4096断言，结果至多4 MiB。工程容量、路径、重复字段、摘要和保存冲突保护保留。

运行包附完整事件定义、10步三类场景、实际结果、示例工程JSON及PLC/HMI联合交接包。示例包括整数设定、启动切屏、停止返回、禁用拒绝、断连拒绝、离线导航和恢复后再点击。

不执行PLC扫描或真实通信，不把HMI变量写入自动送入已有LAD场景引擎；两类场景分别验证、共享工程版本。未实现按下/释放、长按、输入框编辑、脚本、原生事件导入或画面渲染；未做V16/PLCSIM/实体设备验收。`simulation=true`，`nativeCompileVerified/runtimeVerified=false`。
