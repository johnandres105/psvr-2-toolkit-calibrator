// WatchMode.cs  (run with:  dotnet run -- --watch    ;  register with SteamVR:  dotnet run -- --install)
// A small program that stays running while SteamVR is up, fully automatic:
//   * The first time the headset is worn after this program starts (= SteamVR's initial start), and only if the headset is
//     a PS VR2, it waits a few seconds and runs the FULL calibration: 48 random targets spread over the reachable gaze area,
//     shrinking ring, each target accepted automatically once the ring has closed. Everything (straight line and the 16 zone
//     nudges) is fitted from that run's data only; nothing from older calibrations is carried into the fit.
//   * Every later time the headset is taken off and put on again, it runs the SHORT test: 16 targets, one at each zone point.
//     The straight line (offset and gain) is refitted from that run and saved; the zone nudges from the full calibration stay.
//   Every run that passes the sanity checks is saved and is the one in use from then on.
//
//   --watch            the automatic behaviour described above (this is what SteamVR starts)
//   --now              do not wait for the headset: run one FULL calibration straight away (after --wait), then exit. For trying it out.
//   --now --short      the same, but run the 16-dot short test instead
//   --install          register this program with SteamVR so it starts together with SteamVR (run once; run again after moving the folder)
//   --uninstall        remove that registration
//
// Options:
//   --wait N           seconds between "headset on" and the first target (default 5)
//   --hold N           steady-gaze time that closes the ring (default 1.0)
//   --points N         number of targets in the full calibration (default 48)
//   --fit line|full    for the short test only. line (default): refit only the straight-line offset and gain, keep the zone nudges.
//                      full: refit the offset and gain, then refit all 16 zone nudges from the 16 points too.
//   --nosave           run and report but never save
//   --force            do not check that the headset is a PS VR2
//   --nospeech         (reserved; this mode only beeps)
//   --dist N --target N --ringmax N --ringmin N --radius N     as in --align
//   <folder>           any other argument is taken as the folder that holds psvr2_toolkit_capi.dll
//
// At the end of every run an animation in the headset (about 9 s) says what happened (see ResultAnimation.cs).
// A line for every run is appended to watch_runs.csv next to the calibration file. Backups of the calibration file are
// never deleted by this program (each saved run keeps PSVR2GazeCalibration_<time>_before_watch.json).

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Valve.VR;

namespace TargetCalibrator;

internal static class WatchMode
{
    private const string AppKey = "gazecalibrator.autocal";
    private const double MaxRmsToSave = 1.2;
    private const int MinPoints = 12;
    private const double TargetTimeoutSeconds = 8.0;

    private sealed class Opts
    {
        public double Wait = 15, Hold = 1.0, Dist = 3.0, TargetDeg = 1.0, RingMax = 4.0, RingMin = 1.6, Radius = 0.9;
        public bool FullFit, NoSave, Force, Now, Short;
        public int Points = 48;
        public string? DllArg;
    }

    private sealed class PointRec
    {
        public double TargetYaw, TargetPitch, RawYaw, RawPitch;
    }

    // -------------------------------------------------------------------------------------------------------------
    public static int Run(string[] args)
    {
        var o = new Opts();
        bool install = false, uninstall = false, watch = false;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--watch": watch = true; continue;
                case "--now": o.Now = true; continue;
                case "--short": o.Short = true; continue;
                case "--install": install = true; continue;
                case "--uninstall": uninstall = true; continue;
                case "--nosave": o.NoSave = true; continue;
                case "--force": o.Force = true; continue;
                case "--nospeech": continue;
                case "--hidden": continue;     // handled in Program.Main
            }
            if (a == "--fit")
            {
                if (i + 1 >= args.Length) { Console.WriteLine("Missing value after --fit (line or full)."); return 1; }
                string v = args[++i].ToLowerInvariant();
                if (v != "line" && v != "full") { Console.WriteLine("--fit must be line or full."); return 1; }
                o.FullFit = v == "full";
                continue;
            }
            if (a is "--wait" or "--hold" or "--dist" or "--target" or "--ringmax" or "--ringmin" or "--radius" or "--points")
            {
                if (i + 1 >= args.Length || !ModeCommon.TryNumber(args[i + 1], out double v))
                {
                    Console.WriteLine($"Missing or bad value after {a}.");
                    return 1;
                }
                i++;
                switch (a)
                {
                    case "--wait": o.Wait = Math.Max(0, v); break;
                    case "--hold": o.Hold = Math.Max(0.4, v); break;
                    case "--dist": o.Dist = Math.Max(0.5, v); break;
                    case "--target": o.TargetDeg = Math.Max(0.2, v); break;
                    case "--ringmax": o.RingMax = Math.Max(0.5, v); break;
                    case "--ringmin": o.RingMin = Math.Max(0.3, v); break;
                    case "--points": o.Points = (int)Math.Clamp(v, 20, 100); break;
                    default: o.Radius = Math.Max(0.2, v); break;
                }
                continue;
            }
            o.DllArg = a;
        }
        if (o.RingMin >= o.RingMax)
        {
            Console.WriteLine("--ringmin must be smaller than --ringmax.");
            return 1;
        }
        if (!watch && !o.Now && !install && !uninstall)
        {
            Console.WriteLine("Use --watch, --now, --install or --uninstall.");
            return 1;
        }

        // OpenVR once for the whole session.
        EVRInitError initError = EVRInitError.None;
        try
        {
            OpenVR.Init(ref initError, EVRApplicationType.VRApplication_Overlay);
        }
        catch (Exception ex) when (ex is DllNotFoundException || ex is BadImageFormatException || ex is EntryPointNotFoundException)
        {
            Console.WriteLine($"Could not load openvr_api.dll ({ex.Message}).");
            return 1;
        }
        if (initError != EVRInitError.None)
        {
            Console.WriteLine($"OpenVR init failed: {initError} ({OpenVR.GetStringForHmdError(initError)}). Is SteamVR running?");
            return 1;
        }

        try
        {
            if (install || uninstall) return InstallOrUninstall(install);

            CVRSystem? sys = OpenVR.System;
            if (sys == null)
            {
                Console.WriteLine("OpenVR started but the system interface is not available.");
                return 1;
            }

            // The headset may not have reported its name yet when SteamVR has only just started: ask for up to 90 s.
            string tracking = "";
            for (int w = 0; w < 180; w++)
            {
                tracking = ReadString(sys, 0, ETrackedDeviceProperty.Prop_TrackingSystemName_String);
                if (tracking.Length > 0) break;
                Thread.Sleep(500);
            }
            string model = ReadString(sys, 0, ETrackedDeviceProperty.Prop_ModelNumber_String);
            Console.WriteLine($"Headset: tracking system '{tracking}', model '{model}'.");
            if (!o.Force && tracking.IndexOf("playstation_vr2", StringComparison.OrdinalIgnoreCase) < 0)
            {
                Console.WriteLine("This is not a PS VR2 headset, so nothing will run. (--force overrides.)");
                return 0;
            }

            // Make sure the driver's copy of the current calibration exists and matches the saved one.
            if (!o.NoSave)
            {
                Program.CalFile? current = Program.LoadCalibration(out string _);
                if (current != null)
                {
                    string? exportProblem = CorrectionExport.Write(current);
                    Console.WriteLine(exportProblem == null ? "Driver copy of the calibration is up to date." : "Could not write the driver copy: " + exportProblem);
                }
            }

            GazeReader? reader = GazeReader.Open(o.DllArg, out string readerError);
            if (reader == null)
            {
                Console.WriteLine(readerError);
                return 1;
            }
            try
            {
                Console.WriteLine($"Driver active: {reader.DriverActive}");
                return o.Now ? RunNow(sys, reader, o) : WatchLoop(sys, reader, o);
            }
            finally
            {
                reader.Dispose();
            }
        }
        finally
        {
            OpenVR.Shutdown();
        }
    }

    // -------------------------------------------------------------------------------------------------------------
    private static string ReadString(CVRSystem sys, uint device, ETrackedDeviceProperty prop)
    {
        var sb = new StringBuilder(256);
        ETrackedPropertyError err = ETrackedPropertyError.TrackedProp_Success;
        sys.GetStringTrackedDeviceProperty(device, prop, sb, (uint)sb.Capacity, ref err);
        return err == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : "";
    }

    private static int InstallOrUninstall(bool install)
    {
        CVRApplications? apps = OpenVR.Applications;
        if (apps == null)
        {
            Console.WriteLine("The SteamVR applications interface is not available.");
            return 1;
        }
        string dir = AppContext.BaseDirectory;
        string manifest = Path.Combine(dir, "TargetCalibrator.vrmanifest");
        if (!install)
        {
            apps.SetApplicationAutoLaunch(AppKey, false);
            EVRApplicationError rm = apps.RemoveApplicationManifest(manifest);
            Console.WriteLine($"Removed from SteamVR: {rm}.");
            return 0;
        }

        string exe = Path.Combine(dir, "TargetCalibrator.exe");
        if (!File.Exists(exe))
        {
            Console.WriteLine($"Cannot find {exe}. Run  dotnet build  in the project folder first, then try again.");
            return 1;
        }
        var doc = new Dictionary<string, object>
        {
            ["source"] = "builtin",
            ["applications"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["app_key"] = AppKey,
                    ["launch_type"] = "binary",
                    ["binary_path_windows"] = exe,
                    ["arguments"] = "--watch --hidden",
                    ["working_directory"] = dir,
                    ["is_dashboard_overlay"] = true,
                    ["strings"] = new Dictionary<string, object>
                    {
                        ["en_us"] = new Dictionary<string, object> { ["name"] = "PSVR2 gaze calibrator" },
                    },
                },
            },
        };
        File.WriteAllText(manifest, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
        EVRApplicationError add = apps.AddApplicationManifest(manifest, false);
        Console.WriteLine($"AddApplicationManifest: {add}");
        if (add != EVRApplicationError.None) return 1;
        EVRApplicationError auto = apps.SetApplicationAutoLaunch(AppKey, true);
        Console.WriteLine($"SetApplicationAutoLaunch: {auto}");
        Console.WriteLine($"Registered {exe} with SteamVR. It should start together with SteamVR from now on.");
        Console.WriteLine("It runs as  TargetCalibrator.exe --watch --hidden  (no window; it writes a log to " + BackgroundMode.LogPath() + "). Re-run  dotnet build  after code changes; the registration points at that file.");
        return auto == EVRApplicationError.None ? 0 : 1;
    }

    // -------------------------------------------------------------------------------------------------------------
    private static int RunNow(CVRSystem sys, GazeReader reader, Opts o)
    {
        Console.WriteLine($"Running one {(o.Short ? "short (16-dot)" : "full")} test in {o.Wait:F0} s. Put the headset on now.");
        if (!WaitSeconds(sys, o.Wait, requireWorn: false)) return 1;
        RunOnce(sys, reader, o, requireWorn: false, full: !o.Short);
        return 0;
    }

    private static int WatchLoop(CVRSystem sys, GazeReader reader, Opts o)
    {
        Console.WriteLine("Watching. The first time the headset is worn: full calibration. Each later time it is put on again: short test. Ctrl+C or closing SteamVR stops this.");
        bool fullDone = false;
        bool running = true;
        Console.CancelKeyPress += (_, cancelArgs) => { cancelArgs.Cancel = true; running = false; };

        bool wasWorn = IsWorn(sys);
        Console.WriteLine($"Headset worn right now: {wasWorn} (activity level {sys.GetTrackedDeviceActivityLevel(0)}).");
        DateTime lastRunEnd = DateTime.MinValue;
        var ev = new VREvent_t();
        uint evSize = (uint)Marshal.SizeOf(typeof(VREvent_t));
        bool leaveStandby = false;

        while (running)
        {
            while (sys.PollNextEvent(ref ev, evSize))
            {
                var type = (EVREventType)ev.eventType;
                if (type == EVREventType.VREvent_Quit)
                {
                    Console.WriteLine("SteamVR is shutting down.");
                    sys.AcknowledgeQuit_Exiting();
                    return 0;
                }
                if (ev.trackedDeviceIndex == 0 &&
                    (type == EVREventType.VREvent_TrackedDeviceUserInteractionStarted ||
                     type == EVREventType.VREvent_TrackedDeviceUserInteractionEnded ||
                     type == EVREventType.VREvent_EnterStandbyMode ||
                     type == EVREventType.VREvent_LeaveStandbyMode))
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss}  event: {type}");
                    if (type == EVREventType.VREvent_LeaveStandbyMode) leaveStandby = true;
                }
            }

            bool worn = IsWorn(sys);
            if (worn != wasWorn)
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss}  headset {(worn ? "WORN" : "not worn")} (activity level {sys.GetTrackedDeviceActivityLevel(0)})");
            }
            bool trigger = worn && (!wasWorn || leaveStandby || !fullDone);
            wasWorn = worn;
            leaveStandby = false;

            if (trigger && (DateTime.Now - lastRunEnd).TotalSeconds > 15)
            {
                bool doFull = !fullDone;
                Console.WriteLine($"Headset on: {(doFull ? "full calibration" : "short test")} starting in {o.Wait:F0} s.");
                if (WaitSeconds(sys, o.Wait, requireWorn: true))
                {
                    bool finished = RunOnce(sys, reader, o, requireWorn: true, full: doFull);
                    if (doFull && finished) fullDone = true;   // if it was interrupted, the next wear tries the full one again
                    if (finished) lastRunEnd = DateTime.Now;   // an interrupted run does not block the next put-on
                    wasWorn = IsWorn(sys);
                }
                else if (_quitSeen)
                {
                    Console.WriteLine("SteamVR is shutting down.");
                    sys.AcknowledgeQuit_Exiting();
                    return 0;
                }
                else
                {
                    // Off for too long during the countdown: forget this wear, so the next time it goes on counts as a new one.
                    Console.WriteLine("Headset stayed off too long; no test.");
                    wasWorn = false;
                }
            }
            Thread.Sleep(100);
        }
        return 0;
    }

    private static bool IsWorn(CVRSystem sys)
        => sys.GetTrackedDeviceActivityLevel(0) == EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction;

    private static bool _quitSeen;
    private const double MaxOffDuringCountdown = 180;   // seconds the headset may stay off before the countdown is given up

    private static bool WaitSeconds(CVRSystem sys, double seconds, bool requireWorn)
    {
        // The countdown only runs while the headset is on. If the signal drops it pauses, and carries on from where it
        // was when the headset is back on. If the headset stays off for MaxOffDuringCountdown seconds it is given up.
        var clock = Stopwatch.StartNew();
        double last = 0, counted = 0, offTotal = 0;
        bool paused = false;
        var ev = new VREvent_t();
        uint evSize = (uint)Marshal.SizeOf(typeof(VREvent_t));
        while (counted < seconds)
        {
            double now = clock.Elapsed.TotalSeconds;
            double dt = now - last;
            last = now;

            while (sys.PollNextEvent(ref ev, evSize))
            {
                if ((EVREventType)ev.eventType == EVREventType.VREvent_Quit)
                {
                    _quitSeen = true;
                    return false;
                }
            }

            if (!requireWorn || IsWorn(sys))
            {
                if (paused)
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss}  headset back on: countdown continues ({seconds - counted:F0} s left).");
                    paused = false;
                }
                counted += dt;
            }
            else
            {
                if (!paused)
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss}  headset signal lost: countdown paused ({seconds - counted:F0} s left).");
                    paused = true;
                }
                offTotal += dt;
                if (offTotal > MaxOffDuringCountdown) return false;
            }
            Thread.Sleep(100);
        }
        return true;
    }

    // -------------------------------------------------------------------------------------------------------------
    /// <summary>Returns false if the run was cut short (overlay problem, or the headset came off); true if it ran to the end.</summary>
    private static bool RunOnce(CVRSystem sys, GazeReader reader, Opts o, bool requireWorn, bool full)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string outcome;
        GazeCorrection corr = ModeCommon.LoadCorrection();
        var recs = new List<PointRec>();
        var targets = new List<(double Yaw, double Pitch)>();
        int attempted = 0;
        bool aborted = false;

        DotOverlay? tg = DotOverlay.Create(o.Dist, o.TargetDeg, out string e1, "gazecalibrator.watchdot", false, DotShape.Dot);
        DotOverlay? rg = DotOverlay.Create(o.Dist, o.RingMax, out string e2, "gazecalibrator.watchring", false, DotShape.Ring);
        if (tg == null || rg == null)
        {
            Console.WriteLine("Could not create the overlays: " + (tg == null ? e1 : e2));
            tg?.Dispose();
            rg?.Dispose();
            Log(stamp, "overlay_failed", 0, 0, 0, 0, 0, 0);
            return false;
        }

        try
        {
            rg.SetSortOrder(10);
            var rng = new Random();
            if (full)
            {
                targets = RandomTargets(rng, o.Points);
            }
            else
            {
                for (int k = 0; k < 16; k++) targets.Add((corr.KnotYaw(k % GazeCorrection.Cols), corr.KnotPitch(k / GazeCorrection.Cols)));
                for (int k = targets.Count - 1; k > 0; k--)
                {
                    int j = rng.Next(k + 1);
                    (targets[k], targets[j]) = (targets[j], targets[k]);
                }
            }
            DotShape[] shapes = { DotShape.Dot, DotShape.Bullseye };

            // The ring is drawn with a working copy that is moved onto each target as it is measured (like --align),
            // so you can see where your gaze lands. The saved fit at the end is computed from the raw readings.
            var live = new GazeCorrection(Clone(corr.File));

            ModeCommon.Beep(true, 700, 120);
            ModeCommon.Beep(true, 900, 120);

            var clock = Stopwatch.StartNew();
            double lastValid = -10, lastLoop = 0, lastRingSize = 0, lastRingMove = 0;
            double ringDiam = o.RingMax, dispYaw = 0, dispPitch = 0;
            var recentYaw = new double[3];
            var recentPitch = new double[3];
            int recentCount = 0, recentPos = 0;
            bool haveGaze = false;

            for (int n = 0; n < targets.Count && !aborted; n++)
            {
                double tY = targets[n].Yaw, tP = targets[n].Pitch;
                string? problem = tg.SetShape(shapes[n % shapes.Length]) ?? tg.MoveTo(tY, tP) ?? tg.Show();
                if (problem != null) Console.WriteLine(problem);
                rg.Show();
                attempted++;

                double holdStart = -1, anchorYaw = 0, anchorPitch = 0;
                var holdYaw = new List<double>();
                var holdPitch = new List<double>();
                double targetStart = clock.Elapsed.TotalSeconds;
                bool measured = false;

                while (!measured && !aborted)
                {
                    double now = clock.Elapsed.TotalSeconds;
                    if (now - targetStart > TargetTimeoutSeconds) break;   // skipped: no usable hold on this target
                    if (requireWorn && !IsWorn(sys)) { aborted = true; break; }

                    bool isNew = reader.Read(8, out GazeStatus s);
                    now = clock.Elapsed.TotalSeconds;
                    double dt = Math.Min(0.1, now - lastLoop);
                    lastLoop = now;

                    if (isNew && s.Wearable.IsGazeDirCombinedValid != 0)
                    {
                        Vec3 c = s.Wearable.GazeDirCombinedNorm;
                        double ry = Math.Atan2(c.X, c.Z) * 180.0 / Math.PI;
                        double rp = Math.Asin(Math.Clamp(c.Y, -1f, 1f)) * 180.0 / Math.PI;

                        bool restart = holdStart < 0 || now - lastValid > 0.3;
                        if (!restart)
                        {
                            double dy = ry - anchorYaw, dp = rp - anchorPitch;
                            restart = Math.Sqrt(dy * dy + dp * dp) > o.Radius;
                        }
                        if (restart)
                        {
                            holdStart = now;
                            anchorYaw = ry;
                            anchorPitch = rp;
                            holdYaw.Clear();
                            holdPitch.Clear();
                        }
                        else
                        {
                            anchorYaw = 0.98 * anchorYaw + 0.02 * ry;
                            anchorPitch = 0.98 * anchorPitch + 0.02 * rp;
                        }
                        holdYaw.Add(ry);
                        holdPitch.Add(rp);
                        lastValid = now;

                        (double cy, double cp) = live.Apply(ry, rp);
                        recentYaw[recentPos] = cy;
                        recentPitch[recentPos] = cp;
                        recentPos = (recentPos + 1) % 3;
                        recentCount = Math.Min(3, recentCount + 1);
                        double sy = 0, sp = 0;
                        for (int q = 0; q < recentCount; q++) { sy += recentYaw[q]; sp += recentPitch[q]; }
                        dispYaw = sy / recentCount;
                        dispPitch = sp / recentCount;
                        haveGaze = true;

                        if (holdStart >= 0 && now - holdStart >= o.Hold && holdYaw.Count >= 25)
                        {
                            double mY = ModeCommon.Median(holdYaw), mP = ModeCommon.Median(holdPitch);
                            recs.Add(new PointRec
                            {
                                TargetYaw = tY,
                                TargetPitch = tP,
                                RawYaw = mY,
                                RawPitch = mP,
                            });
                            (double lbY, double lbP) = live.Base(mY, mP);
                            live.HitAt(lbY, lbP, tY, tP, 8.0, 6.0);
                            measured = true;
                        }
                    }

                    double holdTime = (holdStart >= 0 && now - lastValid < 0.3) ? now - holdStart : 0;
                    double desired = o.RingMax + (o.RingMin - o.RingMax) * Math.Clamp(holdTime / o.Hold, 0.0, 1.0);
                    ringDiam += (desired - ringDiam) * Math.Min(1.0, dt * (desired > ringDiam ? 10.0 : 30.0));
                    if (now - lastRingSize >= 0.033) { lastRingSize = now; rg.SetDiameter(ringDiam); }
                    if (haveGaze && now - lastRingMove >= 0.016) { lastRingMove = now; rg.MoveTo(dispYaw, dispPitch); }
                }

                if (measured)
                {
                    ModeCommon.Beep(true, 1000, 50);
                    // Show the ring on the target for a quarter of a second before the target goes away.
                    double showUntil = clock.Elapsed.TotalSeconds + 0.25;
                    while (clock.Elapsed.TotalSeconds < showUntil)
                    {
                        bool shownNew = reader.Read(8, out GazeStatus shown);
                        if (shownNew && shown.Wearable.IsGazeDirCombinedValid != 0)
                        {
                            Vec3 sc = shown.Wearable.GazeDirCombinedNorm;
                            double sy2 = Math.Atan2(sc.X, sc.Z) * 180.0 / Math.PI;
                            double sp2 = Math.Asin(Math.Clamp(sc.Y, -1f, 1f)) * 180.0 / Math.PI;
                            (double ly, double lp) = live.Apply(sy2, sp2);
                            rg.MoveTo(ly, lp);
                        }
                    }
                    tg.Hide();
                    Thread.Sleep(150);
                }
            }
            tg.Hide();
            rg.Hide();
        }
        finally
        {
            rg.Dispose();
            tg.Dispose();
        }

        if (aborted)
        {
            Console.WriteLine("Headset taken off during the test: nothing saved.");
            Log(stamp, (full ? "full_" : "short_") + "aborted_headset_removed", attempted, recs.Count, 0, 0, 0, 0);
            ModeCommon.Beep(true, 300, 200);
            return false;
        }
        int minPoints = full ? Math.Max(MinPoints, (int)(0.65 * targets.Count)) : MinPoints;
        if (recs.Count < minPoints)
        {
            Console.WriteLine($"Only {recs.Count} of {targets.Count} targets gave a steady reading (need {minPoints}): nothing saved.");
            Log(stamp, (full ? "full_" : "short_") + "too_few_points", attempted, recs.Count, 0, 0, 0, 0);
            ModeCommon.Beep(true, 300, 200);
            Animate(recs, "Old calibration kept", $"Only {recs.Count} of {targets.Count} points were steady");
            return true;
        }

        // ----- Fit -----
        Program.CalFile file = corr.File;
        double oldOffY = file.Yaw.OffsetDeg, oldGainY = file.Yaw.Gain, oldOffP = file.Pitch.OffsetDeg, oldGainP = file.Pitch.Gain;

        // Full calibration: start from a blank correction (no old nudges) so the fit comes only from this run's data.
        // Short test: straight line only (or line + zones with --fit full), on top of the zone nudges currently saved.
        Program.CalFile cand = Clone(file);
        GazeCorrection fitBase = corr;
        if (full)
        {
            Array.Clear(cand.ZoneNudgeYawDeg);
            Array.Clear(cand.ZoneNudgePitchDeg);
            fitBase = new GazeCorrection(Clone(cand));
        }
        (double offY, double gainY, double offP, double gainP) = FitLine(fitBase, recs);
        cand.Yaw = new Program.AxisCal { OffsetDeg = offY, Gain = gainY };
        cand.Pitch = new Program.AxisCal { OffsetDeg = offP, Gain = gainP };
        var candCorr = new GazeCorrection(cand);
        if (full || o.FullFit) RefitZones(candCorr, recs);

        double rmsY = 0, rmsP = 0, maxY = 0, maxP = 0;
        double oldY = 0, oldP = 0;
        foreach (PointRec r in recs)
        {
            (double cy, double cp) = candCorr.Apply(r.RawYaw, r.RawPitch);
            double ey = cy - r.TargetYaw, ep = cp - r.TargetPitch;
            rmsY += ey * ey; rmsP += ep * ep;
            maxY = Math.Max(maxY, Math.Abs(ey)); maxP = Math.Max(maxP, Math.Abs(ep));
            (double oy, double op) = corr.Apply(r.RawYaw, r.RawPitch);
            oldY += (oy - r.TargetYaw) * (oy - r.TargetYaw);
            oldP += (op - r.TargetPitch) * (op - r.TargetPitch);
        }
        int cnt = recs.Count;
        rmsY = Math.Sqrt(rmsY / cnt); rmsP = Math.Sqrt(rmsP / cnt);
        oldY = Math.Sqrt(oldY / cnt); oldP = Math.Sqrt(oldP / cnt);

        Console.WriteLine($"{(full ? "Full calibration: " : "Short test: ")}{cnt} of {targets.Count} targets used. Error before this run's fit: yaw {oldY:F2}, pitch {oldP:F2} deg (rms). After: yaw {rmsY:F2}, pitch {rmsP:F2}.");
        Console.WriteLine($"Yaw offset {oldOffY:+0.00;-0.00} -> {offY:+0.00;-0.00}, gain {oldGainY:F3} -> {gainY:F3};  pitch offset {oldOffP:+0.00;-0.00} -> {offP:+0.00;-0.00}, gain {oldGainP:F3} -> {gainP:F3}");

        bool sane = rmsY <= MaxRmsToSave && rmsP <= MaxRmsToSave &&
                    Math.Abs(offY) < 8 && Math.Abs(offP) < 8 &&
                    gainY > 0.6 && gainY < 1.3 && gainP > 0.6 && gainP < 1.3;
        if (!sane)
        {
            outcome = (full ? "full_" : "short_") + "rejected_not_sane";
            Console.WriteLine("The fit does not look sane (error too large, or offset/gain out of range): the saved calibration was left alone.");
            ModeCommon.Beep(true, 300, 300);
        }
        else if (o.NoSave)
        {
            outcome = (full ? "full_" : "short_") + "nosave";
            Console.WriteLine("--nosave: not saved.");
        }
        else
        {
            cand.Created = DateTime.Now.ToString("s", CultureInfo.InvariantCulture);
            cand.TargetsUsed = cnt;
            cand.ResidualRmsYawDeg = Math.Round(rmsY, 3);
            cand.ResidualRmsPitchDeg = Math.Round(rmsP, 3);
            cand.ResidualMaxYawDeg = Math.Round(maxY, 3);
            cand.ResidualMaxPitchDeg = Math.Round(maxP, 3);
            var saver = new CalibrationSaver(stamp, full ? "watch_full" : "watch");
            if (saver.Save(cand))
            {
                outcome = full ? "saved_full_calibration" : (o.FullFit ? "saved_short_zones" : "saved_short_line");
                Console.WriteLine("Saved. This calibration is now the one in use.");
                PruneBackups();
                ModeCommon.Beep(true, 800, 100);
                ModeCommon.Beep(true, 1000, 100);
                ModeCommon.Beep(true, 1200, 150);
            }
            else
            {
                outcome = (full ? "full_" : "short_") + "save_failed";
                Console.WriteLine("Saving failed.");
                ModeCommon.Beep(true, 300, 300);
            }
        }
        Log(stamp, outcome, attempted, cnt, rmsY, rmsP, offY, offP);

        string kind = full ? "Full calibration" : "Quick test";
        string detail = $"{kind} · {cnt} points · error {rmsY:F1}° / {rmsP:F1}°";
        if (outcome.EndsWith("rejected_not_sane")) Animate(recs, "Old calibration kept", "The new fit did not look right");
        else if (outcome.EndsWith("save_failed")) Animate(recs, "Old calibration kept", "Saving failed");
        else if (outcome.EndsWith("nosave")) Animate(recs, "Test run, not saved", detail);
        else Animate(recs, "New calibration saved", detail);
        return true;
    }

    // The end animation (see ResultAnimation.cs). It uses the dots that were measured in this run. Never allowed to break a run.
    private static void Animate(List<PointRec> recs, string line1, string line2)
    {
        try
        {
            var pts = new List<(double Yaw, double Pitch)>();
            foreach (PointRec r in recs) pts.Add((r.TargetYaw, r.TargetPitch));
            string? problem = ResultAnimation.Play(pts, line1, line2);
            if (problem != null) Console.WriteLine("End animation: " + problem);
        }
        catch (Exception ex)
        {
            Console.WriteLine("End animation failed: " + ex.Message);
        }
    }

    // Random targets spread over the reachable gaze area (same shape as --align): an ellipse reaching 36 deg left/right,
    // 31 deg up and 27 deg down, with a minimum spacing that is relaxed only if the points would not fit.
    private static List<(double Yaw, double Pitch)> RandomTargets(Random rng, int count)
    {
        const double yawReach = 36, upReach = 31, downReach = 27;
        double sep = 5.5;
        int tries = 0;
        var list = new List<(double Yaw, double Pitch)>();
        while (list.Count < count)
        {
            double ty = (rng.NextDouble() * 2 - 1) * yawReach;
            double tp = (rng.NextDouble() * 2 - 1) * Math.Max(upReach, downReach);
            double b = tp >= 0 ? upReach : downReach;
            bool ok = (ty / yawReach) * (ty / yawReach) + (tp / b) * (tp / b) <= 1.0;
            if (ok)
            {
                foreach ((double Yaw, double Pitch) q in list)
                {
                    double dy = q.Yaw - ty, dp = q.Pitch - tp;
                    if (dy * dy + dp * dp < sep * sep) { ok = false; break; }
                }
            }
            if (ok) { list.Add((ty, tp)); tries = 0; }
            else if (++tries > 4000) { sep *= 0.9; tries = 0; }
        }
        return list;
    }

    // -------------------------------------------------------------------------------------------------------------
    // Straight-line fit: raw = offset + gain * (target - zone nudge at that position), per axis, solved twice
    // so the nudge is looked up at the new position.
    private static (double, double, double, double) FitLine(GazeCorrection corr, List<PointRec> recs)
    {
        Program.CalFile f = corr.File;
        double offY = f.Yaw.OffsetDeg, gainY = f.Yaw.Gain, offP = f.Pitch.OffsetDeg, gainP = f.Pitch.Gain;
        var w = new double[16];
        for (int pass = 0; pass < 3; pass++)
        {
            var xy = new List<double>(); var ry = new List<double>();
            var xp = new List<double>(); var rp = new List<double>();
            foreach (PointRec r in recs)
            {
                double by = (r.RawYaw - offY) / gainY, bp = (r.RawPitch - offP) / gainP;
                corr.Weights(by, bp, w);
                double ny = 0, np = 0;
                for (int k = 0; k < 16; k++) { ny += w[k] * f.ZoneNudgeYawDeg[k]; np += w[k] * f.ZoneNudgePitchDeg[k]; }
                xy.Add(r.TargetYaw - ny); ry.Add(r.RawYaw);
                xp.Add(r.TargetPitch - np); rp.Add(r.RawPitch);
            }
            (offY, gainY) = Regress(xy, ry);
            (offP, gainP) = Regress(xp, rp);
        }
        return (offY, gainY, offP, gainP);
    }

    private static (double Offset, double Gain) Regress(List<double> x, List<double> y)
    {
        int n = x.Count;
        double mx = x.Average(), my = y.Average();
        double sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++) { sxx += (x[i] - mx) * (x[i] - mx); sxy += (x[i] - mx) * (y[i] - my); }
        double g = sxx < 1e-9 ? 1.0 : sxy / sxx;
        return (my - g * mx, g);
    }

    // Refits all 16 nudges from this run on top of the already-updated straight line (ridge least squares).
    private static void RefitZones(GazeCorrection candCorr, List<PointRec> recs)
    {
        const int K = 16;
        var A = new double[K, K];
        var bY = new double[K];
        var bP = new double[K];
        var w = new double[K];
        foreach (PointRec r in recs)
        {
            (double by, double bp) = candCorr.Base(r.RawYaw, r.RawPitch);
            candCorr.Weights(by, bp, w);
            double dy = r.TargetYaw - by, dp = r.TargetPitch - bp;
            for (int a = 0; a < K; a++)
            {
                if (w[a] == 0) continue;
                bY[a] += w[a] * dy;
                bP[a] += w[a] * dp;
                for (int b = 0; b < K; b++) A[a, b] += w[a] * w[b];
            }
        }
        for (int a = 0; a < K; a++) A[a, a] += 1.0;
        double[]? sy = PursuitMode.SolveSystem(A, bY);
        double[]? sp = PursuitMode.SolveSystem(A, bP);
        if (sy == null || sp == null) return;
        for (int a = 0; a < K; a++)
        {
            candCorr.NudgeYaw[a] = Math.Clamp(sy[a], -8, 8);
            candCorr.NudgePitch[a] = Math.Clamp(sp[a], -8, 8);
        }
    }

    private static Program.CalFile Clone(Program.CalFile f)
    {
        string json = JsonSerializer.Serialize(f, Program.JsonOpts);
        return JsonSerializer.Deserialize<Program.CalFile>(json, Program.JsonOpts) ?? f;
    }

    // Backups are never deleted by this program: every run keeps its own PSVR2GazeCalibration_<time>_before_watch.json.
    private static void PruneBackups()
    {
    }

    private static void Log(string stamp, string outcome, int attempted, int used, double rmsY, double rmsP, double offY, double offP)
    {
        try
        {
            string dir = Path.GetDirectoryName(Program.CalibrationPath())!;
            string path = Path.Combine(dir, "watch_runs.csv");
            bool header = !File.Exists(path);
            using var w = new StreamWriter(path, true);
            if (header) w.WriteLine("time,outcome,targets_tried,targets_used,rms_yaw,rms_pitch,offset_yaw,offset_pitch");
            w.WriteLine(string.Join(",", stamp, outcome, ModeCommon.I(attempted), ModeCommon.I(used),
                ModeCommon.F(rmsY), ModeCommon.F(rmsP), ModeCommon.F(offY), ModeCommon.F(offP)));
        }
        catch
        {
            // Not important.
        }
    }
}
