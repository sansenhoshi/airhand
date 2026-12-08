# Compatible with the Windows PowerShell included with Windows 10 and 11.
[CmdletBinding()]
param([string]$OutputDirectory = [Environment]::GetFolderPath('DesktopDirectory'))
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:LOCALAPPDATA 'Airhand/WinUI-Test/diagnostics'
$logs = @(foreach ($pattern in @('display-switch-*.jsonl','network-path-*.jsonl')) {
    Get-ChildItem -LiteralPath $root -Filter $pattern -File -ErrorAction SilentlyContinue |
        Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 5
})
if (-not $logs) { throw 'No candidate logs found. Start the test client and reproduce the issue first.' }
Add-Type -AssemblyName System.IO.Compression
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$zipPath = Join-Path $OutputDirectory ('Airhand-diagnostics-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss-fff') + '.zip')
$file = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    $zip = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($log in $logs) {
            $inputStream = [IO.File]::Open($log.FullName, 'Open', 'Read', [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
            try {
                $outputStream = $zip.CreateEntry($log.Name).Open()
                try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
        }
    } finally { $zip.Dispose() }
} catch { $file.Dispose(); [IO.File]::Delete($zipPath); throw } finally { $file.Dispose() }
Write-Output $zipPath
