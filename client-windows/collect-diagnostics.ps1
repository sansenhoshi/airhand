# Compatible with the Windows PowerShell included with Windows 10 and 11.
[CmdletBinding()]
param([string]$OutputDirectory = [Environment]::GetFolderPath('DesktopDirectory'))
$ErrorActionPreference = 'Stop'
function Get-LogDirectory([string]$Base, [string[]]$Segments) {
    $directory = $Base
    foreach ($segment in $Segments) {
        $directory = Join-Path $directory $segment
        $item = Get-Item -LiteralPath $directory -Force -ErrorAction SilentlyContinue
        if (-not $item -or -not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            return
        }
    }
    $directory
}

$controllerRoot = Get-LogDirectory -Base $env:LOCALAPPDATA -Segments @('Airhand', 'WinUI-Test', 'diagnostics')
$hostRoot = Get-LogDirectory -Base (Join-Path $PSScriptRoot 'app') -Segments @('diagnostics')
if (-not $hostRoot) { $hostRoot = Get-LogDirectory -Base $PSScriptRoot -Segments @('diagnostics') }
$sources = @(
    @{ Root = $controllerRoot; Filter = 'display-switch-*.jsonl'; Name = '^display-switch-\d{8}-\d{6}-\d{3}-p\d+-[a-f0-9]{32}(?:\.part\d+)?\.jsonl$'; Count = 5; MaxBytes = 17MB }
    @{ Root = $controllerRoot; Filter = 'network-path-*.jsonl'; Name = '^network-path-\d+-p\d+\.jsonl$'; Count = 5; MaxBytes = 9MB }
    @{ Root = $hostRoot; Filter = 'host-video*.jsonl'; Name = '^host-video(?:\.previous)?\.jsonl$'; Count = 2; MaxBytes = 4MB }
)
$logs = @(foreach ($source in $sources) {
    if (-not $source.Root) { continue }
    $files = Get-ChildItem -LiteralPath $source.Root -Filter $source.Filter -File -ErrorAction SilentlyContinue |
        Where-Object {
            $_.Name -match $source.Name -and $_.Length -le $source.MaxBytes -and
            -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
        } |
        Sort-Object LastWriteTimeUtc -Descending
    $files | Group-Object { $_.Name -replace '\.part\d+\.jsonl$', '.jsonl' } |
        Sort-Object { $_.Group[0].LastWriteTimeUtc } -Descending | Select-Object -First $source.Count |
        ForEach-Object {
            $_.Group | Select-Object -First 2 | ForEach-Object { @{ File = $_; MaxBytes = $source.MaxBytes } }
        }
})
if (-not $logs) { throw 'No diagnostic logs found. Start Airhand with diagnostics enabled first.' }
Add-Type -AssemblyName System.IO.Compression
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$zipPath = Join-Path $OutputDirectory ('Airhand-diagnostics-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss-fff') + '.zip')
$file = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
$collected = 0
try {
    $zip = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        $buffer = New-Object byte[] 65536
        foreach ($log in $logs) {
            try {
                $inputStream = [IO.File]::Open($log.File.FullName, 'Open', 'Read', [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
            } catch [IO.FileNotFoundException] {
                # A writer can rotate the file while the archive is being collected.
                continue
            }
            try {
                $remaining = $inputStream.Length
                if ($remaining -gt $log.MaxBytes) { continue }
                $outputStream = $zip.CreateEntry($log.File.Name).Open()
                try {
                    while ($remaining -gt 0) {
                        $read = $inputStream.Read($buffer, 0, [int][Math]::Min($remaining, $buffer.Length))
                        if ($read -eq 0) { break }
                        $outputStream.Write($buffer, 0, $read)
                        $remaining -= $read
                    }
                    $collected++
                } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
        }
    } finally { $zip.Dispose() }
    if ($collected -eq 0) { throw 'Diagnostic files rotated during collection. Run the collector again.' }
} catch { $file.Dispose(); [IO.File]::Delete($zipPath); throw } finally { $file.Dispose() }
Write-Output $zipPath
