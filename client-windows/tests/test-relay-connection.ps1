#requires -Version 7.4
# Real controller-to-relay handshake only. No GUI, host, session, OS input or clipboard.
[CmdletBinding()]
param([string]$BuildRoot=(Join-Path $PSScriptRoot '../../../.airhand-build/winui3'),[ValidateSet('Debug','Release')][string]$Configuration='Release',[ValidateRange(2,30)][int]$TimeoutSeconds=15)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$root=Join-Path $env:LOCALAPPDATA 'Airhand/WinUI-Dev'
$choice=Get-Content -Raw -LiteralPath (Join-Path $root 'runtime.json')|ConvertFrom-Json
if($choice.Mode-ne'controllerOnly'){throw 'Relay validation requires the already-selected controllerOnly source profile; it will not create or change an identity.'}
if(Get-Process -Name Airhand.WinUI,airhand -ErrorAction SilentlyContinue){throw 'An existing client is running; validation will not stop it.'}
$service=Get-CimInstance Win32_Service -Filter "Name='Airhand'"
if($service-and$service.State-ne'Stopped'){throw 'An existing service is active; validation will not change it.'}
$guard=[Threading.Mutex]::new($false,'Local\Airhand.WinUI.RelayValidation')
if(!$guard.WaitOne(0)){$guard.Dispose();throw 'Another relay validation is running.'}
$profile=Join-Path $root 'controller/config.toml'
$hash=(Get-FileHash -LiteralPath $profile -Algorithm SHA256).Hash
$settings=Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../../../.airhand-build/windows-build-settings.json')|ConvertFrom-Json
$build=[IO.Path]::GetFullPath($BuildRoot);$dll=Join-Path $build "app-$Configuration/airhand_winui_core.dll"
$run=Join-Path $build ('relay-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
[void][IO.Directory]::CreateDirectory($run)
$handle=[UInt64]0;$result=[ordered]@{exitCode=1;scope='Real relay handshake; no host, remote sessions, GUI or OS input';coreAbi=0;serverMatches=$false;fingerprintMatches=$false;connected=$false;states=@();profileUnchanged=$false}
try{
 $source=@"
using System;using System.Runtime.InteropServices;
public static class AirhandRelayProbeNative {
 const string Dll=@"$dll";
 [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] public static extern uint awc_version();
 [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] public static extern ulong awc_start(byte[] json,UIntPtr length,byte[] error,UIntPtr capacity);
 [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] public static extern int awc_submit(ulong h,byte[] json,UIntPtr length);
 [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] public static extern int awc_poll(ulong h,byte[] data,UIntPtr capacity,out ulong window,out uint kind,out UIntPtr length);
 [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] public static extern void awc_wait(ulong h,uint milliseconds);
 [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] public static extern void awc_close(ulong h);
}
"@
 Add-Type $source
 $result.coreAbi=[AirhandRelayProbeNative]::awc_version();if($result.coreAbi-ne3){throw 'Unexpected core ABI'}
 $options=[Text.Encoding]::UTF8.GetBytes((@{config=$profile;isolated=$false;openConsole=$true;development=$true;hostMode='controllerOnly'}|ConvertTo-Json -Compress))
 $errorBuffer=[byte[]]::new(8192)
 $handle=[AirhandRelayProbeNative]::awc_start($options,[UIntPtr]$options.Length,$errorBuffer,[UIntPtr]$errorBuffer.Length)
 if(!$handle){throw ([Text.Encoding]::UTF8.GetString($errorBuffer).TrimEnd([char]0))}
 $request=[Text.Encoding]::UTF8.GetBytes('{"id":1,"op":"server"}')
 if([AirhandRelayProbeNative]::awc_submit($handle,$request,[UIntPtr]$request.Length)-ne0){throw 'Cannot read effective server settings'}
 $watch=[Diagnostics.Stopwatch]::StartNew();$buffer=[byte[]]::new(262144);$serverRead=$false
 while($watch.Elapsed.TotalSeconds-lt$TimeoutSeconds){
  [UInt64]$window=0;[UInt32]$kind=0;[UIntPtr]$length=[UIntPtr]::Zero
  $status=[AirhandRelayProbeNative]::awc_poll($handle,$buffer,[UIntPtr]$buffer.Length,[ref]$window,[ref]$kind,[ref]$length)
  if($status-lt0-or$status-eq2){throw 'Unexpected relay validation event size or closed core'}
  if($status-eq0){[AirhandRelayProbeNative]::awc_wait($handle,50);continue}
  if($kind-ne1){throw 'Unexpected media received without a session'}
  $message=[Text.Encoding]::UTF8.GetString($buffer,0,[int]$length.ToUInt64())|ConvertFrom-Json
  if($message.type-eq'reply'-and$message.id-eq1){
   if(!$message.ok){throw $message.error}
   $actual=$message.value;$result.serverMatches=$actual.server-eq$settings.server
   $result.fingerprintMatches=($actual.fingerprint-replace'[:\s]','').ToLowerInvariant()-eq($settings.serverFingerprint-replace'[:\s]','').ToLowerInvariant()
   $result.effectiveServer=$actual.server;$serverRead=$true
   if(!$result.serverMatches-or!$result.fingerprintMatches){throw 'Built relay defaults do not match the existing local Windows build settings'}
  }
  if($message.type-eq'server'){$result.states+=@($message.state);if($message.state.state-eq'connected'){$result.connected=$true}}
  if($message.type-eq'fatal'){throw $message.message}
  if($serverRead-and$result.connected){$result.exitCode=0;break}
 }
 if(!$result.connected){throw 'Relay did not complete the QUIC/TLS/controller handshake within the bounded timeout'}
}catch{$result.error=$_.Exception.Message}
finally{
 if($handle){[AirhandRelayProbeNative]::awc_close($handle)}
 $result.profileUnchanged=(Get-FileHash -LiteralPath $profile -Algorithm SHA256).Hash-eq$hash
 if(!$result.profileUnchanged){$result.exitCode=1;$result.error='Controller profile changed during relay-only validation'}
 $result|ConvertTo-Json -Depth 10|Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
 $guard.ReleaseMutex();$guard.Dispose()
}
$result|ConvertTo-Json -Depth 10
Write-Host ('Relay evidence: '+$run)
if($result.exitCode-ne0){throw 'Relay validation failed; see the recorded result above.'}
