// TargetCalibrator
// Shows a small fixation dot in the headset (a SteamVR overlay locked to your head), moves it through
// a grid of known directions, and records where the eye tracker says you are looking at each one.
// The result is a per-target error table plus the raw samples, ready for fitting a correction.
//
// Angles are in the toolkit's gaze frame (checked against your recordings):
//   yaw   + = your left,  - = your right
//   pitch + = up,         - = down
//
// Run:   dotnet run
// Options (all optional):
//   --pre N        seconds of setup time after you press Enter, dot hidden (default 30)
//   --dwell N      seconds per target (default 3)
//   --settle N     seconds at the start of each target that are ignored in the summary (default 1.2)
//   --post N       seconds after the last target before the program ends (default 4)
//   --dist N       distance of the dot from your head, metres (default 3)
//   --dot N        size of the dot, degrees (default 1.7)
//   --passes N     how many times to go through the grid (default 1; even passes run bottom to top)
//   --yaws a,b,c   yaw angles of the grid columns in degrees (default 25,0,-25)
//   --pitches a,b  pitch angles of the grid rows in degrees (default 20,10,0,-10,-20)
//   --nospeech     turn the spoken instructions off
//   --check        do NOT save anything: load the saved calibration and report how much it would
//                  reduce the errors measured in this run (use it for a second, independent run)
//   --nosave       run and fit as normal but do not write the calibration file
//   --read         a different mode: read a paragraph in the headset, words struck out by gaze, 16 adjustable
//                  zones (see ReadMode.cs for its own options)
//   --align        a different mode: targets with a shrinking gaze ring (see AlignMode.cs)
//   --pursuit      a different mode: follow a slowly moving dot (see PursuitMode.cs)
//   --watch        a different mode: test automatically each time the headset is put on (see WatchMode.cs; --install registers it with SteamVR)
//   --worn         a test: prints a line whenever SteamVR says the headset was put on or taken off (see WornMode.cs)
//   --fov          a different mode: grey field, trace the edge of your view to measure the usable area (see FovMode.cs)
//   <folder>       any other argument is taken as the folder that holds psvr2_toolkit_capi.dll

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TargetCalibrator;

internal static class Program
{
    // One step of the timed run. Yaw/Pitch are null for the setup and end phases (dot hidden).
    private sealed record Phase(string Label, double Seconds, string Speech, double? Yaw, double? Pitch);

    private static string D(double v, string format = "F4") => v.ToString(format, CultureInfo.InvariantCulture);

    private static string F(float v) => v.ToString("F5", CultureInfo.InvariantCulture);

    // Console.WindowWidth throws if there is no real console, so fall back to a fixed width.
    private static int LineWidth()
    {
        try { return Math.Max(40, Console.WindowWidth - 1); }
        catch { return 119; }
    }

    // Speaks a phrase through Windows' built-in speech engine (SAPI) without waiting for it to finish.
    // Flag 3 = asynchronous (1) + cut off anything still being said (2).
    private static void Say(object? voice, string text)
    {
        if (voice == null) return;
        try
        {
            ((dynamic)voice).Speak(text, 3);
        }
        catch
        {
            // Speech failed: ignore, the dot and the console still show what is happening.
        }
    }

    private static bool TryNumber(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static bool TryList(string text, out double[] values)
    {
        var list = new List<double>();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryNumber(part, out double v))
            {
                values = Array.Empty<double>();
                return false;
            }
            list.Add(v);
        }
        values = list.ToArray();
        return values.Length > 0;
    }

    private static double Quantile(List<double> sorted, double q)
    {
        if (sorted.Count == 1) return sorted[0];
        double pos = q * (sorted.Count - 1);
        int lo = (int)Math.Floor(pos);
        int hi = Math.Min(lo + 1, sorted.Count - 1);
        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }

    // Least-squares line y = intercept + slope * x. Null if there are too few distinct points.
    private static (double Intercept, double Slope)? Fit(List<double> x, List<double> y)
    {
        int n = x.Count;
        if (n < 3) return null;
        double mx = x.Average();
        double my = y.Average();
        double sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++)
        {
            sxx += (x[i] - mx) * (x[i] - mx);
            sxy += (x[i] - mx) * (y[i] - my);
        }
        if (sxx < 1e-9) return null;
        double slope = sxy / sxx;
        return (my - slope * mx, slope);
    }

    // ----- Saved calibration -----
    // Model, per axis, in the angles used everywhere in this program (yaw + = left, pitch + = up):
    //     measured = offset_deg + gain * true
    // so the correction applied to a tracker reading is:
    //     corrected = (measured - offset_deg) / gain
    // Both are straight lines, so the correction changes smoothly with gaze angle (no zones, no jumps).
    internal sealed class AxisCal
    {
        public double OffsetDeg { get; set; }
        public double Gain { get; set; } = 1;
    }

    internal sealed class CalFile
    {
        public int Version { get; set; } = 1;
        public string Created { get; set; } = "";
        public string Frame { get; set; } = "";
        public string Apply { get; set; } = "";
        public AxisCal Yaw { get; set; } = new();
        public AxisCal Pitch { get; set; } = new();
        public int TargetsUsed { get; set; }
        public double ResidualRmsYawDeg { get; set; }
        public double ResidualRmsPitchDeg { get; set; }
        public double ResidualMaxYawDeg { get; set; }
        public double ResidualMaxPitchDeg { get; set; }

        // 4 x 4 zone nudges used by the reading mode (--read). Index = row * 4 + column; row 0 = highest pitch,
        // column 0 = highest yaw. Knots run from high to low. See GazeCorrection.cs.
        public double[] ZoneYawKnotsDeg { get; set; } = { 30, 10, -10, -30 };
        public double[] ZonePitchKnotsDeg { get; set; } = { 24, 8, -8, -24 };
        public double[] ZoneNudgeYawDeg { get; set; } = new double[16];
        public double[] ZoneNudgePitchDeg { get; set; } = new double[16];
    }

    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    internal static string CalibrationPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PSVR2GazeCalibration.json");

    internal static CalFile? LoadCalibration(out string error)
    {
        string path = CalibrationPath();
        try
        {
            if (!File.Exists(path))
            {
                error = $"No saved calibration at {path}";
                return null;
            }
            CalFile? cal = JsonSerializer.Deserialize<CalFile>(File.ReadAllText(path), JsonOpts);
            if (cal == null || Math.Abs(cal.Yaw.Gain) < 0.2 || Math.Abs(cal.Pitch.Gain) < 0.2)
            {
                error = $"The file {path} could not be used.";
                return null;
            }
            error = "";
            return cal;
        }
        catch (Exception ex)
        {
            error = $"Could not read {path}: {ex.Message}";
            return null;
        }
    }

    private static double Rms(IEnumerable<double> v)
    {
        var list = v.ToList();
        return list.Count == 0 ? 0 : Math.Sqrt(list.Sum(x => x * x) / list.Count);
    }

    private static double MaxAbs(IEnumerable<double> v)
    {
        var list = v.ToList();
        return list.Count == 0 ? 0 : list.Max(Math.Abs);
    }

    private static int Main(string[] args)
    {
        // Started by SteamVR: no window, output goes to a log file (BackgroundMode.cs).
        if (args.Contains("--hidden")) BackgroundMode.Start();

        // Reading mode: a paragraph in the headset, strike-out by gaze, 16 adjustable zones. See ReadMode.cs.
        if (args.Contains("--read")) return ReadMode.Run(args.Where(x => x != "--read").ToArray());
        if (args.Contains("--align")) return AlignMode.Run(args.Where(x => x != "--align").ToArray());
        if (args.Contains("--pursuit")) return PursuitMode.Run(args.Where(x => x != "--pursuit").ToArray());
        if (args.Contains("--fov")) return FovMode.Run(args.Where(x => x != "--fov").ToArray());
        if (args.Contains("--worn")) return WornMode.Run(args.Where(x => x != "--worn").ToArray());
        if (args.Contains("--export") || args.Contains("--export-off")) return CorrectionExport.Run(args);
        if (args.Contains("--watch") || args.Contains("--install") || args.Contains("--uninstall") || args.Contains("--now"))
            return WatchMode.Run(args);

        // ----- Options -----
        double pre = 30, dwell = 3.0, settle = 1.2, post = 4, dist = 3.0, dotDeg = 1.7;
        int passes = 1;
        bool speak = true;
        bool checkMode = false;
        bool noSave = false;
        string? dllArg = null;
        double[] yaws = { 25, 0, -25 };
        double[] pitches = { 20, 10, 0, -10, -20 };

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--nospeech")
            {
                speak = false;
                continue;
            }
            if (a == "--check")
            {
                checkMode = true;
                continue;
            }
            if (a == "--nosave")
            {
                noSave = true;
                continue;
            }

            bool takesValue = a is "--pre" or "--dwell" or "--settle" or "--post" or "--dist" or "--dot"
                or "--passes" or "--yaws" or "--pitches";
            if (!takesValue)
            {
                dllArg = a;
                continue;
            }

            if (i + 1 >= args.Length)
            {
                Console.WriteLine($"Missing value after {a}.");
                return 1;
            }

            string text = args[++i];
            bool ok;
            switch (a)
            {
                case "--pre": ok = TryNumber(text, out pre) && pre >= 0; break;
                case "--dwell": ok = TryNumber(text, out dwell) && dwell >= 1; break;
                case "--settle": ok = TryNumber(text, out settle) && settle >= 0; break;
                case "--post": ok = TryNumber(text, out post) && post >= 0; break;
                case "--dist": ok = TryNumber(text, out dist) && dist >= 0.5; break;
                case "--dot": ok = TryNumber(text, out dotDeg) && dotDeg > 0.2; break;
                case "--passes": ok = int.TryParse(text, out passes) && passes >= 1; break;
                case "--yaws": ok = TryList(text, out yaws); break;
                default: ok = TryList(text, out pitches); break;
            }
            if (!ok)
            {
                Console.WriteLine($"Bad value for {a}: {text}");
                return 1;
            }
        }

        if (settle >= dwell)
        {
            Console.WriteLine("--settle must be smaller than --dwell.");
            return 1;
        }

        // In check mode the saved calibration must exist before we start, so a long run is not wasted.
        CalFile? checkCal = null;
        if (checkMode)
        {
            checkCal = LoadCalibration(out string checkError);
            if (checkCal == null)
            {
                Console.WriteLine(checkError);
                Console.WriteLine("Run once without --check first so a calibration gets saved.");
                return 1;
            }
            Console.WriteLine($"Check mode: using the calibration saved at {CalibrationPath()} (nothing will be saved).");
        }

        // ----- Target list: a warm-up dot at the centre, then the grid in serpentine order -----
        var targets = new List<(double Yaw, double Pitch)> { (0, 0) };
        for (int pass = 0; pass < passes; pass++)
        {
            List<double> rows = pitches.ToList();
            if (pass % 2 == 1) rows.Reverse();
            for (int r = 0; r < rows.Count; r++)
            {
                List<double> cols = yaws.ToList();
                if (r % 2 == 1) cols.Reverse();
                foreach (double yaw in cols) targets.Add((yaw, rows[r]));
            }
        }

        // ----- Timed phases -----
        var phases = new List<Phase>
        {
            new("setup", pre,
                "Starting. Put the headset on and keep your head still. A dot will appear. Look at the dot, and follow it when it moves.",
                null, null),
        };
        for (int k = 0; k < targets.Count; k++)
        {
            string speech = k == 0 ? "Look at the dot." : (k == targets.Count / 2 ? "Halfway." : "");
            phases.Add(new Phase($"T{k:D2}", dwell, speech, targets[k].Yaw, targets[k].Pitch));
        }
        phases.Add(new Phase("end", post, "Finished. You can relax.", null, null));

        var starts = new double[phases.Count];
        for (int i = 1; i < phases.Count; i++) starts[i] = starts[i - 1] + phases[i - 1].Seconds;
        double total = starts[phases.Count - 1] + phases[phases.Count - 1].Seconds;

        // Which target (0-based) each phase belongs to, or -1 for setup/end.
        var targetOfPhase = new int[phases.Count];
        for (int i = 0; i < phases.Count; i++) targetOfPhase[i] = (i >= 1 && i <= targets.Count) ? i - 1 : -1;

        // ----- Speech (Windows built-in, created through COM so no extra package is needed) -----
        object? voice = null;
        if (speak)
        {
            try
            {
                Type? voiceType = Type.GetTypeFromProgID("SAPI.SpVoice");
                if (voiceType != null) voice = Activator.CreateInstance(voiceType);
            }
            catch
            {
                voice = null;
            }
            if (voice == null)
            {
                Console.WriteLine("Speech is not available on this PC. Spoken instructions are off.");
                speak = false;
            }
        }

        // ----- Connect to the gaze API and to SteamVR -----
        GazeReader? reader = GazeReader.Open(dllArg, out string readerError);
        if (reader == null)
        {
            Console.WriteLine(readerError);
            return 1;
        }

        DotOverlay? dot = null;
        StreamWriter? csv = null;
        try
        {
            Console.WriteLine($"Driver active: {reader.DriverActive}");

            dot = DotOverlay.Create(dist, dotDeg, out string overlayError);
            if (dot == null)
            {
                Console.WriteLine(overlayError);
                return 1;
            }

            Console.WriteLine();
            Console.WriteLine($"{targets.Count} targets (first one is a centre warm-up), {dwell:F1} s each, dot {dotDeg:F1} deg wide at {dist:F1} m.");
            Console.WriteLine("Grid (yaw + = left, pitch + = up), in the order they are shown:");
            Console.WriteLine("  " + string.Join("  ", targets.Select(t => $"({t.Yaw:F0},{t.Pitch:F0})")));
            Console.WriteLine($"Total {total:F0} s: {pre:F0} s setup, {targets.Count * dwell:F0} s of targets, {post:F0} s at the end.");
            Console.WriteLine("Esc stops early. Make sure SteamVR is running first.");
            Console.WriteLine();
            if (speak) Say(voice, "Speech is working. Press Enter to start.");
            Console.WriteLine("Press Enter to start the countdown, then put the headset on.");
            Console.ReadLine();

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string csvPath = Path.Combine(Directory.GetCurrentDirectory(), $"target_log_{stamp}.csv");
            string summaryPath = Path.Combine(Directory.GetCurrentDirectory(), $"target_summary_{stamp}.csv");
            csv = new StreamWriter(csvPath);
            csv.WriteLine(
                "pc_time_s,phase,phase_time_s,target_yaw_deg,target_pitch_deg," +
                "wearable_timestamp,wearable_frame,combined_valid,cx,cy,cz,atan2_x_z_deg,asin_y_deg," +
                "left_valid,lx,ly,lz,right_valid,rx,ry,rz," +
                "fov_cx,fov_cy,fov_cz,fov_tracking_state," +
                "blink_l,blink_r,pupil_l_mm,pupil_r_mm");
            Console.WriteLine($"Logging to {csvPath}");
            Console.WriteLine();

            // Per-target statistics for the summary at the end.
            var goodSamples = new List<(double Yaw, double Pitch)>[targets.Count];
            for (int k = 0; k < targets.Count; k++) goodSamples[k] = new List<(double Yaw, double Pitch)>();
            var afterSettleTotal = new long[targets.Count];
            var afterSettleValid = new long[targets.Count];

            var clock = Stopwatch.StartNew();
            bool running = true;
            bool warned = false;
            int cur = 0;
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; running = false; };

            void Announce(int idx)
            {
                Phase p = phases[idx];
                Console.WriteLine();
                string where = p.Yaw.HasValue ? $"  dot at yaw {p.Yaw.Value:F0}, pitch {p.Pitch!.Value:F0}" : "";
                Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:F1} s] {p.Label}{where}");

                string? problem = p.Yaw.HasValue ? (dot!.MoveTo(p.Yaw.Value, p.Pitch!.Value) ?? dot.Show()) : dot!.Hide();
                if (problem != null) Console.WriteLine("  Overlay problem: " + problem);

                if (speak && p.Speech.Length > 0) Say(voice, p.Speech);
            }

            Announce(0);

            long rows = 0;
            double lastPrint = 0;
            double lastFlush = 0;
            double lastNewSample = 0;

            while (running)
            {
                if (!Console.IsInputRedirected)
                {
                    while (Console.KeyAvailable)
                    {
                        if (Console.ReadKey(true).Key == ConsoleKey.Escape) running = false;
                    }
                }

                // Waits up to 50 ms. True only if a NEW sample arrived since the last call.
                bool isNew = reader.Read(50, out GazeStatus s);
                double now = clock.Elapsed.TotalSeconds;
                if (now >= total) break;

                while (cur + 1 < phases.Count && now >= starts[cur + 1])
                {
                    cur++;
                    Announce(cur);
                }
                if (!warned && cur == 0 && pre >= 8 && now >= pre - 5)
                {
                    warned = true;
                    if (speak) Say(voice, "Get ready.");
                }

                Phase phase = phases[cur];
                double phaseTime = now - starts[cur];
                int tIdx = targetOfPhase[cur];

                if (isNew)
                {
                    lastNewSample = now;
                    Vec3 c = s.Wearable.GazeDirCombinedNorm;
                    bool valid = s.Wearable.IsGazeDirCombinedValid != 0;

                    // Plain maths on the components. Same convention as the target angles:
                    // yaw + = left, pitch + = up.
                    double yawDeg = Math.Atan2(c.X, c.Z) * 180.0 / Math.PI;
                    double pitchDeg = Math.Asin(Math.Clamp(c.Y, -1f, 1f)) * 180.0 / Math.PI;

                    WearableEye l = s.Wearable.Left;
                    WearableEye r = s.Wearable.Right;
                    Vec3 fc = s.Foveated.GazeDirCombinedNorm;

                    csv.WriteLine(string.Join(",",
                        D(now), phase.Label, D(phaseTime, "F3"),
                        phase.Yaw.HasValue ? D(phase.Yaw.Value, "F2") : "",
                        phase.Pitch.HasValue ? D(phase.Pitch.Value, "F2") : "",
                        s.Wearable.Timestamp.ToString(CultureInfo.InvariantCulture),
                        s.Wearable.FrameCounter.ToString(CultureInfo.InvariantCulture),
                        s.Wearable.IsGazeDirCombinedValid, F(c.X), F(c.Y), F(c.Z),
                        D(yawDeg, "F3"), D(pitchDeg, "F3"),
                        l.IsGazeDirValid, F(l.GazeDirNorm.X), F(l.GazeDirNorm.Y), F(l.GazeDirNorm.Z),
                        r.IsGazeDirValid, F(r.GazeDirNorm.X), F(r.GazeDirNorm.Y), F(r.GazeDirNorm.Z),
                        F(fc.X), F(fc.Y), F(fc.Z), s.Foveated.TrackingState,
                        l.Blink, r.Blink, F(l.PupilDiaMm), F(r.PupilDiaMm)));
                    rows++;

                    if (tIdx >= 0 && phaseTime >= settle)
                    {
                        afterSettleTotal[tIdx]++;
                        if (valid)
                        {
                            afterSettleValid[tIdx]++;
                            goodSamples[tIdx].Add((yawDeg, pitchDeg));
                        }
                    }

                    if (now - lastPrint >= 0.1)
                    {
                        lastPrint = now;
                        string tgt = phase.Yaw.HasValue ? $"target ({phase.Yaw.Value:F0},{phase.Pitch!.Value:F0})" : "no target";
                        string line =
                            $"{phase.Label,-5} {Math.Max(0, phase.Seconds - phaseTime),4:F1}s left  valid={(valid ? 1 : 0)}  " +
                            $"gaze yaw {yawDeg,6:F1} pitch {pitchDeg,6:F1}  {tgt}  rows={rows}";
                        Console.Write("\r" + line.PadRight(LineWidth()));
                    }
                }
                else if (now - lastNewSample > 1.0 && now - lastPrint >= 0.5)
                {
                    lastPrint = now;
                    Console.Write("\r" + "No new gaze samples for over a second. Is SteamVR running with the headset on?".PadRight(LineWidth()));
                }

                if (now - lastFlush >= 1.0)
                {
                    lastFlush = now;
                    csv.Flush();
                }
            }

            dot.Hide();
            csv.Flush();

            // ----- Summary -----
            Console.WriteLine();
            Console.WriteLine();
            Console.WriteLine($"Done. {rows} samples written to {csvPath}");
            Console.WriteLine();
            Console.WriteLine("Per target (first " + D(settle, "F1") + " s of each target ignored; valid samples only).");
            Console.WriteLine("error = what the tracker reported minus where the dot was. + yaw = tracker says more to the left, + pitch = tracker says higher.");
            Console.WriteLine();
            Console.WriteLine("  #   target yaw/pitch    n  valid   measured yaw/pitch    error yaw/pitch   spread(IQR) yaw/pitch");

            var summary = new List<string>
            {
                "target,target_yaw_deg,target_pitch_deg,n_valid,pct_valid,meas_yaw_deg,meas_pitch_deg,err_yaw_deg,err_pitch_deg,iqr_yaw_deg,iqr_pitch_deg",
            };
            var fitTargetYaw = new List<double>();
            var fitErrYaw = new List<double>();
            var fitTargetPitch = new List<double>();
            var fitErrPitch = new List<double>();
            var fitMeasYaw = new List<double>();
            var fitMeasPitch = new List<double>();

            for (int k = 0; k < targets.Count; k++)
            {
                var g = goodSamples[k];
                double pct = afterSettleTotal[k] > 0 ? 100.0 * afterSettleValid[k] / afterSettleTotal[k] : 0;
                if (g.Count < 5)
                {
                    Console.WriteLine($"  {k,2}   ({targets[k].Yaw,4:F0},{targets[k].Pitch,4:F0})   {g.Count,5}  {pct,4:F0}%   not enough valid samples");
                    continue;
                }

                var ys = g.Select(v => v.Yaw).OrderBy(v => v).ToList();
                var ps = g.Select(v => v.Pitch).OrderBy(v => v).ToList();
                double my = Quantile(ys, 0.5), mp = Quantile(ps, 0.5);
                double ey = my - targets[k].Yaw, ep = mp - targets[k].Pitch;
                double iy = Quantile(ys, 0.75) - Quantile(ys, 0.25);
                double ip = Quantile(ps, 0.75) - Quantile(ps, 0.25);

                Console.WriteLine(
                    $"  {k,2}   ({targets[k].Yaw,4:F0},{targets[k].Pitch,4:F0})   {g.Count,5}  {pct,4:F0}%   " +
                    $"({my,6:F1},{mp,6:F1})     ({ey,6:+0.0;-0.0},{ep,6:+0.0;-0.0})      ({iy,4:F1},{ip,4:F1})");
                summary.Add(string.Join(",", k.ToString(CultureInfo.InvariantCulture),
                    D(targets[k].Yaw, "F2"), D(targets[k].Pitch, "F2"), g.Count.ToString(CultureInfo.InvariantCulture),
                    D(pct, "F1"), D(my, "F3"), D(mp, "F3"), D(ey, "F3"), D(ep, "F3"), D(iy, "F3"), D(ip, "F3")));

                fitTargetYaw.Add(targets[k].Yaw);
                fitErrYaw.Add(ey);
                fitTargetPitch.Add(targets[k].Pitch);
                fitErrPitch.Add(ep);
                fitMeasYaw.Add(my);
                fitMeasPitch.Add(mp);
            }

            File.WriteAllLines(summaryPath, summary);
            Console.WriteLine();
            Console.WriteLine($"Summary table also saved to {summaryPath}");

            Console.WriteLine();
            int used = fitTargetYaw.Count;

            if (checkMode && checkCal != null)
            {
                // Apply the SAVED correction to this run's measurements and see what is left.
                var cy = new List<double>();
                var cp = new List<double>();
                var checkCorrection = new GazeCorrection(checkCal);
                Console.WriteLine("Check of the saved calibration (straight-line fit plus any zone nudges) against this run (error = corrected reading minus dot):");
                Console.WriteLine("  #   target yaw/pitch    error before (yaw,pitch)   error after (yaw,pitch)");
                for (int i = 0; i < used; i++)
                {
                    (double cyaw, double cpit) = checkCorrection!.Apply(fitMeasYaw[i], fitMeasPitch[i]);
                    double ey2 = cyaw - fitTargetYaw[i], ep2 = cpit - fitTargetPitch[i];
                    cy.Add(ey2);
                    cp.Add(ep2);
                    Console.WriteLine(
                        $"  {i,2}   ({fitTargetYaw[i],4:F0},{fitTargetPitch[i],4:F0})       " +
                        $"({fitErrYaw[i],6:+0.0;-0.0},{fitErrPitch[i],6:+0.0;-0.0})          ({ey2,6:+0.0;-0.0},{ep2,6:+0.0;-0.0})");
                }
                Console.WriteLine();
                Console.WriteLine($"  yaw   rms {Rms(fitErrYaw):F2} -> {Rms(cy):F2} deg,  worst {MaxAbs(fitErrYaw):F2} -> {MaxAbs(cy):F2} deg");
                Console.WriteLine($"  pitch rms {Rms(fitErrPitch):F2} -> {Rms(cp):F2} deg,  worst {MaxAbs(fitErrPitch):F2} -> {MaxAbs(cp):F2} deg");
            }
            else
            {
                // Fit measured = offset + gain * target, separately for each axis.
                var yawLine = Fit(fitTargetYaw, fitMeasYaw);
                var pitchLine = Fit(fitTargetPitch, fitMeasPitch);

                if (used < 8 || !yawLine.HasValue || !pitchLine.HasValue)
                {
                    Console.WriteLine("Not enough good targets to fit a calibration (need at least 8, spread over several angles). Nothing saved.");
                }
                else
                {
                    var cal = new CalFile
                    {
                        Created = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                        Frame = "yaw + = left, pitch + = up, angles in degrees from the toolkit's combined gaze direction: yaw = atan2(x, z), pitch = asin(y)",
                        Apply = "corrected = (measured - offset_deg) / gain, separately for yaw and pitch; then add the zone nudge " +
                                "(bilinear blend of the 4 x 4 zone_nudge_*_deg grids, row 0 = highest pitch, column 0 = highest yaw, knots in zone_*_knots_deg). " +
                                "Rebuild the direction as x = sin(yaw)*cos(pitch), y = sin(pitch), z = cos(yaw)*cos(pitch).",
                        Yaw = new AxisCal { OffsetDeg = yawLine.Value.Intercept, Gain = yawLine.Value.Slope },
                        Pitch = new AxisCal { OffsetDeg = pitchLine.Value.Intercept, Gain = pitchLine.Value.Slope },
                        TargetsUsed = used,
                    };

                    var ry = new List<double>();
                    var rp = new List<double>();
                    for (int i = 0; i < used; i++)
                    {
                        ry.Add((fitMeasYaw[i] - cal.Yaw.OffsetDeg) / cal.Yaw.Gain - fitTargetYaw[i]);
                        rp.Add((fitMeasPitch[i] - cal.Pitch.OffsetDeg) / cal.Pitch.Gain - fitTargetPitch[i]);
                    }
                    cal.ResidualRmsYawDeg = Math.Round(Rms(ry), 3);
                    cal.ResidualRmsPitchDeg = Math.Round(Rms(rp), 3);
                    cal.ResidualMaxYawDeg = Math.Round(MaxAbs(ry), 3);
                    cal.ResidualMaxPitchDeg = Math.Round(MaxAbs(rp), 3);

                    Console.WriteLine("Fitted calibration (from the targets that had enough valid samples):");
                    Console.WriteLine($"  yaw   : measured = {cal.Yaw.OffsetDeg:+0.00;-0.00} deg + {cal.Yaw.Gain:F3} x true   -> corrected = (measured - offset) / gain");
                    Console.WriteLine($"  pitch : measured = {cal.Pitch.OffsetDeg:+0.00;-0.00} deg + {cal.Pitch.Gain:F3} x true");
                    Console.WriteLine($"  error before: yaw rms {Rms(fitErrYaw):F2}, worst {MaxAbs(fitErrYaw):F2} deg   pitch rms {Rms(fitErrPitch):F2}, worst {MaxAbs(fitErrPitch):F2} deg");
                    Console.WriteLine($"  error after : yaw rms {cal.ResidualRmsYawDeg:F2}, worst {cal.ResidualMaxYawDeg:F2} deg   pitch rms {cal.ResidualRmsPitchDeg:F2}, worst {cal.ResidualMaxPitchDeg:F2} deg   ({used} targets)");

                    bool sane = cal.Yaw.Gain is > 0.5 and < 1.5 && cal.Pitch.Gain is > 0.5 and < 1.5
                                && Math.Abs(cal.Yaw.OffsetDeg) < 15 && Math.Abs(cal.Pitch.OffsetDeg) < 15;

                    if (noSave)
                    {
                        Console.WriteLine("  --nosave given: calibration not written.");
                    }
                    else if (!sane)
                    {
                        Console.WriteLine("  These numbers look implausible (gain outside 0.5-1.5 or offset over 15 deg), so NOT saved. Run again.");
                    }
                    else
                    {
                        string path = CalibrationPath();
                        try
                        {
                            if (File.Exists(path))
                            {
                                string backup = Path.Combine(Path.GetDirectoryName(path)!, $"PSVR2GazeCalibration_{stamp}_previous.json");
                                File.Copy(path, backup, true);
                                Console.WriteLine($"  Previous calibration kept as {backup}");
                            }
                            File.WriteAllText(path, JsonSerializer.Serialize(cal, JsonOpts));
                            CorrectionExport.Write(cal);
                            Console.WriteLine($"  Saved to {path}");
                            Console.WriteLine("  (A new fit starts with all zone nudges at zero. Earlier zone work stays in the *_previous.json copy.)");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"  Could not save the calibration: {ex.Message}");
                        }
                    }
                }
            }
        }
        finally
        {
            csv?.Dispose();
            dot?.Dispose();
            reader.Dispose();
        }

        return 0;
    }
}
