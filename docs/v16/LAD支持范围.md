# 博途 V16 梯形图支持范围

本模块按模板生成或修改完整 PLC 块 XML。默认保留接口、网络拓扑、指令版本和未选中的元数据。只有显式传入 `declarations` 才会改接口。离线操作不连接 PLC，也不导入或编译工程。

## 操作入口

- `inspect_lad_v16`：读取一个 V16 导出的 LAD OB/FB/FC，返回网络 ID、符号访问 UID、分段符号名称、常量、实例及可编辑性。
- `build_lad_v16`：以完整块 XML 为外壳，按调用方给定顺序复制一个或多个原有网络，修改块名/块号和选定参数。可多次引用同一网络模板，文档级对象 ID 会重新分配。
- `edit_lad_v16`：在指定网络中改已有符号、常量、实例名；其余网络和元数据保持原样。

两个写操作仅返回候选 XML，要求 `expectedSha256` 与完整输入字符串的 UTF-8 SHA-256 一致。每个替换还需要精确旧值。它们不写文件、不覆盖原工程、不改变原始模板字符串。

## 支持方式

| 内容 | 本版方式与边界 |
| --- | --- |
| 常开/常闭触点、普通/置位/复位线圈 | 复制已有 `Contact`、`Coil`、`SCoil`、`RCoil` 网络；保留取反标记，修改已有符号绑定。 |
| 串联、并联 | 完整复制模板的接线和 `O` 分支结构。检查已知基础端口及引用；本版不从任意布尔表达式自动合成新拓扑。 |
| TON/TOF/TP、CTU/CTD/CTUD | 复制模板，改已有访问符号、常量或实例组件名；保留端口、指令版本、实例作用域和块接口。不会自动创建实例 DB，也不推断 CPU 支持。 |
| FC/FB 调用 | 保留现有 `CallInfo` 参数及调用目标；允许改连入的符号/常量和已有实例名。没有根据函数名推断接口或更换调用签名。 |
| 未知指令 | 检查时列出并标为不可编辑。拒绝复制或编辑含未知指令的选中网络；编辑其他网络时仍原样保留。 |
| 空 LAD 网络 | 原生导出中的空 `NetworkSource` 可检查和原样保留，不作为逻辑模板复制或改参数。 |
| 边沿和触发器 | `PContact`、`NContact`、`R_TRIG`、`F_TRIG`、`Sr`、`Rs`。保留已有实例和引脚，兼容模板中的 `SR`、`RS` 拼写。 |
| 比较及数据处理 | `Eq`、`Ne`、`Gt`、`Ge`、`Lt`、`Le`、`Move`、`Add`、`Sub`、`Mul`、`Div`。按既有网络编辑参数，保留类型和端口。 |
| 数组、结构体 | 可改已存在的整数字面量下标。普通结构体成员按组件路径替换。变量下标、间接访问和复杂组件保留原样，具体下标范围交给博途编译器检查。 |
| 标题、注释、接口 | 按语言编辑网络纯文本，用空字符串清空。可在现有分区中增删基础声明、修改类型，Static 只适用于 FB。 |

仓库的 18 个示例分别在 1214C 和 1511-1 PN 的独立 V16 副本上用编辑后的候选验证。其他工程的地址、类型和接口需单独检查。详见[本版验证记录](0.16.4验证记录.md)。

## 校验层级

本版限定于已公开原生样本证实的 `Engineering version="V16"` + `FlgNet/v4` 模板格式，不把它外推为所有 V16 历史版本/兼容 API 的格式。其他命名空间会被拒绝，绝不通过改版本号转换。离线检查包括对象 ID 唯一性、网络内 UID 唯一性、接线引用和基础端口。高级指令端口仍需要 V16 验证，返回 `requiresNativePortValidation=true`。所有结果固定返回 `nativeCompileVerified=false`。

这些检查不是完整 Siemens XSD 校验，不证明符号存在、参数类型兼容、实例唯一、程序逻辑正确或设备可运行。修改 Time/数值常量仅替换 XML 文本并保留原类型；最终语法和范围由 V16 编译器判断。

## 依据

- [Siemens V16 Openness 手册，11/2019](https://cache.industry.siemens.com/dl/files/802/109773802/att_1007204/v1/TIAPortalOpenness_en-US.pdf)：第 827 页说明网络 schema 应从安装目录取得，第 871 页说明 LAD/FB/FC/OB 的 XML 导入；不将手册中的旧 schema 文件名推断为所有 V16 实际导出命名空间。
- [公开原生 V16 Update 1 导出](https://github.com/mking2203/CodeGeneratorOpenness/blob/7ceff738e01687ba6aa99c569daecc05879916be/Sample/plcBlock_LAD_Block_Logic.xml#L82)：第 3 行是 `Engineering V16`，第 10 行记录 `V16 Update 1`，第 82/143 行使用 `FlgNet/v4`。同提交的 [阀门原生导出](https://github.com/mking2203/CodeGeneratorOpenness/blob/7ceff738e01687ba6aa99c569daecc05879916be/Sample/LAD_Valve_V0.1.xml#L90) 核对了串联及 SCoil/RCoil。只读核验格式，没有把该 GPL 仓库的样本或代码复制到本项目；公开导出也不能替代本机 V16 编译验收。
- [Siemens 官方 BitLogicNetworks 示例](https://github.com/siemens/modular-application-creator-use-cases/blob/main/MAC_use_cases/Model/UseCases/BitLogicNetworks.cs)：用于交叉核验 Contact/Negated/接线的结构，示例本身使用较新 FlgNet 版本，不能充当 V16 验收。
- 已只读核对第三方仓库所收录的 Siemens V16 `SW.PlcBlocks.LADFBD_v4.xsd` / `SW.PlcBlocks.Access_v4.xsd` 中的元素和属性签名。未复制或分发该 schema 或第三方 GPL 实现代码；实际工程应使用本机 V16 安装自带文件。

## 后续原生验收

1. 在独立工程副本中，使用真实 V16 导出的接点/线圈、串并联、置位复位、定时器、计数器、FC/FB 调用模板。
2. 对每类模板生成候选，核对差异，再走既有 `plc_preview_xml_import` / `plc_apply_object_plan` 导入流程。
3. 运行 `plc_compile`，保留 Siemens 错误/警告和块读回证据。
4. 保存并重新打开副本，复核网络、符号、实例和元数据。通过后才能记录相应原生验收结论。
