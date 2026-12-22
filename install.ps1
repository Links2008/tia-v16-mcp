<#
.SYNOPSIS
    一键下载、校验、安装并配置 TIA Portal V16 MCP (Windows x64)。
.EXAMPLE
    irm https://raw.githubusercontent.com/Links2008/tia-v16-mcp/main/install.ps1 | iex
.EXAMPLE
    .\install.ps1 -InstallDir "C:\TIA-MCP" -Mode native -Client codex
#>
[CmdletBinding()]
param(
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'TIA-V16-MCP'),
    [ValidateSet('offline', 'native')]
    [string]$Mode = 'offline',
    [ValidateSet('none', 'codex', 'claude-code', 'cursor', 'claude-desktop', 'antigravity')]
    [string]$Client = 'none',
    [string]$Tag = '',
    [switch]$AllowWrites,
    [switch]$NoStarPrompt
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$Repo = 'Links2008/tia-v16-mcp'
$RepoUrl = "https://github.com/$Repo"

function Test-PreferChinese {
    foreach ($k in @('SIEMENS_MCP_LANG', 'LANG')) {
        $v = [Environment]::GetEnvironmentVariable($k)
        if ($v) {
            if ($v.ToLowerInvariant().StartsWith('zh')) { return $true }
            if (-not $v.ToLowerInvariant().StartsWith('c')) { return $false }
        }
    }
    return [Globalization.CultureInfo]::CurrentUICulture.Name.StartsWith('zh', [StringComparison]::OrdinalIgnoreCase)
}

function Show-FirstInstallStarPrompt {
    if ($NoStarPrompt -or $env:SIEMENS_MCP_DISABLE_STAR_PROMPT -eq '1') { return }
    $markerDir = Join-Path $env:LOCALAPPDATA 'TIA-V16-MCP'
    New-Item -ItemType Directory -Force -Path $markerDir | Out-Null
    $marker = Join-Path $markerDir '.star-prompted'
    try {
        $fs = [IO.File]::Open($marker, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $fs.Dispose()
    } catch {
        return
    }
    Write-Host ''
    if (Test-PreferChinese) {
        Write-Host '✅ TIA Portal V16 MCP 已成功安装！' -ForegroundColor Green
        Write-Host '如果这个开源项目对你有所帮助，欢迎给原作者点一颗 ⭐ Star，你的支持是我持续更新的动力！'
        Write-Host "👉 前往 GitHub 支持作者: $RepoUrl" -ForegroundColor Cyan
    } else {
        Write-Host '✅ TIA Portal V16 MCP has been installed successfully!' -ForegroundColor Green
        Write-Host 'If this open-source project helps you, please consider giving it a ⭐ Star on GitHub — your support keeps updates coming!'
        Write-Host "👉 Support the author on GitHub: $RepoUrl" -ForegroundColor Cyan
    }
}

function Get-ReleaseAsset {
    $headers = @{ 'User-Agent' = 'tia-v16-mcp-installer' }
    if ($Tag) {
        $rel = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/tags/$Tag" -Headers $headers
        $candidates = @($rel)
    } else {
        $candidates = @(Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases?per_page=10" -Headers $headers)
    }
    foreach ($r in $candidates) {
        $asset = $r.assets | Where-Object { $_.name -match '^Siemens-V16-MCP-.*-win-x64\.zip$' } | Select-Object -First 1
        if ($asset) {
            return [pscustomobject]@{
                Tag  = $r.tag_name
                Name = $asset.name
                Url  = $asset.browser_download_url
                Body = [string]$r.body
            }
        }
    }
    throw '未在 GitHub Releases 中找到 Windows x64 运行包。'
}

function Merge-JsonMcpConfig([string]$ConfigPath, [string]$ExePath, [string[]]$ArgsList) {
    $dir = Split-Path -Parent $ConfigPath
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    if (Test-Path -LiteralPath $ConfigPath) {
        Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak.$(Get-Date -Format 'yyyyMMddHHmmss')" -Force
        $raw = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8
        $obj = if ([string]::IsNullOrWhiteSpace($raw)) { [pscustomobject]@{} } else { $raw | ConvertFrom-Json }
    } else {
        $obj = [pscustomobject]@{}
    }
    if (-not $obj.PSObject.Properties['mcpServers']) {
        $obj | Add-Member -NotePropertyName 'mcpServers' -NotePropertyValue ([pscustomobject]@{})
    }
    $entry = [pscustomobject]@{
        command = $ExePath.Replace('\', '/')
        args    = @($ArgsList)
    }
    if ($obj.mcpServers.PSObject.Properties['tia-v16']) {
        $obj.mcpServers.'tia-v16' = $entry
    } else {
        $obj.mcpServers | Add-Member -NotePropertyName 'tia-v16' -NotePropertyValue $entry
    }
    [IO.File]::WriteAllText($ConfigPath, ($obj | ConvertTo-Json -Depth 12), [Text.UTF8Encoding]::new($false))
    Write-Host "已写入 MCP 配置：$ConfigPath" -ForegroundColor Green
}

function Merge-CodexToml([string]$ConfigPath, [string]$ExePath, [string[]]$ArgsList) {
    $dir = Split-Path -Parent $ConfigPath
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $norm = $ExePath.Replace('\', '/')
    $argsToml = if ($ArgsList.Count -eq 0) { '[]' } else { '[' + (($ArgsList | ForEach-Object { "`"$_`"" }) -join ', ') + ']' }
    $block = @"

[mcp_servers.tia-v16]
command = "$norm"
args = $argsToml
"@
    if (Test-Path -LiteralPath $ConfigPath) {
        $raw = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8
        if ($raw -match '\[mcp_servers\.tia-v16\]') {
            Write-Host "检测到 $ConfigPath 已包含 [mcp_servers.tia-v16]，跳过覆写；请核对路径为：$norm" -ForegroundColor Yellow
            return
        }
        Copy-Item -LiteralPath $ConfigPath -Destination "$ConfigPath.bak.$(Get-Date -Format 'yyyyMMddHHmmss')" -Force
        [IO.File]::WriteAllText($ConfigPath, ($raw.TrimEnd() + "`r`n" + $block.TrimStart()), [Text.UTF8Encoding]::new($false))
    } else {
        [IO.File]::WriteAllText($ConfigPath, $block.TrimStart(), [Text.UTF8Encoding]::new($false))
    }
    Write-Host "已写入 Codex 配置：$ConfigPath" -ForegroundColor Green
}

Write-Host '正在查询 TIA Portal V16 MCP 最新 Windows x64 运行包...' -ForegroundColor Cyan
$asset = Get-ReleaseAsset
Write-Host "准备下载：$($asset.Tag) / $($asset.Name)"

$tmpDir = Join-Path ([IO.Path]::GetTempPath()) ('tia-v16-mcp-install-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
try {
    $zipPath = Join-Path $tmpDir $asset.Name
    Invoke-WebRequest -Uri $asset.Url -OutFile $zipPath -UseBasicParsing

    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($asset.Body -match '[0-9a-fA-F]{64}') {
        $matchesAll = [regex]::Matches($asset.Body, '[0-9a-fA-F]{64}') | ForEach-Object { $_.Value.ToLowerInvariant() }
        if ($matchesAll -and -not ($matchesAll -contains $actualHash)) {
            throw "SHA-256 核验未匹配 Release 说明中的摘要（实际：$actualHash），已中止安装。"
        }
        Write-Host "SHA-256 核验通过：$actualHash" -ForegroundColor Green
    }

    $stageDir = Join-Path $tmpDir 'extract'
    Expand-Archive -LiteralPath $zipPath -DestinationPath $stageDir -Force

    $exeRel = 'server\SiemensMCPServer.Mcp.exe'
    if (-not (Test-Path -LiteralPath (Join-Path $stageDir $exeRel))) {
        throw "压缩包缺少核心程序：$exeRel"
    }

    $targetDir = [IO.Path]::GetFullPath($InstallDir)
    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
    Copy-Item -Path (Join-Path $stageDir '*') -Destination $targetDir -Recurse -Force

    $mainExe = Join-Path $targetDir $exeRel
    Write-Host "已解压至：$targetDir" -ForegroundColor Green

    $argsList = @()
    if ($Mode -eq 'native') {
        $argsList += '--tia-version=V16'
        if ($AllowWrites) { $argsList += '--allow-writes' }
    }

    $envScript = Join-Path $targetDir 'Test-V16Environment.ps1'
    if ($Mode -eq 'native' -and (Test-Path -LiteralPath $envScript)) {
        Write-Host '正在执行博途 V16 只读环境检查...' -ForegroundColor Cyan
        & $envScript
    }

    switch ($Client) {
        'codex'          { Merge-CodexToml (Join-Path $env:USERPROFILE '.codex\config.toml') $mainExe $argsList }
        'claude-code'    { Merge-JsonMcpConfig (Join-Path $env:USERPROFILE '.claude.json') $mainExe $argsList }
        'cursor'         { Merge-JsonMcpConfig (Join-Path $env:USERPROFILE '.cursor\mcp.json') $mainExe $argsList }
        'claude-desktop' { Merge-JsonMcpConfig (Join-Path $env:APPDATA 'Claude\claude_desktop_config.json') $mainExe $argsList }
        'antigravity'    { Merge-JsonMcpConfig (Join-Path $env:USERPROFILE '.gemini\antigravity\mcp_config.json') $mainExe $argsList }
        'none' {
            Write-Host ''
            Write-Host '下一步：将以下配置加入你的 MCP 客户端（Codex / Claude Code / Cursor / Antigravity）：' -ForegroundColor Yellow
            Write-Host "  command = `"$($mainExe.Replace('\', '/'))`""
            if ($argsList.Count -gt 0) { Write-Host "  args    = [$($argsList -join ', ')]" }
        }
    }

    Show-FirstInstallStarPrompt
} finally {
    if (Test-Path -LiteralPath $tmpDir) {
        Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
