param([Parameter(Mandatory = $true)][string]$Destination, [string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not [IO.Path]::IsPathRooted($Destination)) { throw '模拟版交付目录必须是绝对路径。' }
$Destination = [IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $Destination) { throw '目标目录已存在，请选择新的目录以避免混入旧产物。' }
$dotnetCommand = (Get-Command $Dotnet -ErrorAction Stop).Source
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$serverRoot = Join-Path $Destination 'server'
& $dotnetCommand publish (Join-Path $repoRoot 'Mock\SiemensMCPServer.Mock.csproj') -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o $serverRoot
if ($LASTEXITCODE -ne 0) { throw '模拟宿主构建失败，保留不完整产物供排查。' }
if (Get-ChildItem -LiteralPath $serverRoot -Recurse -File -Filter 'Siemens.Engineering*') { throw '模拟包不能含有 Siemens API 程序集。' }
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $Destination
Copy-Item -LiteralPath (Join-Path $repoRoot 'plugin\licenses') -Destination $Destination -Recurse
$upstreamLicense = Join-Path $Destination 'licenses\TIA-Openness-Studio-MIT.txt'
Copy-Item -LiteralPath (Join-Path $repoRoot 'ThirdParty\TiaOpennessStudio\LICENSE') -Destination $upstreamLicense
Copy-Item -LiteralPath (Join-Path $repoRoot 'ThirdParty\TiaOpennessStudio\来源说明.md') -Destination (Join-Path $Destination 'licenses\TIA-Openness-Studio-来源说明.md')
Copy-Item -LiteralPath (Join-Path $repoRoot 'docs\v16\模拟后端说明.md') -Destination $Destination
$metadata = [ordered]@{
    product = '博途 V16 MCP 模拟版'; version = '0.15.0'; backend = 'mock'; simulation = $true
    nativeCompileVerified = $false; executesPlcLogic = $false
    upstreamCommit = '63817dd4c621e1a2bfa0f6ed69427295d746a1ec'
    mockUpstreamCommit = '87099c576fbc06e6b6ac523ddbf763fe0aa2ce02'
    builtUtc = [DateTime]::UtcNow.ToString('o')
}
[IO.File]::WriteAllText((Join-Path $Destination 'mock-build.json'), ($metadata | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
$config = @{ mcpServers = @{ 'tia-v16-mock' = @{
    command = 'C:/TIA-V16-Mock/server/SiemensMCPServer.Mock.exe'
    args = @('--mock', '--workspace', 'C:/TIA-V16-Mock/workspace', '--allow-writes')
} } }
[IO.File]::WriteAllText((Join-Path $Destination 'mcp.example.json'), ($config | ConvertTo-Json -Depth 6), [Text.UTF8Encoding]::new($false))
Write-Output ('模拟版构建完成：' + $Destination)
Write-Output '此宿主执行受限离线模型回放，不执行真实PLC程序或Siemens原生编译。'
