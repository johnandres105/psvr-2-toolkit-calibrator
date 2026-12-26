// WornMode.cs  (run with:  dotnet run -- --worn)
// A test for the "headset put on / taken off" signal. It connects to SteamVR as a background overlay program and prints
// a line every time SteamVR reports a change for the headset: its activity level (user interaction = on your face,
// idle / standby = not), the "user interaction started / ended" events, and standby events.
// Put the headset on and take it off a few times, a few seconds each, and send me the text it printed.
// It changes nothing, draws nothing and saves nothing. Ctrl+C (or SteamVR quitting) ends it.
//
// Options:  --seconds N   stop by itself after N seconds (default: run until you press Ctrl+C)

#nullable enable

using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Valve.VR;

namespace TargetCalibrator;

internal static class WornMode
{
    public static int Run(string[] args)
    {
        double limit = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--seconds" && i + 1 < args.Length && ModeCommon.TryNumber(args[i + 1], out double v))
            {
                limit = Math.Max(5, v);
                i++;
            }
        }

        EVRInitError initError = EVRInitError.None;
        try
        {
            OpenVR.Init(ref initError, EVRApplicationType.VRApplication_Overlay);
        }
        catch (Exception ex) when (ex is DllNotFoundException || ex is BadImageFormatException || ex is EntryPointNotFoundException)
        {
            Console.WriteLine($"Could not load openvr_api.dll ({ex.Message}). It must sit next to TargetCalibrator.exe.");
            return 1;
        }
        if (initError != EVRInitError.None)
        {
            Console.WriteLine($"OpenVR init failed: {initError} ({OpenVR.GetStringForHmdError(initError)}). Is SteamVR running?");
            return 1;
        }

        try
        {
            CVRSystem? sys = OpenVR.System;
            if (sys == null)
            {
                Console.WriteLine("OpenVR started but the system interface is not available.");
                return 1;
            }

            string Prop(ETrackedDeviceProperty p)
            {
                var sb = new System.Text.StringBuilder(256);
                ETrackedPropertyError err = ETrackedPropertyError.TrackedProp_Success;
                sys.GetStringTrackedDeviceProperty(OpenVR.k_unTrackedDeviceIndex_Hmd, p, sb, (uint)sb.Capacity, ref err);
                return err == ETrackedPropertyError.TrackedProp_Success ? sb.ToString() : "(" + err + ")";
            }

            Console.WriteLine($"Headset: manufacturer {Prop(ETrackedDeviceProperty.Prop_ManufacturerName_String)}, model {Prop(ETrackedDeviceProperty.Prop_ModelNumber_String)}, tracking system {Prop(ETrackedDeviceProperty.Prop_TrackingSystemName_String)}");
            Console.WriteLine("Put the headset on and take it off a few times (a few seconds each). Every change is printed below. Ctrl+C ends this.");
            Console.WriteLine();

            bool running = true;
            Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; running = false; };

            var clock = Stopwatch.StartNew();
            EDeviceActivityLevel last = (EDeviceActivityLevel)(-99);
            uint evSize = (uint)Marshal.SizeOf<VREvent_t>();
            while (running && (limit <= 0 || clock.Elapsed.TotalSeconds < limit))
            {
                EDeviceActivityLevel level = sys.GetTrackedDeviceActivityLevel(OpenVR.k_unTrackedDeviceIndex_Hmd);
                if (level != last)
                {
                    Console.WriteLine($"{Stamp(clock)}  activity level: {level}   {Meaning(level)}");
                    last = level;
                }

                var ev = new VREvent_t();
                while (sys.PollNextEvent(ref ev, evSize))
                {
                    var type = (EVREventType)ev.eventType;
                    bool forHmd = ev.trackedDeviceIndex == OpenVR.k_unTrackedDeviceIndex_Hmd;
                    switch (type)
                    {
                        case EVREventType.VREvent_TrackedDeviceUserInteractionStarted:
                        case EVREventType.VREvent_TrackedDeviceUserInteractionEnded:
                        case EVREventType.VREvent_EnterStandbyMode:
                        case EVREventType.VREvent_LeaveStandbyMode:
                            Console.WriteLine($"{Stamp(clock)}  event: {type}  (device {ev.trackedDeviceIndex}{(forHmd ? ", the headset" : "")})");
                            break;
                        case EVREventType.VREvent_TrackedDeviceActivated:
                        case EVREventType.VREvent_TrackedDeviceDeactivated:
                            if (forHmd) Console.WriteLine($"{Stamp(clock)}  event: {type}  (the headset)");
                            break;
                        case EVREventType.VREvent_Quit:
                            Console.WriteLine($"{Stamp(clock)}  SteamVR is quitting.");
                            running = false;
                            break;
                    }
                }
                System.Threading.Thread.Sleep(50);
            }
            Console.WriteLine("Finished.");
        }
        finally
        {
            OpenVR.Shutdown();
        }
        return 0;
    }

    private static string Stamp(Stopwatch clock) => clock.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture).PadLeft(6) + " s";

    private static string Meaning(EDeviceActivityLevel level) => level switch
    {
        EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction => "(on your face / being used)",
        EDeviceActivityLevel.k_EDeviceActivityLevel_UserInteraction_Timeout => "(in use, but nothing moved for a while)",
        EDeviceActivityLevel.k_EDeviceActivityLevel_Idle => "(not in use)",
        EDeviceActivityLevel.k_EDeviceActivityLevel_Idle_Timeout => "(not in use for a while)",
        EDeviceActivityLevel.k_EDeviceActivityLevel_Standby => "(standby)",
        _ => "",
    };
}
