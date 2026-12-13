param(
    [ValidateSet('Offline', 'Native')][string]$Mode = 'Offline',
    [string]$PackageRoot = $PSScriptRoot, [switch]$AllowWrites,
    [string]$ArtifactRoot = '', [string]$InstallRoot = ''
)
$ErrorActionPreference = 'Stop'
$PackageRoot = [IO.Path]::GetFullPath($PackageRoot)
if ($Mode -eq 'Offline') {
    if ($AllowWrites) { throw '离线模式仅生成候选内容，不接受原生工程写入开关。' }
    $executable = Join-Path $PackageRoot 'server\SiemensMCPServer.Offline.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw '未找到离线 MCP，请从已构建的交付目录启动。' }
    & $executable
} else {
    $diagnosis = & (Join-Path $PSScriptRoot 'Test-V16Environment.ps1') -InstallRoot $InstallRoot -Json | ConvertFrom-Json
    if (-not $diagnosis.readyForBuild) { throw '缺少 V16 Openness，无法启动原生工程服务。可先使用 Offline 模式。' }
    $executable = Join-Path $PackageRoot 'server\SiemensMCPServer.Mcp.exe'
    if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) { throw '缺少原生 MCP，请先在 V16 环境构建 Native 包。' }
    if (-not $ArtifactRoot) { $ArtifactRoot = Join-Path $PackageRoot 'session-artifacts' }
    $ArtifactRoot = [IO.Path]::GetFullPath($ArtifactRoot)
    $arguments = @('--tia-version=V16', ('--artifact-root=' + $ArtifactRoot))
    if ($AllowWrites) { $arguments += '--allow-writes' }
    $previousApiDirectory = $env:SIEMENS_MCP_V16_API_DIRECTORY
    try {
        $env:SIEMENS_MCP_V16_API_DIRECTORY = $diagnosis.publicApiDirectory
        & $executable @arguments
    } finally { $env:SIEMENS_MCP_V16_API_DIRECTORY = $previousApiDirectory }
}
exit $LASTEXITCODE
