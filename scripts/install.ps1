. (Join-Path $PSScriptRoot 'common.ps1')
try {
    Write-Host '1/5  Checking this PC...'
    $dir     = Find-DriverFolder
    $current = Join-Path $dir 'driver_playstation_vr2.dll'
    $backup  = Join-Path $dir 'driver_playstation_vr2_toolkit_original.dll'
    $marker  = Join-Path $dir 'driver_playstation_vr2_gaze_calibrator.txt'
    Write-Host "     PS VR2 driver folder: $dir"

    if (-not ((Test-Path -LiteralPath (Join-Path $dir 'driver_playstation_vr2_orig.dll')) -or
              (Test-Path -LiteralPath (Join-Path $dir 'driver_playstation_vr2_orig.dll.dll')))) {
        throw 'PSVR2Toolkit is not installed. Install it first (see README.md), then run this again.'
    }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'The .NET 11 SDK is not installed (see README.md).' }
    if (-not (@(& dotnet --list-sdks) -match '^11\.')) { throw 'The .NET 11 SDK is not installed (see README.md).' }
    if (Test-SteamVR) { throw 'SteamVR is running. Close it completely, then run this again.' }
    if (Get-Process -Name 'TargetCalibrator' -ErrorAction SilentlyContinue) {
        throw 'The calibrator is still running. Wait a few seconds after closing SteamVR, then run this again.'
    }

    Write-Host '2/5  Building the calibrator...'
    & dotnet build (Join-Path $Root 'calibrator\TargetCalibrator.csproj') -c Release
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $Exe)) { throw 'The calibrator did not build. Nothing was installed.' }

    Write-Host '3/5  Building the driver (this can take a few minutes)...'
    & (Join-Path $PSScriptRoot 'build_driver.cmd')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $NewDll)) { throw 'The driver did not build. Nothing was installed.' }

    Write-Host '4/5  Installing the driver...'
    if (Test-SteamVR) { throw 'SteamVR was started during the build. Close it, then run this again. Nothing was installed.' }
    $currentHash = (Get-FileHash -LiteralPath $current).Hash
    if (-not (Test-Path -LiteralPath $backup)) {
        Copy-Item -LiteralPath $current -Destination $backup
        Write-Host "     Your toolkit driver was backed up to: $backup"
    } elseif ((Test-Path -LiteralPath $marker) -and ((Get-Content -LiteralPath $marker -Raw).Trim() -ne $currentHash)) {
        # The toolkit was reinstalled or updated since last time: keep the old backup and back up the newer driver.
        Move-Item -LiteralPath $backup -Destination ($backup + '.' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
        Copy-Item -LiteralPath $current -Destination $backup
        Write-Host "     Your newer toolkit driver was backed up to: $backup"
    }
    Copy-Item -LiteralPath $NewDll -Destination $current -Force
    Set-Content -LiteralPath $marker -Value (Get-FileHash -LiteralPath $current).Hash

    Write-Host '5/5  Adding the calibrator to SteamVR...'
    Start-SteamVR
    $ok = $false
    for ($i = 0; $i -lt 5 -and -not $ok; $i++) {
        & $Exe --install
        $ok = ($LASTEXITCODE -eq 0)
        if (-not $ok) { Start-Sleep -Seconds 5 }
    }
    if (-not $ok) { throw 'The driver is installed, but the calibrator could not be added to SteamVR. Run Install.bat again.' }

    Write-Host ''
    Write-Host 'Installed. Restart SteamVR, put the headset on, and the first calibration starts after 15 seconds.' -ForegroundColor Green
} catch {
    Write-Host ''
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
