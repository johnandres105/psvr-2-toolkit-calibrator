#pragma once

#include "hmd2_gaze.h"

namespace psvr2_toolkit {

// Personal gaze correction, read from  %LOCALAPPDATA%\PSVR2GazeCalibration\correction.txt  (written by the
// TargetCalibrator program). The file is checked about once a second and re-read when it changes, so a new
// calibration takes effect without restarting SteamVR. With no file (or a file that does not look sane) gaze is
// left exactly as the headset reported it.
//
// Only call this from the gaze thread (it keeps unsynchronised state).
class GazeCorrection {
public:
  // Corrects wearable.gaze_dir_combined_norm in place when it is valid and a correction is loaded.
  static void ApplyToCombinedGaze(hmd2_gaze_status_t *pState);
};

} // namespace psvr2_toolkit
