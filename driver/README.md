# Edited PSVR2Toolkit driver

This is the PSVR2Toolkit driver (experimental-4) by [Bnuuy Solutions](https://github.com/BnuuySolutions/PSVR2Toolkit), with a gaze correction step added. It is not an official toolkit release, so please don't report problems with it to the toolkit's authors.

**Added** in `projects/psvr2_openvr_driver_ex/`:

- `gaze_correction.cpp` and `gaze_correction.h` read the calibrator's `correction.txt` and apply it.
- `gaze_correction_math.h` holds the maths.

**Changed:**

- `usb_thread_gaze.cpp` corrects the combined gaze before it goes to SteamVR. The toolkit's shared-memory stream stays raw.
- The CMake files list the new sources and build only the driver. The `CMakeLists.original.txt` files are the untouched `projects` and `externals` versions.

The toolkit's own readme is kept as [README-PSVR2Toolkit.md](README-PSVR2Toolkit.md).
