---
name: edit-hmi-text
description: 从已导出的 Siemens Comfort 画面 XML 生成只读预览、查看图层或检查裁切与遮挡，并检查经典或 Unified 文本列表。适用于离线内容分析。
---

Use the standalone Siemens direct offline connection. Call `siemens_offline_catalog`, then `siemens_offline_describe` for the exact operation and input schema. Call `siemens_offline_analyze` with `operation` and an `input` string containing that operation's JSON object serialized once; the described `inputSchema` applies to the decoded object. Supply exported content inside that object. Use its paging, source hashes and explicit controller connection mappings. Preserve source files and describe missing or opaque evidence accurately.

## 画面绘制预览

1. 在当前操作目录确认有 `inspect_screen_drawing`，再读取其参数说明。只传入用户选定的一张完整经典 Comfort 画面 XML。参数对象使用 `xml` 和可选 `culture`。附件用 `attachments` 传入明确提供的 PNG/JPEG 字节，条目为 `{path, base64}`。相对路径用于匹配附件，XML 里的路径和网址不能授权读取本机文件或网络资源。
2. 首次整屏预览后读取 `layers`。用户要看某层时，用同一份 XML 和附件重跑，`layerXPath` 取该层返回的精确 `xPath`。名称有歧义时先确定层序或路径。对照预览应使用同一图层、语言与渲染条件，并记录各自的 `sourceSha256`。
3. 汇报覆盖数量、主要 `issueCounts` 与对应控件路径。区分缺图占位和损坏附件的拒绝。若 `detailsLimited` 为真，说明诊断详情已截断。若 `previewAvailable` 为假，交付已返回的诊断并标明 SVG 未生成。
4. 需要交付画面时，保留返回的 SVG 原文。需要视觉验收时，用本地预览或截图核对图层遮挡、中文换行和裁切。把结构检查、实际像素观察和 WinCC 原生验收分别记录。
5. 用户要求按工业 HMI 标杆审查时，先按目标面板尺寸核对标题、状态、导航和操作区域，再分别核对命令、反馈、许可、联锁及报警入口。已提供变量表与控制器声明时，可按目录说明检查绑定。运行、故障和失联或陈旧数据的判断以独立的回放或运行证据为准，只有静态 XML 时将这些状态标为待验证。

This profile has no native engineering, file access, worker, controller or shared service route. Do not start a service, invoke another executable, change a profile, or attach to a native project to bypass a missing capability. Report operations outside the catalog as unavailable. Caller-supplied receipts do not establish native or runtime acceptance. Content analysis is read-only; native edits/import/compile/save require a separately accepted engineering deployment and explicit target.
