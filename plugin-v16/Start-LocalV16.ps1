# Opt-in Windows PowerShell 5.1 host. No prompts, elevation or trust-list edits.
$ErrorActionPreference = 'Stop'
if (-not [Environment]::Is64BitProcess -or $PSVersionTable.PSEdition -ne 'Desktop') { throw 'Requires Windows PowerShell x64.' }
$base = Join-Path $PSScriptRoot 'server'
$exe = Join-Path $base 'SiemensMCPServer.Mcp.exe'
if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne '@SERVER_SHA256@') { throw 'Plugin server hash mismatch.' }
$adapter = Join-Path $PSScriptRoot 'V16PluginHost.dll'
if ((Get-FileHash -LiteralPath $adapter -Algorithm SHA256).Hash -ne '@ADAPTER_SHA256@') { throw 'Plugin adapter hash mismatch.' }
$api = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'v16-api.path')).Trim()
$setup = [AppDomainSetup]::new()
$setup.ApplicationBase = $base
$setup.ConfigurationFile = "$exe.config"
$domain = [AppDomain]::CreateDomain('TIA-V16-Plugin',$null,$setup)
try {
    [void][Reflection.Assembly]::LoadFrom($adapter)
    $entry = $domain.CreateInstanceFromAndUnwrap($adapter, 'SiemensMCPServer.Mcp.V16PluginEntry')
    $code = $entry.Start($api, [string[]]$args)
    exit $code
} catch {
    [Console]::Error.WriteLine($_.Exception.ToString())
    exit 1
}
