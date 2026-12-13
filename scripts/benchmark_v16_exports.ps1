# Windows PowerShell 5.1. Exercises the packaged assembly, not a stdio host.
# Operates exclusively on new restores of these published samples.
param(
 [Parameter(Mandatory=$true)][string]$Api,
 [Parameter(Mandatory=$true)][string]$Package,
 [Parameter(Mandatory=$true)][string]$Archives,
 [Parameter(Mandatory=$true)][string]$OutputDir,
 [string]$Cases='S71200,Basic,S71500,Mobile,Comfort',
 [ValidateRange(0,400)][int]$Extra=0,
 [switch]$ReplaceExisting,
 [switch]$Negative
)
$Fixtures=Join-Path $PSScriptRoot 'fixtures\v16'
$hashes=@{
 S71200='8dd3e3a76a7a18a7a9f0415bd586c02f3c273dbfa77c45a8276e7b91e3ba90ca'
 S71500='10a13d62187495d874066eb26974de3de2cb1dce7fd73f27af8dd8ca538e1c0e'
 Basic='dc3aada8c4d0a9422370789f768e844a09876f4b68158ee09b6f22347492dbdf'
 Mobile='cf843adad5e2b1b6069932430dbe157ab41913cdb8d3f9aefab4b24e9c88e6fc'
 Comfort='12d19223ee33c9fd5d971e4302e277a4c9d9cd123c5590c0f456d024cb1d1ad9'
}
$ErrorActionPreference='Stop'
[void][Reflection.Assembly]::LoadFrom("$Api\Siemens.Engineering.dll")
[void][Reflection.Assembly]::LoadFrom("$Api\Siemens.Engineering.Hmi.dll")
$asm=[Reflection.Assembly]::LoadFrom("$Package\server\SiemensMCPServer.Mcp.exe")
$t=$asm.GetType("SiemensMCPServer.Mcp.HmiSession",$true)
$features=[Activator]::CreateInstance($asm.GetType('SiemensMCPServer.Extensions.LocalFeatureEngine',$true),$true)
$root=New-Item -ItemType Directory -Path $OutputDir
$portal=[Siemens.Engineering.TiaPortal]::new([Siemens.Engineering.TiaPortalMode]::WithoutUserInterface)
$failed=0
try{
 foreach($case in $Cases.Split(',')){
  if($case -notin @('S71200','S71500','Basic','Mobile','Comfort')){throw 'Unexpected case'}
  $folder=New-Item -ItemType Directory -Path "$root\$case"
  $file=Get-Item -LiteralPath "$Archives\$case\$case.zap16"
  if((Get-FileHash -LiteralPath $file.FullName).Hash -ne $hashes[$case]){throw 'Use the original public V16 samples only'}
  $project=$portal.Projects.Retrieve($file,$folder)
  try{
   if($project.Name -ne "MCP_$case" -or $project.Devices.Count -ne 1){throw 'Unexpected sample'}
   $session=[Activator]::CreateInstance($t,[object[]]@($folder.FullName,$features,$null))
   $t.GetField('portal','Instance,NonPublic').SetValue($session,$portal)
   $t.GetField('project','Instance,NonPublic').SetValue($session,$project)
   $t.GetField('projectPath','Instance,NonPublic').SetValue($session,$project.Path.FullName)
   $catalog=$asm.GetType('SiemensMCPServer.HmiCatalog').GetMethod('Discover').Invoke($null,[object[]]@($project,$true))
   $t.GetField('hmis','Instance,NonPublic').SetValue($session,$catalog)
   [void]$t.GetMethod('ResetWorkflows',[Reflection.BindingFlags]'Instance,NonPublic').Invoke($session,$null)
   $st=$session.Status()
   $plc=$case.StartsWith('S7')
   $id=if($plc){$st.plcTargets[0].plcId}else{$st.hmis[0].hmiId}
   if(!$id){throw 'Missing software'}
   if($plc -and $Extra){
    foreach($item in $project.Devices[0].DeviceItems){
     $c=$item.GetType().GetMethod('GetService').MakeGenericMethod([Siemens.Engineering.HW.Features.SoftwareContainer]).Invoke($item,$null)
     if($c -and $c.Software -is [Siemens.Engineering.SW.PlcSoftware]){$sw=$c.Software;break}
    }
    $nl=[Environment]::NewLine
    $extraCode=(1..$Extra|ForEach-Object {'FUNCTION "TestExtra'+$_+'" : Int'+$nl+'BEGIN'+$nl+' #TestExtra'+$_+' := 7;'+$nl+'END_FUNCTION'+$nl}) -join $nl
    Set-Content -LiteralPath "$folder\extra.scl" -Value $extraCode -Encoding UTF8
    $src=$sw.ExternalSourceGroup.ExternalSources.CreateFromFile('Extras',"$folder\extra.scl")
    $generated=$src.GenerateBlocksFromSource([Siemens.Engineering.SW.ExternalSources.GenerateBlockOption]::None)
    if($generated.Count -ne $Extra){throw 'Extra block count'}
    $baseCompile=$session.CompilePlc($id)
    if($baseCompile.errors -gt 0){throw 'Synthetic FCs did not compile'}
    Write-Host "Prepared $Extra FCs"
   }
   $status=$session.ReadEngineeringObject($id,'')
   $code=(Get-Content "$Fixtures\Logic_SCL.scl" -Encoding UTF8 -Raw).Replace('100','97')
   if(!$ReplaceExisting){$code=$code.Replace('Logic_SCL','BenchNew')}
   $spec='{"resources":[{"templatePath":"p:ScreenFolder/p:Screens/n:PanelTest","name":"BenchScreen","keepTemplateMembers":true,"edits":[{"xPath":"//Hmi.Screen.Screen/AttributeList/Number","expectedValue":"1","newValue":"101"}]}]}'
   if($Negative -and $plc){
    $stale=$session.PreviewPlcSource($id,$status.fingerprint,'StaleSource','SCL',$code,$true)
    $many=$session.PreviewPlcSource($id,$status.fingerprint,'MultiSource','SCL',($code+[Environment]::NewLine+$code.Replace('Logic_SCL','Logic_Other').Replace('BenchNew','BenchOther')),$true)
    if($many.sourceBlock){throw 'Multiple declarations used a narrow scope'}
   }
   if($Negative -and !$plc){
    $rejected=$false
    $conflict=$spec.Replace('/Number','/BackColor').Replace('"1"','"239, 244, 246"').Replace('"101"','"239, 244, 245"')
    try{[void]$session.PreviewHmiGeneration($id,$status.fingerprint,$conflict)}
    catch{$reason=$_.Exception.GetBaseException().Message;$rejected=$reason -match '\u7f16\u53f7';Write-Host 'duplicate:' $reason}
    if(!$rejected){throw 'Duplicate number was accepted'}
   }
   $timer=[Diagnostics.Stopwatch]::StartNew()
   if($plc){$plan=$session.PreviewPlcSource($id,$status.fingerprint,'TestSingle','SCL',$code,$true)}
   else{$plan=$session.PreviewHmiGeneration($id,$status.fingerprint,$spec)}
   $previewMs=$timer.ElapsedMilliseconds
   Write-Host "$case preview=$previewMs"
   $timer.Restart()
   try{$apply=$session.ApplyEngineeringPlan($plan.planId,$plan.candidateSha256)}
   catch{Write-Host "applyFailedMs=$($timer.ElapsedMilliseconds)";throw}
   $applyMs=$timer.ElapsedMilliseconds
   $dir=$apply.artifactDirectory
   $stages=@(foreach($key in 'before-export','apply-baseline','after-export'){
    $dirPath=Join-Path $dir $key
    $files=@(Get-ChildItem -LiteralPath $dirPath -Recurse -File)
    $index=Get-Content -LiteralPath "$dirPath\export-index.json" -Raw -Encoding UTF8|ConvertFrom-Json
    $metrics=$null
    if(Test-Path -LiteralPath "$dir\$key.metrics.json"){$metrics=Get-Content -LiteralPath "$dir\$key.metrics.json" -Raw -Encoding UTF8|ConvertFrom-Json}
    [ordered]@{phase=$key;files=$files.Count;bytes=($files|Measure-Object Length -Sum).Sum;resources=$index.entries.Count;metrics=$metrics}
   })
   $compile=if($plc){$session.CompilePlc($id)}else{$session.Compile($id)}
   $extraXml=@(Get-ChildItem "$folder\hmi-generated\*\exports\*\*.xml" -File -ErrorAction SilentlyContinue)
   $res=[ordered]@{case=$case;extra=$Extra;previewMs=$previewMs;applyMs=$applyMs;extraXml=$extraXml.Count;stages=$stages;errors=$compile.errors;warnings=$compile.warnings;state=$compile.state}
   if($compile.errors -or $compile.warnings -or $compile.state -ne 'Success'){throw 'Unexpected compile diagnostics'}
   if($Negative -and $plc){
    $blocked=$false
    try{[void]$session.ApplyEngineeringPlan($stale.planId,$stale.candidateSha256)}
    catch{$reason=$_.Exception.GetBaseException().Message;$blocked=$reason -match 'changed';Write-Host 'stale:' $reason}
    if(!$blocked){throw 'A stale preview was accepted'}
    $fresh=$session.ReadEngineeringObject($id,'')
    $badCode=$code.Replace(':= 97;',':= ;')
    $bad=$session.PreviewPlcSource($id,$fresh.fingerprint,'BrokenSource','SCL',$badCode,$true)
    $rejected=$false
    try{[void]$session.ApplyEngineeringPlan($bad.planId,$bad.candidateSha256)}
    catch{$reason=$_.Exception.GetBaseException().Message;$rejected=$reason -match 'GenerateBlocksFromSource';Write-Host 'invalid:' $reason}
    if(!$rejected){throw 'Invalid source was accepted'}
    $retry=$session.PreviewPlcSource($id,$session.ReadEngineeringObject($id,'').fingerprint,'BrokenSource','SCL',$code,$true)
    if(!$retry.planId){throw 'Rollback left an external source'}
   }
   $path=$project.Path.FullName
   [void]$session.Save($path)
   [void]$session.Reopen($path)
   $project=$portal.Projects[0]
   if($plc){
    $name=if($ReplaceExisting){'Logic_SCL'}else{'BenchNew'}
    $result=[xml]$session.ReadPlcResource($id,"p:BlockGroup/p:Blocks/n:$name").xml
    if($result.SelectNodes('//*[local-name()="ConstantValue" and text()="97"]').Count -ne 2){throw 'Wrong SCL readback'}
   }else{
    $result=[xml]$session.ReadClassicXml($id,'p:ScreenFolder/p:Screens/n:BenchScreen').xml
    if($result.Document.'Hmi.Screen.Screen'.AttributeList.Number -ne '101' -or $result.SelectNodes('//*[@CompositionName="ScreenItems"]').Count -ne 4){throw 'Wrong HMI readback'}
   }
   $recompiled=if($plc){$session.CompilePlc($id)}else{$session.Compile($id)}
   if($recompiled.errors -or $recompiled.warnings -or $recompiled.state -ne 'Success'){throw 'Reopen compile failed'}
   $res.reopened=$true
   $res.negativeChecks=[bool]$Negative
   $res |ConvertTo-Json -Depth 9|Set-Content -LiteralPath "$folder\bench.json" -Encoding UTF8
   Write-Host ($res|ConvertTo-Json -Depth 9 -Compress)
  }catch{$failed++;Write-Host $case $_.Exception.ToString() $_.ScriptStackTrace}
  finally{if($portal.Projects.Count){$portal.Projects[0].Close()}}
 }
} finally {$portal.Dispose()}
exit $failed
