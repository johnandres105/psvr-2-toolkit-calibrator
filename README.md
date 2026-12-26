# PSVR2 Gaze Calibrator

Corrects PS VR2 eye tracking on PC when the gaze point lands a little off from where you're really looking.

It measures the error in the headset, then fixes the gaze that SteamVR passes to games. It runs by itself each time you put the headset on.

> **Early version.** It has been used on one PC and one headset so far.

## What it does

- **First time you put the headset on after SteamVR starts:** a full calibration with 48 targets.
- **Each time you take it off and put it back on:** a short 16-target check, because the offset shifts when the headset moves.
- **After each run:** the new correction is live in about a second, with no SteamVR restart. A result that doesn't look right is thrown away.

Each run starts 15 seconds after the headset goes on. Look at each target and hold steady while the ring closes around it.

## What you need

- Windows 10 or 11, and a PS VR2 with the PC adapter
- SteamVR and the PlayStation VR2 App, both from Steam
- [PSVR2Toolkit](https://github.com/BnuuySolutions/PSVR2Toolkit/wiki/Installation) already installed. The driver here is based on experimental-4, and other versions haven't been tested.
- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- [Visual Studio](https://visualstudio.microsoft.com/downloads/) with the **Desktop development with C++** workload

## Install

1. On this page, click **Code**, then **Download ZIP**.
2. Extract it somewhere permanent. SteamVR runs the calibrator from that folder.
3. Close SteamVR.
4. Plug in the headset and switch it on.
5. Double-click **Install.bat**. It builds everything, backs up your toolkit driver, installs the edited one and adds the calibrator to SteamVR.
6. Restart SteamVR and put the headset on.

If you update PSVR2Toolkit later, it replaces this driver and the correction stops. Running **Install.bat** again puts back the version here, which may be older than your update.

## Uninstall

Double-click **Uninstall.bat**. It removes the calibrator from SteamVR and puts your original toolkit driver back. Your calibration files are kept.

## Good to know

- Only the gaze sent through SteamVR is corrected. Apps that read gaze directly from PSVR2Toolkit still get the raw version.
- Your calibration stays on your PC, in `Documents\PSVR2GazeCalibration.json` and `%LOCALAPPDATA%\PSVR2GazeCalibration`.
- If something goes wrong, look in `%LOCALAPPDATA%\PSVR2GazeCalibration\watch.log`.
- The manual modes (reading, alignment, moving dot, field of view) are described in [calibrator/README.txt](calibrator/README.txt).

## Credits and license

The driver is an edited copy of [PSVR2Toolkit](https://github.com/BnuuySolutions/PSVR2Toolkit) by Bnuuy Solutions. [driver/README.md](driver/README.md) lists what was changed.

This project is under the [MIT License](LICENSE), and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) covers the code by others. PSVR2Toolkit's authors say it is meant for non-commercial use only, including its eye tracking data.

This project is not affiliated with Sony, Valve or Bnuuy Solutions.
