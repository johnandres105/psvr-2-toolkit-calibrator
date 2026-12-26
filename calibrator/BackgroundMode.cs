// BackgroundMode.cs
// "--hidden": hides the console window and writes everything the program prints to a log file instead.
// SteamVR starts the calibrator this way (see --install), so nothing is left on screen. Nothing is ever deleted:
// when the log gets big it is renamed with a time stamp and a new one is started.

#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TargetCalibrator;

internal static class BackgroundMode
{
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const long MaxLogBytes = 2_000_000;

    public static string LogPath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSVR2GazeCalibration");
        return Path.Combine(dir, "watch.log");
    }

    public static void Start()
    {
        try
        {
            IntPtr w = GetConsoleWindow();
            if (w != IntPtr.Zero) ShowWindow(w, 0);   // SW_HIDE
        }
        catch
        {
            // A visible window is not a problem.
        }

        try
        {
            string path = LogPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && new FileInfo(path).Length > MaxLogBytes)
                File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, $"watch_{DateTime.Now:yyyyMMdd_HHmmss}.log"));

            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(writer);
            Console.SetError(writer);
            Console.WriteLine();
            Console.WriteLine($"==== started {DateTime.Now:yyyy-MM-dd HH:mm:ss} (hidden) ====");

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try { Console.WriteLine($"{DateTime.Now:HH:mm:ss} CRASH: {e.ExceptionObject}"); } catch { }
            };
        }
        catch
        {
            // No log file: carry on without one.
        }
    }
}
