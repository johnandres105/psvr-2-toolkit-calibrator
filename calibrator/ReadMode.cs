// ReadMode.cs  (run with:  dotnet run -- --read)
// Passages of text appear in the headset, on the same kind of head-locked layer the calibration dots used.
// You read line by line. A word is struck out once your eyes have rested on it and then moved away.
// A gaze dot shows where the corrected tracker thinks you are looking (Square toggles it).
//
// The view is divided into 16 control points (4 rows x 4 columns). The passage is placed over the selected point.
//   Left stick   choose the point (one flick = one step)
//   Right stick  nudge that point's correction (push the way the dot should move)
//   Square       gaze dot on / off
//   Triangle     next passage (passages also advance by themselves when you have read the last word)
//   Circle       automatic learning on / off
//
// Automatic learning: every time a word is struck, the program knows where your eyes rested (the median of the
// gaze samples during that fixation) and roughly where they should have been (the middle of the lower-case
// letters of that word, in the middle of the word). The difference is a small error. A small fraction of it is
// subtracted from the nearby control points. Vertical errors are learned faster than horizontal ones because the
// line you are reading is a much better reference than the exact spot inside a word. Fixations on the first word
// of a line (return sweeps), very short words, and fixations more than 1 degree off the line are ignored for
// learning. Learning pauses for 2 s after you touch the right stick. Every completed fixation is logged.
//
// Options (all optional):
//   --pre N         seconds between pressing Enter and the controller setup / start (default 10)
//   --dist N        distance of the layer from your head, metres (default 3)
//   --width N       width of the text panel, degrees (default 32)
//   --em N          letter size (height of the em square), degrees (default 1.5)
//   --dot N         size of the gaze dot, degrees (default 1.0)
//   --dwell N       how long your eyes must rest on a word before it can be struck, ms (default 120)
//   --learnv R      vertical learning rate per fixation, 0 to 0.5 (default 0.10)
//   --learnh R      horizontal learning rate per fixation, 0 to 0.5 (default 0.03)
//   --nolearn       start with automatic learning switched off
//   --textfile F    read passages from a text file; passages are separated by a blank line
//   --rebind        redo the whole guided controller setup
//   --nospeech      turn the spoken instructions off
//   <folder>        any other argument is taken as the folder that holds psvr2_toolkit_capi.dll
//
// Keyboard fallback (the console window must have focus): arrows = choose point, I/J/K/L = nudge up/left/down/right,
// G = toggle the dot, N = next passage, A = toggle learning, Esc = save and quit.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using Valve.VR;

namespace TargetCalibrator;

internal static class ReadMode
{
    private static readonly string[] BuiltInPassages =
    {
        "The lighthouse keeper climbed the narrow stairs each evening with a small lamp. " +
        "From the top he watched the ships drift past the rocks, and he wrote down every name " +
        "before the fog rolled in from the sea.",

        "On the first cold morning of autumn the baker lit the oven before sunrise. " +
        "The smell of warm bread drifted down the quiet street, and one by one the neighbours " +
        "opened their windows to follow it toward the little shop on the corner.",

        "A narrow river ran through the middle of the valley, carrying snow from the mountains toward the sea. " +
        "Every spring the farmers walked its banks to measure the water, " +
        "because a good harvest begins with a patient look at the river.",

        "The old library kept its best stories on the highest shelf, where only a patient reader would think to look. " +
        "Maya climbed the wooden ladder each afternoon, pulled down a dusty book, " +
        "and read until the windows turned orange.",

        "Before the market opened, the fishermen sorted their catch into shallow wooden boxes. " +
        "Silver sardines lay beside heavy crabs, and the harbour echoed with the slow rhythm of gulls, " +
        "bells and the low voices of people who had worked all night.",
    };

    private const double NudgeRateDegPerSec = 1.5;
    private const double MaxNudgeDeg = 8.0;
    private const double HorizontalFraction = 0.5;   // where along a word the eyes are expected to rest (0 = start, 1 = end)
    private const int RecentCount = 30;

    private static void Say(object? voice, string text)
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

    private static bool TryNumber(string text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static int LineWidth()
    {
        try { return Math.Max(40, Console.WindowWidth - 1); }
        catch { return 119; }
    }

    // Dead zone and a gentle curve so small pushes give fine control.
    private static double Shape(double v)
    {
        double m = Math.Abs(v);
        if (m < 0.15) return 0;
        double s = (m - 0.15) / 0.85;
        return Math.Sign(v) * s * s;
    }

    private static double Median(List<double> values)
    {
        var sorted = new List<double>(values);
        sorted.Sort();
        int n = sorted.Count;
        if (n == 0) return 0;
        return n % 2 == 1 ? sorted[n / 2] : 0.5 * (sorted[n / 2 - 1] + sorted[n / 2]);
    }

    private static double MeanOf(double[] values, int count)
    {
        if (count <= 0) return 0;
        double sum = 0;
        for (int i = 0; i < count; i++) sum += values[i];
        return sum / count;
    }

    private static string F(double v) => v.ToString("F3", CultureInfo.InvariantCulture);

    public static int Run(string[] args)
    {
        double dist = 3.0, widthDeg = 32, emDeg = 1.5, dotDeg = 1.0, dwellMs = 120, pre = 10;
        double learnV = 0.10, learnH = 0.03;
        bool speak = true, rebind = false, noLearn = false;
        string? dllArg = null, textFile = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--nospeech") { speak = false; continue; }
            if (a == "--rebind") { rebind = true; continue; }
            if (a == "--nolearn") { noLearn = true; continue; }

            bool takesValue = a is "--dist" or "--width" or "--em" or "--dot" or "--dwell" or "--pre"
                or "--textfile" or "--learnv" or "--learnh";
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

            string v = args[++i];
            bool ok = true;
            switch (a)
            {
                case "--dist": ok = TryNumber(v, out dist) && dist >= 0.5; break;
                case "--width": ok = TryNumber(v, out widthDeg) && widthDeg >= 8; break;
                case "--em": ok = TryNumber(v, out emDeg) && emDeg >= 0.5; break;
                case "--dot": ok = TryNumber(v, out dotDeg) && dotDeg >= 0.2; break;
                case "--dwell": ok = TryNumber(v, out dwellMs) && dwellMs >= 20; break;
                case "--pre": ok = TryNumber(v, out pre) && pre >= 0; break;
                case "--learnv": ok = TryNumber(v, out learnV) && learnV >= 0 && learnV <= 0.5; break;
                case "--learnh": ok = TryNumber(v, out learnH) && learnH >= 0 && learnH <= 0.5; break;
                default: textFile = v; break;
            }
            if (!ok)
            {
                Console.WriteLine($"Bad value for {a}: {v}");
                return 1;
            }
        }

        // ----- Passages -----
        var passages = new List<string>();
        if (textFile != null)
        {
            try
            {
                string all = File.ReadAllText(textFile);
                foreach (string chunk in all.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = chunk.Trim();
                    if (trimmed.Length > 0) passages.Add(trimmed);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not read {textFile}: {ex.Message}");
                return 1;
            }
            if (passages.Count == 0)
            {
                Console.WriteLine($"{textFile} has no text.");
                return 1;
            }
        }
        else
        {
            passages.AddRange(BuiltInPassages);
        }

        // ----- The saved calibration (straight-line fit + zone nudges) -----
        Program.CalFile? loaded = Program.LoadCalibration(out string calError);
        Program.CalFile cal;
        if (loaded != null)
        {
            cal = loaded;
        }
        else
        {
            Console.WriteLine("Note: " + calError);
            Console.WriteLine("Starting from NO straight-line correction (gain 1, offset 0). Run the dot test (without --read) first for a better start.");
            cal = new Program.CalFile
            {
                Created = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                Frame = "yaw + = left, pitch + = up, angles in degrees from the toolkit's combined gaze direction: yaw = atan2(x, z), pitch = asin(y)",
                Apply = "corrected = (measured - offset_deg) / gain, separately for yaw and pitch; then add the zone nudge " +
                        "(bilinear blend of the 4 x 4 zone_nudge_*_deg grids, row 0 = highest pitch, column 0 = highest yaw, knots in zone_*_knots_deg). " +
                        "Rebuild the direction as x = sin(yaw)*cos(pitch), y = sin(pitch), z = cos(yaw)*cos(pitch).",
            };
        }
        var corr = new GazeCorrection(cal);

        // ----- Speech -----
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
            }
        }

        // ----- Gaze and overlays -----
        GazeReader? reader = GazeReader.Open(dllArg, out string readerError);
        if (reader == null)
        {
            Console.WriteLine(readerError);
            return 1;
        }

        DotOverlay? gazeDot = null;
        PanelOverlay? panel = null;
        StreamWriter? log = null;
        try
        {
            Console.WriteLine($"Driver active: {reader.DriverActive}");

            gazeDot = DotOverlay.Create(dist, dotDeg, out string overlayError);
            if (gazeDot == null)
            {
                Console.WriteLine(overlayError);
                return 1;
            }
            panel = PanelOverlay.Create(dist, passages, widthDeg, emDeg, 1.5, out string panelError);
            if (panel == null)
            {
                Console.WriteLine(panelError);
                return 1;
            }
            DotOverlay g = gazeDot;
            PanelOverlay p = panel;
            g.SetOpacity(0.75f);
            g.SetSortOrder(10);

            Console.WriteLine();
            Console.WriteLine($"{p.PassageCount} passage(s), up to {p.LineCount} lines; panel {widthDeg:F0} x {p.HeightDeg:F0} degrees at {dist:F1} m.");
            Console.WriteLine("Left stick: choose a control point. Right stick: nudge it (push the way the dot should move).");
            Console.WriteLine("Square: dot on/off. Triangle: next passage. Circle: automatic learning on/off.");
            Console.WriteLine($"Learning rates per fixation: vertical {learnV:F2}, horizontal {learnH:F2}. Esc (console focused) saves and quits; changes are also saved automatically.");
            Console.WriteLine();
            Say(voice, "Speech is working. Press Enter to start.");
            Console.WriteLine("Press Enter to start, then put the headset on and pick up both controllers.");
            Console.ReadLine();

            bool running = true;
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; running = false; };

            // Countdown.
            Say(voice, "Put the headset on and pick up both controllers.");
            var countdown = Stopwatch.StartNew();
            while (running && countdown.Elapsed.TotalSeconds < pre)
            {
                Console.Write($"\rStarting in {Math.Max(0, pre - countdown.Elapsed.TotalSeconds),4:F0} s".PadRight(LineWidth()));
                Thread.Sleep(100);
            }
            Console.WriteLine();

            // ----- Controller input -----
            CVRSystem? sys = OpenVR.System;
            InputBindings? bindings = rebind ? null : ControllerInput.LoadBindings();
            bool needSetup = bindings == null || bindings.TriangleBit < 0 || bindings.CircleBit < 0;
            if (needSetup && sys != null && running)
            {
                Console.WriteLine(bindings == null
                    ? "Controller setup (the program learns which stick and button is which):"
                    : "Controller setup for the new buttons (Triangle and Circle):");
                Say(voice, "Controller setup.");
                Thread.Sleep(1500);
                InputBindings? updated = ControllerInput.RunSetup(sys, msg => { Console.WriteLine("  " + msg); Say(voice, msg); }, () => !running, bindings);
                if (updated != null)
                {
                    bindings = updated;
                    ControllerInput.SaveBindings(bindings);
                    Console.WriteLine($"  Saved the controller mapping to {ControllerInput.BindingPath()}");
                }
            }
            ControllerInput? input = (bindings != null && sys != null) ? new ControllerInput(sys, bindings) : null;
            if (input == null)
            {
                Console.WriteLine("No controller input available. Use the keyboard: arrows = choose point, I/J/K/L = nudge, G = dot, N = next passage, A = learning, Esc = quit (console must have focus).");
                Say(voice, "No controller input. Use the keyboard.");
            }

            // ----- State -----
            var clock = Stopwatch.StartNew();
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            int sel = 5;                         // row 1, column 1: the point just up-left of straight ahead
            int passageIndex = 0;
            bool dotOn = true;
            bool learnOn = !noLearn;
            bool dirty = false;
            bool backedUp = false;
            bool renderWarned = false;
            double lastSave = 0, lastRender = 0, lastHud = 0, lastDotMove = 0, lastLoop = 0, lastSample = 0;
            double lastManualAdjust = -10;
            double allDoneAt = -1;
            int struck = 0;
            bool prevSquare = false, prevTriangle = false, prevCircle = false;
            bool stepArmed = true;

            // Fixation tracking.
            int cand = -1;            // word the eyes are resting on
            double candSince = 0, candLast = 0;
            int pend = -1;            // a different word (or none) seen, waiting to be confirmed
            double pendSince = 0;

            // Samples collected during the current fixation (raw, straight-line corrected, fully corrected).
            var fixRawYaw = new List<double>();
            var fixRawPitch = new List<double>();
            var fixBaseYaw = new List<double>();
            var fixBasePitch = new List<double>();
            var fixCorrYaw = new List<double>();
            var fixCorrPitch = new List<double>();

            // Learning statistics.
            int fixCount = 0, learned = 0;
            var recentYawError = new double[RecentCount];
            var recentPitchError = new double[RecentCount];
            int recentFill = 0, recentIndex = 0;

            // Light smoothing of the corrected gaze (mean of the last three samples) for the dot and the word under the eyes.
            var recentYaw = new double[3];
            var recentPitch = new double[3];
            int recentCount = 0, recentPos = 0;
            double dispYaw = 0, dispPitch = 0;
            bool haveGaze = false;

            string logPath = Path.Combine(Directory.GetCurrentDirectory(), $"reading_log_{stamp}.csv");
            log = new StreamWriter(logPath);
            log.WriteLine("time_s,passage,zone_row,zone_col,word_index,word,line,line_start,fixation_ms,samples," +
                          "raw_yaw,raw_pitch,base_yaw,base_pitch,corr_yaw,corr_pitch,target_yaw,target_pitch," +
                          "resid_yaw,resid_pitch,learn_on,used_for_learning,zone_nudge_yaw,zone_nudge_pitch");
            Console.WriteLine($"Logging every completed fixation to {logPath}");

            void ClearFixation()
            {
                fixRawYaw.Clear();
                fixRawPitch.Clear();
                fixBaseYaw.Clear();
                fixBasePitch.Clear();
                fixCorrYaw.Clear();
                fixCorrPitch.Clear();
            }

            void AddFixationSample(double rawYaw, double rawPitch, double baseYaw, double basePitch, double corrYaw, double corrPitch)
            {
                fixRawYaw.Add(rawYaw);
                fixRawPitch.Add(rawPitch);
                fixBaseYaw.Add(baseYaw);
                fixBasePitch.Add(basePitch);
                fixCorrYaw.Add(corrYaw);
                fixCorrPitch.Add(corrPitch);
            }

            void ResetReading()
            {
                p.ResetStrikes();
                struck = 0;
                allDoneAt = -1;
                cand = -1;
                pend = -1;
                ClearFixation();
            }

            void Save()
            {
                try
                {
                    string path = Program.CalibrationPath();
                    if (!backedUp && File.Exists(path))
                    {
                        string dir = Path.GetDirectoryName(path)!;
                        File.Copy(path, Path.Combine(dir, $"PSVR2GazeCalibration_{stamp}_before_zones.json"), true);
                        backedUp = true;
                    }
                    File.WriteAllText(path, JsonSerializer.Serialize(cal, Program.JsonOpts));
                    CorrectionExport.Write(cal);
                    dirty = false;
                    lastSave = clock.Elapsed.TotalSeconds;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"\nCould not save the calibration: {ex.Message}");
                }
            }

            // Called when your eyes leave a word they rested on: logs the fixation and (if allowed) learns from it.
            void FinishFixation(int wordIndex, double fixationMs, double nowSeconds)
            {
                fixCount++;
                int n = fixCorrYaw.Count;
                if (n < 6) return;

                double rawY = Median(fixRawYaw), rawP = Median(fixRawPitch);
                double baseY = Median(fixBaseYaw), baseP = Median(fixBasePitch);
                double corrY = Median(fixCorrYaw), corrP = Median(fixCorrPitch);

                PanelOverlay.Word w = p.Words[wordIndex];
                p.WordTargetAngles(wordIndex, HorizontalFraction, out double targetYaw, out double targetPitch);
                double errYaw = corrY - targetYaw;
                double errPitch = corrP - targetPitch;

                bool eligible = !w.LineStart && w.Text.Length >= 3 && n >= 8 && Math.Abs(errPitch) <= 1.0;
                bool used = false;
                if (eligible)
                {
                    recentYawError[recentIndex] = errYaw;
                    recentPitchError[recentIndex] = errPitch;
                    recentIndex = (recentIndex + 1) % RecentCount;
                    recentFill = Math.Min(RecentCount, recentFill + 1);

                    if (learnOn && nowSeconds - lastManualAdjust >= 2.0)
                    {
                        corr.AddNudge(baseY, baseP, -learnH * errYaw, -learnV * errPitch, MaxNudgeDeg);
                        dirty = true;
                        learned++;
                        used = true;
                    }
                }

                int row = sel / GazeCorrection.Cols, col = sel % GazeCorrection.Cols;
                log?.WriteLine(string.Join(",",
                    F(nowSeconds), (passageIndex + 1).ToString(CultureInfo.InvariantCulture),
                    (row + 1).ToString(CultureInfo.InvariantCulture), (col + 1).ToString(CultureInfo.InvariantCulture),
                    wordIndex.ToString(CultureInfo.InvariantCulture), w.Text.Replace(',', ' '),
                    w.Line.ToString(CultureInfo.InvariantCulture), w.LineStart ? "1" : "0",
                    F(fixationMs), n.ToString(CultureInfo.InvariantCulture),
                    F(rawY), F(rawP), F(baseY), F(baseP), F(corrY), F(corrP), F(targetYaw), F(targetPitch),
                    F(errYaw), F(errPitch), learnOn ? "1" : "0", used ? "1" : "0",
                    F(corr.NudgeYaw[sel]), F(corr.NudgePitch[sel])));
            }

            // Refreshes the status strip at the top of the panel.
            void UpdateZoneInfo()
            {
                string errorText = recentFill >= 5
                    ? $"recent error yaw {MeanOf(recentYawError, recentFill):+0.00;-0.00;0.00} pitch {MeanOf(recentPitchError, recentFill):+0.00;-0.00;0.00}"
                    : "recent error: collecting";
                string status = $"passage {passageIndex + 1}/{p.PassageCount}   auto-learn {(learnOn ? "ON" : "off")}   " +
                                $"fixations {fixCount} (learned from {learned})   {errorText}";
                p.SetZoneInfo(sel / GazeCorrection.Cols, sel % GazeCorrection.Cols,
                    corr.KnotYaw(sel % GazeCorrection.Cols), corr.KnotPitch(sel / GazeCorrection.Cols),
                    corr.NudgeYaw, corr.NudgePitch, sel, status);
            }

            void GoTo(int newSel)
            {
                newSel = Math.Clamp(newSel, 0, GazeCorrection.Rows * GazeCorrection.Cols - 1);
                if (newSel == sel) return;
                if (dirty) Save();
                sel = newSel;
                string? problem = p.SetCentre(corr.KnotYaw(sel % GazeCorrection.Cols), corr.KnotPitch(sel / GazeCorrection.Cols));
                if (problem != null) Console.WriteLine("\n" + problem);
                ResetReading();
                UpdateZoneInfo();
                p.Render();
                Say(voice, $"Row {sel / GazeCorrection.Cols + 1}, column {sel % GazeCorrection.Cols + 1}.");
            }

            void Step(int dRow, int dCol)
            {
                int row = Math.Clamp(sel / GazeCorrection.Cols + dRow, 0, GazeCorrection.Rows - 1);
                int col = Math.Clamp(sel % GazeCorrection.Cols + dCol, 0, GazeCorrection.Cols - 1);
                GoTo(row * GazeCorrection.Cols + col);
            }

            void NextPassage()
            {
                passageIndex = (passageIndex + 1) % p.PassageCount;
                p.SetPassage(passageIndex);
                ResetReading();
                UpdateZoneInfo();
                p.Render();
                Say(voice, $"Passage {passageIndex + 1} of {p.PassageCount}.");
            }

            // Moves the dot (for the selected point) right / up by this many degrees. Yaw + = left, so right = minus.
            void AdjustBy(double rightDeg, double upDeg, double nowSeconds)
            {
                if (rightDeg == 0 && upDeg == 0) return;
                corr.NudgeYaw[sel] = Math.Clamp(corr.NudgeYaw[sel] - rightDeg, -MaxNudgeDeg, MaxNudgeDeg);
                corr.NudgePitch[sel] = Math.Clamp(corr.NudgePitch[sel] + upDeg, -MaxNudgeDeg, MaxNudgeDeg);
                dirty = true;
                lastManualAdjust = nowSeconds;
            }

            void ToggleDot()
            {
                dotOn = !dotOn;
                if (dotOn) g.Show(); else g.Hide();
                Say(voice, dotOn ? "Dot on." : "Dot off.");
            }

            void ToggleLearning()
            {
                learnOn = !learnOn;
                UpdateZoneInfo();
                Say(voice, learnOn ? "Learning on." : "Learning off.");
            }

            // Start: panel over the first point, dot visible.
            p.SetPassage(0);
            p.SetCentre(corr.KnotYaw(sel % GazeCorrection.Cols), corr.KnotPitch(sel / GazeCorrection.Cols));
            UpdateZoneInfo();
            p.Render();
            p.Show();
            g.MoveTo(0, 0);
            g.Show();
            Say(voice, "Ready. Read the text line by line. Left stick chooses the zone. Right stick moves the dot. Square toggles the dot. Triangle is the next passage. Circle toggles learning.");
            Console.WriteLine();

            while (running)
            {
                double now0 = clock.Elapsed.TotalSeconds;

                // ----- Keyboard fallback -----
                if (!Console.IsInputRedirected)
                {
                    while (Console.KeyAvailable)
                    {
                        switch (Console.ReadKey(true).Key)
                        {
                            case ConsoleKey.Escape: running = false; break;
                            case ConsoleKey.LeftArrow: Step(0, -1); break;
                            case ConsoleKey.RightArrow: Step(0, 1); break;
                            case ConsoleKey.UpArrow: Step(-1, 0); break;
                            case ConsoleKey.DownArrow: Step(1, 0); break;
                            case ConsoleKey.I: AdjustBy(0, 0.1, now0); break;
                            case ConsoleKey.K: AdjustBy(0, -0.1, now0); break;
                            case ConsoleKey.J: AdjustBy(-0.1, 0, now0); break;
                            case ConsoleKey.L: AdjustBy(0.1, 0, now0); break;
                            case ConsoleKey.G: ToggleDot(); break;
                            case ConsoleKey.N: NextPassage(); break;
                            case ConsoleKey.A: ToggleLearning(); break;
                        }
                    }
                }

                bool isNew = reader.Read(8, out GazeStatus s);
                double now = clock.Elapsed.TotalSeconds;
                double dt = Math.Min(0.1, now - lastLoop);
                lastLoop = now;

                // ----- Controllers -----
                if (input != null)
                {
                    PadFrame f = input.Poll(now);
                    if (f.Valid)
                    {
                        // Left stick: one flick = one step. It must return to the middle before the next step.
                        if (stepArmed)
                        {
                            if (f.LX > 0.6) { stepArmed = false; Step(0, 1); }
                            else if (f.LX < -0.6) { stepArmed = false; Step(0, -1); }
                            else if (f.LY > 0.6) { stepArmed = false; Step(-1, 0); }
                            else if (f.LY < -0.6) { stepArmed = false; Step(1, 0); }
                        }
                        else if (Math.Abs(f.LX) < 0.3 && Math.Abs(f.LY) < 0.3)
                        {
                            stepArmed = true;
                        }

                        // Right stick: move the dot for the selected point.
                        double rate = NudgeRateDegPerSec * dt;
                        AdjustBy(Shape(f.RX) * rate, Shape(f.RY) * rate, now);

                        if (f.Square && !prevSquare) ToggleDot();
                        if (f.Triangle && !prevTriangle) NextPassage();
                        if (f.Circle && !prevCircle) ToggleLearning();
                        prevSquare = f.Square;
                        prevTriangle = f.Triangle;
                        prevCircle = f.Circle;
                    }
                }

                // ----- Gaze -----
                if (isNew && s.Wearable.IsGazeDirCombinedValid != 0)
                {
                    lastSample = now;
                    Vec3 c = s.Wearable.GazeDirCombinedNorm;
                    double rawYaw = Math.Atan2(c.X, c.Z) * 180.0 / Math.PI;
                    double rawPitch = Math.Asin(Math.Clamp(c.Y, -1f, 1f)) * 180.0 / Math.PI;
                    (double baseYaw, double basePitch) = corr.Base(rawYaw, rawPitch);
                    (double cyaw, double cpitch) = corr.Apply(rawYaw, rawPitch);

                    recentYaw[recentPos] = cyaw;
                    recentPitch[recentPos] = cpitch;
                    recentPos = (recentPos + 1) % 3;
                    recentCount = Math.Min(3, recentCount + 1);
                    double sy = 0, sp = 0;
                    for (int k = 0; k < recentCount; k++)
                    {
                        sy += recentYaw[k];
                        sp += recentPitch[k];
                    }
                    dispYaw = sy / recentCount;
                    dispPitch = sp / recentCount;
                    haveGaze = true;

                    // A word is struck when the eyes have rested on it for at least the dwell time and then moved off it.
                    int word = p.HitTest(dispYaw, dispPitch);
                    if (word == cand)
                    {
                        candLast = now;
                        pend = -1;
                        if (cand >= 0) AddFixationSample(rawYaw, rawPitch, baseYaw, basePitch, cyaw, cpitch);
                    }
                    else
                    {
                        if (word != pend)
                        {
                            pend = word;
                            pendSince = now;
                        }
                        if (now - pendSince >= 0.05)
                        {
                            if (cand >= 0 && candLast - candSince >= dwellMs / 1000.0 && !p.Words[cand].Struck)
                            {
                                FinishFixation(cand, (candLast - candSince) * 1000.0, now);
                                p.Strike(cand);
                                struck++;
                                if (struck >= p.Words.Count) allDoneAt = now;
                            }
                            cand = pend;
                            candSince = pendSince;
                            candLast = now;
                            pend = -1;
                            ClearFixation();
                            if (cand >= 0) AddFixationSample(rawYaw, rawPitch, baseYaw, basePitch, cyaw, cpitch);
                        }
                    }
                }

                // Dot follows the corrected gaze (about 60 updates a second is plenty).
                if (dotOn && haveGaze && now - lastDotMove >= 0.016)
                {
                    lastDotMove = now;
                    g.MoveTo(dispYaw, dispPitch);
                }

                // Texture upload (only does anything if something changed).
                if (now - lastRender >= 0.1)
                {
                    lastRender = now;
                    UpdateZoneInfo();
                    string? renderProblem = p.Render();
                    if (renderProblem != null && !renderWarned)
                    {
                        renderWarned = true;
                        Console.WriteLine("\n" + renderProblem);
                    }
                }

                // Everything read: on to the next passage.
                if (allDoneAt >= 0 && now - allDoneAt >= 1.5) NextPassage();

                if (dirty && now - lastSave >= 10.0) Save();
                if (now - lastSave >= 5.0) log?.Flush();

                if (now - lastHud >= 0.25)
                {
                    lastHud = now;
                    int row = sel / GazeCorrection.Cols, col = sel % GazeCorrection.Cols;
                    string gazeState = now - lastSample < 0.5 ? "gaze ok" : "NO GAZE";
                    string line =
                        $"point r{row + 1}c{col + 1}  nudge yaw {corr.NudgeYaw[sel]:+0.00;-0.00} pitch {corr.NudgePitch[sel]:+0.00;-0.00}  " +
                        $"passage {passageIndex + 1}/{p.PassageCount} struck {struck}/{p.Words.Count}  " +
                        $"learn {(learnOn ? "ON" : "off")} fix {fixCount}/{learned}  dot {(dotOn ? "on" : "off")}  {gazeState}";
                    Console.Write("\r" + line.PadRight(LineWidth()));
                }
            }

            // ----- Finish -----
            g.Hide();
            p.Hide();
            Save();
            log?.Flush();

            Console.WriteLine();
            Console.WriteLine();
            Console.WriteLine($"Saved to {Program.CalibrationPath()}");
            Console.WriteLine($"Fixation log: {logPath}  ({fixCount} fixations, {learned} used for learning)");
            Console.WriteLine("Zone nudges in degrees (yaw, pitch); rows run top to bottom, columns left to right as you see them:");
            for (int r = 0; r < GazeCorrection.Rows; r++)
            {
                string rowText = "  ";
                for (int cIdx = 0; cIdx < GazeCorrection.Cols; cIdx++)
                {
                    int idx = r * GazeCorrection.Cols + cIdx;
                    rowText += $"({corr.NudgeYaw[idx],5:+0.0;-0.0;0.0},{corr.NudgePitch[idx],5:+0.0;-0.0;0.0})  ";
                }
                Console.WriteLine(rowText);
            }
            Say(voice, "Saved. Finished.");
            Thread.Sleep(1800);
        }
        finally
        {
            log?.Dispose();
            panel?.Dispose();
            gazeDot?.Dispose();
            reader.Dispose();
        }

        return 0;
    }
}
