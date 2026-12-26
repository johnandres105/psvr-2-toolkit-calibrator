// DotOverlay.cs
// A small marker drawn as a SteamVR overlay that is locked to the headset. It is created once with a fixed
// texture; moving it is just changing its transform, which is cheap. The look can be switched between a few shapes:
//   Dot       white disc with a black pinhole and ring (the calibration target)
//   Cross     white plus sign with a black outline
//   Bullseye  alternating black and white rings
//   Ring      hollow white ring with black edges (used as a gaze marker that does not hide what is inside it)
// Only black, white and transparent are used, so the result does not depend on whether the compositor
// reads the colour channels as RGBA or BGRA.
//
// Angles use the same frame as the gaze data the toolkit reports (verified from your recordings):
//   +x = your left, +y = up, +z = straight ahead.
// OpenVR's head space is +x right, +y up, -z forward, so the conversion happens in MoveTo.
//
// Several markers can exist at once. The first one starts OpenVR (startOpenVr = true) and must be disposed last;
// the others pass startOpenVr = false and a different overlay key.

#nullable enable

using System;
using System.Runtime.InteropServices;
using Valve.VR;

namespace TargetCalibrator;

internal enum DotShape
{
    Dot,
    Cross,
    Bullseye,
    Ring,
    Plane,
}

internal sealed class DotOverlay : IDisposable
{
    private const string DefaultOverlayKey = "gazecalibrator.dot";
    private const int TextureSize = 256;

    private readonly CVROverlay _overlay;
    private readonly ulong _handle;
    private readonly double _distanceM;
    private double _diameterDeg;
    private readonly bool _ownsOpenVr;
    private IntPtr _textureBuffer;
    private bool _disposed;

    public DotShape Shape { get; private set; }

    private DotOverlay(CVROverlay overlay, ulong handle, double distanceM, double diameterDeg, bool ownsOpenVr, IntPtr textureBuffer)
    {
        _overlay = overlay;
        _handle = handle;
        _distanceM = distanceM;
        _diameterDeg = diameterDeg;
        _ownsOpenVr = ownsOpenVr;
        _textureBuffer = textureBuffer;
    }

    /// <summary>
    /// Creates a (hidden) marker whose outer edge spans dotDiameterDeg as seen from the head.
    /// With startOpenVr = true this also starts OpenVR as an overlay app. Returns null and sets error on failure.
    /// </summary>
    public static DotOverlay? Create(double distanceM, double dotDiameterDeg, out string error,
        string overlayKey = DefaultOverlayKey, bool startOpenVr = true, DotShape shape = DotShape.Dot)
    {
        error = "";

        if (startOpenVr)
        {
            try
            {
                EVRInitError initError = EVRInitError.None;
                OpenVR.Init(ref initError, EVRApplicationType.VRApplication_Overlay);
                if (initError != EVRInitError.None)
                {
                    error = $"OpenVR init failed: {initError} ({OpenVR.GetStringForHmdError(initError)}). Is SteamVR running?";
                    return null;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is BadImageFormatException || ex is EntryPointNotFoundException)
            {
                error = $"Could not load openvr_api.dll ({ex.Message}). It must sit next to TargetCalibrator.exe.";
                return null;
            }
        }

        CVROverlay overlay = OpenVR.Overlay;
        if (overlay == null)
        {
            error = "OpenVR started but the overlay interface is not available.";
            if (startOpenVr) OpenVR.Shutdown();
            return null;
        }

        ulong handle = 0;
        EVROverlayError err = overlay.CreateOverlay(overlayKey, "Gaze calibrator " + overlayKey, ref handle);
        if (err != EVROverlayError.None)
        {
            error = $"CreateOverlay failed: {err}. If another copy of this program is still running, close it first.";
            if (startOpenVr) OpenVR.Shutdown();
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(TextureSize * TextureSize * 4);
        var dot = new DotOverlay(overlay, handle, distanceM, dotDiameterDeg, startOpenVr, buffer);

        string? problem =
            Check(overlay.SetOverlayColor(handle, 1f, 1f, 1f), "SetOverlayColor") ??
            Check(overlay.SetOverlayAlpha(handle, 1f), "SetOverlayAlpha") ??
            dot.SetShape(shape);
        if (problem != null)
        {
            error = problem;
            dot.Dispose();
            return null;
        }

        return dot;
    }

    private static string? Check(EVROverlayError result, string what)
        => result == EVROverlayError.None ? null : $"{what} failed: {result}";

    // Radius (in texture pixels) of the outer edge of each shape; the quad is sized so this edge spans the requested angle.
    private static double OuterRadius(DotShape shape)
    {
        switch (shape)
        {
            case DotShape.Cross: return 28.5;
            case DotShape.Bullseye: return 24.5;
            case DotShape.Ring: return 29.5;
            case DotShape.Plane: return TextureSize / 2.0;
            default: return 30.0;
        }
    }

    /// <summary>Switches the look of the marker (re-sends the texture, so use it between targets, not every frame).</summary>
    public string? SetShape(DotShape shape)
    {
        byte[] pixels = BuildRgba(shape);
        Marshal.Copy(pixels, 0, _textureBuffer, pixels.Length);

        Shape = shape;

        return
            Check(_overlay.SetOverlayWidthInMeters(_handle, QuadWidthM(shape)), "SetOverlayWidthInMeters") ??
            Check(_overlay.SetOverlayRaw(_handle, _textureBuffer, (uint)TextureSize, (uint)TextureSize, 4), "SetOverlayRaw");
    }

    // Width of the quad so that the outer edge of the shape spans the current diameter as seen from the head.
    private float QuadWidthM(DotShape shape)
    {
        double angle = Math.Min(_diameterDeg, 170.0);
        double outerDiameterM = 2.0 * _distanceM * Math.Tan(angle * Math.PI / 360.0);
        double outerFractionOfQuad = (2.0 * OuterRadius(shape)) / TextureSize;
        return (float)(outerDiameterM / outerFractionOfQuad);
    }

    /// <summary>Changes the size of the marker (outer edge, degrees). Cheap: no texture is re-sent.</summary>
    public string? SetDiameter(double diameterDeg)
    {
        _diameterDeg = Math.Max(0.1, diameterDeg);
        return Check(_overlay.SetOverlayWidthInMeters(_handle, QuadWidthM(Shape)), "SetOverlayWidthInMeters");
    }

    // RGBA, 4 bytes per pixel.
    private static byte[] BuildRgba(DotShape shape)
    {
        var data = new byte[TextureSize * TextureSize * 4];
        double centre = (TextureSize - 1) / 2.0;
        for (int y = 0; y < TextureSize; y++)
        {
            for (int x = 0; x < TextureSize; x++)
            {
                double dx = x - centre;
                double dy = y - centre;
                double r = Math.Sqrt(dx * dx + dy * dy);
                double adx = Math.Abs(dx);
                double ady = Math.Abs(dy);

                byte value;
                double alpha;
                switch (shape)
                {
                    case DotShape.Cross:
                    {
                        bool white = (adx <= 3.0 && ady <= 26.0) || (ady <= 3.0 && adx <= 26.0);
                        bool outline = (adx <= 5.5 && ady <= 28.5) || (ady <= 5.5 && adx <= 28.5);
                        value = white ? (byte)255 : (byte)0;
                        alpha = outline ? 1.0 : 0.0;
                        break;
                    }
                    case DotShape.Bullseye:
                    {
                        if (r <= 3.0) value = 0;
                        else if (r <= 9.0) value = 255;
                        else if (r <= 13.0) value = 0;
                        else if (r <= 19.0) value = 255;
                        else value = 0;
                        alpha = Math.Clamp(24.5 - r + 0.5, 0.0, 1.0);
                        break;
                    }
                    case DotShape.Plane:
                    {
                        value = 110;
                        alpha = 1.0;
                        break;
                    }
                    case DotShape.Ring:
                    {
                        value = (r >= 21.0 && r <= 26.0) ? (byte)255 : (byte)0;
                        alpha = Math.Clamp(r - 17.5, 0.0, 1.0) * Math.Clamp(30.0 - r, 0.0, 1.0);
                        break;
                    }
                    default:
                    {
                        // Black pinhole, white disc, black ring, one pixel of soft edge on the outside.
                        value = (r <= 3.0 || r > 24.0) ? (byte)0 : (byte)255;
                        alpha = Math.Clamp(30.0 - r + 0.5, 0.0, 1.0);
                        break;
                    }
                }

                int i = (y * TextureSize + x) * 4;
                data[i + 0] = value;
                data[i + 1] = value;
                data[i + 2] = value;
                data[i + 3] = (byte)Math.Round(alpha * 255.0);
            }
        }
        return data;
    }

    /// <summary>Places the marker at the given direction, relative to the head, at the fixed distance.</summary>
    public string? MoveTo(double yawDeg, double pitchDeg)
    {
        double yaw = yawDeg * Math.PI / 180.0;
        double pitch = pitchDeg * Math.PI / 180.0;

        // Unit direction in the toolkit's gaze frame: +x left, +y up, +z forward.
        double gx = Math.Sin(yaw) * Math.Cos(pitch);
        double gy = Math.Sin(pitch);
        double gz = Math.Cos(yaw) * Math.Cos(pitch);

        // Position in OpenVR head space: +x right, +y up, -z forward.
        double px = -gx * _distanceM;
        double py = gy * _distanceM;
        double pz = -gz * _distanceM;

        // Turn the quad to face the head: its +z axis points back at the origin.
        double[] zAxis = { gx, -gy, gz };
        double[] xAxis = Normalize(Cross(new[] { 0.0, 1.0, 0.0 }, zAxis));
        double[] yAxis = Cross(zAxis, xAxis);

        HmdMatrix34_t m = new HmdMatrix34_t
        {
            m0 = (float)xAxis[0], m1 = (float)yAxis[0], m2 = (float)zAxis[0], m3 = (float)px,
            m4 = (float)xAxis[1], m5 = (float)yAxis[1], m6 = (float)zAxis[1], m7 = (float)py,
            m8 = (float)xAxis[2], m9 = (float)yAxis[2], m10 = (float)zAxis[2], m11 = (float)pz,
        };

        return Check(
            _overlay.SetOverlayTransformTrackedDeviceRelative(_handle, OpenVR.k_unTrackedDeviceIndex_Hmd, ref m),
            "SetOverlayTransformTrackedDeviceRelative");
    }

    /// <summary>How see-through the marker is: 1 = solid, lower = fainter.</summary>
    public string? SetOpacity(float alpha) => Check(_overlay.SetOverlayAlpha(_handle, alpha), "SetOverlayAlpha");

    /// <summary>Overlays with a higher number are drawn on top of those with a lower one.</summary>
    public string? SetSortOrder(uint order) => Check(_overlay.SetOverlaySortOrder(_handle, order), "SetOverlaySortOrder");

    public string? Show() => Check(_overlay.ShowOverlay(_handle), "ShowOverlay");

    public string? Hide() => Check(_overlay.HideOverlay(_handle), "HideOverlay");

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
        if (_ownsOpenVr) OpenVR.Shutdown();
        if (_textureBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_textureBuffer);
            _textureBuffer = IntPtr.Zero;
        }
    }
}
