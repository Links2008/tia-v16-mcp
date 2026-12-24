param(
    [ValidateSet('Combined', 'Native')][string]$Mode = 'Combined',
    [string]$Destination = '', [string]$Dotnet = 'dotnet',
    [string]$Python = 'python', [string]$InstallRoot = '',
    [string]$PluginVersion = '1.2.1', [string]$PluginZip = ''
)
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not $Destination) { $Destination = Join-Path $repoRoot 'artifacts\v16-combined' }
$Destination = [IO.Path]::GetFullPath($Destination)
$diagnosis = & (Join-Path $PSScriptRoot 'Test-V16Environment.ps1') -InstallRoot $InstallRoot -Json | ConvertFrom-Json
if (-not $diagnosis.readyForBuild) { throw '合并构建需要真实 V16 Openness 程序集。请先运行 Test-V16Environment.ps1。' }
if (Test-Path -LiteralPath $Destination) { throw '目标目录已经存在，请指定新的 Destination，避免混入旧产物。' }
$dotnetCommand = (Get-Command $Dotnet -ErrorAction Stop).Source
$pythonCommand = (Get-Command $Python -ErrorAction Stop).Source
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$serverRoot = Join-Path $Destination 'server'
$flags = @('-c','Release','-r','win-x64','-p:RestoreLockedMode=true','-p:LangVersion=12.0','-p:DebugType=none','-p:DebugSymbols=false','-p:CopyOutputSymbolsToPublishDirectory=false')
& $dotnetCommand publish (Join-Path $repoRoot 'Mcp\SiemensMCPServer.Mcp.csproj') @flags -p:StageFeatureExtensions=false -p:TiaPortalVersion=V16 -p:TiaPortalInstallVersion=V16 ('-p:TiaPublicApiDir=' + $diagnosis.publicApiDirectory) -o $serverRoot
if ($LASTEXITCODE -ne 0) { throw 'V16 MCP 构建失败。' }
$workerRoot = Join-Path $repoRoot ('artifacts\v16-worker-' + [Guid]::NewGuid().ToString('N'))
try {
    & $dotnetCommand publish (Join-Path $repoRoot 'Extensions\SiemensMCPServer.ExtensionWorker.csproj') @flags -o $workerRoot
    if ($LASTEXITCODE -ne 0) { throw '扩展模块构建失败。' }
    & (Join-Path $PSScriptRoot 'Build-Extensions.ps1') -Destination (Join-Path $serverRoot 'extensions') -WorkerDirectory $workerRoot -Modules @('comfort', 'plc', 'project') -ShareHostPayload
} finally {
    if (Test-Path -LiteralPath $workerRoot) { Remove-Item -LiteralPath $workerRoot -Recurse -Force -ErrorAction SilentlyContinue }
}
& $pythonCommand (Join-Path $repoRoot 'scripts\build_native_guidance.py') --repo $repoRoot --destination (Join-Path $serverRoot 'native-guidance')
if ($LASTEXITCODE -ne 0) { throw '原生使用指引打包失败。' }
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
Copy-Item -LiteralPath "$scripts\fixtures\v16\field" -Destination $fixtures.FullName -Recurse
Copy-Item -LiteralPath "$scripts\fixtures\v16\Logic_LAD.xml","$scripts\fixtures\v16\replay.json" -Destination $fixtures.FullName
Copy-Item -LiteralPath "$scripts\verify_v16_plcsim.py","$scripts\v16_simulation_fixture.ps1" -Destination $extras.FullName
Copy-Item -LiteralPath "$scripts\fixtures\v16\simulation" -Destination $fixtures.FullName -Recurse
$isCombined = ($Mode -eq 'Combined')
$info = [ordered]@{ product = '博途 V16 MCP'; adaptationVersion = $PluginVersion; mode = $Mode; defaultProfile = $(if ($isCombined) { 'Offline' } else { 'Native' }); profiles = $(if ($isCombined) { @('Offline','Native') } else { @('Native') }); targetVersion = 'V16'; upstreamCommit = '63817dd4c621e1a2bfa0f6ed69427295d746a1ec'; nativeAcceptance = 'not-run'; builtUtc = [DateTime]::UtcNow.ToString('o') }
[IO.File]::WriteAllText((Join-Path $Destination 'v16-build.json'), ($info | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
& (Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe') /nologo /target:library /optimize+ ("/out:" + (Join-Path $Destination 'V16PluginHost.dll')) (Join-Path $repoRoot 'plugin-v16\V16PluginHost.cs')
if ($LASTEXITCODE -ne 0) { throw 'Failed to build the Windows PowerShell plugin adapter.' }
$pluginArgs = @($Destination, $PluginVersion)
if ($PluginZip) { $pluginArgs += @('--zip', [IO.Path]::GetFullPath($PluginZip)) }
& $pythonCommand (Join-Path $repoRoot 'scripts\package_v16_plugin.py') @pluginArgs
if ($LASTEXITCODE -ne 0) { throw 'V16 插件打包失败。' }
Write-Output ('插件构建完成：' + $Destination)
Write-Output '此结果仅代表代码构建完成，原生工程编译需另行验收。'
