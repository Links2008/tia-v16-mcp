# 博途 V16 工程助手 · Codex 插件

在 Codex 中分析 PLC 和 WinCC 导出文件，或通过本机博途 V16 在副本中编译和回读。插件自带后台 MCP 服务，不需要单独启动桌面软件。

[v1.3.1 验证记录](../docs/v16/validation-1.3.1.md) · [旧工程升级与中断恢复](../docs/v16/ux-fixes.md)

## 安装

需要 Windows x64、.NET Framework 4.8 和支持 `codex plugin` 的 Codex CLI。核对发布包 SHA-256 后，完整解压到新目录，保留隐藏文件。在该目录打开 PowerShell，选择一条命令。

```powershell
# 离线模式，无需博途
.\Install-Plugin.ps1

# 原生只读
.\Install-Plugin.ps1 -Mode Native

# 原生读写，建议只操作隔离副本
.\Install-Plugin.ps1 -Mode Native -AllowWrites
```

安装后新建 Codex 会话。离线模式请助手调用 `siemens_offline_catalog`，原生模式调用 `tia_list_versions` 检查 `selectedEngineeringVersion` 和 `writesEnabled`。检查 `v16Adaptation` 与包内 `v16-build.json` 的 `pluginVersion` 一致。工程访问还需要本机 Openness 授权。

**升级前**请查看[点表、分片和工程复核](../docs/v16/ux-fixes.md)。现有设备数组可用 `namingMode="legacy"` 保持旧名称。更换顺控模板前请核对启动沿、停止和复位。改用新模式前保存获准保存的副本并结束旧会话。

## 为什么会出现授权窗口

PowerShell 运行安装脚本，不需要为此给 PowerShell 授予博途权限。首次原生安装默认由包内服务直接访问 Openness。博途可能因程序路径、版本或文件内容变化再次请求确认。请核对程序身份，按本机管理要求决定是否允许。安装器不修改 Openness 白名单，也不会自动确认弹窗。

只有在 Windows PowerShell 5.1 x64 已获本机 Openness 授权，且你明确选择由它托管插件时，才使用以下方式。安装器会核对现有授权，不能确认时停止。无需为了这个插件给通用脚本宿主新增权限。

```powershell
.\Install-Plugin.ps1 -Mode Native -NativeHost PowerShell -AllowWrites
```

原生升级沿用上次的宿主。写权限每次都需要 `-AllowWrites`。使用 `-NativeHost Direct` 切回直接启动。非标准路径可传 `-TiaInstallRoot 'D:\Siemens\Automation\Portal V16'`。同一客户端只保留一套 `tia-v16` 注册。切换模式前先保存已授权的工程副本并结束会话。

## 使用和卸载

- 运行 `.\Test-V16Environment.ps1 -Json` 检查本机安装、工程 API 和用户组。原生 V16 默认每个工作进程树上限为 12 GiB，按需使用。现有 `safeguards.json` 的显式限制优先。
- WinCC 编译可能使工程变为已修改。若 `saveRequiredBeforeDetach` 为真，先核对工程路径和保存授权，再保存副本并断开。更多说明见 [V16 手册](../docs/v16/使用说明.md)。
- 卸载执行 `codex plugin remove tia-v16@links2008-tia`，移除本地插件源执行 `codex plugin marketplace remove links2008-tia`。工程副本和导出文件独立保存。

如果它帮你查清了一个信号，欢迎在[GitHub 仓库右上角点一下 **Star**](https://github.com/Links2008/tia-v16-mcp)。安装成功后最多提示一次。使用 `-NoStarPrompt` 或 `SIEMENS_MCP_DISABLE_STAR_PROMPT=1` 可关闭提示。

[项目主页](https://github.com/Links2008/tia-v16-mcp) · [插件格式](https://developers.openai.com/plugins/build/plugins)
