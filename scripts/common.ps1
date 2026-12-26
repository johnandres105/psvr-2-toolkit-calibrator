# Shared by install.ps1 and uninstall.ps1.
$ErrorActionPreference = 'Stop'
$Root   = Split-Path -Parent $PSScriptRoot
$Exe    = Join-Path $Root 'calibrator\bin\Release\net11.0\TargetCalibrator.exe'
$NewDll = Join-Path $Root 'driver\out\build\bin\driver_playstation_vr2.dll'

function Find-DriverFolder {
    $steam = $null
    $key = Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue
    if ($key) { $steam = $key.SteamPath }
    if (-not $steam) { throw 'Steam was not found on this PC.' }

    $libraries = @($steam)
    $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path -LiteralPath $vdf) {
        foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw -Encoding UTF8), '"path"\s+"([^"]+)"')) {
            $libraries += $m.Groups[1].Value.Replace('\\', '\')
        }
    }
    foreach ($lib in $libraries) {
        # Plain string joining, because Join-Path fails on a drive that is not plugged in.
        $dir = $lib.TrimEnd('\', '/') + '\steamapps\common\PlayStation VR2 App\SteamVR_Plug-In\bin\win64'
        if ([IO.File]::Exists("$dir\driver_playstation_vr2.dll")) { return $dir }
    }
    throw 'The PlayStation VR2 App was not found in any Steam library. Install it from Steam first.'
}

function Test-SteamVR { return [bool](Get-Process -Name 'vrserver' -ErrorAction SilentlyContinue) }

function Start-SteamVR {
    if (Test-SteamVR) { return }
    Write-Host 'Starting SteamVR (the headset must be plugged in and switched on)...'
    Start-Process 'steam://rungameid/250820'
    for ($i = 0; $i -lt 60; $i++) {
        if (Test-SteamVR) { Start-Sleep -Seconds 10; return }
        Start-Sleep -Seconds 2
    }
    throw 'SteamVR did not start. Start it yourself, then run this again.'
}
