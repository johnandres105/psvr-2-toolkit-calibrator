// ModeCommon.cs
// Small helpers shared by the --align and --pursuit modes.

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace TargetCalibrator;

internal static class ModeCommon
{
    public static GazeCorrection LoadCorrection()
    {
        Program.CalFile? loaded = Program.LoadCalibration(out string calError);
        if (loaded == null)
        {
            Console.WriteLine("Note: " + calError);
            Console.WriteLine("Starting from NO straight-line correction (gain 1, offset 0). Run the dot test (without any mode option) first for a better start.");
            loaded = new Program.CalFile
            {
                Created = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                Frame = "yaw + = left, pitch + = up, angles in degrees from the toolkit's combined gaze direction: yaw = atan2(x, z), pitch = asin(y)",
                Apply = "corrected = (measured - offset_deg) / gain, separately for yaw and pitch; then add the zone nudge " +
                        "(bilinear blend of the 4 x 4 zone_nudge_*_deg grids, row 0 = highest pitch, column 0 = highest yaw, knots in zone_*_knots_deg). " +
                        "Rebuild the direction as x = sin(yaw)*cos(pitch), y = sin(pitch), z = cos(yaw)*cos(pitch).",
            };
        }
        return new GazeCorrection(loaded);
    }

    public static object? CreateVoice(bool speak)
    {
        if (!speak) return null;
        try
        {
            Type? voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (voiceType != null) return Activator.CreateInstance(voiceType);
        }
        catch
        {
            // fall through
        }
        Console.WriteLine("Speech is not available on this PC. Spoken instructions are off.");
        return null;
    }

    public static void Say(object? voice, string text)
    {
        if (voice == null) return;
        try
        {
            ((dynamic)voice).Speak(text, 3);
        }
        catch
        {
            // Speech failed: the console still shows everything.
        }
    }

    public static void Beep(bool enabled, int hz, int ms)
    {
        if (!enabled) return;
        try
        {
            Console.Beep(hz, ms);
        }
        catch
        {
            // No beep available.
        }
    }

    public static bool TryNumber(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    public static int LineWidth()
    {
        try { return Math.Max(40, Console.WindowWidth - 1); }
        catch { return 119; }
    }

    public static double Median(List<double> values)
    {
        var sorted = new List<double>(values);
        sorted.Sort();
        int n = sorted.Count;
        if (n == 0) return 0;
        return n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
    }

    public static string F(double v) => v.ToString("F3", CultureInfo.InvariantCulture);

    public static string I(int v) => v.ToString(CultureInfo.InvariantCulture);
}

// Writes the calibration file; the first save of a session keeps a copy of whatever was there before.
internal sealed class CalibrationSaver
{
    private readonly string _stamp;
    private readonly string _tag;
    private bool _backedUp;

    public CalibrationSaver(string stamp, string tag)
    {
        _stamp = stamp;
        _tag = tag;
    }

    public bool Save(Program.CalFile cal)
    {
        try
        {
            string path = Program.CalibrationPath();
            if (!_backedUp && File.Exists(path))
            {
                string dir = Path.GetDirectoryName(path)!;
                string backup = Path.Combine(dir, $"PSVR2GazeCalibration_{_stamp}_before_{_tag}.json");
                _backedUp = true;
                try
                {
                    // Read and write the bytes ourselves (File.Copy can fail on OneDrive folders). A failed backup must never
                    // stop the new calibration from being saved.
                    File.WriteAllBytes(backup, File.ReadAllBytes(path));
                }
                catch (Exception backupEx)
                {
                    Console.WriteLine($"Note: could not keep a backup copy of the old calibration ({backupEx.Message}). Saving the new one anyway.");
                }
            }
            File.WriteAllText(path, JsonSerializer.Serialize(cal, Program.JsonOpts));

            // Also write the plain-text copy that the toolkit driver reads, so the new calibration is live in SteamVR right away.
            string? exportProblem = CorrectionExport.Write(cal);
            if (exportProblem != null) Console.WriteLine("Note: saved, but could not update the driver's copy: " + exportProblem);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\nCould not save the calibration: {ex.Message}");
            return false;
        }
    }
}
