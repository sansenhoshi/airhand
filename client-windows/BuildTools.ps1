function Resolve-AirhandNode {
 $command=Get-Command node.exe -ErrorAction SilentlyContinue
 if($command){return $command.Source}
 $tools=Join-Path $env:LOCALAPPDATA 'Airhand/DevTools'
 $portable=Get-ChildItem -LiteralPath $tools -Directory -Filter 'Node-v*' -ErrorAction SilentlyContinue|Sort-Object LastWriteTime -Descending|ForEach-Object {Join-Path $_.FullName 'node.exe'}|Where-Object {Test-Path -LiteralPath $_}|Select-Object -First 1
 if($portable){return $portable}
 throw 'Node.js 24 LTS is required for terminal assets. Install it or make node.exe available before building.'
}
