# TIA Portal V16 MCP · AI 自动安装指南

> 本文件面向 Codex、Claude Code、Cursor、Windsurf、Antigravity 等 AI 编程助手。按顺序执行以下步骤即可在 Windows x64 环境下完成安装、校验与接入。

## 适用环境

- 操作系统：Windows 10 / 11 (x64) + .NET Framework 4.8 或更高版本
- **离线模式（推荐默认）**：无需安装 TIA Portal V16、.NET SDK 或 Python，支持 LAD/FBD 模板读写、超大型工程交叉引用、生产安全门禁与 HMI 绘制预览
- **博途原生模式**：需要本机已安装 TIA Portal V16 + Openness，且当前 Windows 用户在 `Siemens TIA Openness` 用户组中

## 已有本地安装包

在新目录完整解压并核对包的 SHA-256。在解压目录运行 `.\Install-Plugin.ps1` 可安装离线模式，原生只读使用 `.\Install-Plugin.ps1 -Mode Native`。分片恢复和旧工程兼容设置详见[升级说明](v16/ux-fixes.md)。

使用本仓库的 `install.ps1` 直接配置客户端时，Codex 优先读取 `CODEX_HOME`，其余客户端按自己的配置位置读取。脚本先检查配置是否可编辑。遇到配置被改动、占用或存在冲突时，先关闭冲突的编辑器并核对备份，再重新安装。环境诊断不写安装标记。可用 `-NoStarPrompt` 关闭安装提示。

## Codex 插件安装

在 PowerShell 中下载并检查发布脚本。以下命令校验 ZIP 对应的 SHA-256 后，将 v1.3.1 注册为 Codex 插件。

```powershell
Invoke-WebRequest -UseBasicParsing -Uri 'https://raw.githubusercontent.com/Links2008/tia-v16-mcp/v1.3.1/install.ps1' -OutFile .\install-tia-v16.ps1
.\install-tia-v16.ps1 -Tag v1.3.1 -Client codex-plugin -Mode offline
```

原生只读将 `-Mode offline` 换为 `-Mode native`，要保留已获准的工程读写权限，每次升级都要加 `-AllowWrites`。原生插件沿用上次的宿主。安装后新建会话验证，不要再按下文手工配置同名服务。手动安装和切换宿主见[插件说明](../plugin-v16/README.md)。

## 其他 MCP 客户端及旧版运行包

### 第 1 步：下载并解压最新 Windows x64 运行包

使用上方已检查的安装脚本。`-Client none` 会显示配置示例，便于手工接入。默认安装目录为 `%LOCALAPPDATA%\TIA-V16-MCP`。需要自定义目录时可追加 `-InstallDir "C:\TIA-MCP"`。

```powershell
.\install-tia-v16.ps1 -Tag v1.3.1 -Mode offline -Client none
```

也可从 [GitHub Releases](https://github.com/Links2008/tia-v16-mcp/releases) 手动下载最新 `Siemens-V16-MCP-*-win-x64.zip` 并完整解压到目标目录（保留 `server/SiemensMCPServer.Mcp.exe` 及完整子目录）。

### 第 2 步：检查本机环境（只读）

若解压目录包含 `Test-V16Environment.ps1`，可执行：

```powershell
.\Test-V16Environment.ps1 -Json
```

检查本机是否具备博途 V16 与 Openness。若未安装博途 V16，离线分析模式仍可直接正常使用。

### 第 3 步：写入当前 AI 客户端的 MCP 配置

请将 `<INSTALL_DIR>` 替换为实际解压路径（使用正斜杠 `/` 或双反斜杠 `\\`），合并到对应客户端配置中（保留其他已有 MCP 服务）：

- **离线模式**（`args` 留空）：
  ```json
  {
    "mcpServers": {
      "tia-v16": {
        "command": "<INSTALL_DIR>/server/SiemensMCPServer.Mcp.exe",
        "args": []
      }
    }
  }
  ```
- **博途 V16 原生模式**（追加 `--tia-version=V16`；如需写入工程再显式加 `--allow-writes`）：
  ```json
  {
    "mcpServers": {
      "tia-v16": {
        "command": "<INSTALL_DIR>/server/SiemensMCPServer.Mcp.exe",
        "args": ["--tia-version=V16"]
      }
    }
  }
  ```
- **Codex (`~/.codex/config.toml`)**：
  ```toml
  [mcp_servers.tia-v16]
  command = "<INSTALL_DIR>/server/SiemensMCPServer.Mcp.exe"
  args = []
  ```

### 第 4 步　验证连接

重载客户端或新建会话后，按安装模式核对结果。

| 模式 | 调用 | 正常结果 |
| --- | --- | --- |
| 离线 | `siemens_offline_catalog` | `v16Adaptation` 为 `1.3.1`，列出 52 项离线操作 |
| 原生 | `tia_list_versions` | `v16Adaptation` 为 `1.3.1`，`selectedEngineeringVersion` 为 `V16`，`writesEnabled` 与安装时所选权限一致 |

如果仍显示旧版，先关闭旧会话，检查是否同时注册了同名的插件和手工服务。无需打开、保存或修改工程来验证连接。详见[本版验证记录](v16/validation-1.3.1.md)。

### 可选的 Star 提示

两种安装脚本共用一次成功提示。安装时传 `-NoStarPrompt` 或将环境变量 `SIEMENS_MCP_DISABLE_STAR_PROMPT` 设为 `1` 可关闭。提示不会打开浏览器或自动点 Star。若这个工具帮到了你，欢迎在[仓库主页](https://github.com/Links2008/tia-v16-mcp)右上角点一下 **Star**。
