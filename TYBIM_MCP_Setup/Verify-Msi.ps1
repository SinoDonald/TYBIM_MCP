param([ValidateSet('2024','2025','2026')][string[]]$RevitVersion=@('2024','2025','2026'),[switch]$KeepDiagnostics)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$version=(Get-Content (Join-Path $root 'server/package.json') -Raw | ConvertFrom-Json).version
$installer=New-Object -ComObject WindowsInstaller.Installer
foreach($year in $RevitVersion){
 $msi=Join-Path $PSScriptRoot "Release/TYBIM_MCP_Revit${year}_$version.msi"
 if(!(Test-Path -LiteralPath $msi)){throw "Missing MSI: $msi"}
 $db=$installer.OpenDatabase($msi,0) # Read-only: does not install/register anything.
 function Rows([string]$sql,[string[]]$columns){
  $view=$db.OpenView($sql);[void]$view.Execute()
  try {while($null -ne ($record=$view.Fetch())){
   $data=[ordered]@{};for($i=0;$i -lt $columns.Count;$i++){$data[$columns[$i]]=$record.StringData($i+1)}
   [pscustomobject]$data
  }}finally{[void]$view.Close()}
 }
 $properties=@{};foreach($r in (Rows 'SELECT `Property`,`Value` FROM `Property`' @('Name','Value'))){$properties[$r.Name]=$r.Value}
 if($properties.ProductVersion -ne $version){throw 'Wrong product version'}
 if($properties.ALLUSERS -eq '1'){throw 'MSI must install for the current user'}
 if($properties.ProductName -ne "TYBIM_MCP for Revit $year"){throw 'Incorrect Windows Apps display name'}
 if($properties.ARPSYSTEMCOMPONENT -or $properties.ARPNOREMOVE){throw 'MSI hides registration or disables uninstall'}
 if($properties.ARPNOMODIFY -ne '1' -or $properties.MSIINSTALLPERUSER -ne '1'){throw 'MSI uninstall/per-user settings are missing'}
 $sequence=@(Rows 'SELECT `Action`,`Condition`,`Sequence` FROM `InstallExecuteSequence`' @('Action','Condition','Sequence'))
 $order=@{}
 foreach($row in $sequence){$order[$row.Action]=[int]$row.Sequence}
 if(!$order.InstallInitialize -or $order.RemoveExistingProducts -ne ($order.InstallInitialize+1) -or $order.RemoveExistingProducts -ge $order.ProcessComponents){throw 'Expected transactional early removal of previous MSI'}
 foreach($requiredAction in @('RegisterProduct','PublishProduct','PublishFeatures')){
  if(!($sequence | Where-Object {$_.Action -eq $requiredAction -and [int]$_.Sequence -gt 0 -and !$_.Condition})){throw "MSI registration action missing or conditional: $requiredAction"}
 }
 $actions=@(Rows 'SELECT `Source`,`Target` FROM `CustomAction`' @('Source','Target'))
 $payloadRoot="[AppDataFolder]Autodesk\Revit\Addins\TYBIM_MCP"
 $registrationRoot="[AppDataFolder]Autodesk\Revit\Addins\$year"
 if(!($actions | Where-Object {$_.Source -eq 'TARGETDIR' -and $_.Target -eq $payloadRoot})){throw 'Incorrect payload root'}
 if(!($actions | Where-Object {$_.Source -eq 'TYBIMREGISTERDIR' -and $_.Target -eq $registrationRoot})){throw 'Incorrect registration root'}
 $directories=@{};foreach($r in (Rows 'SELECT `Directory`,`Directory_Parent`,`DefaultDir` FROM `Directory`' @('Id','Parent','Name'))){$directories[$r.Id]=$r}
 foreach($requiredRoot in @('TARGETDIR','TYBIMREGISTERDIR')){if(!$directories.ContainsKey($requiredRoot)){throw "Required MSI directory is missing: $requiredRoot"}}
 $components=@{};foreach($r in (Rows 'SELECT `Component`,`Directory_` FROM `Component`' @('Id','Directory'))){$components[$r.Id]=$r.Directory}
 function RelativeDirectory([string]$id){
  $parts=@();$seen=@{}
  while($id -ne 'TARGETDIR' -and $id -ne 'TYBIMREGISTERDIR'){
   if($seen.ContainsKey($id) -or !$directories.ContainsKey($id)){throw "Invalid directory chain: $id"}
   $seen[$id]=$true;$d=$directories[$id];$name=($d.Name.Split(':')[0].Split('|') | Select-Object -Last 1)
   if($name -ne '.'){$parts=@($name)+$parts};$id=$d.Parent
  }
  return @{root=$id;relative=($parts -join '/')}
 }
 $cleanup=@(Rows 'SELECT `FileKey`,`FileName`,`DirProperty`,`InstallMode` FROM `RemoveFile`' @('Key','Name','Property','Mode') | Where-Object {$_.Key.StartsWith('TYBIM_Files')})
 if(!$cleanup.Count){throw 'Missing uninstall cleanup records'}
 $cleanupActions=@(Rows 'SELECT `Action`,`Type`,`Source`,`Target` FROM `CustomAction`' @('Action','Type','Source','Target'))
 foreach($row in $cleanup){
  if($row.Name -ne '*' -or $row.Mode -ne '2'){throw 'Cleanup must be uninstall-only wildcard'}
  $action=$cleanupActions | Where-Object {$_.Source -eq $row.Property} | Select-Object -First 1
  if(!$action -or $action.Type -ne '51' -or $action.Target -notmatch '^\[([^\]]+)\]$'){throw 'Unsafe cleanup directory property'}
  $directoryId=$Matches[1];$owned=RelativeDirectory $directoryId
  if($owned.root -ne 'TARGETDIR' -or ($owned.relative.Split('/')[0]) -ne $year){throw 'Cleanup escapes the owned year folder'}
  $entry=$sequence | Where-Object {$_.Action -eq $action.Action} | Select-Object -First 1
  if($entry.Condition -ne 'REMOVE~="ALL" AND NOT UPGRADINGPRODUCTCODE' -or [int]$entry.Sequence -ge 3500){throw 'Cleanup could run during upgrade or after RemoveFiles'}
 }
 $files=@(Rows 'SELECT `File`,`Component_`,`FileName` FROM `File`' @('Id','Component','Name'))
 $index=Get-Content (Join-Path $PSScriptRoot "generated/$year/payload-index.json") -Raw | ConvertFrom-Json
 $actual=@{}
 foreach($file in $files){
  $name=($file.Name.Split('|') | Select-Object -Last 1)
  if($name -match '^(RevitAPI.*\.dll|bridge\.config\.json|external\.bridge\.config\.json|external-ai\.mcp\.json|auth\.json)$'){throw "Forbidden MSI file: $name"}
  $dir=RelativeDirectory $components[$file.Component]
  $relative=(@($dir.relative,$name) | Where-Object {$_}) -join '/'
  if($dir.root -eq 'TYBIMREGISTERDIR'){
   if($relative -ne 'TYBIM.Mcp.addin'){throw 'Unexpected registration file'}
  }else{$actual[$relative]=$file.Id}
 }
 if($files.Count -ne $index.files.Count+1){throw 'MSI file count differs from reviewed payload'}
 foreach($file in $index.files){if(!$actual.ContainsKey("$year/$($file.relative)")){throw "MSI missing payload file: $($file.relative)"}}
 foreach($required in @('Tybim.Mcp.Contracts.dll','Tybim.Revit.Addin.dll','Tybim.Revit.Commands.dll','Tybim.Revit.Study.dll','Tybim.Revit.Upstream.dll','runtime/node/node.exe','runtime/build/chat/index.js','Pic/TYBIM.ico','client-setup/Setup-ExternalAi.ps1','client-setup/ClientSetup.psm1','client-setup/Start-Setup.cmd')){
  if(!$actual.ContainsKey("$year/$required")){throw "Missing runtime dependency: $required"}
 }
 if($actual.ContainsKey("$year/runtime/build/private/register.js")){
  foreach($required in @('ACadSharp.dll','third_party/acadsharp/LICENSE','third_party/acadsharp/NOTICE.md','personal-features/LICENSE.md')){
   if(!$actual.ContainsKey("$year/$required")){throw "Missing personal CAD dependency/notice: $required"}
  }
 }
 $media=@(Rows 'SELECT `Cabinet` FROM `Media`' @('Cabinet'))
 if($media | Where-Object { !$_.Cabinet.StartsWith('#') }){throw 'MSI requires external cabinet files'}
 # Verify the bytes actually inside the MSI, rather than just its File table
 # or the staging folder. This does not install/register the product.
 $qa=Join-Path $root ("artifacts/qa/msi-content-$year-"+[Guid]::NewGuid().ToString('N'))
 $expanded=Join-Path $qa 'cabinet'
 $verified=Join-Path $qa 'verified-dlls'
 New-Item -ItemType Directory -Path $expanded,$verified -Force | Out-Null
 $cabNumber=0
 foreach($cab in $media){
  $cabPath=Join-Path $qa ((++$cabNumber).ToString()+'.cab')
  & (Join-Path $PSScriptRoot 'Export-MsiCabinet.ps1') -Msi $msi -Stream $cab.Cabinet.Substring(1) -Destination $cabPath
  & "$env:SystemRoot/System32/expand.exe" '-F:*' $cabPath $expanded *> (Join-Path $qa "expand-$cabNumber.log")
  if($LASTEXITCODE -ne 0){throw 'Cannot extract embedded MSI cabinet'}
 }
 foreach($file in $index.files){
  $stored=Join-Path $expanded $actual["$year/$($file.relative)"]
  if(!(Test-Path -LiteralPath $stored) -or (Get-FileHash -LiteralPath $stored -Algorithm SHA256).Hash -ne $file.sha256){throw "MSI content mismatch: $($file.relative)"}
  if($file.relative -match '^[^/]+\.dll$'){Copy-Item -LiteralPath $stored -Destination (Join-Path $verified $file.relative)}
 }
 [xml]$manifest=Get-Content (Join-Path $PSScriptRoot "registration/$year/TYBIM.Mcp.addin") -Raw
 $manifestFile=$files | Where-Object {($_.Name.Split('|') | Select-Object -Last 1) -eq 'TYBIM.Mcp.addin'}
 if(@($manifestFile).Count -ne 1){throw 'Expected one add-in manifest'}
 $manifestSource=Join-Path $PSScriptRoot "registration/$year/TYBIM.Mcp.addin"
 if((Get-FileHash -LiteralPath (Join-Path $expanded $manifestFile.Id)).Hash -ne (Get-FileHash -LiteralPath $manifestSource).Hash){throw 'Embedded add-in manifest differs from reviewed registration'}
 if($manifest.RevitAddIns.AddIn.Assembly -ne "..\TYBIM_MCP\$year\Tybim.Revit.Addin.dll"){throw 'Incorrect relative Assembly path'}
 if($properties.UpgradeCode -eq $lastUpgrade){throw 'Revit versions must have different upgrade identities'}
 $lastUpgrade=$properties.UpgradeCode
 & (Join-Path $PSScriptRoot 'Test-PayloadAssembly.ps1') -RevitVersion $year -PayloadPath $verified -KeepDiagnostics:$KeepDiagnostics
 [pscustomobject]@{RevitVersion=$year;Msi=$msi;FileCount=$files.Count;Version=$properties.ProductVersion;DisplayName=$properties.ProductName;UninstallEnabled=$true;PerUser=$true;EmbeddedCabinet=$true;PathsVerified=$true;NoSharedToken=$true} | ConvertTo-Json
 if(!$KeepDiagnostics){
  $qaFull=[IO.Path]::GetFullPath($qa)
  $qaRoot=[IO.Path]::GetFullPath((Join-Path $root 'artifacts/qa'))+[IO.Path]::DirectorySeparatorChar
  if(!$qaFull.StartsWith($qaRoot,[StringComparison]::OrdinalIgnoreCase) -or ((Get-Item -LiteralPath $qaFull).Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unsafe MSI review cleanup path'}
  Remove-Item -LiteralPath $qaFull -Recurse -Force
 }
}

