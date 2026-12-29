# v1.3.1 · 工程复核与恢复验证

[English](#english) · [如何升级与恢复](ux-fixes.md) · [返回项目主页](../../README.md)

## 从用户遇到的问题复测

| 场景 | 复测结果 |
| --- | --- |
| 原生服务中建立交叉引用索引，再调用另一项分析 | 点表核对、生产审查、工程文档、符号重命名计划和 HMI 生成均能复用同一 `sessionId`。修复前 0/5，修复后 5/5 |
| 大工程的结果超过首页 | 基线对比可读完 512 条差异。含中文和 emoji 的 2,048 个变量可分 7 片取回，拼接后核对完整 XML 的 UTF-8 长度及 SHA-256 |
| 上传一半后闲置 305 秒 | 旧索引保留，未完成的更新进入 `interruptedUploads`。重传完整文件或明确放弃更新后再复核 |
| 多台 PLC 有同名变量 | 合并两个测试工程的 84 份回读文件，无范围的重命名计划报告歧义。指定 `plcId` 后只返回对应站点的 HMI 候选 |
| 缺少程序、存在受保护块或索引不完整 | 审查指出资料缺口。监控表中的 `watch` 引用不会被当作程序读取 |
| 两个客户端同时启动 | 在 430、1,400、3,500 和 4,000 份模拟记录下，两个客户端均完成本地测试并正常退出。历史记录较多时启动仍会变慢 |

## TIA Portal V16 工程副本

使用本次修复的候选构建，在独立的 V16 实例中导入、编译、保存、关闭、重开和回读。每个 PLC 工程使用 29 份源文件、7 张变量表及 6 张监控表。测试变量只使用 M 区。

| 测试对象 | 首次编译和重开后编译 | 回读 |
| --- | --- | --- |
| CPU 1214C · 6ES7 214-1AG40-0XB0 · V4.4 | 两次均 0 错误、0 警告 | 42 个对象、262 个字段，12 项预览 |
| CPU 1511 · 6ES7 511-1AK02-0AB0 · V2.8 | 两次均 0 错误、0 警告 | 42 个对象、262 个字段，12 项预览 |
| WinCC Basic、Mobile、Comfort | 配置起始画面后，三类均两次 0 错误、0 警告 | 每类复核 4 个控件的布局和内部变量 |
| 三类 WinCC 均未指定起始画面 | 每类均出现预期的编译错误 | 三类均收到 `hmi_start_screen_missing`，工具不会自动选择画面 |

本版没有新增 PLCSIM 站点测试，也没有连接实体 PLC、运行实体面板或验证机器动作。历史仿真记录见 [v1.3.0](validation-1.3.0.md)。`v16-build.json` 中的 `nativeAcceptance` 是打包时的状态。上述记录来自独立测试工程，不能代替目标工程的验收。

## English

In the native service, all five consumers of a cross-reference session could reuse the same index after the fix. The baseline test retrieved all 512 differences. A 2,048-tag Unicode table was reassembled from seven chunks and verified against the complete XML digest. An upload left idle for 305 seconds was reported as interrupted while the previous index remained intact.

Using a release candidate, we compiled isolated CPU 1214C V4.4 and CPU 1511 V2.8 projects in TIA Portal V16, saved them, reopened them and compiled again. Both passes produced zero errors and warnings on both targets. Each project yielded 42 objects and 262 fields for readback, plus 12 previews. WinCC Basic, Mobile and Comfort projects passed both builds with a configured start screen. All three negative cases reported `hmi_start_screen_missing`.

The package manifest records the build step. The checks above used separate test projects. This release adds no new PLCSIM runs or physical device tests. See the [earlier simulation records](validation-1.3.0.md) and [migration notes](ux-fixes.md#english-migration-notes).
