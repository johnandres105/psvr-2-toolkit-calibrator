#include "gaze_correction.h"
#include "gaze_correction_math.h"

#include <openvr_driver.h>

#include <windows.h>

#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>

namespace psvr2_toolkit {

namespace {

GazeCorrectionData g_data;                 // what is in use right now (enabled == false means: no correction)
bool g_haveFileTime = false;
FILETIME g_fileTime = {};
ULONGLONG g_lastCheckMs = 0;
std::wstring g_path;

void Log(const std::string &text) {
  vr::IVRDriverLog *log = vr::VRDriverLog();
  if (log) log->Log(("[gaze correction] " + text + "\n").c_str());
}

std::wstring BuildPath() {
  wchar_t buffer[MAX_PATH * 2] = {};
  DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", buffer, static_cast<DWORD>(sizeof(buffer) / sizeof(buffer[0])));
  if (n == 0 || n >= sizeof(buffer) / sizeof(buffer[0])) return L"";
  return std::wstring(buffer) + L"\\PSVR2GazeCalibration\\correction.txt";
}

bool ReadNumbers(std::istringstream &in, double *out, int count) {
  for (int i = 0; i < count; i++) {
    std::string token;
    if (!(in >> token)) return false;
    char *end = nullptr;
    double v = std::strtod(token.c_str(), &end);   // "C" locale decimal point is assumed; the file is written with '.'
    if (end == token.c_str() || *end != '\0' || !std::isfinite(v)) return false;
    out[i] = v;
  }
  return true;
}

// File format: one "key numbers..." line each. Lines starting with # are comments.
//   enabled 1
//   yaw 0.123 0.832            (offset in degrees, gain)
//   pitch -2.2 0.83
//   yaw_knots 30 10 -10 -30
//   pitch_knots 24 8 -8 -24
//   nudge_yaw  16 numbers
//   nudge_pitch 16 numbers
bool Parse(const std::string &text, GazeCorrectionData &out, std::string &problem) {
  GazeCorrectionData d;
  bool haveYaw = false, havePitch = false;
  d.enabled = true;

  std::istringstream lines(text);
  std::string line;
  while (std::getline(lines, line)) {
    if (line.empty() || line[0] == '#') continue;
    std::istringstream in(line);
    std::string key;
    if (!(in >> key)) continue;
    double v[16];
    if (key == "enabled") {
      if (!ReadNumbers(in, v, 1)) { problem = "bad 'enabled' line"; return false; }
      d.enabled = v[0] != 0.0;
    } else if (key == "yaw") {
      if (!ReadNumbers(in, v, 2)) { problem = "bad 'yaw' line"; return false; }
      d.yawOffset = v[0]; d.yawGain = v[1]; haveYaw = true;
    } else if (key == "pitch") {
      if (!ReadNumbers(in, v, 2)) { problem = "bad 'pitch' line"; return false; }
      d.pitchOffset = v[0]; d.pitchGain = v[1]; havePitch = true;
    } else if (key == "yaw_knots") {
      if (!ReadNumbers(in, v, 4)) { problem = "bad 'yaw_knots' line"; return false; }
      for (int i = 0; i < 4; i++) d.yawKnots[i] = v[i];
    } else if (key == "pitch_knots") {
      if (!ReadNumbers(in, v, 4)) { problem = "bad 'pitch_knots' line"; return false; }
      for (int i = 0; i < 4; i++) d.pitchKnots[i] = v[i];
    } else if (key == "nudge_yaw") {
      if (!ReadNumbers(in, v, 16)) { problem = "bad 'nudge_yaw' line"; return false; }
      for (int i = 0; i < 16; i++) d.nudgeYaw[i] = v[i];
    } else if (key == "nudge_pitch") {
      if (!ReadNumbers(in, v, 16)) { problem = "bad 'nudge_pitch' line"; return false; }
      for (int i = 0; i < 16; i++) d.nudgePitch[i] = v[i];
    }
    // Unknown keys are ignored so the file can grow later.
  }

  if (!haveYaw || !havePitch) { problem = "missing 'yaw' or 'pitch' line"; return false; }

  // Sanity checks: a bad file must never be able to throw the gaze off.
  if (!(d.yawGain > 0.5 && d.yawGain < 1.5 && d.pitchGain > 0.5 && d.pitchGain < 1.5)) { problem = "gain out of range"; return false; }
  if (!(std::fabs(d.yawOffset) < 10.0 && std::fabs(d.pitchOffset) < 10.0)) { problem = "offset out of range"; return false; }
  for (int i = 0; i < 3; i++) {
    if (!(d.yawKnots[i] > d.yawKnots[i + 1]) || !(d.pitchKnots[i] > d.pitchKnots[i + 1])) { problem = "knots must run from high to low"; return false; }
  }
  for (int i = 0; i < 16; i++) {
    if (!(std::fabs(d.nudgeYaw[i]) <= 8.0) || !(std::fabs(d.nudgePitch[i]) <= 8.0)) { problem = "zone nudge out of range"; return false; }
  }
  out = d;
  return true;
}

void CheckFile() {
  if (g_path.empty()) g_path = BuildPath();
  if (g_path.empty()) return;

  WIN32_FILE_ATTRIBUTE_DATA info;
  if (!GetFileAttributesExW(g_path.c_str(), GetFileExInfoStandard, &info)) {
    if (g_haveFileTime) {
      // The file disappeared: keep using what we have (a missing file at start simply means no correction).
      g_haveFileTime = false;
    }
    return;
  }
  if (g_haveFileTime && CompareFileTime(&info.ftLastWriteTime, &g_fileTime) == 0) return;

  // Read it. (The calibrator may be writing it at this very moment; if it does not parse we try again on the next
  // check, because the time stamp is only remembered after a successful read.)
  std::ifstream file(std::filesystem::path(g_path), std::ios::binary);
  if (!file.is_open()) return;
  std::stringstream buffer;
  buffer << file.rdbuf();

  GazeCorrectionData parsed;
  std::string problem;
  if (!Parse(buffer.str(), parsed, problem)) {
    Log("correction file not used: " + problem);
    return;
  }
  g_data = parsed;
  g_fileTime = info.ftLastWriteTime;
  g_haveFileTime = true;

  char text[256];
  std::snprintf(text, sizeof(text), "correction %s: yaw offset %.2f gain %.3f, pitch offset %.2f gain %.3f", g_data.enabled ? "loaded" : "loaded but switched off",
                g_data.yawOffset, g_data.yawGain, g_data.pitchOffset, g_data.pitchGain);
  Log(text);
}

} // namespace

void GazeCorrection::ApplyToCombinedGaze(hmd2_gaze_status_t *pState) {
  ULONGLONG now = GetTickCount64();
  if (now - g_lastCheckMs >= 1000 || g_lastCheckMs == 0) {
    g_lastCheckMs = now;
    CheckFile();
  }

  if (!g_data.enabled) return;
  if (pState->wearable.is_gaze_dir_combined_valid == HMD2_GAZE_BOOL_FALSE) return;

  hmd2_gaze_vec3_t &dir = pState->wearable.gaze_dir_combined_norm;
  float x = dir.x, y = dir.y, z = dir.z;
  if (gaze_correction_math::ApplyVector(g_data, x, y, z)) {
    dir.x = x;
    dir.y = y;
    dir.z = z;
  }
}

} // namespace psvr2_toolkit
