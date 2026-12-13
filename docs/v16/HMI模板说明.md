# V16 精智面板模板使用说明

本适配针对经典 Comfort Panel。用户暂未确认具体面板型号，不能将它当作 WinCC Unified 的通用接口。

## 模板从哪里来

在合法安装的 TIA Portal V16 中，为目标型号建立最小测试工程，原生导出一张含所需控件的画面和一张变量表。保留完整 `Document`、`Engineering version="V16"`、全部 ID、引用和原型的事件/动画结构。

推荐在模板中准备按钮、文字、输入输出框和状态显示控件。运行时功能依赖原型中已有的事件或动画；适配器只克隆并修改已有字段，不猜测新的西门子 XML 结构。只需按钮时不必准备其他类型。

V16 官方手册要求画面导入的源与目标设备类型匹配，并检查画面尺寸：[Siemens V16 Openness 手册，第 796–797 页](https://cache.industry.siemens.com/dl/files/802/109773802/att_1007204/v1/TIAPortalOpenness_en-US.pdf)。不要把高版本导出文件的版本字符串替换为 V16。

仓库的 `ComfortV16PackageTests` 使用合成 XML，只证明离线算法行为；这些测试字符串不是可直接导入博途的已验证模板。当前没有原生 V16 模板或编译证据。

## 两个离线操作

`inspect_template_v16` 接收：

```json
{
  "xml": "完整的原生 XML 文本",
  "declaredDeviceType": "原工程中的确切型号或设备类型标识"
}
```

它返回版本、资源类型、尺寸、原型名称与类型、来源 SHA-256 和可读取的标量目录。成组原型可用 `inspect_screen_items` 核对其完整子树。`declaredDeviceType` 来自调用者声明，原生设备核验状态保持待验证。

`build_screen_package_v16` 接收：

```json
{
  "templateDeviceType": "原模板所属设备的确切型号",
  "target": {
    "deviceType": "目标设备的同一型号",
    "width": 800,
    "height": 480,
    "existingScreens": [{ "name": "现有主画面", "number": 1 }],
    "existingTagTables": ["现有变量表"],
    "existingTagNames": ["现有标签"]
  },
  "package": {
    "resources": [],
    "plcSymbols": []
  }
}
```

示例中的尺寸与清单仅说明参数格式。必须填写目标工程的实际值，资源数组也必须填写；空资源数组会被拒绝。新建空工程的三个清单允许显式传空数组，已有工程应提供完整清单，不能省略或伪造为空。

`package` 沿用上游 `build_screen_package` 的结构，工具 schema 会完整列出：

- `resources[].kind`：`screen` 或 `tagTable`。
- `templateXml`：完整原生导出字符串；`name`：新资源名。
- `keepTemplateMembers`：是否保留原控件/标签；替换时会检查剩余引用。
- `members[]`：原型名称 `prototype`、新名称 `name` 及可选 `edits`。
- 成组原型的 `members[].childNames` 用于逐一给出所有后代控件的原名和新名，包括内层组。选择顶层组作为原型，例如 `{"prototype":"泵组","name":"P101","childNames":{"反馈组":"P101反馈组","运行反馈":"P101运行反馈","启动按钮":"P101启动按钮"}}`。用 `edits` 修改已存在的显示、绑定或位置字段。内部 ID 引用随复制重映射，涉及控件更名的符号引用需显式核对和更新。
- `edits[]`：已有标量字段的 `xPath`、`expectedValue`、`newValue`；不允许修改原生 ID。
- `plcSymbols[]`：实际 PLC 连接名称 `connection`、符号 `symbol` 和类型 `dataType`。

先检查模板中的路径，再填编辑项。按钮标题/文字使用已存在的文本字段；输入输出框或状态显示的 `Tag/Name` 应与生成的 HMI 标签一致；标签的 `Connection/Name`、`ControllerTag/Name` 和类型必须与 `plcSymbols` 对应。带格式的文字建议用已有 `inspect_screen_texts` 和 `edit_screen_texts`，避免改坏 XML 结构。

## 保护范围

构建前后都核验 V16 版本和画面宽高；新画面名称/编号、标签表名、全局标签名不得与调用者提供的目标清单冲突。重复 ID、悬空内部引用、未声明 PLC 符号、类型不匹配、旧值不匹配会被拒绝。

新建画面检查可解析的静态矩形和线段边界。离线原生候选只接受组偏移为零或同时缺省 `Left`、`Top` 的结构组。工程内模拟生成还可累加明确的组偏移，并按当前面板检查投影后的子控件边界。组内布局需在模板中设置或通过精确标量编辑调整。缺失几何、外部附件、其他版本和 Unified 模板需按各自的原生工作流处理。旋转、运行时动画、脚本和按钮执行效果仍需在博途中验证。

生成操作不覆盖已有资源。修改现有画面时，先读取原生资源，再使用上游的 `edit_xml`、`edit_screen_texts`、`arrange_screen_items`、`rebind_references` 或 `change_screen_items`；这些预览/应用流程会核对旧值和资源指纹。不能通过把目标清单置空来替代更新流程。

## 保存和原生验收

输出保留 `tia-comfort-package-v1` 格式，可交给上游 `build/Write-ComfortPackage.ps1`。必须传入返回的完整包 SHA-256，目标文件夹必须尚不存在；脚本先检查全部文件和摘要再写入。

随后在 V16 环境中执行原生导入预览、应用、读回核对、HMI 与 PLC 编译、保存并重新打开。原生工具在实际执行时仍需重新核验目标项目状态；离线输入清单不能证明目标工程未发生变化。

输出的 `nativeDeviceVerified`、`nativeImportAccepted`、`nativeCompileVerified` 始终为 `false`，`nativeAcceptance` 为 `not-run`。本机没有博途时，这些状态不会因为生成 XML 或单元测试通过而改变。
