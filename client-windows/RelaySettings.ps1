# Shared by the source launcher and WinUI build. Same local source as build-windows.ps1.
function Resolve-AirhandRelayDefaults([string]$SettingsPath,[string]$Server,[string]$ServerFingerprint,[switch]$Public){
 if($Public){
  if($Server -or $ServerFingerprint){throw '-Public forbids private -Server or -ServerFingerprint overrides.'}
  $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("relay-defaults-v1`n`n")))
  return [pscustomobject]@{Server='';Fingerprint='';Hash=$hash;Origin='public clean build (Rust source default)'}
 }
 $localServer='';$localFingerprint='';$origin='Rust source default'
 if(Test-Path -LiteralPath $SettingsPath){
  $settings=Get-Content -Raw -LiteralPath $SettingsPath|ConvertFrom-Json
  $property=$settings.PSObject.Properties['server'];if($null-ne$property){$localServer=([string]$property.Value).Trim()}
  $property=$settings.PSObject.Properties['serverFingerprint'];if($null-ne$property){$localFingerprint=[string]$property.Value}
 }
 $Server=$Server.Trim();$ServerFingerprint=($ServerFingerprint-replace'[:\s]','').ToLowerInvariant()
 if(!$Server-and$localServer){$Server=$localServer;$origin='local Windows build settings'}elseif($Server){$origin='explicit parameter or environment'}
 # A remembered build certificate belongs to that server, not an unrelated override.
 if(!$ServerFingerprint-and$Server-eq$localServer){$ServerFingerprint=($localFingerprint-replace'[:\s]','').ToLowerInvariant()}
 if($ServerFingerprint-and$ServerFingerprint-notmatch'^[0-9a-f]{64}$'){throw 'Invalid relay certificate SHA-256 fingerprint in Windows build settings.'}
 if($ServerFingerprint-and!$Server){throw 'A relay certificate requires a server address.'}
 if($Server){
  $split=$Server.LastIndexOf(':');if($split-le0){throw 'Relay address must be host:port.'}
  $name=$Server.Substring(0,$split);$port=$Server.Substring($split+1);[UInt16]$number=0
  if($name-match'[\s\x00-\x1f\x7f-\x9f]'-or$port-notmatch'^[0-9]+$'-or![UInt16]::TryParse($port,[ref]$number)-or$number-eq0-or($name.StartsWith('[')-ne$name.EndsWith(']'))-or(!$name.StartsWith('[')-and$name.Contains(':'))){throw 'Invalid relay address; use host:port or [IPv6]:port.'}
 }
 $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("relay-defaults-v1`n$Server`n$ServerFingerprint")))
 return [pscustomobject]@{Server=$Server;Fingerprint=$ServerFingerprint;Hash=$hash;Origin=$origin}
}
