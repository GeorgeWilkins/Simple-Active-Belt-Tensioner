param(
    [int]$ParentId,
    [long]$ParentStartTicks,
    [string]$Executable,
    [string]$Archive,
    [string]$Workspace
)

$ErrorActionPreference = 'Stop'
try {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $parent = [System.Diagnostics.Process]::GetProcessById($ParentId)
    if ($parent.StartTime.ToUniversalTime().Ticks -ne $ParentStartTicks) {
        throw 'the SimHub process could not be found'
    }

    $payload = Join-Path $Workspace 'payload'
    [System.IO.Compression.ZipFile]::ExtractToDirectory($Archive, $payload)
    if (-not (Test-Path -LiteralPath (Join-Path $payload 'User.ActiveBeltTensioner.dll') -PathType Leaf)) {
        throw 'the downloaded ZIP file structure was not correct'
    }
    $files = @(Get-ChildItem -LiteralPath $payload -Recurse -File)
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($payload.Length).TrimStart('\')
        if ($relative -ne 'User.ActiveBeltTensioner.dll' -and $relative -notmatch '^Languages\\User\.ActiveBeltTensioner(?:\.[A-Za-z0-9-]+)?\.resx$') {
            throw "the downloaded ZIP file structure was not correct"
        }
    }

    [System.IO.File]::WriteAllText((Join-Path $Workspace 'ready'), '')
    if (-not $parent.WaitForExit(120000)) {
        throw 'the SimHub process did not close in time'
    }

    $installDirectory = [System.IO.Path]::GetDirectoryName($Executable)
    foreach ($file in $files) {
        $relative = $file.FullName.Substring($payload.Length).TrimStart('\')
        $destination = Join-Path $installDirectory $relative
        [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination)) | Out-Null
        [System.IO.File]::Copy($file.FullName, $destination, $true)
    }
    Start-Process -FilePath $Executable -WorkingDirectory $installDirectory | Out-Null
    Remove-Item -LiteralPath $Workspace -Recurse -Force
}
catch {
    [System.Windows.Forms.MessageBox]::Show(
        "The SABT plugin could not be updated ($($_.Exception.Message))",
        'SABT Plugin Update',
        'OK',
        'Error'
    ) | Out-Null
    exit 1
}
