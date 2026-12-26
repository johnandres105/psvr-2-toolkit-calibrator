// CorrectionExport.cs  (run with:  TargetCalibrator.exe --export     or     --export-off)
// Writes the small plain-text copy of the calibration that the PSVR2 toolkit driver reads:
//     %LOCALAPPDATA%\PSVR2GazeCalibration\correction.txt
// The driver checks that file about once a second, so a new calibration takes effect straight away; SteamVR does not need
// restarting. Every save made by this program also writes the file (see CalibrationSaver). Nothing is ever deleted.
//
//   --export        write the file from the current saved calibration (Documents\PSVR2GazeCalibration.json)
//   --export-off    write it with "enabled 0": the driver then passes gaze through unchanged. (--export switches it on again.)

#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace TargetCalibrator;

internal static class CorrectionExport
{
    public static string FilePath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSVR2GazeCalibration", "correction.txt");

    private static string N(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string Row(double[] values)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < values.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(N(values[i]));
        }
        return sb.ToString();
    }

    /// <summary>Writes the driver's copy of the correction. Returns null on success, otherwise a problem text.</summary>
    public static string? Write(Program.CalFile cal, bool enabled = true)
    {
        try
        {
            // Make sure the zone arrays exist and have the right length (the same defaults GazeCorrection uses).
            var fixedCal = new GazeCorrection(cal);
            Program.CalFile f = fixedCal.File;

            var sb = new StringBuilder();
            sb.Append("# Written by TargetCalibrator ").Append(DateTime.Now.ToString("s", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("# Read by the PSVR2 toolkit driver. corrected = (measured - offset) / gain per axis, then the 4x4 zone nudges.\n");
            sb.Append("enabled ").Append(enabled ? "1" : "0").Append('\n');
            sb.Append("yaw ").Append(N(f.Yaw.OffsetDeg)).Append(' ').Append(N(f.Yaw.Gain)).Append('\n');
            sb.Append("pitch ").Append(N(f.Pitch.OffsetDeg)).Append(' ').Append(N(f.Pitch.Gain)).Append('\n');
            sb.Append("yaw_knots ").Append(Row(f.ZoneYawKnotsDeg)).Append('\n');
            sb.Append("pitch_knots ").Append(Row(f.ZonePitchKnotsDeg)).Append('\n');
            sb.Append("nudge_yaw ").Append(Row(f.ZoneNudgeYawDeg)).Append('\n');
            sb.Append("nudge_pitch ").Append(Row(f.ZoneNudgePitchDeg)).Append('\n');

            string path = FilePath();
            string dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);

            // Write to a side file first, then move it into place, so the driver never reads a half-written file.
            string temp = path + ".new";
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
            File.Move(temp, path, true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public static int Run(string[] args)
    {
        bool off = Array.IndexOf(args, "--export-off") >= 0;
        Program.CalFile? cal = Program.LoadCalibration(out string error);
        if (cal == null)
        {
            Console.WriteLine("Nothing to export: " + error);
            return 1;
        }
        string? problem = Write(cal, !off);
        if (problem != null)
        {
            Console.WriteLine("Could not write " + FilePath() + ": " + problem);
            return 1;
        }
        Console.WriteLine($"Wrote {FilePath()} ({(off ? "correction switched OFF" : "correction ON")}).");
        return 0;
    }
}
