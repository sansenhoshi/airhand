#requires -Version 7.4
[CmdletBinding()]
param([string]$BuildRoot=(Join-Path $PSScriptRoot '../../.airhand-build/winui3'),[ValidateSet('Debug','Release')][string]$Configuration='Debug',[ValidateRange(1024,65535)][int]$Port=14434)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
throw 'Historical automated launch is disabled. Use tests/test-ui-assertions.ps1 with its single-instance/activity/input guards; real input scenarios require separate target/sequence/duration authorization.'
$BuildRoot=[IO.Path]::GetFullPath($BuildRoot)
$cache=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../.airhand-build'))
$app=Join-Path $BuildRoot "app-$Configuration/Airhand.WinUI.exe"
$relayExe=Join-Path $cache 'desktop-target/debug/airhand-server.exe'
if(!(Test-Path $app)-or !(Test-Path (Join-Path $BuildRoot "app-$Configuration/airhand_winui_core.dll"))){throw 'Run client-windows/build.ps1 -Core first'}
if(!(Test-Path $relayExe)){throw 'Build the local relay with client-windows/test-authenticated.ps1 first'}
if(Get-NetUDPEndpoint -LocalPort $Port -ErrorAction SilentlyContinue){throw "UDP $Port is occupied"}
$run=Join-Path $BuildRoot ('candidate-'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fffZ'))
New-Item -ItemType Directory -Force -Path $run | Out-Null
$config=Join-Path $run 'config.toml'
@("server = `"127.0.0.1:$Port`"",'lock_on_end = false','remote_terminal = false',"terminal_shell = 'cmd.exe'") | Set-Content -LiteralPath $config -Encoding utf8
$names=@('AIRHAND_LISTEN','AIRHAND_CERT','AIRHAND_KEY','AIRHAND_DB');$saved=@{};$relay=$null;$client=$null
foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process')}
try{
    $env:AIRHAND_LISTEN="127.0.0.1:$Port";$env:AIRHAND_CERT=Join-Path $run 'relay-cert.pem';$env:AIRHAND_KEY=Join-Path $run 'relay-key.pem';$env:AIRHAND_DB=Join-Path $run 'relay.db'
    $relay=Start-Process -FilePath $relayExe -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $run 'relay.out.log') -RedirectStandardError (Join-Path $run 'relay.err.log')
    $until=[DateTime]::UtcNow.AddSeconds(10)
    do { $listener=Get-NetUDPEndpoint -LocalPort $Port -ErrorAction SilentlyContinue;if($relay.HasExited-or[DateTime]::UtcNow-gt$until){throw 'Local relay did not start'};if(!$listener){Start-Sleep -Milliseconds 100} } while(!$listener)
    if($listener.OwningProcess -ne $relay.Id){throw 'Local relay ownership mismatch'}
    $evidence=Join-Path $run 'candidate.json'
    $client=Start-Process -FilePath $app -ArgumentList @('--candidate-smoke','--isolated-config',('"'+$config+'"'),'--evidence',('"'+$evidence+'"')) -PassThru
    if(!$client.WaitForExit(90000)){$client.Kill();if(Test-Path ($evidence+'.progress.json')){Get-Content ($evidence+'.progress.json')};throw 'Candidate smoke timed out (90s)'}
    if(!(Test-Path -LiteralPath $evidence)){throw "No candidate evidence; process exit $($client.ExitCode)"}
    $result=Get-Content -LiteralPath $evidence -Raw | ConvertFrom-Json
    if($client.ExitCode-ne0-or$result.exitCode-ne0){Get-Content -LiteralPath $evidence;throw 'Candidate smoke failed'}
    $hashes=@{}
    foreach($name in @('Airhand.WinUI.exe','Airhand.WinUI.dll','airhand_winui_core.dll','airhand_winui_presenter.dll','terminal/index.html','terminal/terminal.js','terminal/terminal.css')) {
        $hashes[$name]=(Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $BuildRoot "app-$Configuration/$name")).Hash
    }
    @{ exitCode=0; configuration=$Configuration; testedUtc=[DateTime]::UtcNow.ToString('o'); hashes=$hashes; evidence=$evidence } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'verified-build.json') -Encoding utf8
    Write-Host "Candidate smoke passed: $evidence"
}finally{
    if($client-and !$client.HasExited){$client.Kill();$client.WaitForExit()}
    if($relay-and !$relay.HasExited){$relay.Kill();$relay.WaitForExit()}
    foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$saved[$name],'Process')}
}
