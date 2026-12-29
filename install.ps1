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
    [ValidateSet('none', 'codex-plugin', 'codex', 'claude-code', 'cursor', 'claude-desktop', 'antigravity')]
    [string]$Client = 'none',
    [string]$Tag = '',
    [switch]$AllowWrites,
    [switch]$NoStarPrompt
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }

if ($AllowWrites -and $Mode -ne 'native') {
    throw '离线模式不能开启工程写入。'
}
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
        $candidates = @(Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers)
    }
    foreach ($r in $candidates) {
        $asset = $r.assets | Where-Object { $_.name -match '^Siemens-V16-MCP-[0-9A-Za-z.+_-]+-win-x64\.zip$' } | Select-Object -First 1
        if ($asset) {
            $shaAsset = $r.assets | Where-Object { $_.name -eq ($asset.name + '.sha256') } | Select-Object -First 1
            if (!$shaAsset) { $shaAsset = $r.assets | Where-Object { $_.name -match '^SHA256SUMS(\.txt)?$' } | Select-Object -First 1 }
            return [pscustomobject]@{
                Tag    = $r.tag_name
                Name   = $asset.name
                Url    = $asset.browser_download_url
                ShaUrl = if ($shaAsset) { $shaAsset.browser_download_url } else { '' }
                Single = $shaAsset -and $shaAsset.name -eq ($asset.name + '.sha256')
                Body   = [string]$r.body
            }
        }
    }
    throw '未在 GitHub Releases 中找到 Windows x64 运行包。'
}

# Only replace the raw JSON values owned by this installer. Re-serializing the
# whole profile can truncate nested client data and change dates or large numbers.
# Mask comments without moving string/value offsets. Some clients allow JSONC.
function Get-TiaJsonView([string]$Text) {
    return [regex]::Replace($Text, '"(?:[^"\\]|\\.)*"|//[^\r\n]*|/\*[\s\S]*?\*/', {
        param($match)
        if ($match.Value.StartsWith('/')) { return ' ' * $match.Length }
        return $match.Value
    })
}

function Assert-TiaJson([string]$Text) {
    try { $null = (Get-TiaJsonView $Text) | ConvertFrom-Json -ErrorAction Stop }
    catch { throw '无法解析客户端 JSON 配置。请检查括号、引号和重复键，原文件未改动。' }
}

function Get-TiaJsonFields([string]$Text) {
    $view = Get-TiaJsonView $Text
    if (-not $view.TrimStart().StartsWith('{')) { throw '目标 JSON 配置项必须是对象。请检查 mcpServers 结构。' }
    $fields = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    $depth = 0
    $start = -1
    $name = $null
    foreach ($token in [regex]::Matches($view, '"(?:[^"\\]|\\.)*"|[,\[\]{}:]')) {
        $value = $token.Value
        if ($depth -eq 1) {
            if ($value -eq ',' -or $value -eq '}') {
                if ($start -ge 0) {
                    if ($fields.ContainsKey($name)) { throw 'JSON 配置中存在重复字段，未写入。' }
                    if ($null -eq $name) { throw 'JSON 键必须使用双引号。' }
                    $part = $view.Substring($start, $token.Index - $start)
                    $position = $start + $part.Length - $part.TrimStart().Length
                    $fields.Add($name, [pscustomobject]@{ Start = $position; Value = $Text.Substring($position, $part.Trim().Length) })
                }
                $start = -1
                $name = $null
            } elseif ($value -eq ':') { $start = $token.Index + 1 }
            elseif ($start -lt 0 -and $value.StartsWith('"')) { $name = $value | ConvertFrom-Json }
        }
        if ($value -eq '[' -or $value -eq '{') { $depth++ }
        if ($value -eq ']' -or $value -eq '}') { $depth-- }
    }
    return $fields
}

function Set-TiaJsonField([string]$Text, [string]$Name, [string]$Value) {
    $fields = Get-TiaJsonFields $Text
    if ($fields.ContainsKey($Name)) {
        $old = $fields[$Name]
        return $Text.Remove($old.Start, $old.Value.Length).Insert($old.Start, $Value)
    }
    $suffix = if ($fields.Count) { ',' } else { '' }
    return $Text.Insert((Get-TiaJsonView $Text).IndexOf('{') + 1, ('"' + $Name + '": ' + $Value + $suffix))
}

function Merge-JsonMcpConfig([string]$Text, [string]$Command, [string]$Arguments) {
    if ([string]::IsNullOrWhiteSpace($Text)) { $Text = '{}' }
    Assert-TiaJson $Text
    $fields = Get-TiaJsonFields $Text
    $servers = if ($fields.ContainsKey('mcpServers')) { $fields['mcpServers'].Value } else { '{}' }
    $list = Get-TiaJsonFields $servers
    $entry = if ($list.ContainsKey('tia-v16')) { $list['tia-v16'].Value } else { '{}' }
    $old = Get-TiaJsonFields $entry
    if ($old.ContainsKey('url') -or $old.ContainsKey('serverUrl') -or
        ($old.ContainsKey('type') -and ($old['type'].Value | ConvertFrom-Json) -ne 'stdio')) {
        throw '已有同名远程服务 tia-v16。请核对原注册，未覆盖。'
    }
    $entry = Set-TiaJsonField $entry 'command' $Command
    $entry = Set-TiaJsonField $entry 'args' $Arguments
    $result = Set-TiaJsonField $Text 'mcpServers' (Set-TiaJsonField $servers 'tia-v16' $entry)
    Assert-TiaJson $result
    return $result
}

# Recognize complete TOML statements, including arrays, comments and multiline strings.
function Get-TiaTomlStatements([string]$Text) {
    $tokens = '(?s)"""(?:\\.|"(?!"")|[^"\\])*"{3,5}|''{3}.*?''{3,5}|"(?:[^"\\\r\n]|\\[^\r\n])*"|''[^''\r\n]*''|#[^\r\n]*|[\[\]{}''"]|\r?\n'
    $stack = [Collections.Generic.Stack[string]]::new()
    $start = 0
    $end = -1
    foreach ($m in [regex]::Matches($Text, $tokens, [Text.RegularExpressions.RegexOptions]::None, [TimeSpan]::FromSeconds(2))) {
        $value = $m.Value
        if ($value -eq '[' -or $value -eq '{') { $stack.Push($value) }
        elseif ($value -eq ']' -or $value -eq '}') {
            if (!$stack.Count -or ($stack.Pop() + $value) -notin @('[]','{}')) { throw 'TOML 括号不匹配，未更改配置。' }
        } elseif ($value -eq '"' -or $value -eq "'") { throw 'TOML 引号未闭合，未更改配置。' }
        elseif ($stack.Count -eq 0 -and $value.StartsWith('#')) { $end = $m.Index }
        elseif ($stack.Count -eq 0 -and $value.EndsWith([char]10)) {
            if ($end -lt 0) { $end = $m.Index }
            $code = $Text.Substring($start, $end - $start).TrimEnd()
            if ($code.Trim()) { [pscustomobject]@{ Start = $start; Code = $code; Next = $m.Index + $m.Length } }
            $start = $m.Index + $m.Length
            $end = -1
        }
    }
    if ($stack.Count) { throw 'TOML 括号未闭合，未更改配置。' }
    if ($end -lt 0) { $end = $Text.Length }
    $code = $Text.Substring($start, $end - $start).TrimEnd()
    if ($code.Trim()) { [pscustomobject]@{ Start = $start; Code = $code; Next = $Text.Length } }
}

function Merge-CodexToml([string]$Text, [string]$Command, [string]$Arguments) {
    if ($Text -match '\r(?!\n)') { throw 'TOML 换行格式异常，保留原文件。' }
    $nl = if ($Text.Contains("`n") -and !$Text.Contains("`r`n")) { "`n" } else { "`r`n" }
    $rootKey = '(?:mcp_servers|"mcp_servers"|''mcp_servers'')'
    $id = '(?:tia-v16|"tia-v16"|''tia-v16'')'
    $server = $rootKey + '\s*\.\s*' + $id
    $section = 'root'
    $header = $null
    $changes = @{}
    $new = [ordered]@{ command = $Command; args = $Arguments }
    foreach ($st in Get-TiaTomlStatements $Text) {
        $line = $st.Code.TrimStart()
        if ($line.StartsWith('[')) {
            $section = 'other'
            if ($line -cmatch ('^\[\s*' + $server + '\s*\]$')) {
                if ($null -ne $header) { throw 'Codex 配置中有重复的 tia-v16 段，未写入。' }
                $header = $st
                $section = 'target'
            } elseif ($line -cmatch ('^\[\s*' + $rootKey + '\s*\]$')) { $section = 'servers' }
            elseif ($line -cmatch ('^\[\[\s*' + $server + '\s*\]\]$')) { throw '无法合并 tia-v16 表数组，已保留原配置。' }
            continue
        }
        if (($section -eq 'root' -and $line -cmatch ('^' + $rootKey + '\s*(?:=|\.\s*' + $id + '\s*[.=])')) -or
            ($section -eq 'servers' -and $line -cmatch ('^' + $id + '\s*[.=]'))) {
            throw '检测到内联或点号形式的 MCP 配置。请先改用独立的 [mcp_servers.tia-v16] 段，已保留原文件。'
        }
        if ($section -ne 'target') { continue }
        if ($line -cmatch '^(?:url|"url"|''url'')\s*=') { throw '已有同名远程服务 tia-v16，未覆盖。' }
        if ($line -cmatch '^(?:enabled|"enabled"|''enabled'')\s*=\s*false$') { Write-Warning '保留现有 enabled=false。启用服务后新建会话。' }
        if ($st.Code -cmatch '^(\s*(?:"(?<key>command|args)"|''(?<key>command|args)''|(?<key>command|args))\s*=\s*)') {
            $key = $Matches['key']
            if ($changes.ContainsKey($key)) { throw "Codex 中 tia-v16 的 $key 重复，未写入。" }
            $changes[$key] = [pscustomobject]@{ Start = $st.Start + $Matches[1].Length; Length = $st.Code.Length - $Matches[1].Length; Value = $new[$key] }
        }
    }
    if ($null -eq $header) {
        $prefix = if (!$Text.Length) { '' } elseif ($Text.EndsWith("`n")) { $nl } else { $nl + $nl }
        return $Text + $prefix + '[mcp_servers.tia-v16]' + $nl + "command = $Command" + $nl + "args = $Arguments" + $nl
    }
    foreach ($edit in $changes.Values | Sort-Object -Property Start -Descending) {
        $Text = $Text.Remove($edit.Start, $edit.Length).Insert($edit.Start, $edit.Value)
    }
    $missing = @($new.Keys | Where-Object { !$changes.ContainsKey($_) } | ForEach-Object { "$_ = " + $new[$_] })
    if ($missing.Count) {
        $prefix = if ($header.Next -gt 0 -and $Text[$header.Next - 1] -ne [char]10) { $nl } else { '' }
        $Text = $Text.Insert($header.Next, $prefix + ($missing -join $nl) + $nl)
    }
    return $Text
}

function New-TiaConfigPlan([string]$Path, [string]$Command, [string]$Arguments) {
    if ([IO.Directory]::Exists($Path)) { throw "客户端配置路径是目录，无法写入 $Path" }
    $exists = [IO.File]::Exists($Path)
    $raw = ''
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    $before = ''
    if ($exists) {
        $bytes = [IO.File]::ReadAllBytes($Path)
        $before = [Convert]::ToBase64String($bytes)
        $raw = $utf8.GetString($bytes)
        if ($raw.StartsWith([string][char]0xFEFF, [StringComparison]::Ordinal)) {
            $raw = $raw.Substring(1)
            $utf8 = [Text.UTF8Encoding]::new($true, $true)
        }
    }
    $after = if ($Client -eq 'codex') { Merge-CodexToml $raw $Command $Arguments }
        else { Merge-JsonMcpConfig $raw $Command $Arguments }
    return [pscustomobject]@{ Path = $Path; Before = $before; After = $after; Encoding = $utf8; Exists = $exists; Changed = ($after -cne $raw) }
}

function Assert-TiaConfigCurrent($Plan) {
    if (!$Plan) { return }
    if ([IO.Directory]::Exists($Plan.Path) -or [IO.File]::Exists($Plan.Path) -ne $Plan.Exists -or
        ($Plan.Exists -and [Convert]::ToBase64String([IO.File]::ReadAllBytes($Plan.Path)) -cne $Plan.Before)) {
        throw '安装期间客户端配置发生变化，已保留新内容。请核对后重新运行安装。'
    }
}

function Publish-TiaConfig($Plan) {
    Assert-TiaConfigCurrent $Plan
    $path = $Plan.Path
    if (!$Plan.Changed) { Write-Host "客户端配置已是目标设置，保留原文件 $path"; return }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
    $suffix = [Guid]::NewGuid().ToString('N')
    $pending = "$path.pending.$suffix"
    try {
        [IO.File]::WriteAllText($pending, $Plan.After, $Plan.Encoding)
        if ($Plan.Exists) {
            Assert-TiaConfigCurrent $Plan
            $backup = "$path.bak.$(Get-Date -Format 'yyyyMMddHHmmss').$suffix"
            [IO.File]::Replace($pending, $path, $backup)
            Write-Host "原配置备份 $backup"
        } else { [IO.File]::Move($pending, $path) }
        Write-Host "已写入 MCP 配置 $path" -ForegroundColor Green
    } finally {
        if ([IO.File]::Exists($pending)) { [IO.File]::Delete($pending) }
    }
}

# Stage each new file on the same volume. Only touch files belonging to the
# package and undo completed replacements if a later file or client registration fails.
function Install-TiaPackageFiles([string]$Source, [string]$Target, $ConfigPlan) {
    Assert-TiaConfigCurrent $ConfigPlan
    $base = [IO.Path]::GetFullPath($Source).TrimEnd('\') + '\'
    $root = [IO.Path]::GetFullPath($Target).TrimEnd('\') + '\'
    $stage = [IO.Path]::Combine($root, '.tia-update-' + [Guid]::NewGuid().ToString('N'))
    $prepared = [Collections.Generic.List[object]]::new()
    $applied = [Collections.Generic.Stack[object]]::new()
    $retain = $false
    [void][IO.Directory]::CreateDirectory($stage)
    try {
        foreach ($sourceFile in Get-ChildItem -LiteralPath $Source -File -Recurse -Force) {
            $relative = $sourceFile.FullName.Substring($base.Length)
            $path = [IO.Path]::GetFullPath([IO.Path]::Combine($root, $relative))
            if (!$path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase) -or [IO.Directory]::Exists($path)) {
                throw "安装文件路径与现有目录冲突 $relative"
            }
            $oldHash = $null
            $hash = (Get-FileHash -LiteralPath $sourceFile.FullName -Algorithm SHA256).Hash
            if ([IO.File]::Exists($path)) {
                $oldHash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
                if ($oldHash -eq $hash) { continue }
            }
            $stem = [IO.Path]::Combine($stage, [string]$prepared.Count)
            $prepared.Add([pscustomobject]@{ Path=$path; OldHash=$oldHash; Hash=$hash; Pending="$stem.new"; Backup="$stem.old" })
            [IO.File]::Copy($sourceFile.FullName, "$stem.new")
        }
        foreach ($entry in $prepared) {
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($entry.Path))
            if ($entry.OldHash) {
                if ((Get-FileHash -LiteralPath $entry.Path -Algorithm SHA256).Hash -ne $entry.OldHash) {
                    throw "安装期间文件发生变化 $($entry.Path)"
                }
                [IO.File]::Replace($entry.Pending, $entry.Path, $entry.Backup)
            } else { [IO.File]::Move($entry.Pending, $entry.Path) }
            $applied.Push($entry)
        }
        if ($ConfigPlan) { Publish-TiaConfig $ConfigPlan }
    } catch {
        $failure = $_
        while ($applied.Count) {
            $entry = $applied.Pop()
            try {
                if ((Get-FileHash -LiteralPath $entry.Path -Algorithm SHA256).Hash -ne $entry.Hash) {
                    throw '更新后的文件已被其他进程修改。'
                }
                if ($entry.OldHash) { [IO.File]::Replace($entry.Backup, $entry.Path, $entry.Pending) }
                else { [IO.File]::Move($entry.Path, $entry.Pending) }
            } catch {
                $retain = $true
                Write-Warning "无法还原 $($entry.Path)，请保留恢复文件 $($entry.Backup)"
            }
        }
        throw $failure
    } finally {
        if (!$retain) {
            try {
                foreach ($entry in $prepared) {
                    [IO.File]::Delete($entry.Pending)
                    [IO.File]::Delete($entry.Backup)
                }
                [IO.Directory]::Delete($stage, $false)
            } catch { Write-Warning "临时文件未全部清理，目录 $stage" }
        }
    }
}

$targetDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallDir)
$exeRel = 'server\SiemensMCPServer.Mcp.exe'
$mainExe = Join-Path $targetDir $exeRel
$commandText = ConvertTo-Json -InputObject ($mainExe.Replace('\','/')) -Compress
$argumentsText = if ($AllowWrites) { '["--tia-version=V16", "--allow-writes"]' } elseif ($Mode -eq 'native') { '["--tia-version=V16"]' } else { '[]' }
$codexHome = if ($env:CODEX_HOME) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:CODEX_HOME) } else { Join-Path $env:USERPROFILE '.codex' }
$configPath = switch ($Client) {
    'codex'          { Join-Path $codexHome 'config.toml' }
    'claude-code'    { Join-Path $env:USERPROFILE '.claude.json' }
    'cursor'         { Join-Path $env:USERPROFILE '.cursor\mcp.json' }
    'claude-desktop' { Join-Path $env:APPDATA 'Claude\claude_desktop_config.json' }
    'antigravity'    { Join-Path $env:USERPROFILE '.gemini\antigravity\mcp_config.json' }
}
$plan = $null
if ($configPath) { $plan = New-TiaConfigPlan $configPath $commandText $argumentsText }

Write-Host '正在查询 TIA Portal V16 MCP 最新 Windows x64 运行包...' -ForegroundColor Cyan
$asset = Get-ReleaseAsset
Write-Host "准备下载：$($asset.Tag) / $($asset.Name)"

$tmpDir = Join-Path ([IO.Path]::GetTempPath()) ('tia-v16-mcp-install-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
try {
    $zipPath = Join-Path $tmpDir $asset.Name
    Invoke-WebRequest -Uri $asset.Url -OutFile $zipPath -UseBasicParsing

    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $expectedHashes = @()
    if ($asset.ShaUrl) {
        $shaPath = Join-Path $tmpDir 'checksums.txt'
        Invoke-WebRequest -Uri $asset.ShaUrl -OutFile $shaPath -UseBasicParsing
        $pattern = '^([0-9a-fA-F]{64})\s+\*?' + [regex]::Escape($asset.Name) + '$'
        foreach ($line in [IO.File]::ReadAllLines($shaPath)) {
            if ($line.Trim() -match $pattern) { $expectedHashes += $Matches[1].ToLowerInvariant() }
            elseif ($Client -ne 'codex-plugin' -and $asset.Single -and $line.Trim() -match '^([0-9a-fA-F]{64})$') {
                $expectedHashes += $Matches[1].ToLowerInvariant()
            }
        }
        if ($expectedHashes.Count -ne 1) { throw '未找到唯一匹配运行包文件名的 SHA-256，已中止安装。' }
    } elseif ($Client -eq 'codex-plugin') {
        throw '缺少插件 SHA-256 校验文件，已中止安装。'
    } else {
        $expectedHashes = @([regex]::Matches($asset.Body, '(?i)\b[0-9a-f]{64}\b') | ForEach-Object { $_.Value.ToLowerInvariant() } | Select-Object -Unique)
        if ($expectedHashes.Count -gt 1) { throw '发布说明包含多个不同的 SHA-256，无法唯一识别运行包。' }
    }
    if ($expectedHashes.Count -gt 0) {
        if (-not ($expectedHashes -contains $actualHash)) {
            throw "SHA-256 核验未匹配 Release 公布的摘要（实际：$actualHash），已中止安装。"
        }
        Write-Host "SHA-256 核验通过：$actualHash" -ForegroundColor Green
    } else {
        Write-Host "警告：Release 说明与附件中未提供 SHA-256 校验值，已计算本地包摘要：$actualHash（请手工与发布页核对）。" -ForegroundColor Yellow
    }

    $stageDir = Join-Path $tmpDir 'extract'
    Expand-Archive -LiteralPath $zipPath -DestinationPath $stageDir -Force

    if (-not (Test-Path -LiteralPath (Join-Path $stageDir $exeRel))) {
        throw "压缩包缺少核心程序：$exeRel"
    }

    if ($Client -eq 'codex-plugin') {
        $installer = Join-Path $stageDir 'Install-Plugin.ps1'
        if (-not (Test-Path -LiteralPath $installer -PathType Leaf)) { throw '该版本不含 Codex 插件安装器。' }
        $options = @{ Mode = $Mode; AllowWrites = $AllowWrites }
        if ($PSBoundParameters.ContainsKey('InstallDir')) { $options.InstallRoot = $targetDir }
        & $installer @options
        Show-FirstInstallStarPrompt
        return
    }
    if ($Mode -eq 'native') {
        $envScript = Join-Path $stageDir 'Test-V16Environment.ps1'
        if (Test-Path -LiteralPath $envScript -PathType Leaf) {
            Write-Host '正在执行博途 V16 只读环境检查...' -ForegroundColor Cyan
            $diagnosis = & $envScript -Json | ConvertFrom-Json
            if (!$diagnosis.readyForBuild -or !$diagnosis.portalExecutableFound -or $diagnosis.opennessGroup -eq 'absent') {
                $details = @($diagnosis.issues | ForEach-Object { $_.message }) -join ' '
                throw "V16 原生环境不完整，请检查 Portal、Openness API 和用户组。$details 可改用 -Mode offline，原配置未变。"
            }
        } else { Write-Warning '此旧版运行包未包含 V16 环境诊断，原生可用性尚未验证。' }
    }
    $existingExe = $mainExe
    $running = Get-Process -Name 'SiemensMCPServer.Mcp' -ErrorAction SilentlyContinue | Where-Object {
        try { [string]::Equals($_.Path, $existingExe, [StringComparison]::OrdinalIgnoreCase) } catch { $false }
    }
    if ($running) {
        throw "检测到目标目录中的 SiemensMCPServer.Mcp.exe 正在运行（PID: $(($running.Id) -join ', ')）。请先关闭或重载占用它的 MCP 客户端后再执行更新。"
    }
    Install-TiaPackageFiles $stageDir $targetDir $plan
    Write-Host "已安装至 $targetDir" -ForegroundColor Green
    if ($configPath) {
        Write-Host '重启 MCP 客户端或新建会话后生效。'
    } else {
        Write-Host '以下为手动配置示例，请按客户端格式选用一种。' -ForegroundColor Yellow
        Write-Host ('{"mcpServers":{"tia-v16":{"command":' + $commandText + ',"args":' + $argumentsText + '}}}')
        Write-Host '[mcp_servers.tia-v16]'
        Write-Host "command = $commandText"
        Write-Host "args = $argumentsText"
    }
    Show-FirstInstallStarPrompt
} finally {
    if (Test-Path -LiteralPath $tmpDir) {
        Remove-Item -LiteralPath $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
