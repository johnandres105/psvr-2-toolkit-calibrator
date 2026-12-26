// PursuitMode.cs  (run with:  dotnet run -- --pursuit)
// A single dot drifts slowly around the whole field of view (a smooth looping path, at most about 7 degrees per second).
// You just follow it with your eyes; nothing to press. Afterwards the program works out, from all the samples at once,
// how much each of the 16 zones needs to be nudged so that your corrected gaze would have sat on the dot. It prints the
// error before and after, and asks whether to save the new zone nudges.
//
// Smooth following is a little different from staring at a still point (the eyes trail the dot by a fraction of a second);
// the program estimates that delay itself and allows for it. Zones where the dot spent little time are barely changed.
//
// Options (all optional):
//   --pre N        seconds between pressing Enter and the dot appearing (default 10)
//   --dist N       distance of the dot from your head, metres (default 3)
//   --dot N        dot size, degrees (default 1.2)
//   --duration N   seconds of drifting (default 108, one full loop of the path; shorter runs cover less of the field)
//   --nosave       print the result but never save it
//   --nospeech     turn the spoken instructions off
//   <folder>       any other argument is taken as the folder that holds psvr2_toolkit_capi.dll
// Esc during the run stops it early (what was collected so far is still analysed).

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace TargetCalibrator;

internal static class PursuitMode
{
    private const double AmpYaw = 30.0, AmpPitch = 24.0, PeriodYaw = 36.0, PeriodPitch = 27.0;
    private const double WarmUpSeconds = 3.0;   // dot sits still at the start of the path
    private const double SkipSeconds = 4.0;     // first seconds of motion are not analysed (eyes are catching up)
    private const double MaxLagSeconds = 0.35;
    private const double RejectDeg = 4.0;
    private const double Ridge = 20.0;
    private const double NudgeLimit = 8.0;

    // Position on the path after "tau" seconds of path time.
    private static void PathAt(double tau, out double yaw, out double pitch)
    {
        yaw = AmpYaw * Math.Sin(2 * Math.PI * tau / PeriodYaw);
        pitch = AmpPitch * Math.Sin(2 * Math.PI * tau / PeriodPitch + Math.PI / 3);
    }

    // Path time as a function of time since the motion began: a gentle ease-in over the first 4 s, then steady.
    private static double Tau(double motionTime)
    {
        if (motionTime <= 0) return 0;
        return motionTime < 4.0 ? motionTime * motionTime / 8.0 : motionTime - 2.0;
    }

    private struct Sample
    {
        public double T;        // seconds since the motion began
        public double Yaw;      // raw gaze
        public double Pitch;
    }

    public static int Run(string[] args)
    {
        double pre = 10, dist = 3.0, dotDeg = 1.2, duration = 108;
        bool save = true, speak = true;
        string? dllArg = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--nosave") { save = false; continue; }
            if (a == "--nospeech") { speak = false; continue; }
            if (a is "--pre" or "--dist" or "--dot" or "--duration")
            {
                if (i + 1 >= args.Length || !ModeCommon.TryNumber(args[i + 1], out double v))
                {
                    Console.WriteLine($"Missing or bad value after {a}.");
                    return 1;
                }
                i++;
                if (a == "--pre") pre = Math.Max(0, v);
                else if (a == "--dist") dist = Math.Max(0.5, v);
                else if (a == "--dot") dotDeg = Math.Max(0.2, v);
                else duration = Math.Clamp(v, 20, 600);
                continue;
            }
            dllArg = a;
        }

        GazeCorrection corr = ModeCommon.LoadCorrection();
        object? voice = ModeCommon.CreateVoice(speak);

        GazeReader? reader = GazeReader.Open(dllArg, out string readerError);
        if (reader == null)
        {
            Console.WriteLine(readerError);
            return 1;
        }

        DotOverlay? dot = null;
        StreamWriter? log = null;
        var samples = new List<Sample>(20000);
        double motionEnd = 0;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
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
            Console.WriteLine($"A dot will drift around your whole field of view for about {duration:F0} s. Follow it smoothly with your eyes and keep your head still.");
            Console.WriteLine("Do not try to keep up by jumping ahead of it. Blinking is fine. Esc stops early.");
            Console.WriteLine();
            ModeCommon.Say(voice, "Speech is working. Press Enter to start.");
            Console.WriteLine("Press Enter to start, then put the headset on.");
            Console.ReadLine();

            bool running = true;
            Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; running = false; };

            ModeCommon.Say(voice, "Put the headset on. A dot will appear. Follow it with your eyes and keep your head still.");
            var countdown = Stopwatch.StartNew();
            while (running && countdown.Elapsed.TotalSeconds < pre)
            {
                Console.Write($"\rStarting in {Math.Max(0, pre - countdown.Elapsed.TotalSeconds),4:F0} s".PadRight(ModeCommon.LineWidth()));
                Thread.Sleep(100);
            }
            Console.WriteLine();

            PathAt(0, out double y0, out double p0);
            string? problem = dot.MoveTo(y0, p0) ?? dot.Show();
            if (problem != null) Console.WriteLine(problem);

            log = new StreamWriter(Path.Combine(Directory.GetCurrentDirectory(), $"pursuit_log_{stamp}.csv"));
            log.WriteLine("motion_time_s,dot_yaw,dot_pitch,raw_yaw,raw_pitch");

            var clock = Stopwatch.StartNew();
            double lastHud = 0, lastMove = 0, lastValid = -10;
            while (running)
            {
                double now = clock.Elapsed.TotalSeconds;
                double motion = now - WarmUpSeconds;
                if (motion >= duration) break;

                if (!Console.IsInputRedirected)
                {
                    while (Console.KeyAvailable)
                    {
                        if (Console.ReadKey(true).Key == ConsoleKey.Escape) running = false;
                    }
                }

                if (now - lastMove >= 0.016)
                {
                    lastMove = now;
                    PathAt(Tau(motion), out double dy, out double dp);
                    dot.MoveTo(dy, dp);
                }

                bool isNew = reader.Read(8, out GazeStatus s);
                double t = clock.Elapsed.TotalSeconds - WarmUpSeconds;
                if (isNew && s.Wearable.IsGazeDirCombinedValid != 0)
                {
                    Vec3 c = s.Wearable.GazeDirCombinedNorm;
                    double ry = Math.Atan2(c.X, c.Z) * 180.0 / Math.PI;
                    double rp = Math.Asin(Math.Clamp(c.Y, -1f, 1f)) * 180.0 / Math.PI;
                    lastValid = now;
                    if (t >= 0)
                    {
                        samples.Add(new Sample { T = t, Yaw = ry, Pitch = rp });
                        PathAt(Tau(t), out double dy, out double dp);
                        log.WriteLine(string.Join(",", ModeCommon.F(t), ModeCommon.F(dy), ModeCommon.F(dp), ModeCommon.F(ry), ModeCommon.F(rp)));
                    }
                }

                if (now - lastHud >= 0.25)
                {
                    lastHud = now;
                    string line = motion < 0
                        ? $"get ready... {Math.Abs(motion):F0} s"
                        : $"following: {motion,5:F0} / {duration:F0} s   samples {samples.Count}   {(now - lastValid < 0.5 ? "gaze ok" : "NO GAZE")}";
                    Console.Write("\r" + line.PadRight(ModeCommon.LineWidth()));
                }
            }
            motionEnd = Math.Min(duration, clock.Elapsed.TotalSeconds - WarmUpSeconds);
            dot.Hide();
            log.Flush();
            ModeCommon.Say(voice, "Finished. You can take the headset off.");
        }
        finally
        {
            log?.Dispose();
            dot?.Dispose();
            reader.Dispose();
        }

        // ---------------- Analysis ----------------
        Console.WriteLine();
        Console.WriteLine();
        var use = new List<Sample>();
        foreach (Sample sm in samples)
        {
            if (sm.T >= SkipSeconds && sm.T <= motionEnd) use.Add(sm);
        }
        double expected = Math.Max(1, (motionEnd - SkipSeconds) * 120.0);
        Console.WriteLine($"{use.Count} usable gaze samples (about {100.0 * use.Count / expected:F0}% of what the tracker should deliver).");
        if (use.Count < 600)
        {
            Console.WriteLine("Not enough data to fit anything. Nothing was changed.");
            return 1;
        }

        // Base-corrected gaze, once.
        int n = use.Count;
        var by = new double[n];
        var bp = new double[n];
        for (int i = 0; i < n; i++)
        {
            (by[i], bp[i]) = corr.Base(use[i].Yaw, use[i].Pitch);
        }

        // 1) Pursuit lag: the delay (seconds) for which the gaze best matches where the dot was that long ago.
        double bestLag = 0, bestCost = double.MaxValue;
        var sq = new List<double>(n);
        for (int lagMs = 0; lagMs <= (int)(MaxLagSeconds * 1000); lagMs += 10)
        {
            double lag = lagMs / 1000.0;
            sq.Clear();
            for (int i = 0; i < n; i++)
            {
                PathAt(Tau(use[i].T - lag), out double dy, out double dp);
                double ey = dy - by[i], ep = dp - bp[i];
                sq.Add(ey * ey + ep * ep);
            }
            double cost = ModeCommon.Median(sq);
            if (cost < bestCost)
            {
                bestCost = cost;
                bestLag = lag;
            }
        }
        Console.WriteLine($"Estimated delay of your eyes behind the dot: {bestLag * 1000:F0} ms.");

        // 2) Joint ridge least squares for the 16 nudges per axis.
        const int K = GazeCorrection.Rows * GazeCorrection.Cols;
        var A = new double[K, K];
        var bY = new double[K];
        var bP = new double[K];
        var cover = new double[K];
        var w = new double[K];
        var tgtY = new double[n];
        var tgtP = new double[n];
        var keep = new bool[n];
        int kept = 0, rejected = 0;
        for (int i = 0; i < n; i++)
        {
            PathAt(Tau(use[i].T - bestLag), out tgtY[i], out tgtP[i]);
            double dy = tgtY[i] - by[i], dp = tgtP[i] - bp[i];
            if (Math.Sqrt(dy * dy + dp * dp) > RejectDeg)
            {
                rejected++;
                continue;
            }
            keep[i] = true;
            kept++;
            corr.Weights(by[i], bp[i], w);
            for (int a = 0; a < K; a++)
            {
                if (w[a] == 0) continue;
                cover[a] += w[a];
                bY[a] += w[a] * dy;
                bP[a] += w[a] * dp;
                for (int b = 0; b < K; b++) A[a, b] += w[a] * w[b];
            }
        }
        Console.WriteLine($"{kept} samples used, {rejected} rejected as more than {RejectDeg:F0} degrees from the dot (blinks, glances away).");
        if (kept < 500)
        {
            Console.WriteLine("Too few samples remained. Nothing was changed.");
            return 1;
        }
        for (int a = 0; a < K; a++) A[a, a] += Ridge;

        double[]? nudgeY = SolveSystem(A, bY);
        double[]? nudgeP = SolveSystem(A, bP);
        if (nudgeY == null || nudgeP == null)
        {
            Console.WriteLine("The fit failed numerically. Nothing was changed.");
            return 1;
        }
        for (int a = 0; a < K; a++)
        {
            nudgeY[a] = Math.Clamp(nudgeY[a], -NudgeLimit, NudgeLimit);
            nudgeP[a] = Math.Clamp(nudgeP[a], -NudgeLimit, NudgeLimit);
        }

        // 3) Error before (with the nudges currently in the file) and after (with the new ones).
        double bYs = 0, bPs = 0, aYs = 0, aPs = 0;
        for (int i = 0; i < n; i++)
        {
            if (!keep[i]) continue;
            (double cy, double cp) = corr.Apply(use[i].Yaw, use[i].Pitch);
            bYs += (tgtY[i] - cy) * (tgtY[i] - cy);
            bPs += (tgtP[i] - cp) * (tgtP[i] - cp);
            corr.Weights(by[i], bp[i], w);
            double ny = 0, np = 0;
            for (int a = 0; a < K; a++)
            {
                ny += w[a] * nudgeY[a];
                np += w[a] * nudgeP[a];
            }
            aYs += (tgtY[i] - by[i] - ny) * (tgtY[i] - by[i] - ny);
            aPs += (tgtP[i] - bp[i] - np) * (tgtP[i] - bp[i] - np);
        }
        Console.WriteLine();
        Console.WriteLine($"Error against the dot, rms:  before  yaw {Math.Sqrt(bYs / kept):F2} deg, pitch {Math.Sqrt(bPs / kept):F2} deg");
        Console.WriteLine($"                             after   yaw {Math.Sqrt(aYs / kept):F2} deg, pitch {Math.Sqrt(aPs / kept):F2} deg   (measured on the same data, so a little optimistic)");
        Console.WriteLine();
        Console.WriteLine("New zone nudges (yaw, pitch) in degrees, and how much data each zone got (rows top to bottom, columns left to right as you see them):");
        for (int r = 0; r < GazeCorrection.Rows; r++)
        {
            string line1 = "  ";
            string line2 = "  ";
            for (int c = 0; c < GazeCorrection.Cols; c++)
            {
                int idx = r * GazeCorrection.Cols + c;
                line1 += $"({nudgeY[idx],5:+0.0;-0.0;0.0},{nudgeP[idx],5:+0.0;-0.0;0.0})  ";
                line2 += $"  data {cover[idx],5:F0}    ";
            }
            Console.WriteLine(line1);
            Console.WriteLine(line2);
        }
        Console.WriteLine("A zone with little data keeps a nudge near zero. The path is a loop, so the corners are covered least.");

        if (!save)
        {
            Console.WriteLine("--nosave given: nothing was saved.");
            return 0;
        }

        Console.WriteLine();
        Console.Write("Save these zone nudges into the calibration file? (y = save, anything else = discard): ");
        string? answer = Console.ReadLine();
        if (answer != null && answer.Trim().ToLowerInvariant().StartsWith("y"))
        {
            for (int a = 0; a < K; a++)
            {
                corr.NudgeYaw[a] = nudgeY[a];
                corr.NudgePitch[a] = nudgeP[a];
            }
            var saver = new CalibrationSaver(stamp, "pursuit");
            Console.WriteLine(saver.Save(corr.File)
                ? "Saved (the previous file was copied to PSVR2GazeCalibration_" + stamp + "_before_pursuit.json)."
                : "Saving failed. Nothing was changed.");
        }
        else
        {
            Console.WriteLine("Discarded. The calibration file is unchanged.");
        }
        return 0;
    }

    // Gaussian elimination with partial pivoting. Returns null if the matrix is singular.
    internal static double[]? SolveSystem(double[,] matrix, double[] rhs)
    {
        int n = rhs.Length;
        var m = new double[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++) m[i, j] = matrix[i, j];
            m[i, n] = rhs[i];
        }
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < n; r++)
            {
                if (Math.Abs(m[r, col]) > Math.Abs(m[pivot, col])) pivot = r;
            }
            if (Math.Abs(m[pivot, col]) < 1e-12) return null;
            if (pivot != col)
            {
                for (int j = col; j <= n; j++)
                {
                    double tmp = m[col, j];
                    m[col, j] = m[pivot, j];
                    m[pivot, j] = tmp;
                }
            }
            for (int r = col + 1; r < n; r++)
            {
                double f = m[r, col] / m[col, col];
                if (f == 0) continue;
                for (int j = col; j <= n; j++) m[r, j] -= f * m[col, j];
            }
        }
        var x = new double[n];
        for (int i = n - 1; i >= 0; i--)
        {
            double sum = m[i, n];
            for (int j = i + 1; j < n; j++) sum -= m[i, j] * x[j];
            x[i] = sum / m[i, i];
        }
        return x;
    }
}
