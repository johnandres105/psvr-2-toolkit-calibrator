// AlignMode.cs  (run with:  dotnet run -- --align)
// Targets appear one at a time at random places inside the area your eyes can actually reach (by default 48 of them,
// spread evenly with a minimum spacing), with a different shape each time (dot, bullseye).
// A hollow gaze ring is ALWAYS visible and follows where the corrected tracker thinks you are looking. While you hold
// your eyes steady on the target the ring shrinks, like the aiming reticle in an archery game; move your eyes and it
// springs open again. When the ring has fully closed the program measures where your eyes really were and moves the
// correction so the ring lands on the target. You can then trim it, and accept:
//
//   Arrow keys    move the ring (0.1 degree per press; hold Shift for 0.5, Ctrl for 0.02)
//   Space/Enter   accept this target and go to the next one (only once it has been measured)
//   S             skip this target without measuring it
//   R             measure this target again
//   Backspace     go back one target
//   T             change the target's shape
//   Esc           stop early (what you finished so far is still used)
//
// While you work, the ring uses quick local changes so you can see it land. At the end the program takes every accepted
// point and fits all 16 zone nudges at once (so no point is spoiled by the ones after it), reports the error with the
// old calibration, after the fit, and after the fit measured on points that were left out of it, and asks whether to save.
// Keep your eyes on the TARGET, not on the ring. The console window must have focus for the keys to work.
//
// Options (all optional):
//   --points N     number of random targets (default 48)
//   --yawreach N   half-width of the target area, degrees (default 36)
//   --up N         how far up the target area reaches, degrees (default 31)
//   --down N       how far down the target area reaches, degrees (default 27)
//   --minsep N     smallest distance between two targets, degrees (default 5.5)
//   --grid         use the 16 zone points (shuffled) instead of random points
//   --pre N        seconds between pressing Enter and the first target (default 10)
//   --dist N       distance of the targets from your head, metres (default 3)
//   --target N     size of the target, degrees (default 1.0)
//   --ringmax N    ring diameter when you are not steady, degrees (default 4.0)
//   --ringmin N    ring diameter when fully closed, degrees (default 1.6)
//   --hold N       seconds of steady gaze needed to close the ring and measure (default 1.5)
//   --radius N     how far your gaze may wander and still count as steady, degrees (default 0.9)
//   --auto N       accept automatically N seconds after the measurement if you press no key (default: off)
//   --autosave     save at the end without asking (a backup is always made first)
//   --nosave       never save
//   --nospeech     turn the spoken instructions off
//   --nobeep       turn the beep after each measurement off
//   <folder>       any other argument is taken as the folder that holds psvr2_toolkit_capi.dll

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace TargetCalibrator;

internal static class AlignMode
{
    private const double MaxNudgeDeg = 8.0;
    private const double MaxLiveErrorDeg = 6.0;
    private const int MinPointsToFit = 12;
    private const double Ridge = 0.5;
    private static readonly DotShape[] TargetShapes = { DotShape.Dot, DotShape.Bullseye };

    private sealed class PointRec
    {
        public double TargetYaw, TargetPitch;
        public double BaseYaw, BasePitch;     // straight-line-corrected reading (median of the hold)
        public double NeedYaw, NeedPitch;     // what the zone nudges must add here so the result is where the user accepted it
        public int Samples;
    }

    public static int Run(string[] args)
    {
        int points = 48;
        double yawReach = 36, upReach = 31, downReach = 27, minSep = 5.5;
        double pre = 10, dist = 3.0, targetDeg = 1.0, ringMax = 4.0, ringMin = 1.6, hold = 1.5, radius = 0.9, autoAccept = 0;
        bool grid = false, autoSave = false, noSave = false, speak = true, beep = true;
        string? dllArg = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--grid") { grid = true; continue; }
            if (a == "--autosave") { autoSave = true; continue; }
            if (a == "--nosave") { noSave = true; continue; }
            if (a == "--nospeech") { speak = false; continue; }
            if (a == "--nobeep") { beep = false; continue; }

            bool takesValue = a is "--points" or "--yawreach" or "--up" or "--down" or "--minsep" or "--pre" or "--dist"
                or "--target" or "--ringmax" or "--ringmin" or "--hold" or "--radius" or "--auto";
            if (!takesValue)
            {
                dllArg = a;
                continue;
            }
            if (i + 1 >= args.Length || !ModeCommon.TryNumber(args[i + 1], out double v))
            {
                Console.WriteLine($"Missing or bad value after {a}.");
                return 1;
            }
            i++;
            switch (a)
            {
                case "--points": points = (int)Math.Clamp(v, 12, 200); break;
                case "--yawreach": yawReach = Math.Clamp(v, 10, 60); break;
                case "--up": upReach = Math.Clamp(v, 5, 55); break;
                case "--down": downReach = Math.Clamp(v, 5, 55); break;
                case "--minsep": minSep = Math.Clamp(v, 1, 20); break;
                case "--pre": pre = Math.Max(0, v); break;
                case "--dist": dist = Math.Max(0.5, v); break;
                case "--target": targetDeg = Math.Max(0.2, v); break;
                case "--ringmax": ringMax = Math.Max(0.5, v); break;
                case "--ringmin": ringMin = Math.Max(0.3, v); break;
                case "--hold": hold = Math.Max(0.5, v); break;
                case "--radius": radius = Math.Max(0.2, v); break;
                default: autoAccept = Math.Max(0, v); break;
            }
        }
        if (ringMin >= ringMax)
        {
            Console.WriteLine("--ringmin must be smaller than --ringmax.");
            return 1;
        }

        GazeCorrection corr = ModeCommon.LoadCorrection();
        object? voice = ModeCommon.CreateVoice(speak);

        const int K = GazeCorrection.Rows * GazeCorrection.Cols;
        double[] oldNudgeYaw = (double[])corr.NudgeYaw.Clone();
        double[] oldNudgePitch = (double[])corr.NudgePitch.Clone();

        // ----- Targets -----
        var rng = new Random();
        var targets = new List<(double Yaw, double Pitch)>();
        if (grid)
        {
            for (int r = 0; r < GazeCorrection.Rows; r++)
            {
                for (int c = 0; c < GazeCorrection.Cols; c++) targets.Add((corr.KnotYaw(c), corr.KnotPitch(r)));
            }
            for (int k = targets.Count - 1; k > 0; k--)
            {
                int j = rng.Next(k + 1);
                (targets[k], targets[j]) = (targets[j], targets[k]);
            }
        }
        else
        {
            double sep = minSep;
            int tries = 0;
            double span = Math.Max(upReach, downReach);
            while (targets.Count < points)
            {
                double ty = (rng.NextDouble() * 2 - 1) * yawReach;
                double tp = (rng.NextDouble() * 2 - 1) * span;
                double b = tp >= 0 ? upReach : downReach;
                bool ok = (ty / yawReach) * (ty / yawReach) + (tp / b) * (tp / b) <= 1.0;
                if (ok)
                {
                    foreach ((double Yaw, double Pitch) q in targets)
                    {
                        double dy = q.Yaw - ty, dp = q.Pitch - tp;
                        if (dy * dy + dp * dp < sep * sep)
                        {
                            ok = false;
                            break;
                        }
                    }
                }
                if (ok)
                {
                    targets.Add((ty, tp));
                    tries = 0;
                }
                else if (++tries > 4000)
                {
                    sep *= 0.9;
                    tries = 0;
                }
            }
        }
        int total = targets.Count;
        var recs = new PointRec?[total];

        GazeReader? reader = GazeReader.Open(dllArg, out string readerError);
        if (reader == null)
        {
            Console.WriteLine(readerError);
            return 1;
        }

        DotOverlay? targetOverlay = null;
        DotOverlay? ringOverlay = null;
        StreamWriter? log = null;
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        int pos = 0;
        try
        {
            Console.WriteLine($"Driver active: {reader.DriverActive}");

            targetOverlay = DotOverlay.Create(dist, targetDeg, out string overlayError);
            if (targetOverlay == null)
            {
                Console.WriteLine(overlayError);
                return 1;
            }
            ringOverlay = DotOverlay.Create(dist, ringMax, out string ringError, "gazecalibrator.ring", false, DotShape.Ring);
            if (ringOverlay == null)
            {
                Console.WriteLine(ringError);
                return 1;
            }
            DotOverlay tg = targetOverlay;
            DotOverlay rg = ringOverlay;
            rg.SetSortOrder(10);

            Console.WriteLine();
            Console.WriteLine(grid
                ? $"{total} targets at the 16 zone points. Hold your eyes steady on each target until the ring closes ({hold:F1} s)."
                : $"{total} random targets inside +/-{yawReach:F0} deg sideways, {upReach:F0} up, {downReach:F0} down. Hold your eyes steady on each until the ring closes ({hold:F1} s).");
            Console.WriteLine("Arrow keys move the ring (Shift = bigger steps, Ctrl = smaller). Space = next target. R = measure again. Backspace = back. T = change shape. Esc = stop early.");
            Console.WriteLine("Keep your eyes on the TARGET, not on the ring.");
            Console.WriteLine();
            ModeCommon.Say(voice, "Speech is working. Press Enter to start.");
            Console.WriteLine("Press Enter to start, then put the headset on. Keep the console window in front so the keys work.");
            Console.ReadLine();

            bool running = true;
            Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; running = false; };

            ModeCommon.Say(voice, "Put the headset on. Look at each target and hold steady. The ring shrinks while you hold.");
            var countdown = Stopwatch.StartNew();
            while (running && countdown.Elapsed.TotalSeconds < pre)
            {
                Console.Write($"\rStarting in {Math.Max(0, pre - countdown.Elapsed.TotalSeconds),4:F0} s".PadRight(ModeCommon.LineWidth()));
                Thread.Sleep(100);
            }
            Console.WriteLine();

            // ----- State -----
            var clock = Stopwatch.StartNew();
            string logPath = Path.Combine(Directory.GetCurrentDirectory(), $"align_log_{stamp}.csv");
            log = new StreamWriter(logPath);
            log.WriteLine("time_s,order_pos,target_yaw,target_pitch,shape,measured,hold_samples,raw_yaw,raw_pitch," +
                          "err_before_yaw,err_before_pitch,trim_steps,trim_yaw,trim_pitch,need_yaw,need_pitch");
            Console.WriteLine($"Logging to {logPath}");

            int shapeOffset = 0;
            bool hintGiven = false;

            bool measured = false;
            int trims = 0;
            double trimYaw = 0, trimPitch = 0;
            double measuredAt = -1;
            int measSamples = 0;
            double measRawYaw = 0, measRawPitch = 0, measBaseYaw = 0, measBasePitch = 0, errBeforeYaw = 0, errBeforePitch = 0;

            double holdStart = -1, anchorYaw = 0, anchorPitch = 0, lastValid = -10;
            var holdYaw = new List<double>();
            var holdPitch = new List<double>();

            double ringDiam = ringMax;
            double lastRingSize = 0, lastRingMove = 0, lastHud = 0, lastLoop = 0, lastSample = 0;

            var recentYaw = new double[3];
            var recentPitch = new double[3];
            int recentCount = 0, recentPos = 0;
            double dispYaw = 0, dispPitch = 0;
            bool haveGaze = false;

            void ClearHold()
            {
                holdStart = -1;
                holdYaw.Clear();
                holdPitch.Clear();
            }

            void StartTarget(int p)
            {
                DotShape shape = TargetShapes[(p + shapeOffset) % TargetShapes.Length];
                string? problem = tg.SetShape(shape) ?? tg.MoveTo(targets[p].Yaw, targets[p].Pitch) ?? tg.Show();
                if (problem != null) Console.WriteLine("\n" + problem);
                rg.MoveTo(0, 0);
                rg.Show();
                measured = false;
                trims = 0;
                trimYaw = 0;
                trimPitch = 0;
                measuredAt = -1;
                ClearHold();
                ringDiam = ringMax;
                rg.SetDiameter(ringDiam);
            }

            void MeasureNow(double nowSeconds)
            {
                double rawY = ModeCommon.Median(holdYaw), rawP = ModeCommon.Median(holdPitch);
                (double baseY, double baseP) = corr.Base(rawY, rawP);
                (double corrY, double corrP) = corr.Apply(rawY, rawP);
                double tY = targets[pos].Yaw, tP = targets[pos].Pitch;

                if (corr.HitAt(baseY, baseP, tY, tP, MaxNudgeDeg, MaxLiveErrorDeg))
                {
                    measSamples = holdYaw.Count;
                    measRawYaw = rawY;
                    measRawPitch = rawP;
                    measBaseYaw = baseY;
                    measBasePitch = baseP;
                    errBeforeYaw = corrY - tY;
                    errBeforePitch = corrP - tP;
                    measured = true;
                    measuredAt = nowSeconds;
                    ModeCommon.Beep(beep, 900, 80);
                    if (!hintGiven)
                    {
                        hintGiven = true;
                        ModeCommon.Say(voice, "Measured. Use the arrow keys to move the ring onto the target, then press space.");
                    }
                }
                else
                {
                    Console.WriteLine($"\nThe reading was more than {MaxLiveErrorDeg:F0} degrees from this target, so it was not used. Look again.");
                    ClearHold();
                }
            }

            // Moves the ring right / up by this many degrees. Yaw + = left, so right = minus.
            void AdjustBy(double rightDeg, double upDeg, double nowSeconds)
            {
                if (!measured) return;
                corr.ShiftAt(measBaseYaw, measBasePitch, -rightDeg, upDeg, MaxNudgeDeg);
                trimYaw += -rightDeg;
                trimPitch += upDeg;
                trims++;
                measuredAt = nowSeconds;
            }

            void Accept(double nowSeconds)
            {
                double tY = targets[pos].Yaw, tP = targets[pos].Pitch;
                DotShape shape = TargetShapes[(pos + shapeOffset) % TargetShapes.Length];
                double needY = 0, needP = 0;
                if (measured)
                {
                    needY = (tY - measBaseYaw) + trimYaw;
                    needP = (tP - measBasePitch) + trimPitch;
                    recs[pos] = new PointRec
                    {
                        TargetYaw = tY,
                        TargetPitch = tP,
                        BaseYaw = measBaseYaw,
                        BasePitch = measBasePitch,
                        NeedYaw = needY,
                        NeedPitch = needP,
                        Samples = measSamples,
                    };
                }
                else
                {
                    recs[pos] = null;
                }
                log?.WriteLine(string.Join(",",
                    ModeCommon.F(nowSeconds), ModeCommon.I(pos + 1), ModeCommon.F(tY), ModeCommon.F(tP), shape.ToString(),
                    measured ? "1" : "0", ModeCommon.I(measSamples), ModeCommon.F(measRawYaw), ModeCommon.F(measRawPitch),
                    ModeCommon.F(errBeforeYaw), ModeCommon.F(errBeforePitch), ModeCommon.I(trims),
                    ModeCommon.F(trimYaw), ModeCommon.F(trimPitch), ModeCommon.F(needY), ModeCommon.F(needP)));
                log?.Flush();

                measSamples = 0;
                measRawYaw = measRawPitch = measBaseYaw = measBasePitch = errBeforeYaw = errBeforePitch = 0;
                pos++;
                if (pos >= total)
                {
                    running = false;
                    return;
                }
                StartTarget(pos);
            }

            StartTarget(0);

            while (running)
            {
                // ----- Keys -----
                if (!Console.IsInputRedirected)
                {
                    while (Console.KeyAvailable)
                    {
                        ConsoleKeyInfo key = Console.ReadKey(true);
                        double nowKey = clock.Elapsed.TotalSeconds;
                        double step = (key.Modifiers & ConsoleModifiers.Shift) != 0 ? 0.5
                                    : (key.Modifiers & ConsoleModifiers.Control) != 0 ? 0.02 : 0.1;
                        switch (key.Key)
                        {
                            case ConsoleKey.Escape: running = false; break;
                            case ConsoleKey.RightArrow: AdjustBy(step, 0, nowKey); break;
                            case ConsoleKey.LeftArrow: AdjustBy(-step, 0, nowKey); break;
                            case ConsoleKey.UpArrow: AdjustBy(0, step, nowKey); break;
                            case ConsoleKey.DownArrow: AdjustBy(0, -step, nowKey); break;
                            case ConsoleKey.Spacebar:
                            case ConsoleKey.Enter:
                                if (measured) Accept(nowKey);
                                else Console.WriteLine("\nNot measured yet: hold steady until the ring closes. (S skips this target.)");
                                break;
                            case ConsoleKey.S:
                                Accept(nowKey);   // not measured: the target is skipped and not used
                                break;
                            case ConsoleKey.R:
                                measured = false;
                                trims = 0;
                                trimYaw = 0;
                                trimPitch = 0;
                                measuredAt = -1;
                                ClearHold();
                                break;
                            case ConsoleKey.Backspace:
                                pos = Math.Max(0, pos - 1);
                                recs[pos] = null;
                                StartTarget(pos);
                                break;
                            case ConsoleKey.T:
                                shapeOffset++;
                                tg.SetShape(TargetShapes[(pos + shapeOffset) % TargetShapes.Length]);
                                break;
                        }
                        if (!running) break;
                    }
                }
                if (!running) break;

                bool isNew = reader.Read(8, out GazeStatus s);
                double now = clock.Elapsed.TotalSeconds;
                double dt = Math.Min(0.1, now - lastLoop);
                lastLoop = now;

                // ----- Gaze -----
                if (isNew && s.Wearable.IsGazeDirCombinedValid != 0)
                {
                    Vec3 c = s.Wearable.GazeDirCombinedNorm;
                    double rawYaw = Math.Atan2(c.X, c.Z) * 180.0 / Math.PI;
                    double rawPitch = Math.Asin(Math.Clamp(c.Y, -1f, 1f)) * 180.0 / Math.PI;

                    // Steady? Compare with a slowly moving anchor; wandering too far (or a gap in the data) starts over.
                    bool restart = holdStart < 0 || now - lastValid > 0.3;
                    if (!restart)
                    {
                        double dYaw = rawYaw - anchorYaw, dPitch = rawPitch - anchorPitch;
                        restart = Math.Sqrt(dYaw * dYaw + dPitch * dPitch) > radius;
                    }
                    if (restart)
                    {
                        holdStart = now;
                        anchorYaw = rawYaw;
                        anchorPitch = rawPitch;
                        holdYaw.Clear();
                        holdPitch.Clear();
                    }
                    else
                    {
                        anchorYaw = 0.98 * anchorYaw + 0.02 * rawYaw;
                        anchorPitch = 0.98 * anchorPitch + 0.02 * rawPitch;
                    }
                    holdYaw.Add(rawYaw);
                    holdPitch.Add(rawPitch);
                    lastValid = now;
                    lastSample = now;

                    // Corrected gaze for the ring (mean of the last three samples).
                    (double cyaw, double cpitch) = corr.Apply(rawYaw, rawPitch);
                    recentYaw[recentPos] = cyaw;
                    recentPitch[recentPos] = cpitch;
                    recentPos = (recentPos + 1) % 3;
                    recentCount = Math.Min(3, recentCount + 1);
                    double sy = 0, sp = 0;
                    for (int q = 0; q < recentCount; q++)
                    {
                        sy += recentYaw[q];
                        sp += recentPitch[q];
                    }
                    dispYaw = sy / recentCount;
                    dispPitch = sp / recentCount;
                    haveGaze = true;

                    if (!measured && holdStart >= 0 && now - holdStart >= hold && holdYaw.Count >= 40) MeasureNow(now);
                }

                // ----- Ring: persistent, follows the corrected gaze, closes while you hold steady -----
                double holdTime = (holdStart >= 0 && now - lastValid < 0.3) ? now - holdStart : 0;
                double frac = Math.Clamp(holdTime / hold, 0.0, 1.0);
                double desired = ringMax + (ringMin - ringMax) * frac;
                ringDiam += (desired - ringDiam) * Math.Min(1.0, dt * (desired > ringDiam ? 10.0 : 30.0));
                if (now - lastRingSize >= 0.033)
                {
                    lastRingSize = now;
                    rg.SetDiameter(ringDiam);
                }
                if (haveGaze && now - lastRingMove >= 0.016)
                {
                    lastRingMove = now;
                    rg.MoveTo(dispYaw, dispPitch);
                }

                if (autoAccept > 0 && measured && measuredAt >= 0 && now - measuredAt >= autoAccept) Accept(now);

                if (running && now - lastHud >= 0.25)
                {
                    lastHud = now;
                    int done = 0;
                    foreach (PointRec? rec in recs) if (rec != null) done++;
                    string line =
                        $"target {pos + 1}/{total} ({targets[pos].Yaw:+0;-0} yaw, {targets[pos].Pitch:+0;-0} pitch, {TargetShapes[(pos + shapeOffset) % TargetShapes.Length]})  " +
                        $"hold {holdTime,3:F1}/{hold:F1} s  ring {ringDiam,3:F1} deg  {(measured ? "MEASURED" : "measuring")}  trims {trims}  accepted {done}  " +
                        (now - lastSample < 0.5 ? "gaze ok" : "NO GAZE");
                    Console.Write("\r" + line.PadRight(ModeCommon.LineWidth()));
                }
            }

            tg.Hide();
            rg.Hide();
            log?.Flush();
            ModeCommon.Say(voice, "Finished. You can take the headset off.");
        }
        finally
        {
            log?.Dispose();
            ringOverlay?.Dispose();
            targetOverlay?.Dispose();
            reader.Dispose();
        }

        // ---------------- Fit all accepted points at once ----------------
        Console.WriteLine();
        Console.WriteLine();
        var list = new List<PointRec>();
        foreach (PointRec? rec in recs) if (rec != null) list.Add(rec);
        Console.WriteLine($"{list.Count} of {Math.Min(pos + 1, total)} targets gave a usable point.");
        if (list.Count < MinPointsToFit)
        {
            Console.WriteLine($"Fewer than {MinPointsToFit} points: nothing was changed.");
            return 1;
        }

        double[] fitYaw = new double[K], fitPitch = new double[K];
        var cover = new double[K];
        Fit(corr, list, null, fitYaw, fitPitch, cover);

        double beforeSelfY = 0, beforeSelfP = 0, strY = 0, strP = 0, afterY = 0, afterP = 0, cvY = 0, cvP = 0;
        var w = new double[K];
        const int Folds = 5;
        var cvYaw = new double[K];
        var cvPitch = new double[K];
        for (int i = 0; i < list.Count; i++)
        {
            PointRec p = list[i];
            corr.Weights(p.BaseYaw, p.BasePitch, w);
            double oy = 0, op = 0, ny = 0, np = 0;
            for (int k = 0; k < K; k++)
            {
                oy += w[k] * oldNudgeYaw[k];
                op += w[k] * oldNudgePitch[k];
                ny += w[k] * fitYaw[k];
                np += w[k] * fitPitch[k];
            }
            strY += p.NeedYaw * p.NeedYaw;
            strP += p.NeedPitch * p.NeedPitch;
            beforeSelfY += (p.NeedYaw - oy) * (p.NeedYaw - oy);
            beforeSelfP += (p.NeedPitch - op) * (p.NeedPitch - op);
            afterY += (p.NeedYaw - ny) * (p.NeedYaw - ny);
            afterP += (p.NeedPitch - np) * (p.NeedPitch - np);
        }
        for (int f = 0; f < Folds; f++)
        {
            Fit(corr, list, f, cvYaw, cvPitch, null, Folds);
            for (int i = f; i < list.Count; i += Folds)
            {
                PointRec p = list[i];
                corr.Weights(p.BaseYaw, p.BasePitch, w);
                double ny = 0, np = 0;
                for (int k = 0; k < K; k++)
                {
                    ny += w[k] * cvYaw[k];
                    np += w[k] * cvPitch[k];
                }
                cvY += (p.NeedYaw - ny) * (p.NeedYaw - ny);
                cvP += (p.NeedPitch - np) * (p.NeedPitch - np);
            }
        }
        int n = list.Count;
        Console.WriteLine("Error of the corrected gaze against the targets (rms, degrees):");
        Console.WriteLine($"  straight-line correction only          yaw {Math.Sqrt(strY / n):F2}   pitch {Math.Sqrt(strP / n):F2}");
        Console.WriteLine($"  with the zone nudges saved before this run   yaw {Math.Sqrt(beforeSelfY / n):F2}   pitch {Math.Sqrt(beforeSelfP / n):F2}");
        Console.WriteLine($"  with the new fit (same points)         yaw {Math.Sqrt(afterY / n):F2}   pitch {Math.Sqrt(afterP / n):F2}   (a little optimistic)");
        Console.WriteLine($"  with the new fit, on points left out   yaw {Math.Sqrt(cvY / n):F2}   pitch {Math.Sqrt(cvP / n):F2}   (the honest number: each point judged by a fit that did not use it)");
        Console.WriteLine();
        Console.WriteLine("New zone nudges (yaw, pitch) in degrees, and how much data each zone got (rows top to bottom, columns left to right as you see them):");
        for (int r = 0; r < GazeCorrection.Rows; r++)
        {
            string line1 = "  ", line2 = "  ";
            for (int c = 0; c < GazeCorrection.Cols; c++)
            {
                int idx = r * GazeCorrection.Cols + c;
                line1 += $"({fitYaw[idx],5:+0.0;-0.0;0.0},{fitPitch[idx],5:+0.0;-0.0;0.0})  ";
                line2 += $"  data {cover[idx],5:F1}    ";
            }
            Console.WriteLine(line1);
            Console.WriteLine(line2);
        }
        Console.WriteLine("A zone with little data keeps a nudge near zero. Corner zones get the least data because targets stay inside the reach you set.");

        if (noSave)
        {
            Console.WriteLine("--nosave given: nothing was saved.");
            return 0;
        }

        bool save = autoSave;
        if (!autoSave)
        {
            Console.WriteLine();
            Console.Write("Save these zone nudges into the calibration file? (y = save, anything else = discard): ");
            string? answer = Console.ReadLine();
            save = answer != null && answer.Trim().ToLowerInvariant().StartsWith("y");
        }
        if (save)
        {
            for (int k = 0; k < K; k++)
            {
                corr.NudgeYaw[k] = fitYaw[k];
                corr.NudgePitch[k] = fitPitch[k];
            }
            var saver = new CalibrationSaver(stamp, "align");
            Console.WriteLine(saver.Save(corr.File)
                ? $"Saved (the previous file was copied to PSVR2GazeCalibration_{stamp}_before_align.json)."
                : "Saving failed. Nothing was changed.");
        }
        else
        {
            Console.WriteLine("Discarded. The calibration file is unchanged.");
        }
        return 0;
    }

    // Ridge least squares for the 16 nudges. Skips every point i where i % folds == skipFold when skipFold is given.
    private static void Fit(GazeCorrection corr, List<PointRec> list, int? skipFold, double[] outYaw, double[] outPitch, double[]? cover, int folds = 5)
    {
        const int K = GazeCorrection.Rows * GazeCorrection.Cols;
        var A = new double[K, K];
        var bY = new double[K];
        var bP = new double[K];
        var w = new double[K];
        var mass = new double[K];
        for (int i = 0; i < list.Count; i++)
        {
            if (skipFold.HasValue && i % folds == skipFold.Value) continue;
            PointRec p = list[i];
            corr.Weights(p.BaseYaw, p.BasePitch, w);
            for (int a = 0; a < K; a++)
            {
                if (w[a] == 0) continue;
                mass[a] += w[a];
                bY[a] += w[a] * p.NeedYaw;
                bP[a] += w[a] * p.NeedPitch;
                for (int b = 0; b < K; b++) A[a, b] += w[a] * w[b];
            }
        }
        for (int a = 0; a < K; a++) A[a, a] += Ridge;
        double[]? sy = PursuitMode.SolveSystem(A, bY);
        double[]? sp = PursuitMode.SolveSystem(A, bP);
        for (int a = 0; a < K; a++)
        {
            outYaw[a] = sy == null ? 0 : Math.Clamp(sy[a], -MaxNudgeDeg, MaxNudgeDeg);
            outPitch[a] = sp == null ? 0 : Math.Clamp(sp[a], -MaxNudgeDeg, MaxNudgeDeg);
            if (cover != null) cover[a] = mass[a];
        }
    }
}
