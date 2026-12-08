#requires -Version 7.4
[CmdletBinding()]
param([Parameter(Mandatory)][string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'BuildTools.ps1')
$repo = Split-Path $PSScriptRoot
$project = Join-Path $PSScriptRoot 'Airhand.WinUI/Airhand.WinUI.csproj'
[xml]$catalog = Get-Content -Raw -Encoding utf8 -LiteralPath $project
$names = $catalog.SelectSingleNode('/Project/ItemGroup/AirhandIcon').GetAttribute('Include').Split(';')
$node = Resolve-AirhandNode
$cli = Join-Path $repo 'client/node_modules/@tauri-apps/cli/tauri.js'
$output = [IO.Path]::GetFullPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($output)
$scratch = [IO.Directory]::CreateTempSubdirectory('airhand-icons-').FullName
try {
    foreach ($name in $names) {
        $svg = Join-Path $repo "assets/icons/svgs/$name.svg"
        & $node $cli icon $svg --png 64 --output $scratch
        if ($LASTEXITCODE -ne 0) { throw "Could not render $svg" }
        [IO.File]::Move((Join-Path $scratch '64x64.png'), (Join-Path $output "$name.png"), $true)
    }
    # The brand stays in color. The executable and the tray use the same multi-size ICO.
    & $node $cli icon (Join-Path $repo 'assets/icon.svg') --output $scratch
    if ($LASTEXITCODE -ne 0) { throw 'Could not render the Airhand brand icon' }
    [IO.File]::Copy((Join-Path $scratch '128x128.png'), (Join-Path $output 'Airhand.png'), $true)
    [IO.File]::Copy((Join-Path $scratch 'icon.ico'), (Join-Path $output 'Airhand.ico'), $true)
} finally {
    # CreateTempSubdirectory produced this directory, never a caller-supplied target.
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($scratch)) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        [IO.Path]::GetFileName($scratch).StartsWith('airhand-icons-')) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
