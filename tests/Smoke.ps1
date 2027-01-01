# Exercise the downloadable EXE with the .NET cache and library in a disposable directory.
param([Parameter(Mandatory)][string]$Executable)
$ErrorActionPreference = 'Stop'
$root = Join-Path ([IO.Path]::GetTempPath()) ('弦页 Release ' + [Guid]::NewGuid().ToString('N'))
$previousCache = $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR
$folder = Join-Path $root 'FretStudioData'
$exe = Join-Path $root 'Fret Studio.exe'
$catalog = Join-Path $folder 'Library/FretStudio.library.json'
$process = $null
try {
    New-Item -Path $root -ItemType Directory | Out-Null
    Copy-Item -LiteralPath $Executable -Destination $exe
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = Join-Path $root 'cache'
    foreach ($phase in 'first', 'subsequent') {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $process = Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList '--portable','--minimized' -PassThru
        do {
            Start-Sleep -Milliseconds 40
            $process.Refresh()
            if ($process.HasExited) { throw "Unexpected exit $($process.ExitCode)" }
            if ($timer.Elapsed.TotalSeconds -gt 35) { throw "Timed out starting $phase" }
        } until ($process.MainWindowHandle -ne 0 -and (Test-Path -LiteralPath $catalog) -and $process.WaitForInputIdle(1000))
        $ready = [Math]::Round($timer.Elapsed.TotalMilliseconds)
        $embedded = Get-ChildItem -LiteralPath $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR -Recurse -File
        foreach ($name in 'FretStudio.dll','onnxruntime.dll','DirectML.dll') {
            if ($name -notin $embedded.Name) { throw "Missing bundled component $name" }
        }
        if ($process.Modules.ModuleName -contains 'onnxruntime.dll') {
            throw 'The separator should load only on demand'
        }
        $data = Get-Content -Raw -Encoding utf8 -LiteralPath $catalog | ConvertFrom-Json
        if ($data.items.Count -ne 5 -or $process.MainWindowTitle -notmatch '海岸晨光') {
            throw "Unexpected portable startup. $($process.MainWindowTitle)"
        }
        Start-Sleep -Milliseconds 700
        $process.Refresh()
        $before = $process.TotalProcessorTime
        Start-Sleep -Milliseconds 1000
        $process.Refresh()
        # WaitForInputIdle may precede late runtime and window initialization.
        # Report the original sampling window as well as a longer settled one.
        $early = ($process.TotalProcessorTime - $before).TotalMilliseconds
        Write-Host ('{0} startup {1}ms, CPU 0.7-1.7s after ready {2:N1}ms' -f $phase,$ready,$early)
        Start-Sleep -Milliseconds 2300
        $process.Refresh()
        $before = $process.TotalProcessorTime
        Start-Sleep -Milliseconds 5000
        $process.Refresh()
        if ($process.HasExited) { throw 'Unexpected exit while idle' }
        Write-Host ('{0} working set {1:N1} MiB, private {2:N1} MiB, CPU 4-9s after ready {3:N1}ms/5s' -f $phase,($process.WorkingSet64/1MB),($process.PrivateMemorySize64/1MB),($process.TotalProcessorTime-$before).TotalMilliseconds)
        if (!$process.CloseMainWindow() -or !$process.WaitForExit(6000)) { throw 'Window did not close' }
        if ($process.ExitCode -ne 0) { throw "Unexpected exit $($process.ExitCode)" }
        $process.Dispose()
        $process = $null
    }
    Write-Host 'PASS standalone executable, first run, reopen, clean shutdown'
} finally {
    if ($null -ne $process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    $env:DOTNET_BUNDLE_EXTRACT_BASE_DIR = $previousCache
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Force -Recurse }
}
