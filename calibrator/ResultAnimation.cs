// ResultAnimation.cs
// The animation shown in the headset at the end of an automatic calibration (about 8.8 seconds):
//   1. the calibration dots that were used fade in, each at a random moment, where they were measured
//   2. they travel into a rough circle
//   3. the circle spins clockwise and shrinks, flattening into an oval as its width reaches that of the text
//   4. the spin winds down slowly; the dots coast a little past their place, swing back and settle along the oval's outline
//   5. the status text fades in inside the oval, stays for a moment, then everything fades out
// The dots have weight: each one follows its target through a spring, so the ring stretches as it speeds up and the dots
// overshoot when they settle. Short trails show only while the ring spins fast.
// Everything is drawn into one head-locked flat overlay, 3 m in front of you, with a texture that is redrawn each frame.
// Only greys are used, so it does not matter whether the compositor reads the colour bytes as RGBA or BGRA.

#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Valve.VR;

namespace TargetCalibrator;

internal static class ResultAnimation
{
    private const int Tex = 1024;                 // texture is Tex x Tex pixels
    private const double DistM = 3.0;             // distance of the flat overlay
    private const double WidthM = 6.0;            // its width: covers +-45 degrees
    private const double PxPerM = Tex / WidthM;
    private const string OverlayKey = "gazecalibrator.resultanim";

    // Timeline in "design seconds"; everything really runs TimeScale times slower.
    private const double TimeScale = 2.0;
    private const double TotalDesign = 4.4;
    private const double FormA = 1.0;             // dots start travelling to the ring
    private const double SpinRamp0 = 1.45, SpinRamp1 = 1.85;
    private const double ShrinkA = 1.5, ShrinkB = 2.25;
    private const double SettleB = 3.0;           // spin has wound down
    private const double TextA = 3.0, TextB = 3.25;
    private const double HoldB = 4.0;             // text fully shown until here
    private const double OutB = 4.4;
    private const double OmegaPeak = 1.8 * 2.0 * Math.PI;   // rad per design second
    private const double Step = 1.0 / 240.0;      // simulation step, real seconds
    private const double MaxTextWidthPx = 380;

    private sealed class Sim
    {
        public int N;
        public int Steps;
        public float[] Frames = Array.Empty<float>();   // [step][dot][x,y], pixels from the middle, y down
        public double[] Appear = Array.Empty<double>();
    }

    /// <summary>
    /// Plays the animation. OpenVR must already be running (the caller owns it). Returns null on success, otherwise a problem text.
    /// points are (yaw, pitch) in degrees, + yaw = left, + pitch = up.
    /// </summary>
    public static string? Play(IReadOnlyList<(double Yaw, double Pitch)> points, string line1, string line2)
    {
        if (points.Count == 0) return null;

        CVROverlay? ov = OpenVR.Overlay;
        if (ov == null) return "The overlay interface is not available.";

        ulong handle = 0;
        EVROverlayError err = ov.CreateOverlay(OverlayKey, "Gaze calibrator result", ref handle);
        if (err != EVROverlayError.None) return $"CreateOverlay (animation) failed: {err}";

        Text? text = null;
        GpuUploader? gpu = null;
        try
        {
            var m = new HmdMatrix34_t
            {
                m0 = 1f, m1 = 0f, m2 = 0f, m3 = 0f,
                m4 = 0f, m5 = 1f, m6 = 0f, m7 = 0f,
                m8 = 0f, m9 = 0f, m10 = 1f, m11 = (float)-DistM,
            };
            EVROverlayError e =
                ov.SetOverlayWidthInMeters(handle, (float)WidthM);
            if (e == EVROverlayError.None) e = ov.SetOverlayColor(handle, 1f, 1f, 1f);
            if (e == EVROverlayError.None) e = ov.SetOverlayAlpha(handle, 1f);
            if (e == EVROverlayError.None) e = ov.SetOverlaySortOrder(handle, 20);
            if (e == EVROverlayError.None) e = ov.SetOverlayTransformTrackedDeviceRelative(handle, OpenVR.k_unTrackedDeviceIndex_Hmd, ref m);
            if (e != EVROverlayError.None) return $"Setting up the animation overlay failed: {e}";

            text = Text.Build(line1, line2, MaxTextWidthPx, out string? textError);
            if (text == null) return textError;

            // Where the calibration dots were (pixels from the middle of the texture, +x right, +y DOWN).
            int n = points.Count;
            var cx = new double[n];
            var cy = new double[n];
            double maxR = 0;
            for (int i = 0; i < n; i++)
            {
                cx[i] = -DistM * Math.Tan(points[i].Yaw * Math.PI / 180.0) * PxPerM;
                cy[i] = -DistM * Math.Tan(points[i].Pitch * Math.PI / 180.0) * PxPerM;
                maxR = Math.Max(maxR, Math.Sqrt(cx[i] * cx[i] + cy[i] * cy[i]));
            }

            double ovalA = text.OvalA, ovalB = text.OvalB;
            double ringR = Math.Min(440.0, Math.Max(Math.Max(1.4 * ovalA, ovalA + 60), 0.8 * maxR));

            Sim sim = BuildSim(n, cx, cy, ringR, ovalA, ovalB);

            byte[] frame = GC.AllocateArray<byte>(Tex * Tex * 4, pinned: true);
            IntPtr address = Marshal.UnsafeAddrOfPinnedArrayElement(frame, 0);

            // Preferred: a real graphics-card texture. If that is not possible, hand over raw memory at a lower rate.
            gpu = GpuUploader.TryCreate(Tex, out string? gpuWhy);
            if (gpu == null) Console.WriteLine("Animation: graphics texture not available (" + gpuWhy + "), using the slower method.");

            Render(frame, 0.0, sim, text);
            string? upErr = gpu != null ? gpu.Upload(handle, address) : null;
            if (upErr != null)
            {
                Console.WriteLine("Animation: " + upErr + ", using the slower method.");
                gpu?.Dispose();
                gpu = null;
            }
            if (gpu == null) ov.SetOverlayRaw(handle, address, (uint)Tex, (uint)Tex, 4);
            ov.ShowOverlay(handle);

            double total = TotalDesign * TimeScale;
            // One picture per display refresh, read from the headset (fallback 90 Hz; limited to 60-144 so a bad value cannot hurt).
            double hz = 90.0;
            CVRSystem? sys = OpenVR.System;
            if (sys != null)
            {
                var perr = ETrackedPropertyError.TrackedProp_Success;
                float f = sys.GetFloatTrackedDeviceProperty(OpenVR.k_unTrackedDeviceIndex_Hmd, ETrackedDeviceProperty.Prop_DisplayFrequency_Float, ref perr);
                if (perr == ETrackedPropertyError.TrackedProp_Success && f >= 60f && f <= 144f) hz = f;
            }
            if (gpu == null) hz = Math.Min(hz, 45.0);    // the memory method stalls SteamVR at higher rates
            double FramePeriod = 1.0 / hz;
            TimeBeginPeriod(1);                          // Windows normally sleeps in ~15 ms steps; ask for 1 ms
            var clock = Stopwatch.StartNew();
            double nextFrame = 0, worstMs = 0;
            int frames = 0;
            string? uploadError = null;
            while (true)
            {
                double t = clock.Elapsed.TotalSeconds;
                if (t >= total) break;
                if (t < nextFrame)
                {
                    Thread.Sleep(1);
                    continue;
                }
                nextFrame = t + FramePeriod;
                Render(frame, t, sim, text);
                if (gpu != null)
                {
                    string? upProblem = gpu.Upload(handle, address);
                    if (upProblem != null && uploadError == null) uploadError = upProblem;
                }
                else
                {
                    ov.SetOverlayRaw(handle, address, (uint)Tex, (uint)Tex, 4);
                }
                double ms = (clock.Elapsed.TotalSeconds - t) * 1000.0;
                if (ms > worstMs) worstMs = ms;
                frames++;
            }
            TimeEndPeriod(1);
            if (uploadError != null) Console.WriteLine("Animation: upload problem: " + uploadError);
            Console.WriteLine($"Animation: {(gpu != null ? "graphics texture" : "memory")}, {hz:F0} Hz, {frames} pictures in {clock.Elapsed.TotalSeconds:F1} s, slowest one took {worstMs:F1} ms.");
            return null;
        }
        finally
        {
            try
            {
                ov.HideOverlay(handle);
                ov.DestroyOverlay(handle);
            }
            catch
            {
                // Shutting down anyway.
            }
            text?.Dispose();
            gpu?.Dispose();
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint ms);
    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")] private static extern uint TimeEndPeriod(uint ms);

    private static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);

    private static double Smooth(double v)
    {
        v = Clamp01(v);
        return v * v * (3 - 2 * v);
    }

    private static double InOutCubic(double v)
    {
        v = Clamp01(v);
        return v < 0.5 ? 4 * v * v * v : 1 - Math.Pow(-2 * v + 2, 3) / 2;
    }

    private static double OmegaAt(double t)
    {
        if (t < SpinRamp0) return 0;
        if (t < SpinRamp1) return OmegaPeak * Smooth((t - SpinRamp0) / (SpinRamp1 - SpinRamp0));
        if (t < ShrinkB) return OmegaPeak;
        if (t < SettleB) return OmegaPeak * (1 - Smooth((t - ShrinkB) / (SettleB - ShrinkB)));
        return 0;
    }

    // -------------------------------------------------------------------------------------------------------------
    // The motion is simulated once, in small fixed steps, and then just played back.
    private static Sim BuildSim(int n, double[] cx, double[] cy, double ringR, double ovalA, double ovalB)
    {
        var rng = new Random(Environment.TickCount);
        double dtd = Step / TimeScale;                       // simulation step in design seconds
        int steps = (int)Math.Ceiling(TotalDesign * TimeScale / Step) + 1;

        // Arc-length table of the final oval: fraction of the way round -> parameter angle.
        const int tableN = 2000;
        var acc = new double[tableN + 1];
        double px0 = ovalA, py0 = 0, tot = 0;
        for (int i = 1; i <= tableN; i++)
        {
            double a = (double)i / tableN * 2 * Math.PI;
            double x = ovalA * Math.Cos(a), y = ovalB * Math.Sin(a);
            tot += Math.Sqrt((x - px0) * (x - px0) + (y - py0) * (y - py0));
            acc[i] = tot;
            px0 = x; py0 = y;
        }
        double PsiForU(double u)
        {
            double target = u * tot;
            int lo = 0, hi = tableN;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (acc[mid] < target) lo = mid; else hi = mid;
            }
            double f = (target - acc[lo]) / Math.Max(1e-9, acc[hi] - acc[lo]);
            return (lo + f) / tableN * 2 * Math.PI;
        }

        // Each dot gets the ring slot that matches its direction from the middle, so the dots do not cross on the way.
        var order = new int[n];
        for (int i = 0; i < n; i++) order[i] = i;
        Array.Sort(order, (a, b) => Math.Atan2(cy[a], cx[a]).CompareTo(Math.Atan2(cy[b], cx[b])));
        var slot = new double[n];
        for (int i = 0; i < n; i++) slot[order[i]] = (i + 0.5) / n;

        var appear = new double[n];
        var delay = new double[n];
        var wob = new double[n];
        var wobPh = new double[n];
        var k = new double[n];
        for (int i = 0; i < n; i++)
        {
            appear[i] = rng.NextDouble() * 0.72;      // each dot fades in at its own moment
            delay[i] = rng.NextDouble() * 0.1;        // and leaves for the ring a little differently
            wob[i] = (rng.NextDouble() - 0.5) * 0.16; // rough circle: +-8 % radius
            wobPh[i] = rng.NextDouble() * 6.28;
            k[i] = 4000 * (0.88 + rng.NextDouble() * 0.24);
        }

        var px = new double[n];
        var py = new double[n];
        var vx = new double[n];
        var vy = new double[n];
        for (int i = 0; i < n; i++) { px[i] = cx[i]; py[i] = cy[i]; }

        var frames = new float[(long)steps * n * 2];
        double theta = 0;

        for (int s = 0; s < steps; s++)
        {
            double t = s * dtd;
            theta += OmegaAt(t) * dtd;

            double shrink = InOutCubic((t - ShrinkA) / (ShrinkB - ShrinkA));
            double A = ringR + (ovalA - ringR) * shrink;
            double B = ringR + (ovalB - ringR) * shrink;

            // While settling the dots keep their spin: softer spring, less damping, so they coast past their place and swing back.
            double sm = Smooth((t - 2.2) / 0.45);

            for (int i = 0; i < n; i++)
            {
                double phase = slot[i] + theta / (2 * Math.PI);
                phase -= Math.Floor(phase);
                double phi = phase * 2 * Math.PI;
                double psi = phi + (PsiForU(phase) - phi) * shrink;
                double wr = 1 + wob[i] * Math.Sin(wobPh[i] + theta * 0.5) * (1 - shrink);
                double rx = A * wr * Math.Cos(psi), ry = B * wr * Math.Sin(psi);

                double u = Smooth((t - FormA - delay[i]) / 0.4);
                double tx = cx[i] + (rx - cx[i]) * u, ty = cy[i] + (ry - cy[i]) * u;

                double kk = k[i] * (1 - 0.85 * sm), zeta = 0.85 - 0.4 * sm;
                double c = 2 * zeta * Math.Sqrt(kk);
                vx[i] += (kk * (tx - px[i]) - c * vx[i]) * dtd;
                vy[i] += (kk * (ty - py[i]) - c * vy[i]) * dtd;
                px[i] += vx[i] * dtd;
                py[i] += vy[i] * dtd;

                long o = ((long)s * n + i) * 2;
                frames[o] = (float)px[i];
                frames[o + 1] = (float)py[i];
            }
        }

        return new Sim { N = n, Steps = steps, Frames = frames, Appear = appear };
    }

    private static void Render(byte[] frame, double tReal, Sim sim, Text text)
    {
        Array.Clear(frame);

        double t = tReal / TimeScale;                         // design time
        int s = (int)Math.Round(tReal / Step);
        if (s < 0) s = 0;
        if (s > sim.Steps - 1) s = sim.Steps - 1;

        double fadeOut = 1.0 - Smooth((t - HoldB) / (OutB - HoldB));
        double spin = Clamp01(OmegaAt(t) / OmegaPeak) * (1 - Smooth((t - 2.25) / 0.6));
        const int trailLen = 6, trailGap = 3;

        for (int i = 0; i < sim.N; i++)
        {
            double a = Smooth((t - sim.Appear[i]) / 0.25) * fadeOut;
            if (a <= 0.002) continue;
            long o = ((long)s * sim.N + i) * 2;
            double x = Tex / 2.0 + sim.Frames[o], y = Tex / 2.0 + sim.Frames[o + 1];

            if (spin > 0.05)
            {
                for (int q = trailLen; q >= 1; q--)
                {
                    int sq = Math.Max(0, s - q * trailGap);
                    long oq = ((long)sq * sim.N + i) * 2;
                    Disc(frame, Tex / 2.0 + sim.Frames[oq], Tex / 2.0 + sim.Frames[oq + 1],
                        5.0 * (1 - q * 0.08), 255, a * spin * 0.5 * (1 - q / (trailLen + 1.0)));
                }
            }
            Soft(frame, x, y, 17.0, a * 0.32);
            Disc(frame, x, y, 8.0, 0, a * 0.9);       // dark halo so the dot reads against bright scenes
            Disc(frame, x, y, 6.2, 255, a);
        }

        double ta = Smooth((t - TextA) / (TextB - TextA)) * fadeOut;
        if (ta > 0.002) text.Draw(frame, ta);
    }

    // Blends one white/grey pixel over what is already there.
    private static void Plot(byte[] frame, int x, int y, byte grey, double a)
    {
        if (a <= 0) return;
        int i = (y * Tex + x) * 4;
        double ba = frame[i + 3] / 255.0;
        double oa = a + ba * (1 - a);
        byte c = (byte)Math.Round((grey * a + frame[i] * ba * (1 - a)) / oa);
        frame[i] = c;
        frame[i + 1] = c;
        frame[i + 2] = c;
        frame[i + 3] = (byte)Math.Round(oa * 255.0);
    }

    // Filled disc with a soft one-pixel edge, blended over what is already there.
    private static void Disc(byte[] frame, double cx, double cy, double r, byte grey, double alpha)
    {
        int x0 = Math.Max(0, (int)Math.Floor(cx - r - 1));
        int x1 = Math.Min(Tex - 1, (int)Math.Ceiling(cx + r + 1));
        int y0 = Math.Max(0, (int)Math.Floor(cy - r - 1));
        int y1 = Math.Min(Tex - 1, (int)Math.Ceiling(cy + r + 1));
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                double dx = x - cx, dy = y - cy;
                double cover = Clamp01(r - Math.Sqrt(dx * dx + dy * dy) + 0.5);
                Plot(frame, x, y, grey, cover * alpha);
            }
        }
    }

    // Soft white glow that fades out towards its edge.
    private static void Soft(byte[] frame, double cx, double cy, double r, double alpha)
    {
        int x0 = Math.Max(0, (int)Math.Floor(cx - r));
        int x1 = Math.Min(Tex - 1, (int)Math.Ceiling(cx + r));
        int y0 = Math.Max(0, (int)Math.Floor(cy - r));
        int y1 = Math.Min(Tex - 1, (int)Math.Ceiling(cy + r));
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                double dx = x - cx, dy = y - cy;
                double f = 1.0 - Math.Sqrt(dx * dx + dy * dy) / r;
                if (f <= 0) continue;
                Plot(frame, x, y, 255, alpha * f * f);
            }
        }
    }

    // -------------------------------------------------------------------------------------------------------------
    // The text: two lines drawn once with GDI (white on black) into a small bitmap. The brightness of each pixel becomes its
    // opacity when copied into a frame, so the text has no box of its own; the oval around it is drawn by Draw().
    private sealed class Text : IDisposable
    {
        private byte[] _gray = Array.Empty<byte>();
        private int _w, _h;

        /// <summary>Half width / half height of the oval that holds the text, in pixels.</summary>
        public double OvalA => _w / 2.0 * 1.38 + 16;
        public double OvalB => _h / 2.0 * 1.38 + 12;

        public static Text? Build(string line1, string line2, double maxWidthPx, out string? error)
        {
            error = null;
            var t = new Text();
            IntPtr hdc = Gdi.CreateCompatibleDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero) { error = "CreateCompatibleDC failed."; return null; }
            IntPtr big = IntPtr.Zero, small = IntPtr.Zero, bmp = IntPtr.Zero, oldObj = IntPtr.Zero;
            try
            {
                int bigPx = (int)Math.Round(DistM * Math.Tan(3.0 * Math.PI / 180.0) * PxPerM);
                int smallPx = (int)Math.Round(DistM * Math.Tan(2.0 * Math.PI / 180.0) * PxPerM);
                Gdi.SIZE s1, s2;
                while (true)
                {
                    big = Gdi.CreateFontW(-bigPx, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
                    small = Gdi.CreateFontW(-smallPx, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
                    if (big == IntPtr.Zero || small == IntPtr.Zero) { error = "CreateFont failed."; return null; }

                    oldObj = Gdi.SelectObject(hdc, big);
                    Gdi.GetTextExtentPoint32W(hdc, line1, line1.Length, out s1);
                    Gdi.SelectObject(hdc, small);
                    Gdi.GetTextExtentPoint32W(hdc, line2, line2.Length, out s2);

                    bool fits = Math.Max(s1.cx, s2.cx) <= maxWidthPx || bigPx <= 14 || smallPx <= 10;
                    if (fits) break;

                    Gdi.SelectObject(hdc, oldObj);
                    oldObj = IntPtr.Zero;
                    Gdi.DeleteObject(big);
                    Gdi.DeleteObject(small);
                    big = IntPtr.Zero;
                    small = IntPtr.Zero;
                    bigPx = Math.Max(14, (int)(bigPx * 0.92));
                    smallPx = Math.Max(10, (int)(smallPx * 0.92));
                }

                int gap = smallPx / 3;
                int margin = 4;
                t._w = Math.Max(s1.cx, s2.cx) + 2 * margin;
                t._h = s1.cy + gap + s2.cy + 2 * margin;

                var header = new Gdi.BITMAPINFOHEADER { biSize = 40, biWidth = t._w, biHeight = -t._h, biPlanes = 1, biBitCount = 32, biCompression = 0 };
                bmp = Gdi.CreateDIBSection(hdc, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (bmp == IntPtr.Zero || bits == IntPtr.Zero) { error = "CreateDIBSection failed."; return null; }
                IntPtr oldBmp = Gdi.SelectObject(hdc, bmp);

                int len = t._w * t._h * 4;
                Marshal.Copy(new byte[len], 0, bits, len);     // black

                Gdi.SetBkMode(hdc, 1);
                Gdi.SelectObject(hdc, big);
                Gdi.SetTextColor(hdc, 0xFFFFFFu);
                Gdi.TextOutW(hdc, (t._w - s1.cx) / 2, margin, line1, line1.Length);
                Gdi.SelectObject(hdc, small);
                Gdi.SetTextColor(hdc, 0xD0D0D0u);
                Gdi.TextOutW(hdc, (t._w - s2.cx) / 2, margin + s1.cy + gap, line2, line2.Length);
                Gdi.GdiFlush();

                var raw = new byte[len];
                Marshal.Copy(bits, raw, 0, len);
                t._gray = new byte[t._w * t._h];
                for (int i = 0; i < t._gray.Length; i++)
                    t._gray[i] = Math.Max(raw[i * 4], Math.Max(raw[i * 4 + 1], raw[i * 4 + 2]));

                Gdi.SelectObject(hdc, oldBmp);
                return t;
            }
            finally
            {
                if (oldObj != IntPtr.Zero) Gdi.SelectObject(hdc, oldObj);
                if (bmp != IntPtr.Zero) Gdi.DeleteObject(bmp);
                if (big != IntPtr.Zero) Gdi.DeleteObject(big);
                if (small != IntPtr.Zero) Gdi.DeleteObject(small);
                Gdi.DeleteDC(hdc);
            }
        }

        /// <summary>Draws the faint oval fill and the text into the middle of the frame with the given overall opacity (0..1).</summary>
        public void Draw(byte[] frame, double opacity)
        {
            opacity = Clamp01(opacity);
            double a = OvalA - 14, b = OvalB - 12;
            int cxp = Tex / 2, cyp = Tex / 2;

            // oval fill (dark, see-through) so the text reads against any scene
            int y0 = Math.Max(0, (int)(cyp - b - 2)), y1 = Math.Min(Tex - 1, (int)(cyp + b + 2));
            int x0 = Math.Max(0, (int)(cxp - a - 2)), x1 = Math.Min(Tex - 1, (int)(cxp + a + 2));
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    double dx = (x - cxp) / a, dy = (y - cyp) / b;
                    double r = Math.Sqrt(dx * dx + dy * dy);
                    double cover = Clamp01((1.0 - r) * b);
                    Plot(frame, x, y, 14, cover * 0.55 * opacity);
                }
            }

            int left = cxp - _w / 2, top = cyp - _h / 2;
            for (int y = 0; y < _h; y++)
            {
                int fy = top + y;
                if (fy < 0 || fy >= Tex) continue;
                for (int x = 0; x < _w; x++)
                {
                    int fx = left + x;
                    if (fx < 0 || fx >= Tex) continue;
                    byte g = _gray[y * _w + x];
                    if (g == 0) continue;
                    Plot(frame, fx, fy, 255, g / 255.0 * opacity);
                }
            }
        }

        public void Dispose()
        {
        }
    }

    private static class Gdi
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight,
            uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision,
            uint quality, uint pitchAndFamily, string face);

        [DllImport("gdi32.dll")]
        public static extern int SetBkMode(IntPtr hdc, int mode);

        [DllImport("gdi32.dll")]
        public static extern uint SetTextColor(IntPtr hdc, uint colour);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool TextOutW(IntPtr hdc, int x, int y, string text, int count);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetTextExtentPoint32W(IntPtr hdc, string text, int count, out SIZE size);

        [DllImport("gdi32.dll")]
        public static extern bool GdiFlush();
    }
}
