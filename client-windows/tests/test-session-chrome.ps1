#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable,[ValidateSet('light','dark')][string]$Theme='light')
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'SafeTestSession.ps1')
$session=Enter-AirhandTestSession 'session-header' -Offscreen
try{
 $exe=(Get-Item -LiteralPath $Executable).FullName
 $run=Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.airhand-build/winui3'))) ('header-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
 [void][IO.Directory]::CreateDirectory($run);$evidence=Join-Path $run 'header.json'
 $arguments=@('--test-session',$session.Token,'--ui-preview','--ui-offscreen','--exit-after-ui-preview','--ui-scenario','session-header','--ui-theme',$Theme,'--ui-width','1120','--ui-height','700','--evidence',('"'+$evidence+'"'))
 $process=Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
 Register-AirhandTestProcess $session $process $exe '--ui-offscreen' $evidence
 $owned=$session.Owned[$session.Owned.Count-1]
 Wait-AirhandTestProcess $session $owned 25
 if(!(Test-Path -LiteralPath $evidence)){throw 'Header fixture returned no evidence'}
 $result=Get-Content -Raw -LiteralPath $evidence|ConvertFrom-Json
 if($process.ExitCode-ne0-or$result.exitCode-ne0){throw (Get-Content -Raw -LiteralPath $evidence)}
 Write-Host ('PASS read-only/offscreen header assertions: '+$result.assertions.Count)
 Write-Host ('Evidence: '+$run)
}finally{Exit-AirhandTestSession $session}
