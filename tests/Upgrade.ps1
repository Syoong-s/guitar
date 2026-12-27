# Exercise a local upgrade inside an isolated copy of the portable application.
param(
    [Parameter(Mandatory)][string]$PreviousExecutable,
    [Parameter(Mandatory)][string]$Executable
)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('弦页 升级测试 ' + [Guid]::NewGuid().ToString('N'))
$previousCache = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
$exe = Join-Path $root 'FretStudio.exe'
$library = Join-Path $root 'FretStudioData/Library'
$catalog = Join-Path $library 'FretStudio.library.json'
function Invoke-FretUpgradeSample([string]$Source) {
    Copy-Item -LiteralPath $Source -Destination $exe -Force
    $app = Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList '--portable','--minimized' -PassThru
    try {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            Start-Sleep -Milliseconds 60
            $app.Refresh()
            if ($app.HasExited -or $timer.Elapsed.TotalSeconds -gt 35) { throw 'Startup failed' }
        } until ($app.MainWindowHandle -ne 0 -and $app.WaitForInputIdle(1000) -and (Test-Path -LiteralPath $catalog))
        if ($app.MainWindowTitle -notmatch '海岸晨光') { throw 'Wrong song' }
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(7000) -or $app.ExitCode -ne 0) { throw 'Exit failed' }
    } finally {
        if (!$app.HasExited) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
}
function Get-FretPracticeChecksums {
    Get-ChildItem -LiteralPath (Join-Path $library 'scores') -File -Filter '*.fret' |
        Sort-Object Name | Get-FileHash | ForEach-Object { $_.Hash }
}
try {
    New-Item -Path $root -ItemType Directory | Out-Null
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $root 'cache'
    Invoke-FretUpgradeSample $PreviousExecutable
    $old = Get-Content -Raw -Encoding utf8 -LiteralPath $catalog | ConvertFrom-Json
    $before = @(Get-FretPracticeChecksums)
    if ($old.items.Count -ne 5 -or $before.Count -ne 5) { throw 'Wrong initial data' }
    $old.settings.dark = $true
    $old.settings.leftHanded = $true
    $old.settings.volume = 0.29
    $item = $old.items | Where-Object id -eq $old.current
    $item.starred = $true
    $item.resumeBar = 3
    $item.speed = 0.75
    $item.marks = @(2,6)
    $old | ConvertTo-Json -Depth 18 | Set-Content -LiteralPath $catalog -Encoding utf8NoBOM
    Invoke-FretUpgradeSample $Executable
    $current = Get-Content -Raw -Encoding utf8 -LiteralPath $catalog | ConvertFrom-Json
    $updated = $current.items | Where-Object id -eq $old.current
    if (!$updated.starred -or $updated.resumeBar -ne 3 -or $updated.speed -ne 0.75 -or
        ($updated.marks -join ',') -ne '2,6') { throw 'Practice data lost' }
    if (!$current.settings.dark -or !$current.settings.leftHanded -or $current.settings.volume -ne 0.29 -or
        $current.settings.boardView -ne 0 -or $current.settings.boardEffect -ne 1 -or $current.settings.lookAhead -ne 1 -or
        !$current.settings.autoLocate -or !$current.settings.overlapPages -or
        !$current.settings.smartFretboard) { throw 'Unexpected preferences' }
    if (Compare-Object $before @(Get-FretPracticeChecksums)) { throw 'Song content changed' }
    Write-Host 'PASS portable upgrade, song checksums, resume, speed, favorites, markers and preferences'
} finally {
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $previousCache
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Force -Recurse }
}
