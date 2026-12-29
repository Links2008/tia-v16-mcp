# V16 使用说明补充 · 点表、分片与工程复核

本页适用于 [v1.3.1 正式版](https://github.com/Links2008/tia-v16-mcp/releases/tag/v1.3.1)。已下载的 v1.3.0 仍使用原接口。新建会话后，离线查询 `siemens_offline_catalog`，原生查询 `tia_list_versions`，查看 `v16Adaptation`。构建包还可核对 `v16-build.json` 的 `pluginVersion`。客户端显示的通用服务版本是另一个字段。

## 升级已有工程

- `expand_plc_template_v16` 的 `device_array` 默认使用 `namingMode="group"`，按设备组区分生成的标识符。同一工程有多条线、每条线都有 M1 时，先确认 `groupName` 各不相同。沿用旧名称的工程，先传 `namingMode="legacy"`，核对变量、块、DB、调用与 HMI 引用，再决定是否迁移。生成器不会重命名原工程。
- `state_machine` 的启动改为上升沿触发。核对停止、复位、故障、超时及暂停后重新计时的行为。示例只用于普通逻辑，不能代替机器的安全功能。
- CSV 现会指出未闭合引号、歧义表头、列错位、地址位号越界及标量位宽冲突。例如 `Real` 不能用 `%MW10`。字地址和双字地址不能通过自动改名互换。请按原点表检查地址和占用范围。
- JSON 使用真正的布尔值。写入 `"false"` 这样的字符串会报错。原生批处理须先用 `dryRun=true` 核对覆盖范围、外部访问属性、目标语言与名称冲突。

## 从 Excel 找到工程里的同一行

1. `read_io_workbook_v16` 仅传 `xlsxBase64` 可列出工作表。选表后指定 `sheet`、`headerRow` 与各列字母。默认按 A 到 D 读取名称、地址、类型和注释。
2. 从 `offset=0` 开始，后续请求传入第一页的 `selectionSha256` 作为 `expectedSelectionSha256`，用 `page.nextOffset` 继续，直到其为 `null`。遇到摘要不匹配，丢弃旧页并重新选表。
3. 按返回顺序对齐 `tags` 与 `sourceRows`。将完整点表整理成带表头的 `ioCsv`，每条数据对应一个 Excel 行号，原样传给 `io_table_audit_v16` 的 `sourceRows`。带换行、双引号或分隔符的注释请用 CSV 写入器编码。跨页重复和地址重叠需要合并后检查。
4. 多站导出可用 `plcId` 选择目标。地址能唯一对应声明时可以辅助定位。缺程序、缺 HMI 画面、缺列或仅提供地址时，先看 `verdict`、`coverage`、`counts` 与原行号。`consistent=true` 仅说明现有证据之间未发现所检查的冲突。

## 大工程中断后继续

在同一服务进程使用 `xref_session_v16`。先 `create`，再 `ingest` 不同的 `deviceId` 与 `path`。超大单文件使用 `ingest_chunk`，片号从 0 开始。建议从首片提供完整 XML 的 `expectedSha256`。

| 遇到的情况 | 后续操作 |
| --- | --- |
| 断线或重复片号 | 查 `summary.pendingUploads` 的 `missingChunks`，只补缺片。进程已经重启时重建会话。 |
| 不再上传新版本 | 使用 `cancel_upload`，传入 `sessionId`、`deviceId` 和 `path`。已经索引的旧文件会保留。`remove` 同时移除索引。 |
| 分片闲置超过 5 分钟，或整表校验、解析失败 | 检查 `summary.interruptedUploads`，重发完整文件。决定继续用旧索引时明确取消本次更新。 |
| 分页时索引内容有更新 | `query` 续页携带 `expectedRevision`。版本过期时重新读取摘要并从第 0 条开始。 |
| 资源不足或会话已过期 | 用完即 `close`。会话闲置 30 分钟后到期。保留原始导出以便重新索引。 |

使用 `summary` 复核待传内容、未解析项和受保护对象。监控表引用的 `access` 为 `watch`，不能据此推断程序已经读取该信号。

## 大表传输与分页

- 生成 PLC 变量表、监控表或 HMI 变量表时，大文件从 `xmlChunkIndex=0` 开始。后续请求保持原输入不变，将整表 `sha256` 传给 `expectedXmlSha256`，按 `xmlChunk.nextIndex` 继续。
- 检查片号连续、`count` 一致和各片 `chunkSha256`。按顺序原样拼接 `xmlChunk.text`，不加换行、不改行尾，用 UTF-8 无 BOM 校验 `totalUtf8Bytes` 和整表 `sha256`。校验完成后才能预览导入。任何单片都不能作为 XML 单独导入。
- 设备组返回过大时，按 `outputPart` 分别获取 `sources`、`tagTableXml` 和 `watchEntries`。XML 部分也可分片。按 `watchPage.nextIndex` 传回 `watchPageIndex` 收齐各张监控表。源码与 PLC 变量表只处理一次。单表完整条目序列化给 `plc_create_watch_table` 的 `entriesJson`，先预览。
- `build_hmi_from_plc_v16` 需要确认所选 `plcId` 与实际连接一致。省略 `filterSymbols` 表示全部。空筛选或未找到的名称会报错。分别核对 `candidateAvailable`、`skipPage` 和 `alarmPage`，不能只检查前几条报警建议。
- 交接文档、重命名计划和用例核对按 `page.nextOffset` 翻页。轨迹回放使用顶层 `nextOffset`。支持 `expectedSelectionSha256` 的操作在续页时传回首个摘要。返回量可能随文本长度缩小，勿用请求的页长直接累加。

## 逐页复核工程与基线

- 对 `production_safety_audit_v16`、`io_table_audit_v16`、`baseline_drift_audit_v16`，使用 `page.nextOffset` 与首次响应的 `selectionSha256` 续页，后者作为 `expectedSelectionSha256`。每页统计覆盖整个输入。不要把各页总数再相加。
- 遇到 `program_not_provided`，请补齐该站的程序块或完整 SCL。仅有变量表、数据块、监控表、声明或空程序体，不能说明逻辑已核对。受保护文件与未完成上传也会限制结论。
- 基线对比默认每页 64 行。使用 `findingCount` 查看发现总数，`findingRowCount` 包含长明细的续行。同一设备、路径和规则下，按 `detailOffset` 分别拼接各个列表，`detailTotal` 为最长列表的总长度。按 `page.hasMore` 判断是否继续。重新建立比较时请对旧基线和新导出同时使用相同版本的工具，XML 缩进的归一化规则已有更新。
- 真实导出的 XML 可能只含 TIA 自动生成的符号。核对原始 SCL、变量表与程序块，避免从一个符号名推断出物理地址。漂移规则仅提供差异线索，不能作为功能安全证明。

## 编译前后分别确认

`plan_symbol_refactor_v16` 的 `blockedReasons` 会说明同名、缺声明、跨站、保护对象、证据缺口或仅返回部分页面等原因。重命名 PLC 变量时，先在完整候选表中保留其他声明并核对集合指纹。批量新增变量不会删除旧名。HMI 端核对变量表中的 `ControllerTag` 链接，再检查引用它的画面。

`hmi_compile` 返回 `hmi_start_screen_missing` 时，在目标 HMI 的 WinCC 运行系统设置中选择实际应启动的画面，再编译。工具不会代替工程师选择画面。保存、关闭、重新打开及回读需分别核对。只有编译记录时，仿真、实际面板运行和现场设备行为均未验证。

## 多客户端与本地桥接

- 多个客户端同时启动或退出时，资源登记会等待其他会话释放锁。出现 `native resource ledger is busy` 时，先查看现有会话和工程状态。保留资源记录与锁文件。不能因一次超时就重新发送工程写入。
- 可用 `python scripts/test_v16_contention.py <解压目录> --records 430` 在有 V16 运行环境的 Windows 上复查双客户端。此测试只读取本地扩展，使用临时目录中的模拟记录。运行脚本取自源码包。
- 使用可选的 TLS 桥接时，首次初始化需要 OpenSSL 3。默认依次检查 PATH 与 Git for Windows 的常规安装目录。非标准位置用 `--openssl` 明确指定。已存在的证书目录会保留。生成过程失败时会尝试清理刚创建的凭据文件，其他文件保持原样。

## English migration notes

After upgrading, open a new session and check that `v16Adaptation` is `1.3.1`. Call `siemens_offline_catalog` in offline mode or `tia_list_versions` in native mode. Keep `namingMode="legacy"` for existing device arrays until you review references. New arrays default to group-qualified names. Check the rising-edge start, reset and timeout behavior of regenerated state machines. Preserve Excel row numbers across pages. Use the server's next offset and pin the selection hash whenever available. Inspect pending and interrupted uploads before relying on an index. Reassemble XML exactly and verify its UTF-8 SHA-256 before import. Compile and reopen an isolated project copy separately from any simulator or device tests.
