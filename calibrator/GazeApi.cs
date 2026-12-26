// GazeApi.cs
// Reads PSVR2 eye tracking through PSVR2Toolkit's CAPI (same approach as the toolkit's own loader,
// psvr2tk_capi_loader.cpp): find the folder of psvr2_toolkit_capi.dll, load it with
// LOAD_WITH_ALTERED_SEARCH_PATH, look the functions up by name and call them.

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace TargetCalibrator;

// ---------- Native loading ----------

internal static class Native
{
    public const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x00000008;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr LoadLibraryExW(string fileName, IntPtr hFile, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
    public static extern IntPtr GetProcAddress(IntPtr module, string procName);
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int InitFn();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate void DeinitFn();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
[return: MarshalAs(UnmanagedType.U1)]
internal delegate bool DriverActiveFn();

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
[return: MarshalAs(UnmanagedType.U1)]
internal delegate bool GazeStatusFn(IntPtr gazeStatus, uint timeoutMs);

// ---------- hmd2_gaze_status_t (from hmd2_gaze.h; the header asserts sizeof == 0x148 = 328) ----------
// The C structs are not packed, so natural alignment applies. C# "Sequential" does the same.
// Every "bool" in the C header is a 32-bit enum, so they are uint here.

[StructLayout(LayoutKind.Sequential)]
internal struct Vec2 { public float X, Y; }

[StructLayout(LayoutKind.Sequential)]
internal struct Vec3 { public float X, Y, Z; }

[StructLayout(LayoutKind.Sequential)]
internal struct LensConfig { public Vec3 Left, Right; }

[StructLayout(LayoutKind.Sequential)]
internal struct WearableEye
{
    public uint IsGazeOriginValid;
    public Vec3 GazeOriginMm;
    public uint IsGazeDirValid;
    public Vec3 GazeDirNorm;
    public uint IsPupilDiaValid;
    public float PupilDiaMm;
    public uint IsPupilPosInSensorAreaValid;
    public Vec2 PupilPosInSensorArea;
    public uint IsPosGuideValid;
    public Vec2 PosGuide;
    public uint IsBlinkValid;
    public uint Blink;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WearableData
{
    public long Timestamp;
    public uint FrameCounter;
    public WearableEye Left;
    public WearableEye Right;
    public uint IsGazeOriginCombinedValid;
    public Vec3 GazeOriginCombinedMm;
    public uint IsGazeDirCombinedValid;
    public Vec3 GazeDirCombinedNorm;
    public uint IsConvergenceDistanceValid;
}

[StructLayout(LayoutKind.Sequential)]
internal struct FoveatedGaze
{
    public long Timestamp;
    public uint FrameCounter;
    public uint TrackingState;
    public Vec3 GazeDirLeftNorm;
    public Vec3 GazeDirRightNorm;
    public Vec3 GazeDirCombinedNorm;
    public float ConvergenceDistanceMm;
}

[StructLayout(LayoutKind.Sequential)]
internal struct GazeStatus
{
    public byte Magic0, Magic1;
    public ushort Version;
    public uint Size;
    public float ExpL, ExpR;
    public uint LedStatus;
    public uint ExpCounterL, ExpCounterR;
    public uint LedCounter;
    public int DspReturnCode;
    public LensConfig LensConfig;
    public uint UserCalibrationId;
    public Vec3 FrGazeOrigin;
    public byte EnabledEye;
    public byte MotorSequence;
    public byte MotorStrength;
    public WearableData Wearable;
    public FoveatedGaze Foveated;
}


// ---------- Reader ----------

internal sealed class GazeReader : IDisposable
{
    private const int ExpectedStatusSize = 0x148; // 328, from the static_assert in hmd2_gaze.h
    private const string DefaultDllFolder =
        @"C:\Program Files (x86)\Steam\steamapps\common\PlayStation VR2 App\SteamVR_Plug-In\bin\win64";

    private readonly DeinitFn _deinit;
    private readonly DriverActiveFn _active;
    private readonly GazeStatusFn _gaze;
    private readonly IntPtr _buffer;
    private bool _disposed;

    private GazeReader(DeinitFn deinit, DriverActiveFn active, GazeStatusFn gaze, IntPtr buffer)
    {
        _deinit = deinit;
        _active = active;
        _gaze = gaze;
        _buffer = buffer;
    }

    private static string ResultName(int code) => code switch
    {
        0 => "OK",
        -1 => "DRIVER_INACTIVE",
        -2 => "NO_SLOT",
        -3 => "TIMEOUT",
        -4 => "INVALID_PARAMETER",
        _ => "unknown",
    };

    /// <summary>Loads the toolkit API and claims a slot. Returns null and sets error on failure.</summary>
    public static GazeReader? Open(string? folderArg, out string error)
    {
        error = "";

        // Check our copy of the struct is the right size before touching anything.
        int structSize = Marshal.SizeOf<GazeStatus>();
        if (structSize != ExpectedStatusSize)
        {
            error = $"Struct size mismatch: C# says {structSize} bytes, the header says {ExpectedStatusSize}. A field in GazeApi.cs is wrong.";
            return null;
        }

        string dllFolder;
        if (folderArg != null)
        {
            dllFolder = folderArg;
            Console.WriteLine($"Using DLL folder from the command line: {dllFolder}");
        }
        else
        {
            string pathFile = Path.Combine(Path.GetTempPath(), "psvr2tk_capi_path.txt");
            if (File.Exists(pathFile))
            {
                dllFolder = (File.ReadLines(pathFile).FirstOrDefault() ?? "").Trim();
                Console.WriteLine($"Folder from {pathFile}: {dllFolder}");
            }
            else
            {
                dllFolder = DefaultDllFolder;
                Console.WriteLine($"{pathFile} does not exist (SteamVR may not have started yet).");
                Console.WriteLine($"Falling back to: {dllFolder}");
            }
        }

        string dllPath = Path.Combine(dllFolder, "psvr2_toolkit_capi.dll");
        if (!File.Exists(dllPath))
        {
            error = $"Cannot find {dllPath}. Pass the folder as an argument, for example:  dotnet run -- \"C:\\path\\to\\win64\"";
            return null;
        }

        IntPtr module = Native.LoadLibraryExW(dllPath, IntPtr.Zero, Native.LOAD_WITH_ALTERED_SEARCH_PATH);
        if (module == IntPtr.Zero)
        {
            error = $"LoadLibrary failed for {dllPath} (Windows error {Marshal.GetLastWin32Error()}).";
            return null;
        }

        IntPtr pInit = Native.GetProcAddress(module, "psvr2_toolkit_init");
        IntPtr pDeinit = Native.GetProcAddress(module, "psvr2_toolkit_deinit");
        IntPtr pActive = Native.GetProcAddress(module, "psvr2_toolkit_get_driver_active");
        IntPtr pGaze = Native.GetProcAddress(module, "psvr2_toolkit_gaze_status");
        if (pInit == IntPtr.Zero || pDeinit == IntPtr.Zero || pActive == IntPtr.Zero || pGaze == IntPtr.Zero)
        {
            error = "The DLL loaded but one of the expected functions was not found. This build of the toolkit may have a different API.";
            return null;
        }

        var init = Marshal.GetDelegateForFunctionPointer<InitFn>(pInit);
        var deinit = Marshal.GetDelegateForFunctionPointer<DeinitFn>(pDeinit);
        var active = Marshal.GetDelegateForFunctionPointer<DriverActiveFn>(pActive);
        var gaze = Marshal.GetDelegateForFunctionPointer<GazeStatusFn>(pGaze);

        int initResult = init();
        Console.WriteLine($"psvr2_toolkit_init -> {initResult} ({ResultName(initResult)})");
        if (initResult != 0)
        {
            error = $"psvr2_toolkit_init failed: {ResultName(initResult)}.";
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal(structSize);
        return new GazeReader(deinit, active, gaze, buffer);
    }

    public bool DriverActive => _active();

    /// <summary>
    /// Waits up to timeoutMs. Returns true only if a NEW sample arrived since the last call,
    /// and only then is status filled in.
    /// </summary>
    public bool Read(uint timeoutMs, out GazeStatus status)
    {
        bool isNew = _gaze(_buffer, timeoutMs);
        status = isNew ? Marshal.PtrToStructure<GazeStatus>(_buffer) : default;
        return isNew;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _deinit();
        Marshal.FreeHGlobal(_buffer);
    }
}
