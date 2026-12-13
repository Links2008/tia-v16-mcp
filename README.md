# TIA Portal V16 MCP · 博途工程助手

[![Windows tests](https://github.com/Links2008/tia-v16-mcp/actions/workflows/tests.yml/badge.svg?branch=main)](https://github.com/Links2008/tia-v16-mcp/actions/workflows/tests.yml)
[![V16 adaptation](https://img.shields.io/badge/version-0.16.5--preview-0969da)](https://github.com/Links2008/tia-v16-mcp/releases/tag/v0.16.5-preview)
[![TIA Portal V16](https://img.shields.io/badge/TIA%20Portal-V16-008781)](docs/v16/使用说明.md)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](build/Test-V16Environment.ps1)
[![MIT License](https://img.shields.io/badge/license-MIT-475569)](LICENSE)

通过 MCP 客户端检查西门子 PLC 梯形图、生成 SCL 源文件、预览 HMI 画面。安装博途 V16 后，还能通过 Openness 在工程副本中导入、编译、保存并读回结果。

[下载与安装](#下载与安装) · [快速开始](#快速开始) · [PLC 与 HMI 样例](scripts/fixtures/v16) · [中文手册](docs/v16/使用说明.md) · [原生验收记录](docs/v16/原生验收清单.md)

## 下载与安装

[v0.16.5-preview 发行说明](https://github.com/Links2008/tia-v16-mcp/releases/tag/v0.16.5-preview) · [SHA-256 校验文件](https://github.com/Links2008/tia-v16-mcp/releases/download/v0.16.5-preview/SHA256SUMS.txt)

| 下载 | 使用方法 |
| --- | --- |
| [原生运行包 · Windows x64](https://github.com/Links2008/tia-v16-mcp/releases/download/v0.16.5-preview/Siemens-V16-MCP-0.16.5-preview-win-x64.zip) | 已安装博途 V16、Openness 和 .NET Framework 4.8 时选用。解压到 `C:\TIA-MCP\native`，按[原生配置](#连接博途-v16)接入客户端。 |
| [离线运行包 · Windows x64](https://github.com/Links2008/tia-v16-mcp/releases/download/v0.16.5-preview/Siemens-V16-MCP-Offline-0.16.5-preview-win-x64.zip) | 无需安装博途或 .NET。解压到 `C:\TIA-MCP\offline`，直接使用下方 JSON 配置。 |
| [五份博途示例工程](https://github.com/Links2008/tia-v16-mcp/releases/download/v0.16.5-preview/Siemens-V16-MCP-0.16.5-preview-projects.zip) | 解压 ZIP，在博途 V16 中选择“解档”，将任一 `.zap16` 还原到新目录。包含两款 PLC 和三款经典面板的基础工程，另附 LAD、交叉引用和 PLCSIM 样例。 |

运行包要保留完整目录。客户端通过标准输入输出启动服务，双击 EXE 不会打开编辑窗口。

## 0.16.5-preview 更新

- **虚拟机桥接**　用随包提供的 `scripts/v16_bridge.py` 在客户端和 Windows MCP 服务之间建立 TLS 1.3 加密连接。默认不监听，启动时需指定本地地址、客户端地址、端口和凭据。桥接不提供写入或下载操作。
- **PLC 与 HMI 静态交叉引用**　`static_cross_references_v16` 可从 WinCC 画面控件追到变量表、PLC 地址和 LAD/SCL 使用点。需要提供导出 XML 和明确的连接映射。离线版共 28 个分析操作。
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

已经解压离线运行包的用户可直接使用下方 JSON 配置。自行编译时，在 Windows 上安装 .NET SDK 8 或更高版本和 Git，随后在 PowerShell 中执行以下命令。首次构建需要访问 NuGet。

```powershell
git clone https://github.com/Links2008/tia-v16-mcp.git
Set-Location -LiteralPath .\tia-v16-mcp
.\build\Build-V16.ps1 -Mode Offline -Destination C:\TIA-MCP\offline
```

构建脚本要求目标目录尚不存在。支持 `mcpServers` 格式的客户端可以使用以下配置。已存在其他服务时，把 `tia-v16` 条目合并到现有配置中。

```json
{
  "mcpServers": {
    "tia-v16": {
      "command": "C:/TIA-MCP/offline/server/SiemensMCPServer.Offline.exe",
      "args": []
    }
  }
}
```

重载客户端后，先用仓库里的 [Logic_LAD.xml](scripts/fixtures/v16/Logic_LAD.xml) 测试。将文件交给能读取本地文件的客户端，或直接粘贴 XML，再发送这条指令。

> 调用 siemens_offline_catalog 确认可用操作，再用 inspect_lad_v16 分析我提供的 XML。列出块名、指令和符号，并对照原始 XML 说明连接顺序。只读分析，保留原文件。

预期会读到 `Logic_LAD`（FC101）。`EnableTest` 和 `SampleValid` 两个触点串联，输出到 `Accepted` 线圈。要查看参数格式，可调用 `siemens_offline_describe`，再用 `siemens_offline_analyze` 提交操作与输入。

### 连接博途 V16

使用预编译原生包时，在解压目录运行 `.\Test-V16Environment.ps1 -Json`，然后配置客户端。自行编译还需 Python 3.9+。下面的构建命令从仓库根目录运行，安装目录与示例不同时请修改 `$tia`。

```powershell
$tia = 'C:\Program Files\Siemens\Automation\Portal V16'
.\build\Test-V16Environment.ps1 -InstallRoot $tia -Json
.\build\Build-V16.ps1 -Mode Native -InstallRoot $tia -Destination C:\TIA-MCP\native
```

把客户端中的 `command` 改为 `C:/TIA-MCP/native/server/SiemensMCPServer.Mcp.exe`，将 `args` 改为 `["--tia-version=V16"]`。服务自动查询 Openness 和 V16 安装注册表。若未识别，可将 `SIEMENS_MCP_V16_API_DIRECTORY` 显式指向安装目录下的 `PublicAPI\V16`。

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

**验证边界**　原生端仍为 62 个工具，新增查询走 `tia_read_extension`。已实测 Linux 虚拟机客户端与 Windows 原生服务之间的桥接，未验证将博途本身放在 Windows 虚拟机内。独立程序在标准版 S7-PLCSIM V16 上验证了固定 CPU 1511 样例。未通过 stdio 写入博途工程，未接入实体 PLC。GitHub Actions 运行共享、离线和本机桥接测试。

## 示例和开发

- [梯形图支持范围](docs/v16/LAD支持范围.md) · [SCL 限幅函数](scripts/fixtures/v16/Logic_SCL.scl) · [引用 DB 与 UDT 的示例](scripts/fixtures/v16/ReadSample.scl)
- [HMI 画面](scripts/fixtures/v16/Panel.xml) · [内部变量表](scripts/fixtures/v16/PanelTags.xml) · [画面预览说明](docs/v16/HMI绘制与预览说明.md)
- [原生工程验证脚本](scripts/verify_v16_openness.ps1) · [stdio 检查脚本](scripts/test_v16_background.py)

在仓库根目录执行回归测试，无需安装博途。

```powershell
dotnet test Tests/SiemensMCPServer.Tests.csproj -c Release -p:RestoreLockedMode=true -p:LangVersion=12.0
dotnet test Offline.Tests/SiemensMCPServer.Offline.Tests.csproj -c Release -p:RestoreLockedMode=true -p:LangVersion=12.0
```

## 来源与许可

本项目基于 [votecoffee/SiemensMCPServer](https://github.com/votecoffee/SiemensMCPServer/tree/63817dd4c621e1a2bfa0f6ed69427295d746a1ec) 适配，沿用 [MIT 许可](LICENSE)。模拟后端包含 [TIA Openness Studio 的部分源码](ThirdParty/TiaOpennessStudio/来源说明.md)。其他依赖见[第三方许可](plugin/licenses)。

本项目由社区维护，与西门子官方无隶属关系。Siemens 工程程序集由用户本机的博途安装提供。
