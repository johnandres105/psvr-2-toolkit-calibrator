#pragma once
// Pure maths for the personal gaze correction (no Windows or OpenVR code, so it can be tested on its own).
// It is a line-for-line port of GazeCorrection.Apply from the TargetCalibrator program:
//   1. per axis: corrected = (measured - offset) / gain        (yaw = atan2(x, z), pitch = asin(y), degrees)
//   2. plus a 4 x 4 grid of zone nudges, blended bilinearly between the grid points, held constant outside the grid.
// Frame of the gaze vector: +x = the wearer's left, +y = up, +z = straight ahead.

#include <cmath>

namespace psvr2_toolkit {

struct GazeCorrectionData {
  bool enabled = false;
  double yawOffset = 0.0, yawGain = 1.0;
  double pitchOffset = 0.0, pitchGain = 1.0;
  double yawKnots[4] = {30, 10, -10, -30};      // run from high to low
  double pitchKnots[4] = {24, 8, -8, -24};      // run from high to low
  double nudgeYaw[16] = {};                      // index = row * 4 + column; row 0 = highest pitch, column 0 = highest yaw
  double nudgePitch[16] = {};
};

namespace gaze_correction_math {

// Finds the two neighbouring knots around v (knots run from high to low) and how far v is from the first one.
inline void Locate(const double *knots, double v, int &i0, int &i1, double &t) {
  const int n = 4;
  if (v >= knots[0]) {
    i0 = 0; i1 = 0; t = 0;
    return;
  }
  if (v <= knots[n - 1]) {
    i0 = n - 1; i1 = n - 1; t = 0;
    return;
  }
  int i = 0;
  while (i < n - 2 && v < knots[i + 1]) i++;
  i0 = i;
  i1 = i + 1;
  t = (knots[i] - v) / (knots[i] - knots[i + 1]);
}

inline double Blend(const double *grid, int r0, int r1, int c0, int c1, double tr, double tc) {
  double a = grid[r0 * 4 + c0] * (1 - tc) + grid[r0 * 4 + c1] * tc;
  double b = grid[r1 * 4 + c0] * (1 - tc) + grid[r1 * 4 + c1] * tc;
  return a * (1 - tr) + b * tr;
}

// Corrects a direction given as yaw/pitch in degrees.
inline void ApplyAngles(const GazeCorrectionData &c, double yawDeg, double pitchDeg, double &outYaw, double &outPitch) {
  double y = (yawDeg - c.yawOffset) / c.yawGain;
  double p = (pitchDeg - c.pitchOffset) / c.pitchGain;

  int c0, c1, r0, r1;
  double tc, tr;
  Locate(c.yawKnots, y, c0, c1, tc);
  Locate(c.pitchKnots, p, r0, r1, tr);

  outYaw = y + Blend(c.nudgeYaw, r0, r1, c0, c1, tr, tc);
  outPitch = p + Blend(c.nudgePitch, r0, r1, c0, c1, tr, tc);
}

// Corrects a unit gaze vector (x = left, y = up, z = forward). Returns false and leaves it alone if it is not usable.
inline bool ApplyVector(const GazeCorrectionData &c, float &x, float &y, float &z) {
  const double rad = 3.14159265358979323846 / 180.0;
  double len = std::sqrt(double(x) * x + double(y) * y + double(z) * z);
  if (!(len > 0.5) || !(len < 1.5) || !(z > 0.0f)) return false;   // not a forward-looking direction

  double yaw = std::atan2(double(x), double(z)) / rad;
  double sy = double(y) / len;
  sy = sy > 1.0 ? 1.0 : (sy < -1.0 ? -1.0 : sy);
  double pitch = std::asin(sy) / rad;

  double newYaw, newPitch;
  ApplyAngles(c, yaw, pitch, newYaw, newPitch);
  if (!(std::fabs(newYaw) < 85.0) || !(std::fabs(newPitch) < 85.0)) return false;

  double ny = newYaw * rad, np = newPitch * rad;
  x = static_cast<float>(std::sin(ny) * std::cos(np));
  y = static_cast<float>(std::sin(np));
  z = static_cast<float>(std::cos(ny) * std::cos(np));
  return true;
}

}  // namespace gaze_correction_math
}  // namespace psvr2_toolkit
