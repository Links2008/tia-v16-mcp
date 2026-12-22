# TIA Portal V16 MCP · 博途工程助手

[![Windows tests](https://github.com/Links2008/tia-v16-mcp/actions/workflows/tests.yml/badge.svg?branch=main)](https://github.com/Links2008/tia-v16-mcp/actions/workflows/tests.yml)
[![Version v1.0](https://img.shields.io/badge/version-v1.0-0969da)](https://github.com/Links2008/tia-v16-mcp/releases/tag/v1.0)
[![TIA Portal V16](https://img.shields.io/badge/TIA%20Portal-V16-008781)](docs/v16/使用说明.md)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](build/Test-V16Environment.ps1)
[![MIT License](https://img.shields.io/badge/license-MIT-475569)](LICENSE)
[![GitHub Stars](https://img.shields.io/github/stars/Links2008/tia-v16-mcp?style=social)](https://github.com/Links2008/tia-v16-mcp)

通过 MCP 客户端检查西门子 PLC 梯形图/功能块图、生成 SCL 源文件、分析超大型工程静态交叉引用与调用链影响面、执行生产级静态安全门禁审查（含可打印 HTML 验收报告）、预览 HMI 画面。安装博途 V16 后，还能通过 Openness 在隔离工程副本中导入、编译、保存并读回结果。

[下载与安装](#下载与安装) · [AI 自动安装](docs/install.md) · [快速开始](#快速开始) · [PLC 与 HMI 样例](scripts/fixtures/v16) · [中文手册](docs/v16/使用说明.md) · [原生验收记录](docs/v16/原生验收清单.md)

## 下载与安装

### 方式一：让 AI 自动安装（推荐）

复制下面这句话发给 Codex、Claude Code、Cursor、Windsurf 或 Antigravity，AI 会自动下载运行包、校验 SHA-256、解压并写入配置：

```text
帮我安装并配置 TIA Portal V16 MCP：https://raw.githubusercontent.com/Links2008/tia-v16-mcp/main/docs/install.md
```

### 方式二：PowerShell 一键安装

```powershell
irm https://raw.githubusercontent.com/Links2008/tia-v16-mcp/main/install.ps1 | iex
```

### 方式三：手动下载 ZIP / 网页配置向导

[**查看 v1.0 发布页与 Windows x64 运行包**](https://github.com/Links2008/tia-v16-mcp/releases/tag/v1.0) · [全部 Releases](https://github.com/Links2008/tia-v16-mcp/releases) · [网页配置向导](docs/site/index.html)

解压到 `C:\TIA-MCP` 等新目录，保留完整目录结构。离线分析和博途原生共用一个程序，均需 Windows x64 和 .NET Framework 4.8 或更高版本。运行 MCP 无需安装 .NET 8、SDK 或 Python。桥接及仿真脚本另需 Python。

> 💡 如果这个开源项目对你的博途/工控开发有所帮助，欢迎顺手点击页面右上角给原作者点一颗 ⭐ Star，你的支持是持续更新的动力！

**从旧版升级**　原生用户保留 `--tia-version=V16` 参数。离线用户将 `SiemensMCPServer.Offline.exe` 改为新目录下的 `server/SiemensMCPServer.Mcp.exe`，参数留空。

[五份博途示例工程](https://github.com/Links2008/tia-v16-mcp/releases/download/v0.16.5-preview/Siemens-V16-MCP-0.16.5-preview-projects.zip)（选用，沿用 v0.16.5 的样例）。解压后在博途 V16 中选择“解档”，将 `.zap16` 还原到新目录。

## v1.0 更新（2026-12-22）

- **生产级静态安全门禁、I/O 三方核验与防篡改基线比对**：新增 3 项纯内存只读生产分析操作（离线分析扩展至 **32** 项，全部开放至只读 TLS 桥接）：
  - `production_safety_audit_v16`：扫描 SimaticML XML 与纯文本 `.scl` 中的多写冲突、Slice 位片与整字写重叠、F-CPU 安全块边界、绝对地址 `%Q`/`%M` 硬编码、缺失网络标题与 HMI 绑定断链，支持 `includeHtmlReport=true` 输出可打印 SAT 验收报告；
  - `io_table_audit_v16`：电气 CSV 点表 ↔ PLC 变量表/逻辑 ↔ HMI 绑定三方一致性核验；
  - `baseline_drift_audit_v16`：受控基线 vs 现场程序防篡改语义风险比对（检出安全块变更、常闭互锁删减、新增绝对地址写入与时间/常量篡改）。
- **多语言触摸屏预览修复**：修复 `HmiSession.Generation.cs` 画面 SVG 预览硬编码 `"zh-CN"` 问题，改为优先显式 `culture` 或工程首个激活语言，防止非中文工程误报 `captionUnavailable`。
- **零门槛安装与 Star 引导**：新增 AI 自动安装手册（`docs/install.md`）、PowerShell 一键安装脚本（`install.ps1`）与静态配置向导页（`docs/site/index.html`），并在一键安装与非 `-Json` 环境自检通过后提供一次性中英文 Star 提示。

## 0.16.7-preview 更新

- **超大型工程分片增量交叉引用与影响面引擎**　新增 `xref_session_v16`（纯内存只读，支持分批 `ingest` / 单文件最高 16 MiB 分片 `ingest_chunk` / 延迟跨连接 HMI 联结 / BFS 调用链 `impact` / 多写冲突与未解析调用 `summary`），同时修复 `static_cross_references_v16` 的 5 类真实工业 XML 解析缺陷。
- **LAD/FBD 模板与接口编辑扩展**　放开标准 FBD（`FlgNet/v4`），支持 `TypedConstant`、`SliceAccessModifier` 位片保真、高频标准指令集、扩展接口类型（`String[n]`/引号 UDT/一维 `Array`）及大型块精简输出参数 `includeInspection=false`。
- **F-CPU 代码级安全硬护栏与生产级读写边界**　新增 `SafetyGuard` 永久禁止修改/删除/导入任何 `F_LAD`/`F_FBD`/`F_DB`/`F_STL` 安全对象与安全 XML；`SafeguardSettings` 新增 `ReadOnlyProjectPaths`（强制只读主工程，保留只读与 `.zap16` 备份）、`AllowedWriteGroups`、`ProtectedObjectPatterns` 与 `MaxTiaArchiveMiB`（默认 2 GiB，突破 `.zap16` 64 MiB 单成员限制）。
- **SCL 源放置、TLS 桥接与运维加固**　`SourcePlacement` 支持 `(* ... *)` 块注释、真实工程引号块名及 V16 自动头属性回读；基线导出跳过旁观加密块/安全块至 `skippedProtected`；修复 `v16_bridge.py --once` TCP RST 断连挂起与超 8 MiB 防崩，统一 64 KiB 管道缓冲。详见[0.16.7 验证记录](docs/v16/0.16.7验证记录.md)。

## 0.16.6-preview 更新

- 两个运行包合为一个。与上一版两个 ZIP 合计的 38.79 MiB 相比，下载量减少约 92%。
- PLC、Comfort 和工程扩展共用一份工作程序与依赖，每个扩展仍单独校验并在独立进程中运行。
- 默认只开放离线分析。使用[博途原生模式](#连接博途-v16)时才需要本机 V16 和 Openness。
- [精简包复验记录](docs/v16/0.16.6验证记录.md)　标准 S7-PLCSIM V16 连续三次读回预期值。Alpine 虚拟机分别连接原生和离线模式，两轮均返回相同的 52 条静态引用。记录内说明了 QEMU 直接转发的断开限制。

## 0.16.5-preview 更新

- **虚拟机桥接**　用随包提供的 `scripts/v16_bridge.py` 在客户端和 Windows MCP 服务之间建立 TLS 1.3 加密连接。默认不监听，启动时需指定本地地址、客户端地址、端口和凭据。桥接不提供写入或下载操作。
- **PLC 与 HMI 静态交叉引用**　`static_cross_references_v16` 可从 WinCC 画面控件追到变量表、PLC 地址和 LAD/SCL 使用点；大型工程（10 MiB+ / 数百个块）可用 `xref_session_v16` 分批/分片建增量索引、毫秒级多维查询与调用链影响面追踪。离线模式共 29 个分析操作。
- **PLCSIM V16 复验**　独立脚本在私有桌面启动标准版虚拟 CPU，编译指定 S7-1500 样例，载入后读取 SIM 表并检查扫描计数。仅用于配套样例，不是通用下载工具。
- [部署步骤、参数、验证结果与限制](docs/v16/0.16.5验证记录.md) · [交叉引用示例](scripts/fixtures/v16/crossrefs) · [仿真主程序](scripts/fixtures/v16/simulation/Main.scl)

## 0.16.4-preview 更新

- 用 `tia_retrieve_offline_project` 校验可信的本地 `.zap16` 和 SHA-256，在独立目录解档并后台打开。
- `plc_preview_generate_source` 支持为 SCL、DB、UDT 指定子组。可以选择替换同名外部源，或在生成后清理本次新建的源。
- [18 个 LAD 模板](scripts/fixtures/v16/lad)覆盖边沿、比较、Move、算术、SR/RS 和数组。支持编辑常量下标、网络标题、注释与基础接口声明。
- [V16 经典文本表示例](scripts/fixtures/v16/DemoTexts.xml)支持元数据和结构变更检查。编译摘要优先展示有描述的错误和警告。
- [参数示例、验证范围和复跑命令](docs/v16/0.16.4验证记录.md)

## 0.16.3-preview 更新

- 对能完整识别的单个 SCL 函数，只备份目标和相关清单。覆盖前重新检查，写入后通过 V16 回读函数。多声明或依赖不明时保留完整校验。
- HMI 预览在同一次独占访问内复用画面和标签表。应用时重新读取，保留画面编号和绑定检查。
- 原生服务移除 8 个模拟专属入口。带进度令牌的请求每 8 秒发送心跳，编译错误和警告优先显示。
- [实测数据、适用范围和复跑命令](docs/v16/0.16.3验证记录.md)

## 选哪种模式

| | 离线分析 | 博途原生 |
| --- | --- | --- |
| 本机环境 | Windows x64，无需安装博途 | Windows x64、TIA Portal V16、Openness、对应 STEP 7 或 WinCC 组件 |
| PLC | 检查 LAD 网络，按模板替换符号、常量和实例 | 导入 LAD XML，从 SCL、DB、UDT 等源文件生成对象并编译 |
| HMI | 生成 SVG 预览，检查控件越界、重叠、对比度和绑定 | 导入经典面板画面和标签表，读回对象、坐标和引用 |
| 工程 | 返回候选内容，不改工程 | 可查询硬件目录、读取组态地址、创建独立工程、校验解档、保存和归档 |

## 快速开始

客户端通过标准输入输出启动服务，双击 EXE 不会打开编辑窗口。使用下面的配置启动离线分析。已有其他服务时，将 `tia-v16` 条目合并到 `mcpServers`。

```json
{
  "mcpServers": {
    "tia-v16": {
      "command": "C:/TIA-MCP/server/SiemensMCPServer.Mcp.exe",
      "args": []
    }
  }
}
```

重载客户端后，先用仓库里的 [Logic_LAD.xml](scripts/fixtures/v16/Logic_LAD.xml) 测试。将文件交给能读取本地文件的客户端，或直接粘贴 XML，再发送这条指令。

> 调用 siemens_offline_catalog 确认可用操作，再用 inspect_lad_v16 分析我提供的 XML。列出块名、指令和符号，并对照原始 XML 说明连接顺序。只读分析，保留原文件。

预期会读到 `Logic_LAD`（FC101）。`EnableTest` 和 `SampleValid` 两个触点串联，输出到 `Accepted` 线圈。要查看参数格式，可调用 `siemens_offline_describe`，再用 `siemens_offline_analyze` 提交操作与输入。

### 连接博途 V16

在解压目录运行 `.\Test-V16Environment.ps1 -Json`，确认本机已安装博途 V16 和 Openness。

沿用上方 `command`，将 `args` 改为 `["--tia-version=V16"]`。服务自动查询 Openness 和 V16 安装注册表。若未识别，可将 `SIEMENS_MCP_V16_API_DIRECTORY` 显式指向安装目录下的 `PublicAPI\V16`。

1. 调用 `tia_list_versions` 和 `tia_list_processes`，按路径和进程号选择独立工程副本。
2. 用 `tia_attach` 连接，再用 `tia_get_status`、`plc_list_targets` 和 `tia_read_device_hardware` 核对目标。
3. 需要写入时，先备份工程，再显式追加 `--allow-writes`。检查预览和变更范围后，分别执行应用、编译和保存。

> 首次访问可能出现西门子授权窗口。后台创建的独立工程应先保存再断开。服务退出时未保存的修改可能丢失。

## 已验证的范围

| 设备 | V16 工程验证 | 结果 |
| --- | --- | --- |
| S7-1200 CPU 1214C V4.4 | LAD、SCL、UDT、DB、变量表、多文件依赖和回滚 | 软件 0 错误、0 警告。首次整站编译 1 条警告 |
| S7-1500 CPU 1511-1 PN V2.8 | LAD、SCL、UDT、DB、变量表、多文件依赖和回滚 | 软件 0 错误、0 警告。首次整站编译 2 条警告 |
| KTP700 Basic PN、KTP700 Mobile、TP900 Comfort | 800 × 480 画面、4 个控件、内部 Int 变量 | 指定起始画面后，重开和解档均为 0 错误、0 警告 |
| TP700 Comfort | 早期版本的 MCP 画面生成、导入、重开和读回 | 工程编译 0 错误、0 警告 |

两款 CPU 的首次整站编译均提示未配置保护级别，1511 还提示显示屏未设密码。面板样例使用内部变量，首次导入空工程后需在 WinCC 运行系统设置中将起始画面设为 `PanelTest`。

**验证边界**　原生端有 62 个工具。跨虚拟机验证使用 Linux 客户端和 Windows 主机上的精简包，涵盖原生和离线两种模式。未验证将博途本身装在 Windows 虚拟机内。随包独立脚本在标准版 S7-PLCSIM V16 上验证了固定 CPU 1511 样例。未通过 stdio 写入博途工程，未接入实体 PLC。GitHub Actions 运行共享、离线和本机桥接测试。

## 示例和开发

- [梯形图支持范围](docs/v16/LAD支持范围.md) · [SCL 限幅函数](scripts/fixtures/v16/Logic_SCL.scl) · [引用 DB 与 UDT 的示例](scripts/fixtures/v16/ReadSample.scl)
- [HMI 画面](scripts/fixtures/v16/Panel.xml) · [内部变量表](scripts/fixtures/v16/PanelTags.xml) · [画面预览说明](docs/v16/HMI绘制与预览说明.md)
- [原生工程验证脚本](scripts/verify_v16_openness.ps1) · [stdio 检查脚本](scripts/test_v16_background.py)

自行构建合并包需本机 V16 Openness、.NET SDK 8 或更新版本和 Python 3.9+。在仓库根目录执行下列命令，按安装位置修改 `$tia`。目标目录必须尚不存在。

```powershell
$tia = 'C:\Program Files\Siemens\Automation\Portal V16'
.\build\Build-V16.ps1 -InstallRoot $tia -Destination C:\TIA-MCP
```

在仓库根目录执行回归测试，无需安装博途。

```powershell
dotnet test Tests/SiemensMCPServer.Tests.csproj -c Release -p:RestoreLockedMode=true -p:LangVersion=12.0
dotnet test Offline.Tests/SiemensMCPServer.Offline.Tests.csproj -c Release -p:RestoreLockedMode=true -p:LangVersion=12.0
```

## 来源、许可与姐妹项目

本项目基于 [votecoffee/SiemensMCPServer](https://github.com/votecoffee/SiemensMCPServer/tree/63817dd4c621e1a2bfa0f6ed69427295d746a1ec) 适配，沿用 [MIT 许可](LICENSE)。模拟后端包含 [TIA Openness Studio 的部分源码](ThirdParty/TiaOpennessStudio/来源说明.md)。其他依赖见[第三方许可](plugin/licenses)。

**姐妹项目（三菱 PLC）**：如果你同时在做三菱 FX3U/Q 系列与 GX Works2 / GX Simulator2 工程，欢迎查看 **[GX Works2 MCP](https://github.com/Links2008/gxworks2-mcp)**。

本项目由社区维护，与西门子官方无隶属关系。Siemens 工程程序集由用户本机的博途安装提供。

---

## Star History

<a href="https://www.star-history.com/#Links2008/tia-v16-mcp&Date">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=Links2008/tia-v16-mcp&type=Date&theme=dark" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=Links2008/tia-v16-mcp&type=Date" />
   <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=Links2008/tia-v16-mcp&type=Date" />
 </picture>
</a>
