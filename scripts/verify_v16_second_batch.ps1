# Windows PowerShell 5.1, V16 Openness. Only the five published test archives are accepted.
# Loads the native package into this process. No stdio connection or existing TIA session is used.
param([Parameter(Mandatory=$true)][string]$Api,
      [Parameter(Mandatory=$true)][string]$Ar,
      [Parameter(Mandatory=$true)][string]$Package,
      [Parameter(Mandatory=$true)][string]$OutputDir,
      [Parameter(Mandatory=$true)][string]$CandidateDir,
      [string]$Cases='S71200,S71500,Basic,Mobile,Comfort')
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
$t=$asm.GetType('SiemensMCPServer.Mcp.HmiSession',$true)
$engine=[Activator]::CreateInstance($asm.GetType('SiemensMCPServer.Extensions.LocalFeatureEngine',$true),$true)
$root=New-Item -ItemType Directory -Path $OutputDir
$failed=0
foreach($case in $Cases.Split(',')){
 if(!$hashes.ContainsKey($case)){throw 'Unknown sample'}
 $folder=New-Item -ItemType Directory -Path "$root\$case"
 $session=[Activator]::CreateInstance($t,[object[]]@($folder.FullName,$engine,$null))
 try{
  $archive=Get-Item -LiteralPath "$Ar\$case\$case.zap16"
  $hash=(Get-FileHash -LiteralPath $archive.FullName).Hash
  if($hash -ne $hashes[$case]){throw 'Unexpected sample hash'}
  $status=$session.RetrieveOfflineProject($archive.FullName,$hash)
  $project=$t.GetField('project','Instance,NonPublic').GetValue($session)
  $path=$status.projectPath
  Write-Host $case 'restored' $project.Name $status.softwareOwnership
  if(!$status.nativeApplicationLaunchedByThisSession -or !$path.StartsWith($folder.FullName) -or $project.Name -ne "MCP_$case"){throw 'Unexpected restore'}
  $sw=$null
  foreach($item in $project.Devices[0].DeviceItems){
   $c=$item.GetType().GetMethod('GetService').MakeGenericMethod([Siemens.Engineering.HW.Features.SoftwareContainer]).Invoke($item,$null)
   if($c -and $c.Software){$sw=$c.Software;break}
  }
  if($case.StartsWith('S7')){

  $id=$status.plcTargets[0].plcId
  $group='DemoGroup/Sub'
  $srcs=$sw.ExternalSourceGroup.ExternalSources
  $code=(Get-Content "$Fixtures\Logic_SCL.scl" -Raw -Encoding UTF8).Replace('Logic_SCL','TestFC')
  $udt=(Get-Content "$Fixtures\SampleType.udt" -Raw -Encoding UTF8).Replace('SampleType','TestUDT')
  $db=(Get-Content "$Fixtures\SampleData.db" -Raw -Encoding UTF8).Replace('SampleData','TestDB').Replace('SampleType','TestUDT')
  $fb=@'
FUNCTION_BLOCK "TestFB"
{ S7_Optimized_Access := 'TRUE' }
VERSION : 0.1
VAR_INPUT
    Sample : Int;
END_VAR
VAR_OUTPUT
    OutValue : Int;
END_VAR
BEGIN
    #OutValue := #Sample;
END_FUNCTION_BLOCK
'@
  function Plan([string]$name,[string]$lang,[string]$body,[bool]$replace,[bool]$cleanup,[string]$dest){
    $fingerprint=$session.ReadEngineeringObject($id,'').fingerprint
    $session.PreviewPlacedSource($id,$fingerprint,$name,$lang,$body,$true,$replace,$cleanup,$dest)
  }
  function Generate([string]$name,[string]$lang,[string]$body,[bool]$replace,[bool]$cleanup,[string]$dest){
    Write-Host 'generating' $name $lang $replace $cleanup $dest
    $plan=Plan $name $lang $body $replace $cleanup $dest
    $r=$session.ApplyEngineeringPlan($plan.planId,$plan.candidateSha256)
    if(!$r.nativeResult -or $r.nativeResult.sourceRetained -eq $cleanup -or $r.nativeResult.sourceReplaced -ne $replace){throw 'Bad receipt'}
    $compile=$session.CompilePlc($id)
    Write-Host $compile.State $compile.errors $compile.warnings
    if($compile.errors -or $compile.warnings){throw 'Compilation failed'}
  }
  Generate 'DemoSource' 'SCL' $code $false $false $group
  Generate 'DemoSource' 'SCL' $code.Replace('100','83') $true $false $group
  $refused=$false
  try{[void](Plan 'DemoSource' 'SCL' $code $false $false $group)}catch{$refused=$_.Exception.GetBaseException().Message -match 'replaceExistingSource'}
  if(!$refused){throw 'Existing source accepted without option'}
  $bad=Plan 'DemoSource' 'SCL' $code.Replace(':= 100;',':= ;') $true $false $group
  $rolled=$false
  try{[void]$session.ApplyEngineeringPlan($bad.planId,$bad.candidateSha256)}catch{$rolled=$_.Exception.GetBaseException().Message -match 'GenerateBlocksFromSource'}
  if(!$rolled -or !$srcs.Find('DemoSource')){throw 'Replacement rollback failed'}
  Generate 'UdtSource' 'UDT' $udt $false $true $group
  Generate 'DbSource' 'DB' $db $false $true $group
  Generate 'FbSource' 'SCL' $fb $false $true $group
  [void]$session.Save($path)
  [void]$session.Reopen($path)
  $project=$t.GetField('project','Instance,NonPublic').GetValue($session)
  foreach($item in $project.Devices[0].DeviceItems){
   $c=$item.GetType().GetMethod('GetService').MakeGenericMethod([Siemens.Engineering.HW.Features.SoftwareContainer]).Invoke($item,$null)
   if($c -and $c.Software){$sw=$c.Software;break}
  }
  $srcs=$sw.ExternalSourceGroup.ExternalSources
  foreach($n in 'UdtSource','DbSource','FbSource'){if($srcs.Find($n)){throw 'Temporary source remains'}}
  if(!$srcs.Find('DemoSource')){throw 'Retained source missing'}
  $blocks=$sw.BlockGroup.Groups.Find('DemoGroup').Groups.Find('Sub').Blocks
  $types=$sw.TypeGroup.Groups.Find('DemoGroup').Groups.Find('Sub').Types
  foreach($name in 'TestFC','TestFB','TestDB','TestUDT'){
    $target=if($name -eq 'TestUDT'){$types.Find($name)}else{$blocks.Find($name)}
    if(!$target -or $sw.BlockGroup.Blocks.Find($name) -or $sw.TypeGroup.Types.Find($name)){throw "Wrong group $name"}
    $target.Export([IO.FileInfo]::new("$folder\$name.xml"),[Siemens.Engineering.ExportOptions]::WithDefaults)
  }
  if((Get-Content "$folder\TestFC.xml" -Raw) -notmatch '>83<'){throw 'Wrong FC value'}
  $compile=$session.CompilePlc($id)
  if($compile.errors -or $compile.warnings){throw 'Reopen compile errors'}

  $id=$status.plcTargets[0].plcId
  $set=@(Get-ChildItem -LiteralPath $CandidateDir -File -Filter '*.xml')
  if($set.Count -ne 18){throw 'Expected 18 edited templates'}
  foreach($f in $set){
    try{[void]$sw.BlockGroup.Blocks.Import([IO.FileInfo]::new($f.FullName),[Siemens.Engineering.ImportOptions]::None)}
    catch{Write-Host $f.Name $_.Exception.GetBaseException().Message;throw}
  }
  $comp=$session.CompilePlc($id)
  Write-Host 'Compile' $comp.errors $comp.warnings
  if($comp.errors -or $comp.warnings){$comp.diagnostics|ConvertTo-Json|Write-Host;throw 'Unexpected diagnostic'}
  [void]$session.Save($path)
  [void]$session.Reopen($path)
  foreach($f in $set){
   $raw=$session.ReadPlcResource($id,('p:BlockGroup/p:Blocks/n:Demo'+$f.BaseName)).xml
   $doc=[xml]$raw
   if($raw -notmatch 'V16 demo' -or !$raw.Contains(([string][char]0x6d4b+[char]0x8bd5+' '+$f.BaseName))){throw "Missing texts $f"}
   foreach($section in 'Input','Output','InOut','Temp'){
    if(!$doc.SelectSingleNode("//*[@Name='$section']/*[@Name='Extra$section' and @Datatype='Int']")){throw "Missing $section $f"}
   }
   if($f.BaseName -like '*TRIG' -and $raw -notmatch 'ExtraStatic'){throw 'Missing static'}
   if($f.BaseName -eq 'Array' -and !$doc.SelectSingleNode("//*[local-name()='Component' and @AccessModifier='Array']//*[local-name()='ConstantValue' and text()='2']")){throw 'Array index wrong'}
   Set-Content -LiteralPath "$folder\$($f.Name)" -Value $raw -Encoding UTF8
  }
  $comp=$session.CompilePlc($id)
  if($comp.errors -or $comp.warnings){throw 'Recompile diagnostics'}
  Write-Host '18 LAD blocks verified'

  $project=$t.GetField('project','Instance,NonPublic').GetValue($session)
  foreach($item in $project.Devices[0].DeviceItems){
   $c=$item.GetType().GetMethod('GetService').MakeGenericMethod([Siemens.Engineering.HW.Features.SoftwareContainer]).Invoke($item,$null)
   if($c -and $c.Software){$sw=$c.Software;break}
  }

  # Deliberate compile failure in the discarded copy, after the valid project was saved.
  $badXml=[xml](Get-Content "$Fixtures\lad\SR.xml" -Raw -Encoding UTF8)
  $badXml.Document.'SW.Blocks.FC'.AttributeList.Name='InvalidForDiagnostics'
  $badXml.Document.'SW.Blocks.FC'.AttributeList.Number='311'
  foreach($uid in '146','147','30','40'){
    $node=$badXml.SelectSingleNode("//*[@UId='$uid' and (local-name()='Wire' or local-name()='Access' or local-name()='Part')]")
    [void]$node.ParentNode.RemoveChild($node)
  }
  $pin=$badXml.SelectSingleNode("//*[local-name()='NameCon' and @UId='40']")
  [void]$pin.ParentNode.ReplaceChild($badXml.CreateElement('Powerrail',$pin.NamespaceURI),$pin)
  $badXml.Save("$folder\diagnostic.xml")
  [void]$sw.BlockGroup.Blocks.Import([IO.FileInfo]::new("$folder\diagnostic.xml"),[Siemens.Engineering.ImportOptions]::None)
  $diag=$session.CompilePlc($id)
  if($diag.errors -lt 1 -or $diag.diagnostics[0].state -ne 'Error' -or !$diag.diagnostics[0].description.Trim()){throw 'Missing error summary'}
  $diag.diagnostics |ConvertTo-Json -Depth 4|Set-Content "$folder\diagnostics.json" -Encoding UTF8
  Write-Host 'Expected error caught, no save' $diag.errors
  }else{

  $id=$status.hmis[0].hmiId
  [void]$sw.TextLists.Import([IO.FileInfo]::new("$Fixtures\DemoTexts.xml"),[Siemens.Engineering.ImportOptions]::None)
  $r=$session.Read($id,'DemoTexts')
  $x=New-Object SiemensMCPServer.ClassicTextListChange
  $x.Action='addEntry';$x.Entry='2';$x.TemplateEntry='1'
  $tr=New-Object SiemensMCPServer.ClassicTranslation
  $tr.Culture='zh-CN';$tr.Text='Standby'
  $x.Translations=@($tr)
  $p=$session.PreviewClassicTextStructure($id,'DemoTexts',$r.fingerprint,@($x))
  Write-Host 'structure' $p.planId
  [void]$session.Apply($p.planId,$p.candidateSha256)
  $r=$session.Read($id,'DemoTexts')
  $edit=New-Object SiemensMCPServer.TextEdit
  $edit.Entry='2';$edit.Culture='zh-CN';$edit.ExpectedText='Standby';$edit.NewText=([string][char]0x5f85+[char]0x673a)
  $p=$session.Preview($id,'DemoTexts',$r.fingerprint,@($edit))
  [void]$session.Apply($p.planId,$p.candidateSha256)
  $comp=$session.Compile($id)
  Write-Host $comp.state $comp.errors $comp.warnings
  if($comp.errors -or $comp.warnings){throw 'Compile error'}
  [void]$session.Save($path)
  [void]$session.Reopen($path)
  $read=$session.Read($id,'DemoTexts')
  if($read.values.Count -ne 3 -or $read.values.Text -notcontains $edit.NewText){throw 'Text readback mismatch'}
  $comp=$session.Compile($id)
  if($comp.errors -or $comp.warnings){throw 'Recompile error'}
  $read.values|ConvertTo-Json|Set-Content "$folder\texts.json" -Encoding UTF8
  }

  if((Get-FileHash -LiteralPath $archive.FullName).Hash -ne $hash){throw 'Archive changed'}
  Write-Host $case 'PASS'
 }catch{$failed++;Write-Host $case $_.Exception.ToString() $_.ScriptStackTrace}
 finally{$session.Dispose()}
}
exit $failed
