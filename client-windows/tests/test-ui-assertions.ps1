#requires -Version 7.4
[CmdletBinding()]
param([string]$BuildRoot=(Join-Path $PSScriptRoot '../../../.airhand-build/winui3'),[ValidateSet('Debug','Release')][string]$Configuration='Release',[string]$Filter='*')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'SafeTestSession.ps1')
$session=Enter-AirhandTestSession 'ui-assertions'
try {
$BuildRoot=[IO.Path]::GetFullPath($BuildRoot)
$run=Join-Path $BuildRoot ('ui-assertions-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
New-Item -ItemType Directory -Path $run | Out-Null
# The application owns assertions, XAML captures and graceful test shutdown.
# This runner uses no external Windows UI Automation or window messages.
$cases=@(
 @{name='connect-light';page='connect';theme='light';w=900;h=700},
 @{name='connect-dark';page='connect';theme='dark';w=900;h=700},
 @{name='connect-narrow';page='connect';theme='light';w=720;h=520},
 @{name='connect-wide';page='devices';theme='light';w=1200;h=850},
 @{name='pairing';page='pairing';theme='light';w=900;h=800},
 @{name='import';page='import';theme='light';w=900;h=850},
 @{name='local';page='local';theme='light';w=900;h=700},
 @{name='device';page='device';theme='light';w=1000;h=750},
 @{name='confirm';page='confirm';theme='light';w=900;h=700},
 @{name='settings-dark';page='settings';theme='dark';w=900;h=700},
 @{name='session';page='session';theme='light';w=900;h=700},
 @{name='session-narrow';page='session';theme='dark';w=480;h=300},
 @{name='control-center';page='control-center';theme='light';w=900;h=700},
 @{name='control-center-dark';page='control-center';theme='dark';w=900;h=700},
 @{name='control-center-narrow';page='control-center';theme='light';w=480;h=300}
)
$results=@()
foreach($case in $cases){
 if($Filter-ne'*'-and$case.name-notmatch$Filter){continue}
 Assert-AirhandTestIdle $session
 $evidence=Join-Path $run ($case.name+'.json');$process=$null
 try {
  $arguments=@('--test-session',$session.Token,'--ui-preview','--exit-after-ui-preview','--ui-scenario',$case.page,'--ui-theme',$case.theme,'--ui-width',$case.w,'--ui-height',$case.h,'--evidence',('"'+$evidence+'"'))
  if($case.page-in@('connect','devices')){$arguments+='--capture-xaml'}
  $process=Start-Process -FilePath (Join-Path $BuildRoot "app-$Configuration/Airhand.WinUI.exe") -ArgumentList $arguments -PassThru
  Register-AirhandTestProcess $session $process (Join-Path $BuildRoot "app-$Configuration/Airhand.WinUI.exe") '--ui-preview' $evidence
  $owned=$session.Owned[$session.Owned.Count-1]
  Wait-AirhandTestProcess $session $owned 20
  if(!(Test-Path -LiteralPath $evidence)){throw "No UI evidence: $($case.name)"}
  $result=Get-Content -Raw -LiteralPath $evidence|ConvertFrom-Json
  if($process.ExitCode-ne0-or$result.exitCode-ne0){throw (Get-Content -Raw -LiteralPath $evidence)}
  if([Math]::Abs($result.width-$case.w)-gt0.8-or[Math]::Abs($result.height-$case.h)-gt0.8){throw "Client DIP mismatch: $($case.name)"}
  $results+=@{name=$case.name;width=$result.width;height=$result.height;assertions=$result.assertions.Count};Write-Host "PASS $($case.name)"
 }finally{if($process-and!$process.HasExited){Stop-AirhandTestProcess $session $owned}}
}
@{exitCode=0;visualFixturesOnly=$true;cases=$results}|ConvertTo-Json -Depth 5|Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
Write-Host "UI assertion evidence: $run"

} finally { Exit-AirhandTestSession $session }
