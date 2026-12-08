# Build managed UI beside a running client. Never overwrite its loaded files.
function New-AirhandStagedBuild([string]$Repo,[string]$Configuration,[string]$BaseOutput,$Relay,[scriptblock]$Fingerprint,[switch]$RebuildCore,[switch]$RebuildNative){
 $previousPath=[IO.Path]::GetFullPath((Join-Path $Repo "../.airhand-build/winui3/staged-$Configuration.json"))
 if(Test-Path -LiteralPath $previousPath){
  $previous=Get-Content -Raw -LiteralPath $previousPath|ConvertFrom-Json
  $verified=Find-AirhandStagedBuild -Repo $Repo -Configuration $Configuration -Fingerprint $previous.sourceFingerprint -RelayHash $Relay.Hash
  if($verified){$BaseOutput=$verified}
 }
 $baseManifest=Get-Content -Raw -LiteralPath (Join-Path $BaseOutput 'source-build.json')|ConvertFrom-Json
 if($baseManifest.relayDefaultsHash-ne$Relay.Hash){throw 'Staging requires a native core built with the same relay settings. Exit the client and perform a full build.'}
 foreach($stage in @(@{folder='client-windows/native';binary='airhand_winui_presenter.dll'},@{folder='client/src-tauri/src';binary='airhand_winui_core.dll'},@{folder='client-windows/core';binary='airhand_winui_core.dll'})){
  if($RebuildNative-and$stage.binary-eq'airhand_winui_presenter.dll'){continue}
  if($RebuildCore-and$stage.binary-eq'airhand_winui_core.dll'){continue}
  $binary=Get-Item -LiteralPath (Join-Path $BaseOutput $stage.binary)
  $changed=Get-ChildItem -LiteralPath (Join-Path $Repo $stage.folder) -Recurse -File|Where-Object {$_.FullName-notmatch '[\\/](bin|obj|target)[\\/]' -and $_.Extension-in@('.rs','.cpp','.h','.toml','.lock') -and $_.LastWriteTimeUtc-gt$binary.LastWriteTimeUtc}
  if($changed){throw 'Native source is newer than the live binary; staging will not reuse it. Exit and perform a full build.'}
 }
 $nativeTime=(Get-Item -LiteralPath (Join-Path $BaseOutput 'airhand_winui_core.dll')).LastWriteTimeUtc
 foreach($relative in @('client/src-tauri/Cargo.toml','client/src-tauri/Cargo.lock','client/src-tauri/build.rs','client-windows/.cargo/config.toml','client/src-tauri/cmake/msvc-static-crt.cmake')){
  if(!$RebuildCore-and(Get-Item -LiteralPath (Join-Path $Repo $relative)).LastWriteTimeUtc-gt$nativeTime){throw 'Native build inputs changed; a full build is required after exiting the client.'}
 }
 if(!$RebuildNative){
  $assetTime=(Get-Item -LiteralPath (Join-Path $BaseOutput 'terminal/index.html')).LastWriteTimeUtc
  if((Get-ChildItem -LiteralPath (Join-Path $Repo 'client-windows/terminal') -Recurse -File|Where-Object {$_.LastWriteTimeUtc-gt$assetTime})-or(Get-Item -LiteralPath (Join-Path $Repo 'client/src/lib/term-text.ts')).LastWriteTimeUtc-gt$assetTime){throw 'Terminal sources changed; a full asset build is required.'}
 }
 $root=[IO.Path]::GetFullPath((Join-Path $Repo '../.airhand-build/winui3'))
 $stageRoot=Join-Path $root ('stage-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
 $output=Join-Path $stageRoot "app-$Configuration"
 [void][IO.Directory]::CreateDirectory($output)
 $before=& $Fingerprint
 if($RebuildNative){
  & (Join-Path $Repo 'client-windows/build.ps1') -Configuration $Configuration -BuildRoot $stageRoot -Core:$RebuildCore -InputModelsOnly -Server $Relay.Server -ServerFingerprint $Relay.Fingerprint
  if($LASTEXITCODE-ne0){throw 'Isolated staged native build failed; the candidate was not published'}
  if(!$RebuildCore){Copy-Item -LiteralPath (Join-Path $BaseOutput 'airhand_winui_core.dll') -Destination $output}
 }else{
 Push-Location (Join-Path $Repo 'client-windows')
 try{& dotnet build Airhand.WinUI/Airhand.WinUI.csproj --no-restore -c $Configuration -p:Platform=x64 -o "$output/" 2>&1|Tee-Object -FilePath (Join-Path $stageRoot 'managed-build.log')|Out-Host;if($LASTEXITCODE-ne0){throw 'Staged managed build failed'}}finally{Pop-Location}
 foreach($name in @('airhand_winui_presenter.dll','airhand_winui_core.dll')){Copy-Item -LiteralPath (Join-Path $BaseOutput $name) -Destination $output}
 Copy-Item -LiteralPath (Join-Path $BaseOutput 'terminal') -Destination $output -Recurse
 if($RebuildCore){
  & (Join-Path $Repo 'client-windows/build.ps1') -Configuration $Configuration -BuildRoot $stageRoot -ResumeCore -Core -Server $Relay.Server -ServerFingerprint $Relay.Fingerprint
  if($LASTEXITCODE-ne0){throw 'Isolated staged core build failed; the candidate was not published'}
 }
 }
 if((& $Fingerprint)-ne$before){throw 'Source changed while building. The candidate was not published.'}
 @{sourceFingerprint=$before;relayDefaultsHash=$Relay.Hash;createdUtc=[DateTime]::UtcNow.ToString('o')}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $output 'source-build.json') -Encoding utf8
 $descriptor=@{directory=$output;sourceFingerprint=$before;relayDefaultsHash=$Relay.Hash;coreHash=(Get-FileHash -LiteralPath (Join-Path $output 'airhand_winui_core.dll')).Hash;presenterHash=(Get-FileHash -LiteralPath (Join-Path $output 'airhand_winui_presenter.dll')).Hash;assemblyHash=(Get-FileHash -LiteralPath (Join-Path $output 'Airhand.WinUI.dll')).Hash}
 $path=Join-Path $root "staged-$Configuration.json";$temp=$path+'.tmp'
 $descriptor|ConvertTo-Json|Set-Content -LiteralPath $temp -Encoding utf8;Move-Item -LiteralPath $temp -Destination $path -Force
 Write-Host ('Staged build ready: '+$output)
 Write-Host 'The running client was left untouched. After manually exiting it, the root launcher selects this matching candidate.'
}
function Find-AirhandStagedBuild([string]$Repo,[string]$Configuration,[string]$Fingerprint,[string]$RelayHash){
 $root=[IO.Path]::GetFullPath((Join-Path $Repo '../.airhand-build/winui3'))
 $path=Join-Path $root "staged-$Configuration.json";if(!(Test-Path -LiteralPath $path)){return $null}
 $entry=Get-Content -Raw -LiteralPath $path|ConvertFrom-Json
 if($entry.sourceFingerprint-ne$Fingerprint-or$entry.relayDefaultsHash-ne$RelayHash){return $null}
 $selected=[IO.Path]::GetFullPath($entry.directory)
 if(!$selected.StartsWith($root+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)-or(Split-Path (Split-Path $selected -Parent) -Leaf)-notlike'stage-*'-or(Split-Path $selected -Leaf)-ne"app-$Configuration"){throw 'Invalid staged output location'}
 for($p=$selected;$p-and$p-ne$root;$p=Split-Path $p -Parent){if((Get-Item -LiteralPath $p).Attributes-band[IO.FileAttributes]::ReparsePoint){throw 'Staged output cannot contain a reparse point'}}
 foreach($pair in @(@{name='airhand_winui_core.dll';hash=$entry.coreHash},@{name='Airhand.WinUI.dll';hash=$entry.assemblyHash})){
  if((Get-FileHash -LiteralPath (Join-Path $selected $pair.name)).Hash-ne$pair.hash){throw 'Staged output hash mismatch; rebuild the candidate'}
 }
 if($entry.PSObject.Properties['presenterHash']-and(Get-FileHash -LiteralPath (Join-Path $selected 'airhand_winui_presenter.dll')).Hash-ne$entry.presenterHash){throw 'Staged presenter hash mismatch; rebuild the candidate'}
 return $selected
}
