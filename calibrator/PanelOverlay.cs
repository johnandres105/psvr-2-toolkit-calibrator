// PanelOverlay.cs
// A paragraph of text drawn as a SteamVR overlay locked to the headset, on the same kind of layer as the
// calibration dot (same distance, same head-locked placement). The text is drawn with Windows' own GDI
// text functions (no extra packages), and each word's position is remembered so the program can tell
// which word a gaze direction falls on and strike words out.
//
// Gaze angles use the toolkit's frame: +x = your left, +y = up, +z = straight ahead (yaw + = left).
// OpenVR head space is +x right, +y up, -z forward; the conversion happens inside this class.
//
// OpenVR must already be running (DotOverlay.Create starts it and DotOverlay.Dispose shuts it down),
// so this class never starts or stops OpenVR itself.

#nullable enable

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Valve.VR;

namespace TargetCalibrator;

internal sealed class PanelOverlay : IDisposable
{
    private const string OverlayKey = "gazecalibrator.text";
    private const double PxPerDeg = 60.0;            // texture resolution, not the headset's resolution
    private const byte BackgroundGrey = 22;
    private const uint TextGrey = 235;
    private const uint StruckGrey = 110;
    private const uint LineGrey = 190;

    public sealed class Word
    {
        public string Text = "";
        public int X;      // left edge, texture pixels
        public int Y;      // top of the line band, texture pixels
        public int W;      // width, texture pixels
        public bool Struck;
        public int Line;        // 0-based line number within the passage
        public bool LineStart;  // first word on its line
    }

    private readonly CVROverlay _overlay;
    private readonly ulong _handle;
    private readonly double _distanceM;
    private List<Word> _words = new List<Word>();
    private readonly List<List<Word>> _passages = new List<List<Word>>();
    private int _passageIndex;

    private int _texW, _texH, _emPx, _pitchPx, _spacePx, _ascentPx, _cellPx;
    private int _marginPx, _headerPx, _smallEmPx, _smallPitchPx;
    private double _headerDeg;
    private IntPtr _smallFont;

    // What the status strip at the top of the panel shows (set by SetZoneInfo).
    private string _headerLine1 = "";
    private string _headerLine2 = "";
    private string _headerLine3 = "";
    private string _headerSignature = "";
    private int _selectedCell = -1;
    private bool[] _adjustedCells = new bool[16];
    private double _mPerPx;
    private byte[] _background = Array.Empty<byte>();
    private byte[] _frame = Array.Empty<byte>();
    private IntPtr _frameAddress;
    private bool _dirty = true;
    private bool _disposed;

    private IntPtr _hdc, _bitmap, _oldBitmap, _font, _oldFont, _bits;

    // Where the panel currently is (set by SetCentre), used for hit testing.
    private double[] _centreHead = { 0, 0, -1 };
    private double[] _xAxis = { 1, 0, 0 };
    private double[] _yAxis = { 0, 1, 0 };

    private PanelOverlay(CVROverlay overlay, ulong handle, double distanceM)
    {
        _overlay = overlay;
        _handle = handle;
        _distanceM = distanceM;
    }

    public IReadOnlyList<Word> Words => _words;

    public int LineCount { get; private set; }

    public int PassageCount => _passages.Count;

    public int PassageIndex => _passageIndex;

    public double HeightDeg => _texH / PxPerDeg;

    public static PanelOverlay? Create(double distanceM, IReadOnlyList<string> passages, double widthDeg, double emDeg, double lineSpacingEm, out string error)
    {
        error = "";

        CVROverlay overlay = OpenVR.Overlay;
        if (overlay == null)
        {
            error = "The overlay interface is not available (OpenVR is not running).";
            return null;
        }

        ulong handle = 0;
        EVROverlayError err = overlay.CreateOverlay(OverlayKey, "Gaze calibrator text", ref handle);
        if (err != EVROverlayError.None)
        {
            error = $"CreateOverlay (text) failed: {err}. If another copy of this program is still running, close it first.";
            return null;
        }

        var panel = new PanelOverlay(overlay, handle, distanceM);
        string? problem = panel.Build(passages, widthDeg, emDeg, lineSpacingEm);
        if (problem != null)
        {
            error = problem;
            panel.Dispose();
            return null;
        }
        return panel;
    }

    private static string? Check(EVROverlayError result, string what)
        => result == EVROverlayError.None ? null : $"{what} failed: {result}";

    private string? Build(IReadOnlyList<string> passages, double widthDeg, double emDeg, double lineSpacingEm)
    {
        _texW = (int)Math.Round(widthDeg * PxPerDeg);
        _emPx = (int)Math.Round(emDeg * PxPerDeg);
        _pitchPx = (int)Math.Round(_emPx * lineSpacingEm);
        int margin = (int)Math.Round(PxPerDeg * 1.0);
        _marginPx = margin;
        _smallEmPx = (int)Math.Round(_emPx * 0.62);
        _smallPitchPx = (int)Math.Round(_smallEmPx * 1.3);
        _headerPx = 3 * _smallPitchPx + 24;
        _headerDeg = (_headerPx + margin / 2.0) / PxPerDeg;

        _hdc = Gdi.CreateCompatibleDC(IntPtr.Zero);
        if (_hdc == IntPtr.Zero) return "CreateCompatibleDC failed.";

        // Negative height = this many pixels for the em square. Quality 4 = greyscale anti-aliasing.
        _font = Gdi.CreateFontW(-_emPx, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
        if (_font == IntPtr.Zero) return "CreateFont failed.";
        _oldFont = Gdi.SelectObject(_hdc, _font);
        _smallFont = Gdi.CreateFontW(-_smallEmPx, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 4, 0, "Segoe UI");
        if (_smallFont == IntPtr.Zero) return "CreateFont (status strip) failed.";

        // Font metrics: read as raw bytes (tmHeight at byte 0, tmAscent at byte 4) so no struct layout can go wrong.
        var tm = new byte[128];
        if (Gdi.GetTextMetricsW(_hdc, tm))
        {
            _cellPx = BitConverter.ToInt32(tm, 0);
            _ascentPx = BitConverter.ToInt32(tm, 4);
        }
        if (_cellPx <= 0 || _ascentPx <= 0)
        {
            _cellPx = (int)Math.Round(_emPx * 1.3);
            _ascentPx = (int)Math.Round(_emPx * 1.05);
        }

        Gdi.GetTextExtentPoint32W(_hdc, " ", 1, out Gdi.SIZE spaceSize);
        _spacePx = Math.Max(spaceSize.cx, _emPx / 4);

        // Word wrap, once per passage. All passages share one texture height (the tallest one);
        // shorter passages are centred vertically in it.
        int maxX = _texW - margin;
        int maxLines = 0;
        var lineCounts = new List<int>();
        foreach (string passageText in passages)
        {
            var words = new List<Word>();
            string[] parts = passageText.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            int x = margin;
            int line = 0;
            foreach (string w in parts)
            {
                Gdi.GetTextExtentPoint32W(_hdc, w, w.Length, out Gdi.SIZE size);
                if (x > margin && x + size.cx > maxX)
                {
                    line++;
                    x = margin;
                }
                words.Add(new Word
                {
                    Text = w,
                    X = x,
                    Y = margin + _headerPx + line * _pitchPx,
                    W = size.cx,
                    Line = line,
                    LineStart = x == margin,
                });
                x += size.cx + _spacePx;
            }
            _passages.Add(words);
            lineCounts.Add(line + 1);
            maxLines = Math.Max(maxLines, line + 1);
        }
        if (_passages.Count == 0) return "There is no text to show.";
        for (int p = 0; p < _passages.Count; p++)
        {
            int shift = ((maxLines - lineCounts[p]) * _pitchPx) / 2;
            foreach (Word w in _passages[p]) w.Y += shift;
        }
        _words = _passages[0];
        LineCount = maxLines;
        _texH = margin * 2 + _headerPx + LineCount * _pitchPx;

        // Drawing surface: a 32-bit top-down bitmap whose memory we can read back.
        var header = new Gdi.BITMAPINFOHEADER
        {
            biSize = 40,
            biWidth = _texW,
            biHeight = -_texH,
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };
        _bitmap = Gdi.CreateDIBSection(_hdc, ref header, 0, out _bits, IntPtr.Zero, 0);
        if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero) return "CreateDIBSection failed.";
        _oldBitmap = Gdi.SelectObject(_hdc, _bitmap);

        int length = _texW * _texH * 4;
        _background = new byte[length];
        for (int i = 0; i < length; i += 4)
        {
            _background[i] = BackgroundGrey;
            _background[i + 1] = BackgroundGrey;
            _background[i + 2] = BackgroundGrey;
            _background[i + 3] = 255;
        }
        // A slightly lighter band behind the status strip.
        int bandRows = Math.Min(_texH, _headerPx + margin / 2);
        for (int row = 0; row < bandRows; row++)
        {
            for (int col = 0; col < _texW; col++)
            {
                int k = (row * _texW + col) * 4;
                _background[k] = 44;
                _background[k + 1] = 44;
                _background[k + 2] = 44;
            }
        }
        _frame = GC.AllocateArray<byte>(length, pinned: true);
        _frameAddress = Marshal.UnsafeAddrOfPinnedArrayElement(_frame, 0);

        double widthM = 2.0 * _distanceM * Math.Tan(widthDeg * Math.PI / 360.0);
        _mPerPx = widthM / _texW;

        return
            Check(_overlay.SetOverlayWidthInMeters(_handle, (float)widthM), "SetOverlayWidthInMeters") ??
            Check(_overlay.SetOverlayColor(_handle, 1f, 1f, 1f), "SetOverlayColor") ??
            Check(_overlay.SetOverlayAlpha(_handle, 1f), "SetOverlayAlpha") ??
            Check(_overlay.SetOverlaySortOrder(_handle, 0), "SetOverlaySortOrder") ??
            SetCentre(0, 0);
    }

    /// <summary>Puts the middle of the panel at this direction (degrees, + yaw = left, + pitch = up).</summary>
    public string? SetCentre(double yawDeg, double pitchDeg)
    {
        double yaw = yawDeg * Math.PI / 180.0;
        // The direction given is where the TEXT should be centred; the status strip then sits just above it.
        double pitch = (pitchDeg + _headerDeg / 2.0) * Math.PI / 180.0;

        // Unit direction in the gaze frame, then in OpenVR head space.
        double gx = Math.Sin(yaw) * Math.Cos(pitch);
        double gy = Math.Sin(pitch);
        double gz = Math.Cos(yaw) * Math.Cos(pitch);
        double px = -gx * _distanceM;
        double py = gy * _distanceM;
        double pz = -gz * _distanceM;

        // The panel faces the head: its +z axis points back at the origin. Same construction as DotOverlay.
        double[] zAxis = { gx, -gy, gz };
        double[] xAxis = Normalize(Cross(new[] { 0.0, 1.0, 0.0 }, zAxis));
        double[] yAxis = Cross(zAxis, xAxis);

        _centreHead = new[] { -gx, gy, -gz };
        _xAxis = xAxis;
        _yAxis = yAxis;

        var m = new HmdMatrix34_t
        {
            m0 = (float)xAxis[0], m1 = (float)yAxis[0], m2 = (float)zAxis[0], m3 = (float)px,
            m4 = (float)xAxis[1], m5 = (float)yAxis[1], m6 = (float)zAxis[1], m7 = (float)py,
            m8 = (float)xAxis[2], m9 = (float)yAxis[2], m10 = (float)zAxis[2], m11 = (float)pz,
        };
        return Check(
            _overlay.SetOverlayTransformTrackedDeviceRelative(_handle, OpenVR.k_unTrackedDeviceIndex_Hmd, ref m),
            "SetOverlayTransformTrackedDeviceRelative (text)");
    }

    /// <summary>
    /// Updates the status strip at the top of the panel: which zone is selected, its yaw/pitch, its current nudge,
    /// and a small 4 x 4 map (selected cell filled, cells that already have a nudge shaded). Only redraws if the text changed.
    /// </summary>
    public void SetZoneInfo(int row, int col, double knotYawDeg, double knotPitchDeg,
        double[] nudgeYawDeg, double[] nudgePitchDeg, int selectedIndex, string statusLine)
    {
        int index = Math.Clamp(selectedIndex, 0, 15);
        string line1 = $"ZONE  row {row + 1}, column {col + 1}    (yaw {knotYawDeg:+0;-0;0}, pitch {knotPitchDeg:+0;-0;0})";
        string line2 = $"nudge   yaw {nudgeYawDeg[index]:+0.00;-0.00;0.00}   pitch {nudgePitchDeg[index]:+0.00;-0.00;0.00}   degrees";

        var adjusted = new bool[16];
        var sig = new System.Text.StringBuilder(line1.Length + line2.Length + 20);
        sig.Append(line1).Append('|').Append(line2).Append('|').Append(statusLine).Append('|');
        for (int i = 0; i < 16 && i < nudgeYawDeg.Length && i < nudgePitchDeg.Length; i++)
        {
            adjusted[i] = Math.Abs(nudgeYawDeg[i]) > 0.05 || Math.Abs(nudgePitchDeg[i]) > 0.05;
            sig.Append(adjusted[i] ? '1' : '0');
        }

        string signature = sig.ToString();
        if (signature == _headerSignature) return;
        _headerSignature = signature;
        _headerLine1 = line1;
        _headerLine2 = line2;
        _headerLine3 = statusLine;
        _selectedCell = index;
        _adjustedCells = adjusted;
        _dirty = true;
    }

    public string? Show() => Check(_overlay.ShowOverlay(_handle), "ShowOverlay (text)");

    public string? Hide() => Check(_overlay.HideOverlay(_handle), "HideOverlay (text)");

    /// <summary>Where a gaze direction lands on the panel, in texture pixels. False if the panel is behind or far to the side.</summary>
    public bool ProjectToPanel(double yawDeg, double pitchDeg, out double tx, out double ty)
    {
        tx = 0;
        ty = 0;
        double yaw = yawDeg * Math.PI / 180.0;
        double pitch = pitchDeg * Math.PI / 180.0;
        double gx = Math.Sin(yaw) * Math.Cos(pitch);
        double gy = Math.Sin(pitch);
        double gz = Math.Cos(yaw) * Math.Cos(pitch);
        double[] h = { -gx, gy, -gz };

        double facing = Dot(h, _centreHead);
        if (facing <= 0.2) return false;

        double t = _distanceM / facing;
        double[] rel =
        {
            t * h[0] - _distanceM * _centreHead[0],
            t * h[1] - _distanceM * _centreHead[1],
            t * h[2] - _distanceM * _centreHead[2],
        };
        double u = Dot(rel, _xAxis);
        double v = Dot(rel, _yAxis);

        tx = _texW / 2.0 + u / _mPerPx;
        ty = _texH / 2.0 - v / _mPerPx;
        return true;
    }

    /// <summary>The reverse: the gaze direction (degrees, + yaw = left, + pitch = up) that points at a texture pixel.</summary>
    public void PanelToAngles(double tx, double ty, out double yawDeg, out double pitchDeg)
    {
        double u = (tx - _texW / 2.0) * _mPerPx;
        double v = (_texH / 2.0 - ty) * _mPerPx;
        double px = _distanceM * _centreHead[0] + u * _xAxis[0] + v * _yAxis[0];
        double py = _distanceM * _centreHead[1] + u * _xAxis[1] + v * _yAxis[1];
        double pz = _distanceM * _centreHead[2] + u * _xAxis[2] + v * _yAxis[2];
        double len = Math.Sqrt(px * px + py * py + pz * pz);

        // Head space (+x right, +y up, -z forward) back to the gaze frame (+x left, +y up, +z forward).
        double gx = -px / len;
        double gy = py / len;
        double gz = -pz / len;
        yawDeg = Math.Atan2(gx, gz) * 180.0 / Math.PI;
        pitchDeg = Math.Asin(Math.Clamp(gy, -1.0, 1.0)) * 180.0 / Math.PI;
    }

    /// <summary>
    /// The direction at which a word is expected to be looked at: vertically the middle of the lower-case letters
    /// (where the strike-through goes), horizontally this fraction of the way along the word (0.5 = its middle).
    /// </summary>
    public void WordTargetAngles(int index, double horizontalFraction, out double yawDeg, out double pitchDeg)
    {
        Word w = _words[index];
        PanelToAngles(w.X + w.W * horizontalFraction, StrikeY(w), out yawDeg, out pitchDeg);
    }

    private int StrikeY(Word w)
        => w.Y + (_pitchPx - _cellPx) / 2 + _ascentPx - (int)Math.Round(_emPx * 0.27);

    /// <summary>
    /// Which word does a gaze direction land on? Vertically a word owns its whole line band,
    /// horizontally half a space on each side. Returns -1 if none.
    /// </summary>
    public int HitTest(double yawDeg, double pitchDeg)
    {
        if (!ProjectToPanel(yawDeg, pitchDeg, out double tx, out double ty)) return -1;

        for (int i = 0; i < _words.Count; i++)
        {
            Word w = _words[i];
            if (ty >= w.Y && ty < w.Y + _pitchPx && tx >= w.X - _spacePx / 2.0 && tx < w.X + w.W + _spacePx / 2.0)
                return i;
        }
        return -1;
    }

    /// <summary>Switches to another passage (wraps around). All words start unstruck.</summary>
    public void SetPassage(int index)
    {
        int n = _passages.Count;
        _passageIndex = ((index % n) + n) % n;
        _words = _passages[_passageIndex];
        foreach (Word w in _words) w.Struck = false;
        _dirty = true;
    }

    public void Strike(int index)
    {
        if (index < 0 || index >= _words.Count || _words[index].Struck) return;
        _words[index].Struck = true;
        _dirty = true;
    }

    public void ResetStrikes()
    {
        foreach (Word w in _words) w.Struck = false;
        _dirty = true;
    }

    /// <summary>Redraws the texture and sends it to SteamVR, but only if something changed.</summary>
    public string? Render()
    {
        if (!_dirty) return null;
        _dirty = false;

        Marshal.Copy(_background, 0, _bits, _background.Length);
        Gdi.SetBkMode(_hdc, 1); // transparent text background

        DrawHeader();

        int textTop = (_pitchPx - _cellPx) / 2;
        foreach (Word w in _words)
        {
            uint grey = w.Struck ? StruckGrey : TextGrey;
            Gdi.SetTextColor(_hdc, grey | (grey << 8) | (grey << 16));
            Gdi.TextOutW(_hdc, w.X, w.Y + textTop, w.Text, w.Text.Length);
        }

        // Strike-through lines at roughly the middle of the lower-case letters.
        int lineWidth = Math.Max(3, _emPx / 14);
        IntPtr pen = Gdi.CreatePen(0, lineWidth, LineGrey | (LineGrey << 8) | (LineGrey << 16));
        IntPtr oldPen = Gdi.SelectObject(_hdc, pen);
        foreach (Word w in _words)
        {
            if (!w.Struck) continue;
            int y = StrikeY(w);
            Gdi.MoveToEx(_hdc, w.X - 3, y, IntPtr.Zero);
            Gdi.LineTo(_hdc, w.X + w.W + 3, y);
        }
        Gdi.SelectObject(_hdc, oldPen);
        Gdi.DeleteObject(pen);
        Gdi.GdiFlush();

        // GDI does not manage the alpha byte, so read the pixels back and make every pixel opaque.
        Marshal.Copy(_bits, _frame, 0, _frame.Length);
        for (int i = 3; i < _frame.Length; i += 4) _frame[i] = 255;

        return Check(_overlay.SetOverlayRaw(_handle, _frameAddress, (uint)_texW, (uint)_texH, 4), "SetOverlayRaw (text)");
    }

    private static uint Grey(uint g) => g | (g << 8) | (g << 16);

    // Status strip: three lines of text on the left and the 4 x 4 zone map on the right.
    private void DrawHeader()
    {
        if (_headerLine1.Length == 0) return;

        IntPtr previousFont = Gdi.SelectObject(_hdc, _smallFont);
        Gdi.SetTextColor(_hdc, Grey(250));
        Gdi.TextOutW(_hdc, _marginPx, 12, _headerLine1, _headerLine1.Length);
        Gdi.SetTextColor(_hdc, Grey(205));
        Gdi.TextOutW(_hdc, _marginPx, 12 + _smallPitchPx, _headerLine2, _headerLine2.Length);
        Gdi.SetTextColor(_hdc, Grey(170));
        Gdi.TextOutW(_hdc, _marginPx, 12 + 2 * _smallPitchPx, _headerLine3, _headerLine3.Length);
        Gdi.SelectObject(_hdc, previousFont);

        int gap = 6;
        int cell = Math.Max(6, (_headerPx - 24 - 3 * gap) / 4);
        int side = 4 * cell + 3 * gap;
        int x0 = _texW - _marginPx - side;
        int y0 = 12;

        IntPtr selectedBrush = Gdi.CreateSolidBrush(Grey(250));
        IntPtr adjustedBrush = Gdi.CreateSolidBrush(Grey(120));
        IntPtr outlineBrush = Gdi.CreateSolidBrush(Grey(150));
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                int i = r * 4 + c;
                var rect = new Gdi.RECT
                {
                    left = x0 + c * (cell + gap),
                    top = y0 + r * (cell + gap),
                    right = x0 + c * (cell + gap) + cell,
                    bottom = y0 + r * (cell + gap) + cell,
                };
                if (i == _selectedCell) Gdi.FillRect(_hdc, ref rect, selectedBrush);
                else if (_adjustedCells[i]) Gdi.FillRect(_hdc, ref rect, adjustedBrush);
                Gdi.FrameRect(_hdc, ref rect, outlineBrush);
            }
        }
        Gdi.DeleteObject(selectedBrush);
        Gdi.DeleteObject(adjustedBrush);
        Gdi.DeleteObject(outlineBrush);
    }

    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

    private static double[] Cross(double[] a, double[] b) => new[]
    {
        a[1] * b[2] - a[2] * b[1],
        a[2] * b[0] - a[0] * b[2],
        a[0] * b[1] - a[1] * b[0],
    };

    private static double[] Normalize(double[] v)
    {
        double len = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        return len < 1e-9 ? new[] { 1.0, 0.0, 0.0 } : new[] { v[0] / len, v[1] / len, v[2] / len };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _overlay.HideOverlay(_handle);
            _overlay.DestroyOverlay(_handle);
        }
        catch
        {
            // Shutting down anyway.
        }

        if (_hdc != IntPtr.Zero)
        {
            if (_oldFont != IntPtr.Zero) Gdi.SelectObject(_hdc, _oldFont);
            if (_oldBitmap != IntPtr.Zero) Gdi.SelectObject(_hdc, _oldBitmap);
            if (_bitmap != IntPtr.Zero) Gdi.DeleteObject(_bitmap);
            if (_font != IntPtr.Zero) Gdi.DeleteObject(_font);
            if (_smallFont != IntPtr.Zero) Gdi.DeleteObject(_smallFont);
            Gdi.DeleteDC(_hdc);
            _hdc = IntPtr.Zero;
        }
    }

    // Windows GDI functions used for drawing text into memory.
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

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateSolidBrush(uint colour);

        [DllImport("user32.dll")]
        public static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);

        [DllImport("user32.dll")]
        public static extern int FrameRect(IntPtr hdc, ref RECT rect, IntPtr brush);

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

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        public static extern bool GetTextMetricsW(IntPtr hdc, [Out] byte[] metrics);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreatePen(int style, int width, uint colour);

        [DllImport("gdi32.dll")]
        public static extern bool MoveToEx(IntPtr hdc, int x, int y, IntPtr previous);

        [DllImport("gdi32.dll")]
        public static extern bool LineTo(IntPtr hdc, int x, int y);

        [DllImport("gdi32.dll")]
        public static extern bool GdiFlush();
    }
}
