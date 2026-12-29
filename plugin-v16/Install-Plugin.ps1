[CmdletBinding()]
param(
    [ValidateSet('Offline','Native')][string]$Mode = 'Offline',
    [switch]$AllowWrites,
    [switch]$NoStarPrompt,
    [ValidateSet('Keep','Direct','PowerShell')][string]$NativeHost = 'Keep',
    [string]$TiaInstallRoot = '',
    [string]$InstallRoot = (Join-Path $env:LOCALAPPDATA 'TIA-V16-MCP\CodexPlugins')
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
if ($AllowWrites -and $Mode -ne 'Native') { throw '离线模式不能开启工程写入。' }
$codex = (Get-Command codex -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
function Show-FirstInstallStarPrompt {
    if ($NoStarPrompt -or $env:SIEMENS_MCP_DISABLE_STAR_PROMPT -eq '1' -or !$env:LOCALAPPDATA) { return }
    try {
        $folder = Join-Path $env:LOCALAPPDATA 'TIA-V16-MCP'
        [void][IO.Directory]::CreateDirectory($folder)
        $marker = Join-Path $folder '.star-prompted'
        [IO.File]::Open($marker, 'CreateNew', 'Write', 'None').Dispose()
    } catch { return } # Already shown or unable to record the hint. Installation is complete.
    $language = @($env:SIEMENS_MCP_LANG, $env:LANG, [Globalization.CultureInfo]::CurrentUICulture.Name) |
        Where-Object { $_ -and $_ -notmatch '^(C|POSIX)([.@]|$)' } | Select-Object -First 1
    $link = 'https://github.com/Links2008/tia-v16-mcp'
    if ($language -like 'zh*') {
        Write-Host "如果它帮你查清了一个信号，欢迎在 GitHub 右上角点一下 Star  ★  $link" -ForegroundColor Cyan
    } else {
        Write-Host "If this helped you trace a signal, consider giving the project a Star on GitHub.  ★  $link" -ForegroundColor Cyan
    }
}

function Invoke-TiaCodexJson([string[]]$CliArgs) {
    $result = & $codex @CliArgs
    if ($LASTEXITCODE -ne 0) { throw ('Codex 命令失败 ' + ($CliArgs -join ' ')) }
    # Windows PowerShell 5.1 returns JSON arrays as a single pipeline value.
    $decoded = ($result -join [Environment]::NewLine) | ConvertFrom-Json
    foreach ($entry in $decoded) { $entry }
}
$pluginId = 'tia-v16@links2008-tia'
# Only query local registrations. A full plugin list can wait on unrelated remote marketplaces.
$servers = @(Invoke-TiaCodexJson @('mcp','list','--json') | Where-Object { $_.name -eq 'tia-v16' })
$homeDir = if ($env:CODEX_HOME) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($env:CODEX_HOME) } else { Join-Path $env:USERPROFILE '.codex' }
$cache = [IO.Path]::GetFullPath((Join-Path $homeDir 'plugins\cache\links2008-tia\tia-v16')).TrimEnd('\') + '\'
if ($servers.Count -gt 1 -or ($servers.Count -and (-not $servers[0].transport.cwd -or
    -not [IO.Path]::GetFullPath($servers[0].transport.cwd).StartsWith($cache,[StringComparison]::OrdinalIgnoreCase)))) {
    throw '已有其他 tia-v16 注册。请保留一个入口，现有配置未更改。'
}
if ($Mode -eq 'Offline' -and $NativeHost -eq 'PowerShell') { throw 'PowerShell 宿主只适用于原生模式。' }
$wasHosted = $servers.Count -eq 1 -and $servers[0].transport.command -eq 'powershell.exe' -and
    $servers[0].transport.args -contains './Start-LocalV16.ps1'
$hosted = $Mode -eq 'Native' -and ($NativeHost -eq 'PowerShell' -or ($NativeHost -eq 'Keep' -and $wasHosted))

function Test-TiaHostApproval([string]$Executable) {
    # Read-only preflight. Never grant a permission, edit the whitelist or answer a dialog.
    $file = Get-Item -LiteralPath $Executable
    $base = 'HKLM:\SOFTWARE\Siemens\Automation\Openness\16.0\Whitelist\' + $file.Name
    if (!(Test-Path -LiteralPath $base)) { return $false }
    $utc = $file.LastWriteTimeUtc.ToString('yyyy/MM/dd HH:mm:ss.fff',[Globalization.CultureInfo]::InvariantCulture)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [Convert]::ToBase64String($sha.ComputeHash([IO.File]::ReadAllBytes($file.FullName))) }
    finally { $sha.Dispose() }
    foreach ($key in Get-ChildItem -LiteralPath $base) {
        if ($key.GetValue('Path') -eq $file.FullName -and $key.GetValue('DateModified') -eq $utc -and
            $key.GetValue('FileHash') -ceq $digest) { return $true }
    }
    return $false
}
$manifestPath = Join-Path $PSScriptRoot 'plugin-files.json'
$files = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$profile = if ($AllowWrites) { 'write' } elseif ($Mode -eq 'Native') { 'native' } else { 'offline' }
$flags = if ($Mode -eq 'Native') { '--tia-version=V16' } else { '--offline' }
$launchArgs = @($flags)
if ($AllowWrites) { $launchArgs += '--allow-writes' }
$utf8 = [Text.UTF8Encoding]::new($false)
$market = Join-Path ($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($InstallRoot)) 'links2008-tia'
$existing = @((Invoke-TiaCodexJson @('plugin','marketplace','list','--json')).marketplaces | Where-Object { $_.name -eq 'links2008-tia' })
if ($existing.Count -and $existing[0].root -ne $market) { throw '该插件源已指向另一目录，请使用原安装位置。' }
$subdir = 'plugins/' + $profile + '-' + [Guid]::NewGuid().ToString('N').Substring(0,12)
$destination = Join-Path $market $subdir
$catalogPath = Join-Path $market '.agents\plugins\marketplace.json'
$previous = $null
if (Test-Path -LiteralPath $catalogPath) {
    $previous = Get-Content -LiteralPath $catalogPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($previous.name -ne 'links2008-tia' -or @($previous.plugins).Count -ne 1 -or $previous.plugins[0].name -ne 'tia-v16') {
        throw '目标位置已有其他插件清单。'
    }
}
foreach ($file in $files) {
    if ($file.path -match '(^/|\\|:|(^|/)\.{1,2}(/|$))' -or -not $file.path) { throw '插件文件路径不合法。' }
    $source = Join-Path $PSScriptRoot $file.path
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $source).Hash -ne $file.sha256) { throw ('文件校验失败 ' + $file.path) }
}
if ($Mode -eq 'Native') {
    $envCheck = & (Join-Path $PSScriptRoot 'Test-V16Environment.ps1') -InstallRoot $TiaInstallRoot -Json | ConvertFrom-Json
    if (!$envCheck.readyForBuild -or !$envCheck.portalExecutableFound -or $envCheck.opennessGroup -eq 'absent') {
        $details = @($envCheck.issues | ForEach-Object { $_.message }) -join ' '
        throw "未通过 V16 原生环境检查，路径 $($envCheck.installRoot)。$details 请核对 Portal、PublicAPI 及 Openness 用户组。仍可使用离线模式。"
    }
    $policyPath = Join-Path $env:LOCALAPPDATA 'SiemensMCPServer\safeguards.json'
    if (Test-Path -LiteralPath $policyPath) {
        $limit = (Get-Content -LiteralPath $policyPath -Raw -Encoding UTF8 | ConvertFrom-Json).maxOwnedJobMemoryMiB
        if ($null -ne $limit -and $limit -lt 4096) {
            Write-Warning "已保留现有内存上限 $limit MiB。启动后台工程可能内存不足，请检查 $policyPath。"
        }
    }
}
if ($hosted) {
    $winPS = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if (![Environment]::Is64BitProcess -or !(Test-TiaHostApproval $winPS)) {
        throw '未确认 Windows PowerShell x64 的现有 V16 Openness 授权。未更改插件或白名单。可使用 -NativeHost Direct 单独授权插件。'
    }
    $profile += '-ps'
    $launchArgs = @('-NoLogo','-NoProfile','-NonInteractive','-WindowStyle','Hidden','-File','./Start-LocalV16.ps1') + $launchArgs
}
# Prepare the exact profile before creating any new marketplace folders.
$overrides = @{}
if ($hosted) { $overrides['v16-api.path'] = $envCheck.publicApiDirectory }
foreach ($name in @('mcp.json','.mcp.json','plugin.json','.codex-plugin/plugin.json')) {
    $obj = Get-Content -LiteralPath (Join-Path $PSScriptRoot $name) -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($name -in @('mcp.json','.mcp.json')) {
        $entry = $obj.mcpServers.'tia-v16'
        $entry.args = $launchArgs
        if ($hosted) { $entry.command = 'powershell.exe' }
        elseif ($Mode -eq 'Native') {
            # A user-selected or shortcut-only API location must also reach the actual server.
            $entry | Add-Member -NotePropertyName env -NotePropertyValue @{ SIEMENS_MCP_V16_API_DIRECTORY = $envCheck.publicApiDirectory }
        }
    } else {
        $obj.version = $obj.version + '-' + $profile
        $pluginVersion = $obj.version
    }
    $overrides[$name] = $obj | ConvertTo-Json -Depth 12
}

function Test-TiaPluginPayload([string]$Root) {
    foreach ($name in $overrides.Keys) {
        $path = Join-Path $Root $name
        if (![IO.File]::Exists($path) -or [IO.File]::ReadAllText($path) -cne $overrides[$name]) { return $false }
    }
    foreach ($item in $files) {
        if ($overrides.ContainsKey($item.path)) { continue }
        $path = Join-Path $Root $item.path
        if (![IO.File]::Exists($path) -or (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash -ne $item.sha256) { return $false }
    }
    return $true
}
if ($existing.Count -and $servers.Count -eq 1 -and $servers[0].enabled -and $previous -and
    $previous.plugins[0].source.path -match '^\./plugins/(offline|native|write)(-ps)?-[0-9a-f]{12}$') {
    $sourceRoot = Join-Path $market $previous.plugins[0].source.path
    $cached = $servers[0].transport.cwd
    $expected = if ($hosted) { 'powershell.exe' } else { Join-Path $cached 'server\SiemensMCPServer.Mcp.exe' }
    if ($servers[0].transport.command -eq $expected -and ($servers[0].transport.args -join ' ') -eq ($launchArgs -join ' ') -and
        (Test-TiaPluginPayload $sourceRoot) -and (Test-TiaPluginPayload $cached)) {
        Write-Output "已安装 $pluginId ($profile)，版本与文件一致，保留当前插件源和缓存。"
        return
    }
}
foreach ($file in $files) {
    $target = Join-Path $destination $file.path
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    if (!$overrides.ContainsKey($file.path)) { [IO.File]::Copy((Join-Path $PSScriptRoot $file.path), $target, $false) }
}
foreach ($name in $overrides.Keys) {
    [IO.File]::WriteAllText((Join-Path $destination $name), $overrides[$name], $utf8)
}
if (!(Test-TiaPluginPayload $destination)) { throw '复制校验失败。未切换当前插件。' }
$catalog = Get-Content -LiteralPath (Join-Path $destination '.agents\plugins\marketplace.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$catalog.plugins[0].source.path = './' + $subdir
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($catalogPath))
$pending = $catalogPath + '.' + [Guid]::NewGuid().ToString('N')
[IO.File]::WriteAllText($pending, ($catalog | ConvertTo-Json -Depth 12), $utf8)
if ($previous) {
    [IO.File]::Replace($pending, $catalogPath, $pending + '.bak')
} else { [IO.File]::Move($pending, $catalogPath) }
try {
    if (-not $existing.Count) {
        & $codex plugin marketplace add $market
        if ($LASTEXITCODE -ne 0) { throw '添加本地插件源失败。' }
    }
    $receipt = Invoke-TiaCodexJson @('plugin','add',$pluginId,'--json')
    if ($receipt.pluginId -ne $pluginId -or $receipt.version -ne $pluginVersion) { throw 'Codex 插件安装回执异常。' }
    $registered = @(Invoke-TiaCodexJson @('mcp','list','--json') | Where-Object { $_.name -eq 'tia-v16' -and $_.enabled })
    $installed = [IO.Path]::GetFullPath($receipt.installedPath).TrimEnd('\')
    $exe = Join-Path $installed 'server\SiemensMCPServer.Mcp.exe'
    $command = if ($hosted) { 'powershell.exe' } else { $exe }
    if ($registered.Count -ne 1 -or ($registered[0].transport.args -join ' ') -ne ($launchArgs -join ' ') -or
        $registered[0].transport.command -ne $command -or
        [IO.Path]::GetFullPath($registered[0].transport.cwd).TrimEnd('\') -ne $installed) {
        throw '插件回读与安装目标不符，请检查 Codex 的插件清单。'
    }
    foreach ($f in Get-ChildItem -LiteralPath $destination -Recurse -Force -File) {
        $relative = $f.FullName.Substring($destination.Length + 1)
        if ((Get-FileHash -LiteralPath $f.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $installed $relative)).Hash) {
            throw ('插件缓存文件不一致 ' + $relative)
        }
    }
    if ($Mode -eq 'Native' -and !$hosted -and !(Test-TiaHostApproval $exe)) {
        Write-Warning '未找到当前服务路径和版本的持久 Openness 授权。首次打开工程可能要求用户确认。'
    }
} catch {
    if (Test-Path -LiteralPath ($pending + '.bak')) {
        [IO.File]::Replace($pending + '.bak', $catalogPath, $pending + '.failed')
        Write-Warning '已还原上一个插件源清单。请检查已安装缓存的状态。'
    }
    throw
}
Write-Output "已安装 $pluginId ($profile)，新会话生效。"
Show-FirstInstallStarPrompt
