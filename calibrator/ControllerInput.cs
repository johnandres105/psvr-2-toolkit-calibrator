// ControllerInput.cs
// Reads the two thumbsticks and the Square button of the PS VR2 Sense controllers through SteamVR's older
// "controller state" call. I do not know in advance which axis number or button bit SteamVR uses for them,
// so a short guided setup asks you to push each stick and press Square, notices what changed, and saves
// that mapping to Documents\PSVR2GazeInput.json. Delete that file (or use --rebind) to redo the setup.
//
// If SteamVR does not hand controller input to this program at all, the setup says so and prints the raw
// values it saw, and the program falls back to keyboard keys instead.

#nullable enable

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Valve.VR;

namespace TargetCalibrator;

internal sealed class InputBindings
{
    public int LeftStickAxis { get; set; } = -1;
    public int RightStickAxis { get; set; } = -1;
    public double LeftXSign { get; set; } = 1;
    public double LeftYSign { get; set; } = 1;
    public double RightXSign { get; set; } = 1;
    public double RightYSign { get; set; } = 1;
    public string SquareHand { get; set; } = "left";
    public int SquareBit { get; set; } = -1;
    public string TriangleHand { get; set; } = "left";
    public int TriangleBit { get; set; } = -1;
    public string CircleHand { get; set; } = "right";
    public int CircleBit { get; set; } = -1;
}

// What the controllers are doing right now. x + = right, y + = up (after the saved signs are applied).
internal struct PadFrame
{
    public bool Valid;
    public double LX, LY, RX, RY;
    public bool Square;
    public bool Triangle;
    public bool Circle;
}

internal sealed class ControllerInput
{
    private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private const uint InvalidDevice = uint.MaxValue;

    private readonly CVRSystem _sys;
    private readonly InputBindings _b;
    private uint _left = InvalidDevice;
    private uint _right = InvalidDevice;
    private double _lastRoleCheck = -10;

    public ControllerInput(CVRSystem sys, InputBindings bindings)
    {
        _sys = sys;
        _b = bindings;
    }

    public static string BindingPath()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PSVR2GazeInput.json");

    public static InputBindings? LoadBindings()
    {
        try
        {
            string path = BindingPath();
            if (!File.Exists(path)) return null;
            InputBindings? b = JsonSerializer.Deserialize<InputBindings>(File.ReadAllText(path), JsonOpts);
            if (b == null || b.LeftStickAxis < 0 || b.RightStickAxis < 0 || b.SquareBit < 0 || b.SquareBit > 63) return null;
            return b;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveBindings(InputBindings b)
    {
        try
        {
            File.WriteAllText(BindingPath(), JsonSerializer.Serialize(b, JsonOpts));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not save the controller mapping: {ex.Message}");
        }
    }

    private static bool ReadState(CVRSystem sys, uint device, out VRControllerState_t state)
    {
        state = new VRControllerState_t();
        if (device == InvalidDevice) return false;
        return sys.GetControllerState(device, ref state, (uint)Marshal.SizeOf<VRControllerState_t>());
    }

    private static VRControllerAxis_t Axis(VRControllerState_t s, int i)
    {
        switch (i)
        {
            case 0: return s.rAxis0;
            case 1: return s.rAxis1;
            case 2: return s.rAxis2;
            case 3: return s.rAxis3;
            default: return s.rAxis4;
        }
    }

    // ----- Live reading -----

    public PadFrame Poll(double nowSeconds)
    {
        var f = new PadFrame();

        // Controller roles can change (a controller wakes up or is swapped), so look them up about once a second.
        if (nowSeconds - _lastRoleCheck > 1.0)
        {
            _lastRoleCheck = nowSeconds;
            _left = _sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand);
            _right = _sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.RightHand);
        }

        bool haveLeft = ReadState(_sys, _left, out VRControllerState_t ls);
        bool haveRight = ReadState(_sys, _right, out VRControllerState_t rs);

        if (haveLeft)
        {
            f.Valid = true;
            VRControllerAxis_t a = Axis(ls, _b.LeftStickAxis);
            f.LX = a.x * _b.LeftXSign;
            f.LY = a.y * _b.LeftYSign;
        }

        if (haveRight)
        {
            f.Valid = true;
            VRControllerAxis_t a = Axis(rs, _b.RightStickAxis);
            f.RX = a.x * _b.RightXSign;
            f.RY = a.y * _b.RightYSign;
        }

        f.Square = Pressed(_b.SquareHand, _b.SquareBit, haveLeft, ls, haveRight, rs);
        f.Triangle = Pressed(_b.TriangleHand, _b.TriangleBit, haveLeft, ls, haveRight, rs);
        f.Circle = Pressed(_b.CircleHand, _b.CircleBit, haveLeft, ls, haveRight, rs);
        return f;
    }

    private static bool Pressed(string hand, int bit, bool haveLeft, VRControllerState_t left, bool haveRight, VRControllerState_t right)
    {
        if (bit < 0 || bit > 63) return false;
        ulong mask = 1UL << bit;
        if (hand == "left") return haveLeft && (left.ulButtonPressed & mask) != 0;
        return haveRight && (right.ulButtonPressed & mask) != 0;
    }

    // ----- Guided setup -----

    /// <summary>
    /// Asks the user to push each stick and press Square, and works out the mapping. Returns null if nothing
    /// could be detected (and prints what the controllers reported, so the cause can be diagnosed).
    /// </summary>
    public static InputBindings? RunSetup(CVRSystem sys, Action<string> say, Func<bool> cancelled, InputBindings? existing = null)
    {
        uint left = sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.LeftHand);
        uint right = sys.GetTrackedDeviceIndexForControllerRole(ETrackedControllerRole.RightHand);
        if (left == InvalidDevice || right == InvalidDevice)
        {
            Console.WriteLine($"SteamVR does not report both controllers (left index {Describe(left)}, right index {Describe(right)}). Are both switched on and tracked?");
            return null;
        }

        // With an existing mapping only the buttons that are still missing are asked for.
        var b = existing ?? new InputBindings();

        if (existing == null)
        {
            if (!FindStick(sys, left, "left", vertical: true, say, cancelled, out int leftAxis, out double leftY)) return Fail(sys, left, right);
            if (!FindStick(sys, left, "left", vertical: false, say, cancelled, out int leftAxisX, out double leftX)) return Fail(sys, left, right);
            if (leftAxisX != leftAxis) Console.WriteLine($"  Note: left stick up used axis {leftAxis} but right used axis {leftAxisX}; using {leftAxis}.");
            b.LeftStickAxis = leftAxis;
            b.LeftYSign = leftY;
            b.LeftXSign = leftX;

            if (!FindStick(sys, right, "right", vertical: true, say, cancelled, out int rightAxis, out double rightY)) return Fail(sys, left, right);
            if (!FindStick(sys, right, "right", vertical: false, say, cancelled, out int rightAxisX, out double rightX)) return Fail(sys, left, right);
            if (rightAxisX != rightAxis) Console.WriteLine($"  Note: right stick up used axis {rightAxis} but right used axis {rightAxisX}; using {rightAxis}.");
            b.RightStickAxis = rightAxis;
            b.RightYSign = rightY;
            b.RightXSign = rightX;

            if (!FindButton(sys, left, right, "Square", say, cancelled, out string squareHand, out int squareBit)) return Fail(sys, left, right);
            b.SquareHand = squareHand;
            b.SquareBit = squareBit;
        }

        if (b.TriangleBit < 0)
        {
            if (!FindButton(sys, left, right, "Triangle", say, cancelled, out string triangleHand, out int triangleBit)) return Fail(sys, left, right);
            b.TriangleHand = triangleHand;
            b.TriangleBit = triangleBit;
        }
        if (b.CircleBit < 0)
        {
            if (!FindButton(sys, left, right, "Circle", say, cancelled, out string circleHand, out int circleBit)) return Fail(sys, left, right);
            b.CircleHand = circleHand;
            b.CircleBit = circleBit;
        }

        Console.WriteLine($"  Mapping: left stick axis {b.LeftStickAxis}, right stick axis {b.RightStickAxis}, " +
                          $"Square = bit {b.SquareBit} ({b.SquareHand}), Triangle = bit {b.TriangleBit} ({b.TriangleHand}), Circle = bit {b.CircleBit} ({b.CircleHand}).");
        return b;
    }

    private static string Describe(uint device) => device == InvalidDevice ? "none" : device.ToString();

    private static InputBindings? Fail(CVRSystem sys, uint left, uint right)
    {
        Console.WriteLine();
        Console.WriteLine("Could not detect that input. What SteamVR is reporting right now (please send me this):");
        foreach ((string name, uint dev) in new[] { ("left", left), ("right", right) })
        {
            if (ReadState(sys, dev, out VRControllerState_t s))
            {
                Console.WriteLine($"  {name} controller (index {dev}): pressed=0x{s.ulButtonPressed:X} touched=0x{s.ulButtonTouched:X} " +
                                  $"axis0=({s.rAxis0.x:F2},{s.rAxis0.y:F2}) axis1=({s.rAxis1.x:F2},{s.rAxis1.y:F2}) axis2=({s.rAxis2.x:F2},{s.rAxis2.y:F2}) " +
                                  $"axis3=({s.rAxis3.x:F2},{s.rAxis3.y:F2}) axis4=({s.rAxis4.x:F2},{s.rAxis4.y:F2})");
            }
            else
            {
                Console.WriteLine($"  {name} controller (index {Describe(dev)}): SteamVR would not give its state to this program.");
            }
        }
        return null;
    }

    // Waits for the user to push a stick fully up (vertical) or fully right (horizontal), on the given controller.
    private static bool FindStick(CVRSystem sys, uint device, string name, bool vertical, Action<string> say, Func<bool> cancelled,
        out int axis, out double sign)
    {
        axis = -1;
        sign = 1;

        // Let go of the stick before taking the resting values.
        WaitUntil(sys, device, 3.0, cancelled, s => AllAxesNearRest(s));
        if (!ReadState(sys, device, out VRControllerState_t baseline)) return false;

        say(vertical ? $"Push the {name} stick all the way up, and hold it." : $"Now push the {name} stick all the way to the right, and hold it.");

        int bestAxis = -1;
        double bestDelta = 0;
        int held = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 25 && !cancelled())
        {
            if (!ReadState(sys, device, out VRControllerState_t s)) return false;

            int a = -1;
            double delta = 0;
            for (int i = 0; i < 5; i++)
            {
                VRControllerAxis_t now = Axis(s, i);
                VRControllerAxis_t was = Axis(baseline, i);
                double d = vertical ? now.y - was.y : now.x - was.x;
                if (Math.Abs(d) > Math.Abs(delta))
                {
                    delta = d;
                    a = i;
                }
            }

            if (a >= 0 && Math.Abs(delta) >= 0.7 && (a == bestAxis || bestAxis < 0))
            {
                bestAxis = a;
                bestDelta = delta;
                held++;
                if (held >= 8)
                {
                    axis = bestAxis;
                    sign = bestDelta >= 0 ? 1 : -1;
                    say("Got it. Let go.");
                    WaitUntil(sys, device, 5.0, cancelled, st => AllAxesNearRest(st));
                    return true;
                }
            }
            else
            {
                held = 0;
                bestAxis = -1;
            }
            Thread.Sleep(20);
        }
        return false;
    }

    private static bool FindButton(CVRSystem sys, uint left, uint right, string name, Action<string> say, Func<bool> cancelled,
        out string hand, out int bit)
    {
        hand = "left";
        bit = -1;
        if (!ReadState(sys, left, out VRControllerState_t baseL) || !ReadState(sys, right, out VRControllerState_t baseR)) return false;

        say($"Now press and hold the {name} button.");

        int held = 0;
        string seenHand = "";
        int seenBit = -1;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 25 && !cancelled())
        {
            string h = "";
            int bt = -1;
            if (ReadState(sys, left, out VRControllerState_t l))
            {
                ulong fresh = l.ulButtonPressed & ~baseL.ulButtonPressed;
                if (fresh != 0)
                {
                    h = "left";
                    bt = LowestBit(fresh);
                }
            }
            if (bt < 0 && ReadState(sys, right, out VRControllerState_t r))
            {
                ulong fresh = r.ulButtonPressed & ~baseR.ulButtonPressed;
                if (fresh != 0)
                {
                    h = "right";
                    bt = LowestBit(fresh);
                }
            }

            if (bt >= 0 && h == seenHand && bt == seenBit)
            {
                held++;
                if (held >= 6)
                {
                    hand = h;
                    bit = bt;
                    say("Got it. Let go.");
                    Thread.Sleep(600);
                    return true;
                }
            }
            else
            {
                held = bt >= 0 ? 1 : 0;
                seenHand = h;
                seenBit = bt;
            }
            Thread.Sleep(20);
        }
        return false;
    }

    private static int LowestBit(ulong v)
    {
        for (int i = 0; i < 64; i++)
        {
            if ((v & (1UL << i)) != 0) return i;
        }
        return -1;
    }

    private static bool AllAxesNearRest(VRControllerState_t s)
    {
        for (int i = 0; i < 5; i++)
        {
            VRControllerAxis_t a = Axis(s, i);
            if (Math.Abs(a.x) > 0.25 || Math.Abs(a.y) > 0.25) return false;
        }
        return true;
    }

    // Waits (up to the given number of seconds) until the condition holds for the controller's state.
    private static void WaitUntil(CVRSystem sys, uint device, double seconds, Func<bool> cancelled, Func<VRControllerState_t, bool> condition)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < seconds && !cancelled())
        {
            if (ReadState(sys, device, out VRControllerState_t s) && condition(s)) return;
            Thread.Sleep(20);
        }
    }
}
