param([string]$InstallRoot = '', [switch]$Json)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
# 只读取文件及当前令牌，不加载 Siemens 程序集、不启动软件、不修改权限。
function Find-V16RegisteredRoot {
    foreach ($kind in 'Openness','Installed') {
        foreach ($view in 'Registry64','Registry32') {
            $machine=$null
            try {
                $machine=[Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine',$view)
                $paths=if ($kind -eq 'Openness') {
                    @('Openness\16.0\PublicAPI\16.0.0.0','Openness\16.0\PublicAPI\16.0.0.0\net48')
                } else { @('_InstalledSW\TIAP16\Global') }
                foreach ($path in $paths) {
                    $key=$machine.OpenSubKey("SOFTWARE\Siemens\Automation\$path")
                    if (!$key) { continue }
                    try {
                        if ($kind -eq 'Openness') {
                            $dll=$key.GetValue('Siemens.Engineering')
                            if (!$dll -or ![IO.Path]::IsPathRooted($dll)) { continue }
                            $root=[IO.FileInfo]::new($dll).Directory.Parent.Parent.FullName
                        } else { $root=$key.GetValue('Path') }
                        if (!$root -or ![IO.Path]::IsPathRooted($root)) { continue }
                        $file=Join-Path $root 'PublicAPI\V16\Siemens.Engineering.dll'
                        if ($kind -eq 'Openness' -and $file -ne $dll) { continue }
                        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { continue }
                        $identity=[Reflection.AssemblyName]::GetAssemblyName($file)
                        if ($identity.Name -ceq 'Siemens.Engineering' -and $identity.Version.Major -eq 16) { return $root }
                    } finally { $key.Dispose() }
                }
            } catch { continue } finally { if ($machine) { $machine.Dispose() } }
        }
    }
}
if (!$InstallRoot -and $env:SIEMENS_MCP_V16_API_DIRECTORY) {
    $api=[IO.DirectoryInfo]::new($env:SIEMENS_MCP_V16_API_DIRECTORY)
    if (![IO.Path]::IsPathRooted($env:SIEMENS_MCP_V16_API_DIRECTORY) -or $api.Name -ne 'V16' -or $api.Parent.Name -ne 'PublicAPI') {
        throw 'SIEMENS_MCP_V16_API_DIRECTORY must be an absolute PublicAPI\V16 directory.'
    }
    $InstallRoot=$api.Parent.Parent.FullName
}
if (!$InstallRoot) { $InstallRoot=Find-V16RegisteredRoot }
if (-not $InstallRoot) {
    $programRoot = [Environment]::GetEnvironmentVariable('ProgramW6432')
    if (-not $programRoot) { $programRoot = [Environment]::GetFolderPath('ProgramFiles') }
    $InstallRoot = Join-Path $programRoot 'Siemens\Automation\Portal V16'
    if (-not (Test-Path -LiteralPath (Join-Path $InstallRoot 'PublicAPI\V16\Siemens.Engineering.dll') -PathType Leaf)) {
        $shell = New-Object -ComObject WScript.Shell
        foreach ($menu in @([Environment]::GetFolderPath('CommonPrograms'), [Environment]::GetFolderPath('Programs'))) {
            if (-not $menu -or -not (Test-Path -LiteralPath $menu -PathType Container)) { continue }
            $shortcut = Get-ChildItem -LiteralPath $menu -Filter 'TIA Portal V16.lnk' -File -Recurse -ErrorAction SilentlyContinue |
                ForEach-Object { $shell.CreateShortcut($_.FullName).TargetPath } |
                Where-Object { [IO.Path]::IsPathRooted($_) -and [IO.Path]::GetFileName($_) -eq 'Siemens.Automation.Portal.exe' -and
                    (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
            if ($shortcut) {
                $candidate = Split-Path -Parent (Split-Path -Parent $shortcut)
                if (Test-Path -LiteralPath (Join-Path $candidate 'PublicAPI\V16\Siemens.Engineering.dll') -PathType Leaf) {
                    $InstallRoot = $candidate
                    break
                }
            }
        }
    }
}
if (-not [IO.Path]::IsPathRooted($InstallRoot)) { throw 'InstallRoot 必须是绝对路径。' }
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot)
$apiRoot = Join-Path $InstallRoot 'PublicAPI\V16'
$issues = [Collections.Generic.List[object]]::new()
$installed = Test-Path -LiteralPath $InstallRoot -PathType Container
if (-not $installed) {
    $issues.Add(@{ code = 'TIA_NOT_FOUND'; message = '未发现博途 V16 安装目录；可继续使用离线 MCP。' })
}
$assemblies = @(foreach ($name in @('Siemens.Engineering', 'Siemens.Engineering.Hmi')) {
    $path = Join-Path $apiRoot ($name + '.dll')
    $exists = Test-Path -LiteralPath $path -PathType Leaf
    $version = $null; $valid = $false; $identity = $null
    if ($exists) {
        try {
            $identity = [Reflection.AssemblyName]::GetAssemblyName($path)
            $version = $identity.Version.ToString()
            $valid = $identity.Name -ceq $name -and $identity.Version.Major -eq 16
            if (-not $valid) { $issues.Add(@{ code = 'API_VERSION_MISMATCH'; message = "$name 不是 V16 API。" }) }
        } catch { $issues.Add(@{ code = 'API_INVALID'; message = "$name 不是可读取的托管程序集。" }) }
    } else { $issues.Add(@{ code = 'API_MISSING'; message = "缺少 $name.dll，请安装 V16 Openness。" }) }
    @{ name = $name; path = $path; exists = $exists; version = $version; validV16Assembly = $valid }
})
$groupState = 'unknown'
if ($installed) {
    try {
        $currentIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $principal = [Security.Principal.WindowsPrincipal]::new($currentIdentity)
            $groupState = if ($principal.IsInRole('Siemens TIA Openness')) { 'present' } else { 'absent' }
        } finally { $currentIdentity.Dispose() }
    } catch { $groupState = 'unknown' }
}
if ($groupState -eq 'absent') {
    $issues.Add(@{ code = 'OPENNESS_GROUP_MISSING'; message = '当前登录令牌缺少 Siemens TIA Openness 组；由管理员配置后重新登录。' })
}
$portalExe = Join-Path $InstallRoot 'Bin\Siemens.Automation.Portal.exe'
$portalFound = Test-Path -LiteralPath $portalExe -PathType Leaf
if ($installed -and !$portalFound) {
    $issues.Add(@{ code = 'PORTAL_EXE_MISSING'; message = '未找到 Bin\Siemens.Automation.Portal.exe，请核对 V16 安装目录。' })
}
$report = [ordered]@{
    targetVersion = 'V16'; installRoot = $InstallRoot; installedDirectoryFound = $installed
    portalExecutableFound = $portalFound
    publicApiDirectory = $apiRoot; assemblies = $assemblies; opennessGroup = $groupState
    readyForBuild = ($installed -and @($assemblies | Where-Object { -not $_.validV16Assembly }).Count -eq 0)
    nativeCompileVerified = $false; winCcLicense = 'not-checked'; nativeAcceptance = 'not-run'
    issues = @($issues.ToArray())
}
if ($Json) { $report | ConvertTo-Json -Depth 6 }
else {
    Write-Output '博途 V16 环境诊断（只读）'
    Write-Output ('安装路径：' + $InstallRoot)
    Write-Output ('原生构建所需 API：' + $(if ($report.readyForBuild) { '已找到' } else { '未齐备' }))
    Write-Output ('Openness 组：' + $groupState)
    foreach ($issue in $issues) { Write-Output ('[' + $issue.code + '] ' + $issue.message) }
    Write-Output '本检查只核对基础条件。工程编译、WinCC 许可和实际导入须在博途中验收。'
    if ($report.readyForBuild -and $report.portalExecutableFound -and $groupState -eq 'present') {
        Write-Output '原生模式基础条件齐备。首次连接时仍可能需要在博途中确认应用访问。'
    }
}
