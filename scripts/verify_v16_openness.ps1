param(
    [Parameter(Mandatory=$true)][string]$OutputDirectory,
    [Parameter(Mandatory=$true)][string]$ApiDirectory,
    [string]$Cases='S71200,S71500,Basic,Mobile,Comfort',
    [string]$SavedFixtures,
    [string]$ArchiveFixtures,
    [switch]$PlcDependencies,
    [switch]$TestRollback,
    [switch]$RefreshPanel,
    [switch]$TestSubnet
)
$ErrorActionPreference='Stop'
if($SavedFixtures -and $ArchiveFixtures){throw 'Select one fixture source.'}
if($TestSubnet -and (!$ArchiveFixtures -or $Cases -match 'Basic|Mobile|Comfort')){throw 'Subnet tests require fresh PLC archive copies.'}
if($RefreshPanel -and (!$ArchiveFixtures -or $Cases -match 'S7')){throw 'Only refresh new copies of panel archives.'}
if($TestRollback -and (!$ArchiveFixtures -or !$PlcDependencies)){throw 'Rollback tests require fresh archive copies with PLC dependencies.'}
[void][Reflection.Assembly]::LoadFrom((Join-Path $ApiDirectory 'Siemens.Engineering.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $ApiDirectory 'Siemens.Engineering.Hmi.dll'))
$fixtures=Join-Path $PSScriptRoot 'fixtures\v16'
$devices=@{
    S71200='6ES7 214-1AG40-0XB0/V4.4'
    S71500='6ES7 511-1AK02-0AB0/V2.8'
    Basic='6AV2 123-2GB03-0AX0/16.0.0.0'
    Mobile='6AV2 125-2GB03-0AX0/16.0.0.0'
    Comfort='6AV2 124-0JC01-0AX0/16.0.0.0'
}
function Get-NativeService($obj,[type]$type) {
    $obj.GetType().GetMethod('GetService').MakeGenericMethod($type).Invoke($obj,$null)
}
function Get-Target($device) {
    foreach ($item in $device.DeviceItems) {
        $container=Get-NativeService $item ([Siemens.Engineering.HW.Features.SoftwareContainer])
        if($container -and $container.Software){return $container.Software}
    }
    throw 'No software target.'
}
function Read-Diagnostics($messages) {
    foreach($message in $messages) {
        if($message.Description){[ordered]@{state=$message.State.ToString(); description=$message.Description; path=$message.Path}}
        Read-Diagnostics $message.Messages
    }
}
function Invoke-NativeCompile($obj,$phase) {
    $compiler=Get-NativeService $obj ([Siemens.Engineering.Compiler.ICompilable])
    if(-not $compiler){throw "No compiler for $phase"}
    $result=$compiler.Compile()
    $record=[ordered]@{phase=$phase;state=$result.State.ToString();errors=$result.ErrorCount;warnings=$result.WarningCount;messages=@(Read-Diagnostics $result.Messages)}
    $report.compiles+=$record
    Write-Host "$case $phase $($result.State) errors=$($result.ErrorCount) warnings=$($result.WarningCount)"
    foreach($msg in $record.messages){if($msg.state -eq 'Error'){Write-Host $msg.description}}
}
function Export-NativeObject($obj,$name) {
    $p=Join-Path $folder.FullName ($name+'.xml')
    $obj.Export([IO.FileInfo]::new($p),[Siemens.Engineering.ExportOptions]::WithDefaults)
    [xml](Get-Content -LiteralPath $p -Raw -Encoding UTF8)
}
function Test-Plc($software) {
    $blocks=$software.BlockGroup.Blocks
    $lad=$blocks.Import((Get-Item -LiteralPath (Join-Path $fixtures 'Logic_LAD.xml')),[Siemens.Engineering.ImportOptions]::None)
    if($lad.Count -ne 1){throw 'Expected one imported LAD function.'}
    Invoke-NativeCompile $software 'LAD'
    $sources=$software.ExternalSourceGroup.ExternalSources
    $source=$sources.CreateFromFile('SampleSource',(Join-Path $fixtures 'Logic_SCL.scl'))
    $generated=$source.GenerateBlocksFromSource([Siemens.Engineering.SW.ExternalSources.GenerateBlockOption]::None)
    if($generated.Count -ne 1){throw 'Expected one generated SCL function.'}
    Invoke-NativeCompile $software 'SCL'
    if($PlcDependencies){
        $table=$software.TagTableGroup.TagTables.Create('SampleTags')
        [void]$table.Tags.Create('SampleEnabled','Bool','%M100.0')
        foreach($file in 'SampleType.udt','SampleData.db','ReadSample.scl'){
            $source=$sources.CreateFromFile([IO.Path]::GetFileNameWithoutExtension($file),(Join-Path $fixtures $file))
            $generated=$source.GenerateBlocksFromSource([Siemens.Engineering.SW.ExternalSources.GenerateBlockOption]::None)
            if($generated.Count -ne 1){throw "Expected one generated object from $file"}
            Write-Host "$case generated $file"
        }
        Invoke-NativeCompile $software 'Dependencies'
    }
}
function Get-DeviceParts($device) {
    foreach($part in $device.DeviceItems){
        $part
        Get-DeviceParts $part
    }
}
function Test-OfflineSubnet($device) {
    $parts=@(Get-DeviceParts $device)
    $report.deviceName=$device.Name
    $report.addresses=@(foreach($part in $parts){
        foreach($addr in $part.Addresses){
            [ordered]@{item=$part.Name;io=$addr.IoType.ToString();start=$addr.StartAddress;length=$addr.Length}
        }
    })
    $nodes=@(foreach($part in $parts){
        $network=Get-NativeService $part ([Siemens.Engineering.HW.Features.NetworkInterface])
        if($network){foreach($node in $network.Nodes){$node}}
    })
    $report.interfaces=@(foreach($node in $nodes){
        [ordered]@{name=$node.Name;kind=$node.NodeType.ToString();subnet=$node.ConnectedSubnet.Name}
    })
    if(!$nodes.Count -or $nodes[0].ConnectedSubnet -or $project.Subnets.Find('TestPN')){throw 'Unexpected initial network.'}
    $exclusive=$portal.ExclusiveAccess('Offline project subnet test')
    try {
        $txn=$exclusive.Transaction($project,'Discard temporary subnet')
        try {
            $subnet=$project.Subnets.Create('System:Subnet.Ethernet','TestPN')
            $nodes[0].ConnectToSubnet($subnet)
            $report.connected=$nodes[0].ConnectedSubnet.Name
            if($report.connected -ne 'TestPN'){throw 'Subnet connection failed.'}
        } finally { $txn.Dispose() }
    } finally { $exclusive.Dispose() }
    if($nodes[0].ConnectedSubnet -or $project.Subnets.Find('TestPN')){throw 'Subnet rollback failed.'}
    $report.subnetRolledBack=$true
}
function Test-ArchiveRollback($software) {
    $copies=$project.ProjectLibrary.MasterCopyFolder.MasterCopies
    $blocks=$software.BlockGroup.Blocks
    $tables=$software.TagTableGroup.TagTables
    if($copies.Find('Logic_LAD') -or $tables.Find('RollbackOnly')){throw 'Not a clean archive.'}
    $copy=$copies.Create($blocks.Find('Logic_LAD'))
    $report.masterCopy=$copy.Name
    if(!$copies.Find('Logic_LAD')){throw 'Missing master copy.'}
    $exclusive=$portal.ExclusiveAccess('V16 isolated archive rollback')
    try {
        $txn=$exclusive.Transaction($project,'Discard test edits')
        try {
            [void]$tables.Create('RollbackOnly')
            if(!$tables.Find('RollbackOnly')){throw 'Missing temporary tag table.'}
            $duplicate=Get-Item -LiteralPath (Join-Path $fixtures 'Logic_LAD.xml')
            try { [void]$blocks.Import($duplicate,[Siemens.Engineering.ImportOptions]::None) }
            catch { $report.duplicateImport=$_.Exception.GetBaseException().Message }
        } finally { $txn.Dispose() }
    } finally { $exclusive.Dispose() }
    if(!$report.duplicateImport -or !$copies.Find('Logic_LAD') -or $tables.Find('RollbackOnly') -or !$blocks.Find('Logic_LAD')){
        throw 'Duplicate import or rollback did not match expected result.'
    }
    $report.rollbackVerified=$true
}
function Test-Panel($software) {
    $tables=$software.TagFolder.TagTables
    $imported=$tables.Import((Get-Item -LiteralPath (Join-Path $fixtures 'PanelTags.xml')),[Siemens.Engineering.ImportOptions]::None)
    if($imported.Count -ne 1){throw 'Missing tag table.'}
    $screens=$software.ScreenFolder.Screens
    $created=$screens.Import((Get-Item -LiteralPath (Join-Path $fixtures 'Panel.xml')),[Siemens.Engineering.ImportOptions]::None)
    if($created.Count -ne 1){throw 'Missing panel screen.'}
    Invoke-NativeCompile $software 'HMI'
}
$root=New-Item -ItemType Directory -Path $OutputDirectory
$portal=[Siemens.Engineering.TiaPortal]::new([Siemens.Engineering.TiaPortalMode]::WithoutUserInterface)
$failed=0
try {
    foreach($case in $Cases.Split(',')) {
        if(-not $devices.ContainsKey($case)){throw 'Unknown fixture.'}
        $folder=New-Item -ItemType Directory -Path (Join-Path $root.FullName $case)
        $project=$null
        $report=[ordered]@{case=$case; typeIdentifier='OrderNumber:'+$devices[$case]; portalPid=$portal.GetCurrentProcess().Id; compiles=@(); reopened=$false; verified=$false}
        try {
            if($ArchiveFixtures){
                $archive=Get-Item -LiteralPath (Join-Path $ArchiveFixtures "$case\$case.zap16")
                $report.archiveSha256=(Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash
                $project=$portal.Projects.Retrieve($archive,$folder)
                $report.retrieved=$true
                if($RefreshPanel){
                    if($project.Name -ne "MCP_$case" -or $project.Devices.Count -ne 1 -or $project.Devices[0].DeviceItems.TypeIdentifier -cnotcontains $report.typeIdentifier){throw 'Unexpected panel archive.'}
                    $software=Get-Target $project.Devices[0]
                    $screens=$software.ScreenFolder.Screens
                    if(!$screens.Find('PanelTest')){throw 'Expected the isolated test screen.'}
                    $updated=$screens.Import((Get-Item -LiteralPath (Join-Path $fixtures 'Panel.xml')),[Siemens.Engineering.ImportOptions]::Override)
                    if($updated.Count -ne 1){throw 'Unexpected screen count.'}
                    Invoke-NativeCompile $software 'PanelUpdate'
                    $project.Save()
                    $path=[IO.FileInfo]::new($project.Path.FullName)
                    $project.Close()
                    $project=$null
                }
            } elseif($SavedFixtures){
                $path=Get-Item -LiteralPath (Join-Path $SavedFixtures "$case\MCP_$case\MCP_$case.ap16")
            } else {
                $project=$portal.Projects.Create($folder,('MCP_'+$case))
                $device=$project.Devices.GetType().GetMethod('CreateWithItem').Invoke($project.Devices,[object[]]@($report.typeIdentifier,$null,$null))
                $software=Get-Target $device
                if($case.StartsWith('S7')) { Test-Plc $software } else { Test-Panel $software }
                $project.Save()
                $path=[IO.FileInfo]::new($project.Path.FullName)
                $project.Close()
                $project=$null
            }
            if(-not $project){$project=$portal.Projects.Open($path)}
            $report.reopened=$true
            if($project.Devices.Count -ne 1 -or $project.Devices[0].DeviceItems.TypeIdentifier -cnotcontains $report.typeIdentifier){throw 'Fixture hardware mismatch.'}
            $software=Get-Target $project.Devices[0]
            $report.target=$software.GetType().FullName
            $report.activeLanguages=@($project.LanguageSettings.ActiveLanguages | ForEach-Object {$_.Culture.Name})
            if($TestSubnet){Test-OfflineSubnet $project.Devices[0]}
            if($case.StartsWith('S7')) {
                foreach($language in 'LAD','SCL'){
                    $name='Logic_'+$language
                    $xml=Export-NativeObject $software.BlockGroup.Blocks.Find($name) $name
                    if($xml.Document.'SW.Blocks.FC'.AttributeList.ProgrammingLanguage -ne $language){throw "Missing $language block"}
                    if($language -eq 'LAD' -and $xml.SelectNodes('//*[local-name()="Part" and @Name="Contact"]').Count -ne 2){throw 'Unexpected LAD graph.'}
                    if($language -eq 'LAD' -and $xml.SelectNodes('//*[local-name()="Part" and @Name="Coil"]').Count -ne 1){throw 'Missing coil.'}
                    if($language -eq 'SCL' -and ($xml.OuterXml -notmatch 'Sample' -or $xml.SelectNodes('//*[local-name()="ConstantValue" and text()="100"]').Count -ne 2)){throw 'SCL source readback failed.'}
                }
                if($PlcDependencies){
                    $udt=Export-NativeObject $software.TypeGroup.Types.Find('SampleType') 'SampleType'
                    $db=Export-NativeObject $software.BlockGroup.Blocks.Find('SampleData') 'SampleData'
                    $fc=Export-NativeObject $software.BlockGroup.Blocks.Find('ReadSample') 'ReadSample'
                    $table=Export-NativeObject $software.TagTableGroup.TagTables.Find('SampleTags') 'SampleTags'
                    if(!$udt.SelectSingleNode('//*[@Name="Value" and @Datatype="Int"]') -or $db.OuterXml -notmatch 'SampleType' -or $table.OuterXml -notmatch 'SampleEnabled' -or $table.OuterXml -notmatch '%M100\.0'){throw 'UDT, DB or tag mismatch.'}
                    foreach($symbol in 'SampleEnabled','SampleData','Reading','Value','Logic_SCL'){
                        if(!$fc.SelectSingleNode("//*[@Name='$symbol']")){throw "Missing reference: $symbol"}
                    }
                    $report.dependenciesVerified=$true
                    $report.crossReferenceApi=$null -ne [Siemens.Engineering.Project].Assembly.GetType('Siemens.Engineering.CrossReference.CrossReferenceService')
                    if($TestRollback){Test-ArchiveRollback $software}
                    Invoke-NativeCompile $project.Devices[0] 'Device'
                }
            } else {
                $xml=Export-NativeObject $software.ScreenFolder.Screens.Find('PanelTest') 'Screen'
                $tags=Export-NativeObject $software.TagFolder.TagTables.Find('MCP_TestTags') 'TagTable'
                $report.controls=$xml.SelectNodes('//*[@CompositionName="ScreenItems"]').Count
                $report.binding=$xml.SelectSingleNode('//Hmi.Screen.IOField//Tag/Name').InnerText
                $tag=$tags.SelectSingleNode('//Hmi.Tag.Tag[AttributeList/Name="MCP_TestValue"]')
                if($report.controls -ne 4 -or $report.binding -ne 'MCP_TestValue' -or $tag.LinkList.DataType.Name -ne 'Int' -or $tag.LinkList.Connection){throw 'HMI readback failed.'}
                $report.internalTagType='Int'
                $expected=[xml](Get-Content -LiteralPath (Join-Path $fixtures 'Panel.xml') -Raw -Encoding UTF8)
                $report.geometry=@(foreach($item in $expected.SelectNodes('//*[@CompositionName="ScreenItems"]')){
                    $name=$item.AttributeList.ObjectName
                    $actual=$xml.SelectSingleNode("//*[@CompositionName='ScreenItems' and AttributeList/ObjectName='$name']")
                    if($actual.LocalName -ne $item.LocalName){throw "Wrong item: $name"}
                    foreach($key in 'Left','Top','Width','Height'){
                        if($actual.AttributeList.$key -ne $item.AttributeList.$key){throw "Layout mismatch: $name $key"}
                    }
                    $actual.AttributeList | Select-Object ObjectName,Left,Top,Width,Height
                })
            }
            Invoke-NativeCompile $software 'Reopen'
            $report.softwareClean=@($report.compiles | Where-Object {$_.phase -ne 'Device' -and ($_.errors -ne 0 -or $_.warnings -ne 0 -or $_.state -ne 'Success')}).Count -eq 0
            if(!$ArchiveFixtures -or $RefreshPanel){
                $project.Save()
                $project.Archive($folder,($case+'.zap16'),[Siemens.Engineering.ProjectArchivationMode]::Compressed)
            }
            $report.verified=$report.softwareClean -and @($report.compiles | Where-Object {$_.errors -ne 0 -or $_.warnings -ne 0 -or $_.state -ne 'Success'}).Count -eq 0
        } catch {
            $report.failure=$_.Exception.ToString()
            Write-Host $case $report.failure
        } finally {
            if($project){
                try { $project.Close() }
                catch { $report.closeFailure=$_.Exception.GetBaseException().Message; $report.verified=$false }
            }
            $report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $folder.FullName 'result.json') -Encoding UTF8
            if(-not $report.verified){$failed++}
        }
    }
} finally { $portal.Dispose() }
exit $failed
