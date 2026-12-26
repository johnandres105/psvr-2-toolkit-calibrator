// FovMode.cs  (run with:  dotnet run -- --fov)
// Measures how much of the headset's view you can actually use.
// The whole view is filled with a flat grey plane. You move your eyes slowly out to the very edge of what you can
// see and trace around that edge, a few times. The program records where the tracker says you looked (with your
// saved correction applied), works out how far out you got in every direction, and checks the 16 zone points
// against that. It also asks SteamVR what field of view the headset reports, for comparison.
//
// Results: a table in the console, fov_samples_<time>.csv, and fov_map_<time>.svg (open the .svg in a browser).
//
// Options (all optional):
//   --pre N        seconds between pressing Enter and the grey plane appearing (default 10)
//   --seconds N    how long you trace the edge (default 60)
//   --dist N       distance of the plane from your head, metres (default 1)
//   --span N       how wide the plane is, degrees (default 150; the plane must reach past the edge of your view)
//   --showdot      also show a small dot where the corrected gaze is (default: off, so you do not chase it)
//   --nospeech     turn the spoken instructions off
//   <folder>       any other argument is taken as the folder that holds psvr2_toolkit_capi.dll
// Esc (console window focused) stops early.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Valve.VR;

namespace TargetCalibrator;

internal static class FovMode
{
    private const int SectorCount = 24;                 // 15 degrees each
    private const double SectorWidthDeg = 360.0 / SectorCount;
    private const int MinSamplesPerSector = 30;

    private struct Sample
    {
        public double T;
        public double Yaw;      // corrected, + = left
        public double Pitch;    // corrected, + = up
        public bool Valid;
    }

    public static int Run(string[] args)
    {
        double pre = 10, seconds = 60, dist = 1.0, span = 150;
        bool showDot = false, speak = true;
        string? dllArg = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--showdot") { showDot = true; continue; }
            if (a == "--nospeech") { speak = false; continue; }
            if (a is "--pre" or "--seconds" or "--dist" or "--span")
            {
                if (i + 1 >= args.Length || !ModeCommon.TryNumber(args[i + 1], out double v))
                {
                    Console.WriteLine($"Missing or bad value after {a}.");
                    return 1;
                }
                i++;
                if (a == "--pre") pre = Math.Max(0, v);
                else if (a == "--seconds") seconds = Math.Clamp(v, 15, 300);
                else if (a == "--dist") dist = Math.Clamp(v, 0.3, 10);
                else span = Math.Clamp(v, 90, 170);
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

        DotOverlay? plane = null;
        DotOverlay? dot = null;
        var samples = new List<Sample>(40000);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

        // Field of view the headset reports (tangents -> degrees), filled in once OpenVR is running.
        double[] reported = new double[8];   // left eye: left, right, up, down; right eye: left, right, up, down
        bool haveReported = false;

        try
        {
            Console.WriteLine($"Driver active: {reader.DriverActive}");

            plane = DotOverlay.Create(dist, span, out string planeError, "gazecalibrator.greyplane", true, DotShape.Plane);
            if (plane == null)
            {
                Console.WriteLine(planeError);
                return 1;
            }
            string? problem = plane.SetSortOrder(0) ?? plane.MoveTo(0, 0);
            if (problem != null) Console.WriteLine(problem);

            if (showDot)
            {
                dot = DotOverlay.Create(dist, 0.8, out string dotError, "gazecalibrator.fovdot", false, DotShape.Dot);
                if (dot == null)
                {
                    Console.WriteLine(dotError);
                    return 1;
                }
                dot.SetSortOrder(10);
            }

            try
            {
                CVRSystem? sys = OpenVR.System;
                if (sys != null)
                {
                    for (int eye = 0; eye < 2; eye++)
                    {
                        float l = 0, r = 0, t = 0, b = 0;
                        sys.GetProjectionRaw(eye == 0 ? EVREye.Eye_Left : EVREye.Eye_Right, ref l, ref r, ref t, ref b);
                        reported[eye * 4 + 0] = Math.Atan(Math.Abs(l)) * 180.0 / Math.PI;
                        reported[eye * 4 + 1] = Math.Atan(Math.Abs(r)) * 180.0 / Math.PI;
                        reported[eye * 4 + 2] = Math.Atan(Math.Abs(t)) * 180.0 / Math.PI;
                        reported[eye * 4 + 3] = Math.Atan(Math.Abs(b)) * 180.0 / Math.PI;
                    }
                    haveReported = reported[0] > 0 && reported[1] > 0;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Could not read the headset's reported field of view: " + ex.Message);
            }

            Console.WriteLine();
            Console.WriteLine($"The whole view will turn grey. Look at the middle first. Then, slowly, move your eyes out to the very edge of what you can see, and trace all the way around that edge.");
            Console.WriteLine($"Go around two or three times over {seconds:F0} s, as far out as you can while still seeing the edge. Keep your head still. Esc stops early.");
            Console.WriteLine();
            ModeCommon.Say(voice, "Speech is working. Press Enter to start.");
            Console.WriteLine("Press Enter to start, then put the headset on.");
            Console.ReadLine();

            bool running = true;
            Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; running = false; };

            ModeCommon.Say(voice, "Put the headset on. The view will turn grey. Look at the middle, then slowly trace the very edge of what you can see, all the way around, two or three times.");
            var countdown = Stopwatch.StartNew();
            while (running && countdown.Elapsed.TotalSeconds < pre)
            {
                Console.Write($"\rStarting in {Math.Max(0, pre - countdown.Elapsed.TotalSeconds),4:F0} s".PadRight(ModeCommon.LineWidth()));
                Thread.Sleep(100);
            }
            Console.WriteLine();

            problem = plane.Show();
            if (problem != null) Console.WriteLine(problem);
            dot?.Show();

            var clock = Stopwatch.StartNew();
            double lastHud = 0, lastValid = -10, lastYaw = 0, lastPitch = 0;
            double maxEcc = 0;
            while (running && clock.Elapsed.TotalSeconds < seconds)
            {
                if (!Console.IsInputRedirected)
                {
                    while (Console.KeyAvailable)
                    {
                        if (Console.ReadKey(true).Key == ConsoleKey.Escape) running = false;
                    }
                }

                bool isNew = reader.Read(8, out GazeStatus s);
                double now = clock.Elapsed.TotalSeconds;
                if (isNew)
                {
                    if (s.Wearable.IsGazeDirCombinedValid != 0)
                    {
                        Vec3 c = s.Wearable.GazeDirCombinedNorm;
                        double ry = Math.Atan2(c.X, c.Z) * 180.0 / Math.PI;
                        double rp = Math.Asin(Math.Clamp(c.Y, -1f, 1f)) * 180.0 / Math.PI;
                        (double cy, double cp) = corr.Apply(ry, rp);
                        samples.Add(new Sample { T = now, Yaw = cy, Pitch = cp, Valid = true });
                        lastYaw = cy;
                        lastPitch = cp;
                        lastValid = now;
                        maxEcc = Math.Max(maxEcc, Math.Sqrt(cy * cy + cp * cp));
                        dot?.MoveTo(cy, cp);
                    }
                    else
                    {
                        // The driver freezes the last direction when it loses the eyes: remember where, flagged as lost.
                        samples.Add(new Sample { T = now, Yaw = lastYaw, Pitch = lastPitch, Valid = false });
                    }
                }

                if (now - lastHud >= 0.25)
                {
                    lastHud = now;
                    string line = $"tracing: {now,5:F0} / {seconds:F0} s   samples {samples.Count}   farthest so far {maxEcc,4:F0} deg   {(now - lastValid < 0.5 ? "gaze ok" : "NO GAZE")}";
                    Console.Write("\r" + line.PadRight(ModeCommon.LineWidth()));
                }
            }
            plane.Hide();
            dot?.Hide();
            ModeCommon.Say(voice, "Finished. You can take the headset off.");
        }
        finally
        {
            dot?.Dispose();
            plane?.Dispose();
            reader.Dispose();
        }

        Console.WriteLine();
        Console.WriteLine();
        int validCount = 0;
        foreach (Sample sm in samples) if (sm.Valid) validCount++;
        Console.WriteLine($"{samples.Count} samples, {validCount} with valid gaze ({(samples.Count > 0 ? 100.0 * validCount / samples.Count : 0):F0}%).");
        if (validCount < 500)
        {
            Console.WriteLine("Not enough valid gaze data to measure anything.");
            return 1;
        }

        // Samples to disk.
        string csvPath = Path.Combine(Directory.GetCurrentDirectory(), $"fov_samples_{stamp}.csv");
        using (var w = new StreamWriter(csvPath))
        {
            w.WriteLine("time_s,corrected_yaw,corrected_pitch,valid");
            foreach (Sample sm in samples)
            {
                w.WriteLine(string.Join(",", ModeCommon.F(sm.T), ModeCommon.F(sm.Yaw), ModeCommon.F(sm.Pitch), sm.Valid ? "1" : "0"));
            }
        }

        // ---------------- Sectors ----------------
        // View angle: 0 = right, 90 = up, 180 = left, 270 = down (yaw + is left, so x_view = -yaw).
        var ecc = new List<double>[SectorCount];
        var lost = new int[SectorCount];
        var total = new int[SectorCount];
        for (int k = 0; k < SectorCount; k++) ecc[k] = new List<double>();
        foreach (Sample sm in samples)
        {
            double e = Math.Sqrt(sm.Yaw * sm.Yaw + sm.Pitch * sm.Pitch);
            if (e < 8.0) continue;   // too close to the middle to say which direction it is
            int k = SectorOf(sm.Yaw, sm.Pitch);
            total[k]++;
            if (sm.Valid) ecc[k].Add(e);
            else lost[k]++;
        }

        var radius = new double[SectorCount];        // robust edge: 95th percentile of eccentricity
        var maxRadius = new double[SectorCount];
        var covered = new bool[SectorCount];
        for (int k = 0; k < SectorCount; k++)
        {
            if (ecc[k].Count < MinSamplesPerSector) continue;
            ecc[k].Sort();
            radius[k] = ecc[k][(int)Math.Min(ecc[k].Count - 1, Math.Floor(0.95 * ecc[k].Count))];
            maxRadius[k] = ecc[k][ecc[k].Count - 1];
            covered[k] = true;
        }

        Console.WriteLine();
        Console.WriteLine("How far out your corrected gaze got, by direction (as you see it: 0 = right, 90 = up, 180 = left, 270 = down).");
        Console.WriteLine("  edge = the distance reached by the farthest 5% of samples; lost = share of samples where the tracker lost your eyes.");
        Console.WriteLine("  direction   edge (deg)   farthest   samples   lost");
        for (int k = 0; k < SectorCount; k++)
        {
            double centre = (k + 0.5) * SectorWidthDeg;
            string label = $"  {centre,6:F0}      ";
            if (!covered[k])
            {
                Console.WriteLine(label + $"   no data  (only {ecc[k].Count} samples)");
                continue;
            }
            double lostShare = total[k] > 0 ? 100.0 * lost[k] / total[k] : 0;
            Console.WriteLine(label + $"{radius[k],8:F1}   {maxRadius[k],8:F1}   {total[k],7}   {lostShare,3:F0}%");
        }

        // Axis extents from the corrected coordinates themselves.
        var yawList = new List<double>();
        var pitchList = new List<double>();
        foreach (Sample sm in samples)
        {
            if (!sm.Valid) continue;
            yawList.Add(sm.Yaw);
            pitchList.Add(sm.Pitch);
        }
        yawList.Sort();
        pitchList.Sort();
        double left = Pct(yawList, 0.99), right = -Pct(yawList, 0.01);
        double up = Pct(pitchList, 0.99), down = -Pct(pitchList, 0.01);
        Console.WriteLine();
        Console.WriteLine($"Reach (99th percentile): left {left:F1} deg, right {right:F1} deg, up {up:F1} deg, down {down:F1} deg");
        Console.WriteLine($"  that is about {left + right:F0} deg wide and {up + down:F0} deg tall.");
        if (haveReported)
        {
            Console.WriteLine($"Headset-reported field of view (SteamVR, per eye, rendered area; usually larger than what you can see through the lenses):");
            Console.WriteLine($"  left eye : {reported[0]:F0} left, {reported[1]:F0} right, {reported[2]:F0} up, {reported[3]:F0} down");
            Console.WriteLine($"  right eye: {reported[4]:F0} left, {reported[5]:F0} right, {reported[6]:F0} up, {reported[7]:F0} down");
        }

        // ---------------- The 16 zone points ----------------
        Console.WriteLine();
        Console.WriteLine("The 16 zone points against your reach (margin = how far inside your traced edge the point sits; negative = outside it):");
        var knotLines = new List<string>();
        for (int row = 0; row < GazeCorrection.Rows; row++)
        {
            for (int col = 0; col < GazeCorrection.Cols; col++)
            {
                double ky = corr.KnotYaw(col), kp = corr.KnotPitch(row);
                double ke = Math.Sqrt(ky * ky + kp * kp);
                int k = SectorOf(ky, kp);
                string text;
                if (!covered[k]) text = "no data in that direction";
                else
                {
                    double margin = radius[k] - ke;
                    text = margin >= 0 ? $"inside, margin {margin:F1} deg" : $"OUTSIDE by {-margin:F1} deg";
                }
                string line = $"  r{row + 1}c{col + 1}  (yaw {ky,4:F0}, pitch {kp,4:F0}):  {text}";
                knotLines.Add(line);
                Console.WriteLine(line);
            }
        }

        string svgPath = Path.Combine(Directory.GetCurrentDirectory(), $"fov_map_{stamp}.svg");
        File.WriteAllText(svgPath, BuildSvg(samples, radius, covered, corr, haveReported ? reported : null));
        Console.WriteLine();
        Console.WriteLine($"Picture (open in a browser): {svgPath}");
        Console.WriteLine($"Samples: {csvPath}");
        return 0;
    }

    private static int SectorOf(double yaw, double pitch)
    {
        double angle = Math.Atan2(pitch, -yaw) * 180.0 / Math.PI;   // 0 = right, 90 = up
        if (angle < 0) angle += 360.0;
        int k = (int)Math.Floor(angle / SectorWidthDeg);
        return Math.Clamp(k, 0, SectorCount - 1);
    }

    private static double Pct(List<double> sorted, double fraction)
    {
        if (sorted.Count == 0) return 0;
        int i = (int)Math.Clamp(Math.Floor(fraction * sorted.Count), 0, sorted.Count - 1);
        return sorted[i];
    }

    private static string N(double v) => v.ToString("F1", CultureInfo.InvariantCulture);

    // A picture in degrees: x to the right as you see it, y up. 1 degree = 8 pixels.
    private static string BuildSvg(List<Sample> samples, double[] radius, bool[] covered, GazeCorrection corr, double[]? reported)
    {
        const double S = 8.0;
        const double HalfW = 80, HalfH = 60;
        double W = 2 * HalfW * S, H = 2 * HalfH * S, cx = HalfW * S, cy = HalfH * S;
        double X(double yaw) => cx - yaw * S;
        double Y(double pitch) => cy - pitch * S;

        var sb = new StringBuilder();
        sb.AppendLine($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{W:F0}\" height=\"{H:F0}\" viewBox=\"0 0 {W:F0} {H:F0}\" font-family=\"Segoe UI, Arial, sans-serif\">");
        sb.AppendLine($"<rect width=\"{W:F0}\" height=\"{H:F0}\" fill=\"#1b1b1f\"/>");
        for (int d = 10; d <= 70; d += 10)
        {
            sb.AppendLine($"<circle cx=\"{N(cx)}\" cy=\"{N(cy)}\" r=\"{N(d * S)}\" fill=\"none\" stroke=\"#3a3a44\" stroke-width=\"1\" stroke-dasharray=\"4 4\"/>");
            sb.AppendLine($"<text x=\"{N(cx + d * S + 3)}\" y=\"{N(cy - 3)}\" fill=\"#777\" font-size=\"11\">{d}</text>");
        }
        sb.AppendLine($"<line x1=\"0\" y1=\"{N(cy)}\" x2=\"{W:F0}\" y2=\"{N(cy)}\" stroke=\"#3a3a44\"/>");
        sb.AppendLine($"<line x1=\"{N(cx)}\" y1=\"0\" x2=\"{N(cx)}\" y2=\"{H:F0}\" stroke=\"#3a3a44\"/>");

        // Samples (every 3rd valid one).
        int n = 0;
        foreach (Sample sm in samples)
        {
            if (!sm.Valid) continue;
            if (n++ % 3 != 0) continue;
            sb.AppendLine($"<circle cx=\"{N(X(sm.Yaw))}\" cy=\"{N(Y(sm.Pitch))}\" r=\"1.6\" fill=\"#5ec8ff\" fill-opacity=\"0.35\"/>");
        }

        // Traced edge.
        var pts = new List<string>();
        for (int k = 0; k < SectorCount; k++)
        {
            if (!covered[k]) continue;
            double a = (k + 0.5) * SectorWidthDeg * Math.PI / 180.0;
            double vx = radius[k] * Math.Cos(a), vy = radius[k] * Math.Sin(a);   // view x right, y up
            pts.Add($"{N(cx + vx * S)},{N(cy - vy * S)}");
        }
        if (pts.Count >= 3)
        {
            sb.AppendLine($"<polygon points=\"{string.Join(" ", pts)}\" fill=\"#ffd24a\" fill-opacity=\"0.12\" stroke=\"#ffd24a\" stroke-width=\"2.5\"/>");
        }

        // Headset-reported field of view (each eye's rectangle, drawn about the same centre; IPD ignored).
        if (reported != null)
        {
            for (int eye = 0; eye < 2; eye++)
            {
                double l = reported[eye * 4 + 0], r = reported[eye * 4 + 1], u = reported[eye * 4 + 2], d = reported[eye * 4 + 3];
                string colour = eye == 0 ? "#ff7ab0" : "#9cff7a";
                sb.AppendLine($"<rect x=\"{N(cx - l * S)}\" y=\"{N(cy - u * S)}\" width=\"{N((l + r) * S)}\" height=\"{N((u + d) * S)}\" fill=\"none\" stroke=\"{colour}\" stroke-width=\"1.5\" stroke-dasharray=\"8 5\"/>");
            }
        }

        // The 16 zone points.
        for (int row = 0; row < GazeCorrection.Rows; row++)
        {
            for (int col = 0; col < GazeCorrection.Cols; col++)
            {
                double ky = corr.KnotYaw(col), kp = corr.KnotPitch(row);
                sb.AppendLine($"<path d=\"M{N(X(ky) - 6)},{N(Y(kp))} h12 M{N(X(ky))},{N(Y(kp) - 6)} v12\" stroke=\"#ffffff\" stroke-width=\"2\"/>");
                sb.AppendLine($"<text x=\"{N(X(ky) + 8)}\" y=\"{N(Y(kp) - 8)}\" fill=\"#ffffff\" font-size=\"12\">r{row + 1}c{col + 1}</text>");
            }
        }

        sb.AppendLine("<text x=\"12\" y=\"22\" fill=\"#eee\" font-size=\"15\">Blue = your corrected gaze while tracing the edge. Yellow = the edge you reached (95th percentile per 15 degrees). White crosses = the 16 zone points.</text>");
        if (reported != null)
        {
            sb.AppendLine("<text x=\"12\" y=\"42\" fill=\"#eee\" font-size=\"15\">Dashed pink / green = headset-reported field of view, left / right eye (rendered area, usually larger than what the lenses show).</text>");
        }
        sb.AppendLine("<text x=\"12\" y=\"" + N(H - 12) + "\" fill=\"#999\" font-size=\"12\">Rings every 10 degrees. Left in the picture = left as you see it.</text>");
        sb.AppendLine("</svg>");
        return sb.ToString();
    }
}
