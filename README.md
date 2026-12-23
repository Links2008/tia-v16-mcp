# TIA Portal V16 MCP · 博途工程助手

[![Windows tests](https://github.com/Links2008/tia-v16-mcp/actions/workflows/tests.yml/badge.svg?branch=main)](https://github.com/Links2008/tia-v16-mcp/actions/workflows/tests.yml)
[![GitHub Release](https://img.shields.io/github/v/release/Links2008/tia-v16-mcp)](https://github.com/Links2008/tia-v16-mcp/releases)
[![TIA Portal V16](https://img.shields.io/badge/TIA%20Portal-V16-008781)](docs/v16/使用说明.md)
[![Windows x64](https://img.shields.io/badge/Windows-x64-0078D4)](build/Test-V16Environment.ps1)
[![MIT License](https://img.shields.io/badge/license-MIT-475569)](LICENSE)
[![GitHub Stars](https://img.shields.io/github/stars/Links2008/tia-v16-mcp?style=social)](https://github.com/Links2008/tia-v16-mcp)

**在 Codex 里检查 PLC 程序，把变量表同步到 WinCC，再用本机博途 V16 编译并回读工程副本。**

例如，电机状态字用了 `%MW10`，新加的报警位用了 `%M11.7`。两个符号名称不同，却共用一个位。用导出的变量表就能找出这个冲突。改完地址后，还可以沿着引用找到受影响的程序块和画面，在工程副本中检查实际导入结果。

[安装命令](#安装命令) · [应用场景](#应用场景) · [产品对比](#产品对比) · [中文手册](docs/v16/使用说明.md) · [示例文件](scripts/fixtures/v16) · [Star History](#star-history)

## 应用场景

| 你手上的任务 | 可以让助手做什么 | 交付前核对什么 |
| --- | --- | --- |
| 接手一条旧产线 | 分批读取 PLC、WinCC 导出文件，追踪变量写入点、块调用和画面引用 | 未解析的调用、缺失的文件、跨设备同名符号 |
| 增加一组电机或阀岛 | 从点表生成变量表，检查跨表地址重叠，预览批量变更 | 名称、类型、地址范围和已有变量的差异 |
| 修改 LAD、FBD 或 SCL | 检查网络与源文件，生成便于审阅的逻辑草稿和依赖清单 | 未转换网络、原始逻辑和 V16 编译诊断 |
| PLC 和触摸屏联调准备 | 从 PLC 回读结果生成 WinCC 外部变量表，按指定连接预览导入 | 连接名、数据类型、实际地址和重开后的绑定 |
| 交付与复检 | 在隔离副本上编译、保存和归档，换新会话重新解档 | 归档摘要、回读 XML、编译错误及警告 |

### 可以直接发给 Codex 的指令

**离线审查**　把 [PLC 源码](scripts/fixtures/v16/ReadSample.scl) 或你的工程导出文件交给助手。

> 只读检查附件，列出多处写入和地址重叠。每项给出文件、变量、地址范围和判断依据。缺少依赖时单独列出，不要补猜。

**原生复核**　提供一份可用于测试的 `.zap16` 归档。

> 将归档恢复到新目录，确认 PLC 离线。找出连接 BenchLink 对应的 WinCC 变量，对照 PLC 的名称、类型和地址。先给出差异及导入预览，等我确认后只修改副本。编译、保存、重开并回读，列出所有警告，禁止下载到设备。

## 产品对比

| 工具 | 公开资料介绍的典型用法 | 选择本项目的理由 |
| --- | --- | --- |
| [Siemens Industrial Copilot for Engineering](https://press.siemens.com/global/en/pressrelease/siemens-xcelerator-scaling-roll-out-generative-ai-siemens-industrial-copilot) | 在工程环境中生成和解释 SCL，创建 WinCC Unified 可视化初稿 | 现有项目使用 V16 和经典 WinCC 面板，需要在自己的 MCP 客户端中检查导出文件、预览导入和回读绑定 |
| [heilingbrunner/tiaportal-mcp](https://github.com/heilingbrunner/tiaportal-mcp) | 在 VS Code 中浏览 PLC 软件，使用命令行拉取工程内容，可选开启写入 | 需要针对 V16 分析跨表地址冲突和 PLC 到 HMI 的引用，并用同一套工作流验证归档副本 |

对比依据为链接中的公开功能说明，未做同条件性能测试。这个项目尤其适合维护既有 V16 工程的团队。审查人员可以先在没有博途的 Windows 电脑上分析导出文件，再由装有 V16 的工程站执行原生编译。

## 安装命令

运行环境为 Windows x64 和 .NET Framework 4.8。**同一客户端只选一种安装方式**，避免重复注册 `tia-v16`。离线模式无需安装博途。原生模式需要本机 TIA Portal V16、Openness 组件、相应用户组权限及工程所需的软件选件。

### 安装 Codex 插件 v1.0.1

需要支持 `codex plugin` 的 Codex CLI。打开 PowerShell，下载并检查安装脚本，然后执行第二条命令。脚本从 [GitHub Release](https://github.com/Links2008/tia-v16-mcp/releases/tag/v1.0.1) 下载插件，按文件名核对 SHA-256，校验通过后注册到 Codex。默认安装为离线模式。

```powershell
Invoke-WebRequest -UseBasicParsing -Uri 'https://raw.githubusercontent.com/Links2008/tia-v16-mcp/v1.0.1/install.ps1' -OutFile .\install-tia-v16.ps1
.\install-tia-v16.ps1 -Tag v1.0.1 -Client codex-plugin -Mode offline
```

如果需要本机博途，下载脚本后将第二条命令换成以下其中一条。已有插件的用户可按相同方式升级，保留当前宿主。写权限需要每次显式指定。

```powershell
# 原生只读
.\install-tia-v16.ps1 -Tag v1.0.1 -Client codex-plugin -Mode native

# 原生读写，建议只操作工程副本
.\install-tia-v16.ps1 -Tag v1.0.1 -Client codex-plugin -Mode native -AllowWrites
```

**手动安装**　下载 [Windows x64 插件 ZIP](https://github.com/Links2008/tia-v16-mcp/releases/download/v1.0.1/Siemens-V16-MCP-1.0.1-win-x64.zip) 和 [SHA-256 文件](https://github.com/Links2008/tia-v16-mcp/releases/download/v1.0.1/Siemens-V16-MCP-1.0.1-win-x64.zip.sha256)。核对摘要后完整解压到新目录，进入该目录执行 `.\Install-Plugin.ps1`。原生模式参数见[插件说明](plugin-v16/README.md)。

安装后新建 Codex 会话，插件会按需启动后台服务。离线模式让助手调用 `siemens_offline_catalog`，可查看 42 项操作。原生模式提供 82 个工具，先调用 `tia_list_versions` 检查 `selectedEngineeringVersion` 和 `writesEnabled`，再用 `tia_get_status` 检查会话状态。这两组数字分别统计操作和工具。

### 其他 MCP 客户端

使用上面下载的 v1.0.1 安装脚本。例如，在 Cursor 中注册离线服务可执行以下命令。

```powershell
.\install-tia-v16.ps1 -Tag v1.0.1 -Client cursor -Mode offline
```

也可将 `cursor` 换成 `claude-code`、`claude-desktop` 或 `antigravity`。`-Client codex` 保留传统 MCP 注册方式，已使用 `codex-plugin` 的用户请跳过。另见[安装指南](docs/install.md)和[配置向导](docs/site/index.html)。

### 为什么博途有时会询问 PowerShell 授权？

MCP 负责客户端和插件之间的通信。博途 Openness 检查实际访问工程的 Windows 进程。**运行安装脚本本身无需给 PowerShell 授予博途权限。**

- 首次原生安装默认由包内服务直接访问博途。首次访问或更新后，博途可能提示核对服务身份。
- 只有明确选择 `-NativeHost PowerShell` 时，Windows PowerShell 5.1 x64 才会托管服务。此选项要求本机已有相应授权。安装器会检查授权，不会替你批准请求或改写白名单。
- 原生升级保留原有宿主。要恢复直接启动，在手动解压的插件目录中使用 `.\Install-Plugin.ps1 -Mode Native -NativeHost Direct`。每次启用写入都要显式添加 `-AllowWrites`。

[插件升级、卸载与非标准安装路径](plugin-v16/README.md) · [环境检查脚本](build/Test-V16Environment.ps1)

## 工程验证与边界

v1.0.1 插件通过 Codex 调用 V16 Openness，在 S7-1200 工程副本中新增 `CodexReadback`（`UInt`，`%MW80`），从回读 XML 生成 WinCC Basic 变量表，再通过已有的 `BenchLink` 连接导入另一份工程副本。保存重开后，再用新会话独立解档核对名称、类型、地址和连接。两个工程分别在修改后、重开后和独立解档后编译，共六次，均为 0 错误、0 警告。此结果仅覆盖这两份测试工程。

WinCC 编译可能让工程进入已修改状态。检查编译返回的 `projectModified` 和 `saveRequiredBeforeDetach`，核对路径及保存授权后再保存副本并断开。插件不会因为编译通过就自动保存。

离线检查只覆盖已提供的文件。工程编译和回读无法证明现场通信、联锁时序或机器安全。上述验收未向实体 PLC 下载程序。

[原生验收清单](docs/v16/原生验收清单.md) · [梯形图支持范围](docs/v16/LAD支持范围.md) · [HMI 预览](docs/v16/HMI绘制与预览说明.md) · [后台验证脚本](scripts/test_v16_background.py)

## 从源码构建

准备 V16 Openness、.NET SDK 8 或更高版本以及 Python 3.9+。在仓库根目录执行，目标目录和 ZIP 路径需尚未使用。

```powershell
.\build\Test-V16Environment.ps1 -Json
.\build\Build-V16.ps1 -Destination .\artifacts\v16-plugin -PluginZip .\artifacts\Siemens-V16-MCP-local-win-x64.zip
```

构建会生成插件目录、ZIP 和 `.sha256` 文件。包内包含后台 MCP 服务及扩展工作进程，Siemens 工程程序集由本机博途安装提供。

使用真实 Codex CLI 验证插件安装时，可运行 `python scripts/test_v16_plugin.py .\artifacts\v16-plugin --native`。测试使用独立的 Codex 配置，检查多服务共存和首次原生调用，不会打开工程。仅在本机 Windows PowerShell 已有 Openness 授权时，才追加 `--hosted` 测试托管模式和升级。

## 来源与许可

基于 [votecoffee/SiemensMCPServer](https://github.com/votecoffee/SiemensMCPServer/tree/63817dd4c621e1a2bfa0f6ed69427295d746a1ec) 适配，沿用 [MIT 许可](LICENSE)。模拟后端包含 [TIA Openness Studio 的部分源码](ThirdParty/TiaOpennessStudio/来源说明.md)。另见[第三方许可](plugin/licenses)。

本项目由社区维护，与西门子官方无隶属关系。使用三菱 PLC 的工程师也可以查看姐妹项目 [GX Works2 MCP](https://github.com/Links2008/gxworks2-mcp)。

## Star History

<a href="https://www.star-history.com/#Links2008/tia-v16-mcp&Date">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=Links2008/tia-v16-mcp&type=Date&theme=dark" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=Links2008/tia-v16-mcp&type=Date" />
   <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=Links2008/tia-v16-mcp&type=Date" />
 </picture>
</a>
