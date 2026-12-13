# HMI工程内生成与完整性检查（0.8.0）

0.10.0在此基础上新增独立的模拟click事件、变量写入和切屏回放，见《HMI按钮交互回放说明》。本文的未实现项描述0.8.0范围；原生事件与渲染仍未验收。

`hmi_preview_generate_package` 从当前模拟工程读取模板、设备清单、现有HMI标签和PLC符号类型，生成新画面/新标签表候选。沿用现有V16原型克隆和带摘要的导入流程，省去手工拼接设备及PLC清单。

## 使用顺序

1. `hmi_read_object` 浏览当前目标，`hmi_read_classic_resource` 读取选定模板的控件名称、XML和字段目录。
2. 读取 `tia_get_status.contentVersion`，调用新预览入口，参数为 `hmiId`、`expectedContentVersion`、`specificationJson`。
3. 核对返回的 `validation`、模板摘要、生成规格摘要和 `nativePreview` 内的候选文件；通过 `hmi_apply_object_plan(planId,candidateSha256)` 应用。
4. 读回、`hmi_compile`、明确保存并重开。需要交接时同时诊断PLC，并使用既有版本交接流程。

预览只生成工作区内的新候选文件，不改工程；未启用写入也可预览，但不能应用。应用不自动编译或保存。同一计划仅能成功应用一次；摘要错误允许核对后重试，实际应用失败应重新预览。

## 最小生成规格

以下示例针对默认合成模板。字段名 `xPath` 区分大小写；实际模板应使用读取返回的字段位置和旧值。

```json
{
  "resources": [{
    "templatePath": "p:ScreenFolder/p:Screens/n:Main",
    "name": "Operation",
    "keepTemplateMembers": false,
    "edits": [{
      "xPath": "//Hmi.Screen.Screen/AttributeList/Number",
      "expectedValue": "1",
      "newValue": "2"
    }],
    "members": [{
      "prototype": "PrototypeField",
      "name": "CountValue",
      "edits": [{"xPath": "//Left", "expectedValue": "10", "newValue": "200"}]
    }, {
      "prototype": "PrototypeButton",
      "name": "RunButton",
      "edits": [{"xPath": "//Text", "expectedValue": "启动", "newValue": "运行"}]
    }]
  }]
}
```

`keepTemplateMembers=false` 只保留明确请求的克隆控件；true保留模板原控件，再添加请求控件，所有名称仍须唯一。新画面必须明确指定不同的画面编号，不能沿用默认模板的编号。

标签表同样用工程内 `templatePath`，成员以原标签为原型克隆。新画面可引用已有标签，也可引用同一次候选中新建的标签；所有绑定会与当前PLC的连接、符号和类型共同核对。示例包展示新画面引用新建 `NewCount` 和已有 `Motor_Run`。

## 校验和版本

- 模板必须属于当前HMI，种类为经典画面或标签表；复用已存在的控件原型，不猜测原生属性和类型。
- 阻止资源/控件/全局标签重名、画面编号冲突、静态矩形越界、缺失字段、重复XML标识和不明确引用。
- 阻止标签未声明、连接/PLC符号不存在、PLC/HMI类型不匹配；调用者不能提交假的PLC清单绕过核验。
- 候选包与现有HMI资源联合验证；已有工程存在结构或绑定问题时须先明确修复，再生成新包。
- 模拟 `hmi_compile` 逐资源检查控件结构与布局，在 `messages.target` 中定位出问题的画面；不再将越界控件记为诊断成功。
- 生成记录保留整个工程 `contentVersion`、规格 `specificationSha256`、源模板摘要及候选摘要。预览后PLC或HMI内容改变，应用均拒绝；不会只看HMI指纹而遗漏PLC改变。

应用继续使用现有指纹、候选文件摘要、基线导出、原子提交和读回检查。生成证据文件位于候选目录的 `package-report.json`；工程交接包包含实际生成后的程序、I/O、HMI资源与同版本诊断记录。生成规格本身是预览工件，不冒充原生验收证据。

## 数量和边界

规格至多1 MiB；每次1～50资源、每资源至多500克隆成员；模板和生成包仍受4 MiB限制，整个模拟工程的2000资源/内容大小限制保留。名称、旧值、路径、摘要和JSON重复属性检查保持启用。

首批仅限合成800×480经典HMI，默认模板含按钮和输入输出框；其他控件须在工程中已有可支持的原型。新入口不覆盖既有资源；修改已有画面仍使用既有带指纹的编辑工具。

未新增按钮事件执行、数值输入运行、页面导航、画面渲染、Unified或真实设备接口。静态矩形检查不认证字体、旋转、动态布局和现场显示。`simulation=true`、`nativeCompileVerified=false`；无真实V16导入/编译/运行验收。
