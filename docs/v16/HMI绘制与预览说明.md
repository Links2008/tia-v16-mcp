# HMI 绘制与预览（0.14.0）

画面生成支持命名网格。已有画面的移动、对齐、等距分布和缩放工具增加网格操作。绘制检查会返回静态 SVG，供应用前核对控件位置、标签与文字。

## 新画面自动排版

在 `hmi_preview_generate_package` 的画面资源中提供 `grids`。每组按 `names` 的顺序从左到右、从上到下排列，保留控件宽高。

```json
{
  "names": ["Run", "Stop", "Reset"],
  "grid": {
    "region": {"left": 520, "top": 184, "width": 232, "height": 160},
    "columns": 2,
    "gap": 16
  }
}
```

省略 `columns` 时选择区域容得下的最大列数，最多16列。省略 `gap` 时使用12像素间距。每张画面最多16组，总控件最多500个。同一控件只能出现在一组中。

指定网格或克隆整组后，生成结果的 `drawingPreviews` 提供画面路径、XML 摘要、SVG 路径与摘要和检查计数。核对候选后继续使用 `hmi_apply_object_plan`。预览与当前工程版本、面板规格、指纹和候选摘要关联。

## 整理已有画面

先读取 `hmi_read_classic_resource`，再通过 `tia_read_extension` 调用 `comfort/inspect_screen_layout`，使用返回的精确选区与边界。

通过 `tia_preview_extension` 调用 `comfort/arrange_screen_items`。参数使用 `action="grid"`、`items` 和上面的 `grid` 对象，核对后用 `tia_apply_extension_plan` 应用。

网格支持同一画布或图层上的独立矩形控件。区域不足、画布越界、选区过期、名称重复、未知几何或固定控件冲突都会拒绝。先绘制且完整包住内容的矩形可作为底板。线段的移动和对齐沿用现有工具，并保留端点方向和原生几何一致性。

## 绘制检查

通过 `tia_read_extension` 调用 `comfort/inspect_screen_drawing`，参数为 `{"xml":"完整画面XML","culture":"zh-CN"}`。离线版可通过 `siemens_offline_analyze` 使用同名操作。

结果包含画布尺寸、原文摘要、SVG、覆盖数量、问题计数和最多64条问题详情。

| 检查项 | 提示内容 |
| --- | --- |
| outOfBounds | 静态边界超出画布 |
| overlap | 矩形边界存在潜在重叠，线段单独预览 |
| smallButton | 按钮小于44×44像素 |
| lowContrast | 可识别的显式前景色与背景色对比度低于4.5 |
| captionUnavailable | 指定语言的静态文字缺失或超出解析能力 |
| unsupportedGeometry | 控件几何无效，或组的偏移不明确 |
| missingAttachment | 找不到该控件引用的显式附件 |
| unsupportedImageReference | 图像引用格式、路径或文件类型无法用于静态预览 |

预览可识别按钮、输入输出框、文本、矩形、圆或椭圆、线段和带静态附件的图像控件。未知形状使用外框占位。IO 框缺少静态文字时显示标签名。预览支持逗号分隔的 RGB 和六位 Hex 颜色，使用替代字体。

普通静态文字按源文本中的换行分行。经典富文本按已有段落和 `<br/>` 分行，行距使用预览字体。文字受原控件边界裁切。

### 嵌套组与图层

- 模拟预览把 `Hmi.Screen.Group` 中完整、明确的 `Left` 和 `Top` 视为组内坐标偏移。嵌套时逐级累加，直线的两个端点一起移动。两个字段均缺失时按纯结构组处理。任一字段缺失或无效时，报告该组及其无法定位的控件。
- 每层保留控件自身的绘制顺序。所有直接图层的 `Index` 均为有效且唯一的非负整数时，由小到大绘制。否则使用 XML 顺序。结果中的 `layerOrder` 显示实际采用的规则。
- 先调用一次得到 `layers`，把目标图层的 `xPath` 原样放入下一次调用的 `layerXPath`。随后 SVG、遮挡检查和附件使用情况按该层计算。

### 图片附件

对画面控件直接包含的 `Graphic` 或 `Image` 字段，预览识别单个 `external="path"` 引用。示例字段为 `<Graphic external="path">assets/pump.png</Graphic>`。将附件原始字节转为 Base64 并填入 `attachments`。

```json
{"xml":"完整画面XML","attachments":[{"path":"assets/pump.png","base64":"图片字节的Base64"}]}
```

只接受静态 PNG、常用 8 位 JPEG。最多 16 张，单张 128 KiB、总计 256 KiB，每张最长边 4096 像素且总像素不超过 4,194,304。使用安全相对路径，允许 Windows 分隔符并忽略路径大小写。预览按内容 SHA-256 去重，保持图片宽高比。结果返回尺寸、格式、摘要及使用情况。

附件只用于本次绘制，路径仅用来匹配显式字节。SVG 中只生成固定图片类型的数据链接和自身的片段引用。缺失图片会显示占位。传入附件通过尺寸预检与 Windows 图像组件解码后才可嵌入。PNG 同时核对块校验、压缩像素行与 Adler-32。校验失败返回明确错误。

每次最多 500 个控件、64 个图层。过大的 SVG 通过 `previewAvailable=false` 表示，问题详情是否受限由 `detailsLimited` 标识。组内坐标约定、运行时动态图层、旋转、实际字体和 WinCC 设备效果仍需原生验收。

## 验收样例

配套800×480合成面板包含反馈区、命令区、原生水平线段、两项变量绑定和三只按钮。相同控件排版前存在4处重叠，排版后全部检查项为零。SVG经过浏览器实际渲染，13条文字通过裁切检查。该面板和截图可用于检查绘图能力，实际工程继续以自己的设备模板和绑定为准。
