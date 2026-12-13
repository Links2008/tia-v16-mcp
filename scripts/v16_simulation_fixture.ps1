# Internal driver for verify_v16_plcsim.py. No physical interface or user-selected destination.
param([string]$Api,[string]$Archive,[string]$Folder,[int]$VplcPid,[int]$CompactPid,[string]$SimBin)
if(!$VplcPid -or !$CompactPid -or !$SimBin){throw 'Start the isolated test fixture first.'}
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
[void][Reflection.Assembly]::LoadFrom("$Api\Siemens.Engineering.dll")
function Service($obj,[type]$type){$obj.GetType().GetMethod('GetService').MakeGenericMethod($type).Invoke($obj,$null)}
$root=New-Item -ItemType Directory -Path $Folder
$copy=Join-Path $root.FullName 'sample.zap16'
[IO.File]::Copy($Archive,$copy,$false)
$Archive=$copy
if((Get-FileHash -LiteralPath $Archive).Hash -ne '10a13d62187495d874066eb26974de3de2cb1dce7fd73f27af8dd8ca538e1c0e'){throw 'Wrong simulation sample'}
$portal=[Siemens.Engineering.TiaPortal]::new([Siemens.Engineering.TiaPortalMode]::WithoutUserInterface)
try{
 $project=$portal.Projects.Retrieve((Get-Item -LiteralPath $Archive),$root)
 if($project.Name -ne 'MCP_S71500' -or $project.Devices.Count -ne 1){throw 'Unexpected sample'}
 $dev=$project.Devices[0]
 foreach($item in $dev.DeviceItems){
   $c=Service $item ([Siemens.Engineering.HW.Features.SoftwareContainer])
   if($c -and $c.Software -is [Siemens.Engineering.SW.PlcSoftware]){$sw=$c.Software;$cpu=$item;break}
 }
 if($cpu.TypeIdentifier -ne 'OrderNumber:6ES7 511-1AK02-0AB0/V2.8'){throw 'Wrong CPU'}
 $dp=Service $cpu ([Siemens.Engineering.Download.DownloadProvider])
 $project.IsSimulationDuringBlockCompilationEnabled=$true
 $table=$sw.TagTableGroup.TagTables.Create('BenchTags')
 foreach($row in @(@('BenchLow','Int','%MW110'),@('BenchMid','Int','%MW112'),@('BenchHigh','Int','%MW114'),@('BenchPass','Bool','%M116.0'),@('BenchCounter','Int','%MW118'))){
  [void]$table.Tags.Create($row[0],$row[1],$row[2])
 }
 $program = (Get-Content -LiteralPath "$PSScriptRoot\fixtures\v16\simulation\Main.scl" -Raw -Encoding UTF8).Replace([Environment]::NewLine,[string][char]10).Trim()
 $sha = [Security.Cryptography.SHA256]::Create()
 try { $digest=[BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($program))).Replace('-','') } finally { $sha.Dispose() }
 if($digest -ne 'ea99364497e69bc17c5656678d7925b6d7f79099ae5d0e98170a95a89f3ab9ae'){throw 'Unexpected simulation program'}
 [IO.File]::WriteAllText("$root\Main.scl",$program,[Text.UTF8Encoding]::new($false))
 $src=$sw.ExternalSourceGroup.ExternalSources.CreateFromFile('SimulationCheck',"$root\Main.scl")
 $generated=$src.GenerateBlocksFromSource([Siemens.Engineering.SW.ExternalSources.GenerateBlockOption]::None)
 $ob=$sw.BlockGroup.Blocks.Find('Main')
 if($ob.Number -ne 1 -or $ob.ProgrammingLanguage.ToString() -ne 'SCL'){throw 'Wrong OB1'}
 function ShowMessages($ms){foreach($m in $ms){if($m.Description -and $m.State.ToString() -match 'Error|Warning'){Write-Host $m.Description};if($m.Message){Write-Host $m.State $m.Message};ShowMessages $m.Messages}}
 $cr=(Service $dev ([Siemens.Engineering.Compiler.ICompilable])).Compile()
 Write-Host 'compile' $cr.State $cr.ErrorCount $cr.WarningCount
 ShowMessages $cr.Messages
 if($cr.ErrorCount -or $cr.WarningCount -or $cr.State.ToString() -ne 'Success'){throw 'Unexpected compile result'}
 $project.Save()
 $ob.Export([IO.FileInfo]::new("$root\Main.xml"),[Siemens.Engineering.ExportOptions]::WithDefaults)
 $table.Export([IO.FileInfo]::new("$root\BenchTags.xml"),[Siemens.Engineering.ExportOptions]::WithDefaults)
 $mode=@($dp.Configuration.Modes|Where-Object {$_.Name -ceq 'PN/IE'})
 if($mode.Count -ne 1){throw 'Missing PN mode'}
 $interfaces=@($mode[0].PcInterfaces|Where-Object {$_.Name -ceq 'PLCSIM'})
 if($interfaces.Count -ne 1 -or $interfaces[0].Number -ne 1){throw 'Local PLCSIM interface not unique'}
 $targets=@($interfaces[0].TargetInterfaces|Where-Object {$_.Name -ceq '1 X1'})
 if($targets.Count -ne 1){throw 'Simulator target not unique'}
 $target=$targets[0]
 if($target.Parent.Name -cne 'PLCSIM'){throw 'Not a simulator target'}
 function AssertSampleHost(){
  $hostProc=@(Get-Process -Name 'Siemens.Simatic.PlcSim.VplcHost' -ErrorAction SilentlyContinue)
  $compact=Get-Process -Id $CompactPid
  $hostRecord=Get-CimInstance Win32_Process -Filter "ProcessId=$VplcPid"
  $owner=Get-CimInstance Win32_Process -Filter "ProcessId=$CompactPid"
  $driver=Get-CimInstance Win32_Process -Filter "ProcessId=$PID"
  if($compact.Path -ne "$SimBin\Siemens.Simatic.PlcSim.Compact.exe" -or $hostRecord.ParentProcessId -ne $CompactPid -or $owner.ParentProcessId -ne $driver.ParentProcessId){throw 'Simulator ownership mismatch'}
  if($hostProc.Count -ne 1 -or $hostProc[0].Id -ne $VplcPid -or $hostProc[0].Path -ne "$SimBin\Siemens.Simatic.PlcSim.VplcHost.exe" -or (Get-Process -Name 'Siemens.Simatic.Simulation.Runtime.Instance' -ErrorAction SilentlyContinue)){throw 'Only the isolated standard S7-PLCSIM test host is permitted.'}
 }
 AssertSampleHost
 Write-Host 'local interface' $target.Parent.Name $target.Name
 $pre=[Siemens.Engineering.Download.DownloadConfigurationDelegate]{
   param($cfg)
   Write-Host 'pre' $cfg.GetType().Name $cfg.Message
   switch($cfg.GetType().Name){
    'ConsistentBlocksDownload' {$cfg.CurrentSelection='ConsistentDownload'}
    'AlarmTextLibrariesDownload' {$cfg.CurrentSelection='ConsistentDownload'}
    default {throw "Unexpected precondition $($cfg.GetType().Name)"}
   }
 }
 $post=[Siemens.Engineering.Download.DownloadConfigurationDelegate]{
   param($cfg)
   Write-Host 'post' $cfg.GetType().Name $cfg.Message
   if($cfg.GetType().Name -eq 'StartModules'){$cfg.CurrentSelection='StartModule'}else{throw 'Unexpected postcondition'}
 }
 $opts=[Siemens.Engineering.Download.DownloadOptions]::Hardware -bor [Siemens.Engineering.Download.DownloadOptions]::Software
 AssertSampleHost
 $download=$dp.Download($target,$pre,$post,$opts)
 Write-Host 'V16 simulation download' $download.State $download.ErrorCount $download.WarningCount
 ShowMessages $download.Messages
 if($download.ErrorCount -or $download.WarningCount -or $download.State.ToString() -ne 'Success'){throw 'Simulation download failed'}
}finally{if($portal.Projects.Count){$portal.Projects[0].Close()};$portal.Dispose()}
