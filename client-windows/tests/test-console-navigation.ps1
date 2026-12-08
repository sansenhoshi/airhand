#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Executable,[switch]$SnapshotOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'SafeTestSession.ps1')
$session=Enter-AirhandTestSession 'console-navigation' -Offscreen
try{
 $exe=(Get-Item -LiteralPath $Executable).FullName
 $run=Join-Path ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../../.airhand-build/winui3'))) ('navigation-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
 [void][IO.Directory]::CreateDirectory($run);$evidence=Join-Path $run 'navigation.json'
 $arguments=@('--test-session',$session.Token,'--ui-preview','--ui-offscreen','--exit-after-ui-preview','--ui-scenario','console-navigation','--ui-theme','light','--ui-width','1200','--ui-height','850','--evidence',('"'+$evidence+'"'))
 if($SnapshotOnly){$arguments+='--snapshot-only'}
 $process=Start-Process -FilePath $exe -ArgumentList $arguments -WindowStyle Hidden -PassThru
 Register-AirhandTestProcess $session $process $exe '--ui-offscreen' $evidence
 Wait-AirhandTestProcess $session $session.Owned[$session.Owned.Count-1] 25
 if(!(Test-Path -LiteralPath $evidence)){throw 'Navigation fixture returned no evidence'}
 $result=Get-Content -Raw -LiteralPath $evidence|ConvertFrom-Json
 if($process.ExitCode-ne0-or$result.exitCode-ne0){throw (Get-Content -Raw -LiteralPath $evidence)}
 Write-Host ('PASS read-only/offscreen navigation assertions: '+$result.assertions.Count)
 Write-Host ('Evidence: '+$run)
}finally{Exit-AirhandTestSession $session}
