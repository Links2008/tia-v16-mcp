# V16 工程审查与回放 / Engineering review and replay

[中文首页](../../README.md) · [English](../../README.en.md) · [合成样例 / Fixtures](../../scripts/fixtures/v16)

这些离线操作已随 [v1.1.0](validation-1.1.0.md) 发布。先调用 `siemens_offline_catalog` 查操作，再用 `siemens_offline_describe` 取参数。下列 JSON 是解码后的对象。调用 `siemens_offline_analyze` 时将对象序列化一次，放入 `input`。

These operations run on supplied data. Discover them in the installed catalog. Examples below show the decoded object. Serialize it once into the `input` string. Never transmit customer files outside the authorized environment.

## 1. 点表与 HMI / I/O and WinCC

- `read_io_workbook_v16` 收到 `xlsxBase64` 时返回工作表名。传入精确 `sheet` 名称，按列字母读取。例子中表头在第 1 行，点名、类型、地址和注释依次在 B、C、D、E 列。
- Supply standard XLSX bytes encoded as Base64, without a data URL prefix. Omit `sheet` to list worksheets. Read literal values only. Selected formula cells are rejected. No Office automation, external references or macros are executed.

```json
{"xlsxBase64":"<base64>","sheet":"总点表","headerRow":1,"nameColumn":"B","typeColumn":"C","addressColumn":"D","commentColumn":"E","offset":0,"maxItems":200}
```

Keep the workbook unchanged. Collect `tags` and corresponding `sourceRows` while `page.hasMore` is true, setting `offset` to `page.nextOffset`. The extractor defaults to `externalWritable=false`. Review access rights and addresses before import. Input is capped at 4,000,000 Base64 characters, 16,384 nonempty data rows and 500 rows per page. Only conventional SpreadsheetML worksheets and explicit cell coordinates are supported.

1. 用原始点表和**已有工程导出**做 `io_table_audit_v16`。若来源是 Excel，合并所有页后用标准 CSV 编码器写出 `Name,Address,DataType,Comment`，保留 `sourceRows` 对应关系。每台 PLC、每个版本分别核对。不要用刚生成的 XML 代替原工程。
2. Pass approved `tags` and a `tableName` to `build_tag_table_v16`. The builder accepts up to 2,048 tags, subject to output size. Check the entire list for duplicate names and overlaps before dividing it into smaller tables.
3. 把回读的 PLC XML 作为 `resources`，提供 `deviceId`、`path`、`xml`。用 `build_hmi_from_plc_v16` 指定 `hmiTableName` 和已有的 `connectionName`。同一连接只能使用一台 PLC 的资源。候选 XML 不会自动导入。
4. For an accessible, one-dimensional GlobalDB array with supported scalar elements, use symbolic mode and explicitly select indices, for example `"arrayIndices":{"DB_Line.Ready":[1,3]}`. Check bounds against the export. Read `skipPage.nextOffset` into `skipOffset` until complete. Do not import if `candidateAvailable` is false.

`io_table_audit_v16` 支持最多 16,384 行、2 Mi 个字符的 CSV，仍受总输入上限约束。每类明细共用 `offset` 和 `maxItems`（默认 64，最大 256）。读取 `page.nextOffset` 直到 `hasMore=false`，每页的 `counts` 为全量统计，不应相加。

| Output | Interpretation |
| --- | --- |
| `verdict=differences` | Check `conflictingDeclarations`, `ambiguousSymbols`, address and type mismatches, and HMI evidence. Resolve version conflicts before comparing again. |
| `verdict=incomplete` | No counted discrepancy, but key evidence is missing. Check `coverage` and limitations. |
| `verdict=matched_supplied_evidence` | Supplied evidence matched the checks performed. This cannot establish complete coverage of a project or deployed controller. |
| `unusedInLogic` | `not_checked` means program evidence was absent. `undeclared` means a declaration is missing. `no_reference_in_supplied_files` is limited to the analyzed files. None of these permits automatic deletion. |

**导入前核对工程语言和连接。** 用目标工程已启用的 `culture`。集成连接可按符号访问 PLC 变量和指定的 DB 数组元素。只有独立连接名时，先检查它能否解析目标 PLC 符号。仅有绝对地址的独立屏样例使用 `addressAccessMode="Absolute"`，不要直接套用到优化 DB。

Use an enabled project language for `culture`. Check that a symbolic connection resolves the target PLC. A connection name alone does not establish symbol access. The standalone Basic check used absolute PLC addresses. Do not infer absolute offsets for optimized DBs.

## 2. 交接与改动 / Handover and change review

`generate_plc_docs_v16` 接收 `resources` 或同会话的 `sessionId`。可选 `includeHtml=true`。交接文档包含信号、访问方向、块、网络、UID、路径和文件摘要。检查 `truncated` 与 `limitationCount`，缺少文件时另列待办。

Use `compare_lad_networks_v16` with `beforeXml` and `afterXml` of the same named block. Check `headerChanged` separately. Networks are paired by position. An insertion can shift later pairs. Color marks endpoint text changes, including UID changes. The simple rung view only covers supported series contacts and coils. Complex branches use endpoint lists. This is a review aid, not a native LAD renderer or equivalence proof. For larger blocks, pass `nextOffset` back as `offset` and lower `maxItems`. Use `change_impact_lad_v16` separately for dependency analysis.

## 3. 采样回放 / Boolean trace replay

将 [replay.json](../../scripts/fixtures/v16/replay.json) 作为参数起点。将 [Logic_LAD.xml](../../scripts/fixtures/v16/Logic_LAD.xml) 的完整字符串填入 `xml`，对完全相同的字符串按 UTF-8 计算 SHA-256，小写十六进制填入 `expectedSha256`。使用 `replay_lad_trace_v16`，四帧预期依次为 `blocked`、`condition_disagrees`、`active`、`unknown`。

Normalize an authorized export to CSV with an integer `timeMs` column in strictly increasing order. Map each other header in `columns` to a scoped symbol, preserving the component boundaries. Values are `0`, `1`, `true`, `false` or blank. A blank stays unknown. Do not forward-fill samples. Up to 128 signals, 16,384 samples and 100 frames per page are supported. Keep `traceSha256` and `sourceSha256` with the report.

`changed` 表示相邻记录不同，包含缺值变化。仅解释给定块在每个采样时刻的条件。无法证明真实装载版本、采样同步、锁存历史或故障因果。此操作不连接 PLC。

## 4. 条件诊断与 PLCSIM / Diagnostic template and simulation checks

Use `expand_plc_template_v16` with the following object.

```json
{"pattern":"permissive_monitor","blockName":"FB_ConditionReport","conditions":["Ready","Available"]}
```

`sources` 是诊断 FB 候选，`AllPresent` 反映所有条件是否满足，`FirstMissing` 按列表优先级给出首个缺失条件序号，0 表示没有缺失。此序号没有时间先后含义。模板不直接控制设备，也不能用作安全逻辑。

`bench` contains result DB and test FB candidates, a watch table, `cases` and `planSha256`. Review the expected results against independent requirements. In a separate, authorized V16 simulation project, compile the candidates and run the test FB in PLCSIM only. Check the completed run before reading `Actual_<output>[index]` from the result DB. Cases share the DUT instance. Reset or isolate stateful scenarios independently.

调用 `verify_plcsim_cases_v16` 时，把 `bench.cases` 和 `bench.planSha256` 原样传给 `cases` 与 `expectedPlanSha256`。`observations` 来自实际观测，每项提供从 1 开始的 `index` 与 `actual` 对象。布尔值和数值保留 JSON 类型。以下为演示结构的合成观测。

```json
[{"index":1,"actual":{"AllPresent":true,"FirstMissing":0}},{"index":2,"actual":{"AllPresent":false,"FirstMissing":1}},{"index":3,"actual":{"AllPresent":false,"FirstMissing":2}}]
```

Exact checks report missing and mismatched outputs separately. The digest identifies the ordered test cases only. It does not attest simulator identity, code revision, timing or execution. Generated cases are examples and require independent review. The existing [V16 PLCSIM runner](../../scripts/verify_v16_plcsim.py) is limited to its dedicated fixture.
