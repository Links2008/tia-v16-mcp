param(
    [ValidateSet('Offline', 'Native')][string]$Mode = 'Offline',
    [string]$Destination = '', [string]$Dotnet = 'dotnet',
    [string]$Python = 'python', [string]$InstallRoot = ''
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $Destination) { $Destination = Join-Path $repoRoot ('artifacts\v16-' + $Mode.ToLowerInvariant()) }
$Destination = [IO.Path]::GetFullPath($Destination)
if ($Mode -eq 'Native') {
    $diagnosis = & (Join-Path $PSScriptRoot 'Test-V16Environment.ps1') -InstallRoot $InstallRoot -Json | ConvertFrom-Json
    if (-not $diagnosis.readyForBuild) { throw '原生构建需要真实 V16 Openness 程序集。请先运行 Test-V16Environment.ps1。' }
}
if (Test-Path -LiteralPath $Destination) { throw '目标目录已经存在，请指定新的 Destination，避免混入旧产物。' }
$dotnetCommand = (Get-Command $Dotnet -ErrorAction Stop).Source
if ($Mode -eq 'Native') { $pythonCommand = (Get-Command $Python -ErrorAction Stop).Source }
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$serverRoot = Join-Path $Destination 'server'
if ($Mode -eq 'Offline') {
    & $dotnetCommand publish (Join-Path $repoRoot 'Offline\SiemensMCPServer.Offline.csproj') -c Release -r win-x64 --self-contained true -p:RestoreLockedMode=true -o $serverRoot
    if ($LASTEXITCODE -ne 0) { throw '离线 MCP 发布失败；保留不完整产物供排查。' }
} else {
    & $dotnetCommand publish (Join-Path $repoRoot 'Mcp\SiemensMCPServer.Mcp.csproj') -c Release -r win-x64 -p:RestoreLockedMode=true -p:LangVersion=12.0 -p:StageFeatureExtensions=false -p:TiaPortalVersion=V16 -p:TiaPortalInstallVersion=V16 ('-p:TiaPublicApiDir=' + $diagnosis.publicApiDirectory) -o $serverRoot
    if ($LASTEXITCODE -ne 0) { throw 'V16 原生 MCP 构建失败。' }
    $workerRoot = Join-Path $repoRoot ('artifacts\v16-worker-' + [Guid]::NewGuid().ToString('N'))
    & $dotnetCommand publish (Join-Path $repoRoot 'Extensions\SiemensMCPServer.ExtensionWorker.csproj') -c Release -r win-x64 -p:RestoreLockedMode=true -p:LangVersion=12.0 -o $workerRoot
    if ($LASTEXITCODE -ne 0) { throw '扩展模块构建失败。' }
    & (Join-Path $PSScriptRoot 'Build-Extensions.ps1') -Destination (Join-Path $serverRoot 'extensions') -WorkerDirectory $workerRoot -Modules @('comfort', 'plc', 'project')
    & $pythonCommand (Join-Path $repoRoot 'scripts\build_native_guidance.py') --repo $repoRoot --destination (Join-Path $serverRoot 'native-guidance')
    if ($LASTEXITCODE -ne 0) { throw '原生使用指引打包失败。' }
}
if (Get-ChildItem -LiteralPath $serverRoot -Recurse -File -Filter 'Siemens.Engineering*') { throw '分发包不得包含 Siemens 程序集。' }
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination $Destination
Copy-Item -LiteralPath (Join-Path $repoRoot 'plugin\licenses') -Destination $Destination -Recurse
Copy-Item -LiteralPath (Join-Path $repoRoot 'docs\v16') -Destination $Destination -Recurse
foreach ($name in @('Start-V16.ps1', 'Test-V16Environment.ps1', 'Write-ComfortPackage.ps1')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $Destination
}
$scripts = Join-Path $repoRoot 'scripts'
$extras = New-Item -ItemType Directory -Path (Join-Path $Destination 'scripts')
Copy-Item -LiteralPath "$scripts\v16_bridge.py","$scripts\test_v16_bridge.py" -Destination $extras.FullName
$fixtures = New-Item -ItemType Directory -Path (Join-Path $extras.FullName 'fixtures\v16')
Copy-Item -LiteralPath "$scripts\fixtures\v16\crossrefs" -Destination $fixtures.FullName -Recurse
if ($Mode -eq 'Native') {
    Copy-Item -LiteralPath "$scripts\verify_v16_plcsim.py","$scripts\v16_simulation_fixture.ps1" -Destination $extras.FullName
    Copy-Item -LiteralPath "$scripts\fixtures\v16\simulation" -Destination $fixtures.FullName -Recurse
}
$info = [ordered]@{ product = '博途 V16 MCP'; adaptationVersion = '0.16.5-preview'; mode = $Mode; targetVersion = 'V16'; upstreamCommit = '63817dd4c621e1a2bfa0f6ed69427295d746a1ec'; nativeAcceptance = 'not-run'; builtUtc = [DateTime]::UtcNow.ToString('o') }
[IO.File]::WriteAllText((Join-Path $Destination 'v16-build.json'), ($info | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
Write-Output ('构建完成：' + $Destination)
Write-Output '此结果仅代表代码构建完成，原生工程编译需另行验收。'
