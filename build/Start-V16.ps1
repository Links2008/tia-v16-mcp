param(
    [ValidateSet('Offline', 'Native')][string]$Mode = 'Offline',
    [string]$PackageRoot = $PSScriptRoot, [switch]$AllowWrites,
    [string]$ArtifactRoot = '', [string]$InstallRoot = ''
)
$ErrorActionPreference = 'Stop'
$PackageRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($PackageRoot)
if ($Mode -eq 'Offline') {
    if ($AllowWrites) { throw '离线模式仅生成候选内容，不接受原生工程写入开关。' }
    $executable = Join-Path $PackageRoot 'server\SiemensMCPServer.Mcp.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw '未找到离线 MCP，请从已构建的交付目录启动。' }
    & $executable --offline
} else {
    $diagnosis = & (Join-Path $PSScriptRoot 'Test-V16Environment.ps1') -InstallRoot $InstallRoot -Json | ConvertFrom-Json
    if (-not $diagnosis.readyForBuild -or -not $diagnosis.portalExecutableFound) { throw '缺少 V16 Portal 或 Openness，无法启动原生工程服务。可先使用 Offline 模式。' }
    if ($diagnosis.opennessGroup -eq 'absent') { throw '当前 Windows 用户不在 Siemens TIA Openness 用户组中，请加入该组并重新登录后再启动原生模式。' }
    $executable = Join-Path $PackageRoot 'server\SiemensMCPServer.Mcp.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw '未找到 MCP 主程序，请检查运行包是否完整解压。' }
    if (-not $ArtifactRoot) { $ArtifactRoot = Join-Path $PackageRoot 'session-artifacts' }
    $ArtifactRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactRoot)
    $arguments = @('--tia-version=V16', ('--artifact-root=' + $ArtifactRoot))
    if ($AllowWrites) { $arguments += '--allow-writes' }
    $previousApiDirectory = $env:SIEMENS_MCP_V16_API_DIRECTORY
    try {
        $env:SIEMENS_MCP_V16_API_DIRECTORY = $diagnosis.publicApiDirectory
        & $executable @arguments
    } finally { $env:SIEMENS_MCP_V16_API_DIRECTORY = $previousApiDirectory }
}
exit $LASTEXITCODE
