#requires -Version 7.4
# Synthetic build settings only. No network, identity, GUI or user settings changes.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot '../RelaySettings.ps1')
$fixture=Join-Path ([IO.Path]::GetTempPath()) ('airhand-relay-settings-'+[Guid]::NewGuid().ToString('N')+'.json')
function Assert-Relay($condition,[string]$message){if(!$condition){throw $message}}
try{
 @{server='relay.example:4433';serverFingerprint=('AB:'*31+'AB')}|ConvertTo-Json|Set-Content -LiteralPath $fixture -Encoding utf8
 $local=Resolve-AirhandRelayDefaults $fixture '' ''
 Assert-Relay ($local.Server-eq'relay.example:4433'-and$local.Fingerprint-eq('ab'*32)) 'Local relay defaults were not imported/normalized'
 $publicClean=Resolve-AirhandRelayDefaults $fixture '' '' -Public
 Assert-Relay (!$publicClean.Server-and!$publicClean.Fingerprint-and$publicClean.Hash-ne$local.Hash) 'Public mode must ignore local relay settings'
 $override=Resolve-AirhandRelayDefaults $fixture 'other.example:4434' ''
 Assert-Relay ($override.Server-eq'other.example:4434'-and!$override.Fingerprint) 'An unrelated relay inherited the old certificate'
 $pinned=Resolve-AirhandRelayDefaults $fixture 'other.example:4434' ('cd'*32)
 Assert-Relay ($pinned.Fingerprint-eq('cd'*32)-and$pinned.Hash-ne$local.Hash) 'Explicit settings did not change the build fingerprint'
 @{server='relay.example:4433';serverFingerprint=('ef'*32)}|ConvertTo-Json|Set-Content -LiteralPath $fixture -Encoding utf8
 Assert-Relay ((Resolve-AirhandRelayDefaults $fixture '' '').Hash-ne$local.Hash) 'Changed certificate reused a stale build fingerprint'
 foreach($bad in @('no-port','relay:0','relay:65536','a b:4433','::1:4433')){
  $rejected=$false;try{$null=Resolve-AirhandRelayDefaults $fixture $bad ''}catch{$rejected=$true};Assert-Relay $rejected 'Invalid relay address was accepted'
 }
 $rejected=$false;try{$null=Resolve-AirhandRelayDefaults $fixture 'relay:4433' 'abc'}catch{$rejected=$true};Assert-Relay $rejected 'Invalid fingerprint was accepted'
 Write-Host 'PASS relay defaults: import, normalization, override, certificate scoping, stale-build hash and invalid input rejection.'
}finally{if(Test-Path -LiteralPath $fixture){Remove-Item -LiteralPath $fixture}}
