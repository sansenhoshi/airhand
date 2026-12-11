#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable,[Parameter(Mandatory)][string]$Fixture,[switch]$ReconnectOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'SafeTestSession.ps1')
$session=Enter-AirhandTestSession 'surface-handoff' -Offscreen
try{
 $exe=(Get-Item -LiteralPath $Executable).FullName
 $fixturePath=(Get-Item -LiteralPath $Fixture).FullName
 $run=Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.airhand-build/winui3'))) ('surface-ui-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
 [void][IO.Directory]::CreateDirectory($run);$evidence=Join-Path $run 'handoff.json'
 $arguments=@('--test-session',$session.Token,'--ui-preview','--ui-offscreen','--exit-after-ui-preview','--ui-scenario','surface-handoff','--ui-theme','light','--ui-width','1120','--ui-height','700','--fixture',('"'+$fixturePath+'"'),'--evidence',('"'+$evidence+'"'))
 if($ReconnectOnly){$arguments+='--reconnect-only'}
 $process=Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
 Register-AirhandTestProcess $session $process $exe '--ui-offscreen' $evidence
 $owned=$session.Owned[$session.Owned.Count-1]
 Wait-AirhandTestProcess $session $owned 40
 if(!(Test-Path -LiteralPath $evidence)){throw 'Handoff fixture returned no evidence'}
 $result=Get-Content -Raw -LiteralPath $evidence|ConvertFrom-Json
 if($process.ExitCode-ne0-or$result.exitCode-ne0){throw (Get-Content -Raw -LiteralPath $evidence)}
 Write-Host ('PASS read-only/offscreen container handoff assertions: '+$result.assertions.Count)
 Write-Host ('Evidence: '+$run)
}finally{Exit-AirhandTestSession $session}
