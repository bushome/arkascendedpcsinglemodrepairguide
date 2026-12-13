param(
    [Parameter(Mandatory = $true)][string]$Executable,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\bin\publish-smoke')
)

# Runs the actual distribution EXE, not a project-reference build. Only this
# script's process environment is changed; no installed .NET files are moved.
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $Executable).Path
$run = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) ([guid]::NewGuid().ToString('N'))
$standalone = Join-Path $run 'standalone'
$emptyDotNet = Join-Path $run 'empty-dotnet'
New-Item -ItemType Directory -Path $standalone, $emptyDotNet -Force | Out-Null
$copy = Join-Path $standalone 'AsaModDoctor.exe'
Copy-Item -LiteralPath $source -Destination $copy
$sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
if ((Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $sourceHash) { throw 'The standalone test copy does not match the published EXE.' }

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $copy
$start.WorkingDirectory = $standalone
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
$start.RedirectStandardError = $true
$start.Environment['DOTNET_ROOT'] = $emptyDotNet
$start.Environment['DOTNET_ROOT_X64'] = $emptyDotNet
$start.Environment['DOTNET_MULTILEVEL_LOOKUP'] = '0'
$start.Environment['DOTNET_DISABLE_GUI_ERRORS'] = '1'
$start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = Join-Path $run 'extracted'
$start.Environment['DOTNET_HOST_TRACE'] = '1'
$start.Environment['DOTNET_HOST_TRACEFILE'] = Join-Path $run 'host-trace.txt'
$process = [Diagnostics.Process]::Start($start)
$stderr = $process.StandardError.ReadToEndAsync()
$result = [ordered]@{ source = $source; executable = $copy; sha256 = $sourceHash; version = (Get-Item $copy).VersionInfo.FileVersion; passed = $false }
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    $opened = $false
    while (!$process.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -eq 'ASA Mod Doctor') {
            $opened = $true
            break
        }
        Start-Sleep -Milliseconds 250
    }
    if (!$opened) { throw 'The published EXE did not open the application window.' }
    $result['openedMainWindow'] = $true
    $result['extractedDirectWriteForwarder'] = @(Get-ChildItem -LiteralPath (Join-Path $run 'extracted') -Filter DirectWriteForwarder.dll -File -Recurse | Select-Object -ExpandProperty FullName)
    if ($result['extractedDirectWriteForwarder'].Count -eq 0) { throw 'WPF DirectWriteForwarder.dll was not extracted.' }
    $process.CloseMainWindow() | Out-Null
    if (!$process.WaitForExit(10000)) { throw 'The test application did not close normally.' }
    $result['exitCode'] = $process.ExitCode
    $result['stderr'] = $stderr.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0 -or $result['stderr'].Length -gt 0) { throw 'The published application reported a startup/shutdown error.' }
    $result['passed'] = $true
}
catch {
    $result['failure'] = $_.Exception.Message
    throw
}
finally {
    # Clean up only the exact process started by this smoke test.
    if (!$process.HasExited) {
        $process.CloseMainWindow() | Out-Null
        if (!$process.WaitForExit(3000)) { $process.Kill(); $process.WaitForExit() }
    }
    if (!$result.Contains('stderr')) { $result['stderr'] = $stderr.GetAwaiter().GetResult() }
    $result | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    $process.Dispose()
}
Write-Output "Published EXE smoke test passed. Evidence: $run"
