. (Join-Path $PSScriptRoot 'common.ps1')
try {
    $dir     = Find-DriverFolder
    $current = Join-Path $dir 'driver_playstation_vr2.dll'
    $backup  = Join-Path $dir 'driver_playstation_vr2_toolkit_original.dll'
    $marker  = Join-Path $dir 'driver_playstation_vr2_gaze_calibrator.txt'

    if (Test-Path -LiteralPath $Exe) {
        Write-Host '1/2  Removing the calibrator from SteamVR...'
        Start-SteamVR
        & $Exe --uninstall
        if ($LASTEXITCODE -ne 0) { throw 'The calibrator could not be removed from SteamVR. Nothing else was changed.' }
    }

    Write-Host '2/2  Putting your original toolkit driver back...'
    while (Test-SteamVR) { Read-Host 'Close SteamVR completely, then press Enter' | Out-Null }
    if (-not (Test-Path -LiteralPath $backup)) { throw "No driver backup was found in $dir, so the driver was left alone." }
    if ((Test-Path -LiteralPath $marker) -and ((Get-Content -LiteralPath $marker -Raw).Trim() -ne (Get-FileHash -LiteralPath $current).Hash)) {
        throw 'The driver has been replaced since Install.bat ran (a toolkit update?), so it was left alone.'
    }
    Copy-Item -LiteralPath $backup -Destination $current -Force
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }

    Write-Host ''
    Write-Host 'Done. Your saved calibration files were kept.' -ForegroundColor Green
} catch {
    Write-Host ''
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
