// GazeCorrection.cs
// The correction that is applied to a raw tracker reading. It has two parts:
//   1. The straight-line fit from the dot test:  base = (measured - offset) / gain, per axis.
//   2. A 4 x 4 grid of adjustable control points ("zones"). Each point holds a small yaw/pitch nudge,
//      and the nudge for any gaze direction is blended smoothly (bilinear) from the four nearest points,
//      so nothing jumps when your gaze crosses from one zone to the next. Outside the grid the
//      outermost points are used unchanged.
//
// Angles are in degrees in the toolkit's gaze frame: yaw + = left, pitch + = up.
// Grid index = row * 4 + column. Row 0 is the highest pitch, column 0 the highest yaw (leftmost in your view).
// The knot angles must be listed from high to low.

#nullable enable

using System;

namespace TargetCalibrator;

internal sealed class GazeCorrection
{
    public const int Rows = 4;
    public const int Cols = 4;

    private static readonly double[] DefaultYawKnots = { 30, 10, -10, -30 };
    private static readonly double[] DefaultPitchKnots = { 24, 8, -8, -24 };

    private readonly Program.CalFile _cal;

    public GazeCorrection(Program.CalFile cal)
    {
        _cal = cal;
        if (cal.ZoneYawKnotsDeg == null || cal.ZoneYawKnotsDeg.Length != Cols) cal.ZoneYawKnotsDeg = (double[])DefaultYawKnots.Clone();
        if (cal.ZonePitchKnotsDeg == null || cal.ZonePitchKnotsDeg.Length != Rows) cal.ZonePitchKnotsDeg = (double[])DefaultPitchKnots.Clone();
        if (cal.ZoneNudgeYawDeg == null || cal.ZoneNudgeYawDeg.Length != Rows * Cols) cal.ZoneNudgeYawDeg = new double[Rows * Cols];
        if (cal.ZoneNudgePitchDeg == null || cal.ZoneNudgePitchDeg.Length != Rows * Cols) cal.ZoneNudgePitchDeg = new double[Rows * Cols];
    }

    public Program.CalFile File => _cal;

    public double KnotYaw(int col) => _cal.ZoneYawKnotsDeg[col];

    public double KnotPitch(int row) => _cal.ZonePitchKnotsDeg[row];

    public double[] NudgeYaw => _cal.ZoneNudgeYawDeg;

    public double[] NudgePitch => _cal.ZoneNudgePitchDeg;

    /// <summary>Turns a raw tracker reading into the corrected direction.</summary>
    public (double Yaw, double Pitch) Apply(double yawDeg, double pitchDeg)
    {
        double y = (yawDeg - _cal.Yaw.OffsetDeg) / _cal.Yaw.Gain;
        double p = (pitchDeg - _cal.Pitch.OffsetDeg) / _cal.Pitch.Gain;

        Locate(_cal.ZoneYawKnotsDeg, y, out int c0, out int c1, out double tc);
        Locate(_cal.ZonePitchKnotsDeg, p, out int r0, out int r1, out double tr);

        double dy = Blend(_cal.ZoneNudgeYawDeg, r0, r1, c0, c1, tr, tc);
        double dp = Blend(_cal.ZoneNudgePitchDeg, r0, r1, c0, c1, tr, tc);
        return (y + dy, p + dp);
    }

    /// <summary>Only the straight-line part of the correction (no zone nudges).</summary>
    public (double Yaw, double Pitch) Base(double yawDeg, double pitchDeg)
        => ((yawDeg - _cal.Yaw.OffsetDeg) / _cal.Yaw.Gain, (pitchDeg - _cal.Pitch.OffsetDeg) / _cal.Pitch.Gain);

    /// <summary>
    /// Adds a nudge that is shared out between the four control points around a position, in proportion to the
    /// weights Apply() uses there. The position must be given in the straight-line-corrected angles (see Base).
    /// The result is clamped to +/- limitDeg per point.
    /// </summary>
    public void AddNudge(double baseYawDeg, double basePitchDeg, double dYawDeg, double dPitchDeg, double limitDeg)
    {
        Locate(_cal.ZoneYawKnotsDeg, baseYawDeg, out int c0, out int c1, out double tc);
        Locate(_cal.ZonePitchKnotsDeg, basePitchDeg, out int r0, out int r1, out double tr);

        Spread(r0, c0, (1 - tr) * (1 - tc), dYawDeg, dPitchDeg, limitDeg);
        Spread(r0, c1, (1 - tr) * tc, dYawDeg, dPitchDeg, limitDeg);
        Spread(r1, c0, tr * (1 - tc), dYawDeg, dPitchDeg, limitDeg);
        Spread(r1, c1, tr * tc, dYawDeg, dPitchDeg, limitDeg);
    }

    /// <summary>
    /// Sets the nudge of one control point so that a reading taken at (baseYaw, basePitch) - given in straight-line-corrected
    /// angles - comes out at the target direction. Takes the other control points' current nudges into account.
    /// Returns false if the reading is not close enough to that control point for it to decide the result.
    /// </summary>
    public bool SetNudgeToHit(int row, int col, double baseYawDeg, double basePitchDeg,
        double targetYawDeg, double targetPitchDeg, double limitDeg)
    {
        Locate(_cal.ZoneYawKnotsDeg, baseYawDeg, out int c0, out int c1, out double tc);
        Locate(_cal.ZonePitchKnotsDeg, basePitchDeg, out int r0, out int r1, out double tr);

        var w = new double[Rows * Cols];
        w[r0 * Cols + c0] += (1 - tr) * (1 - tc);
        w[r0 * Cols + c1] += (1 - tr) * tc;
        w[r1 * Cols + c0] += tr * (1 - tc);
        w[r1 * Cols + c1] += tr * tc;

        int k = row * Cols + col;
        if (w[k] < 0.5) return false;

        double otherYaw = 0, otherPitch = 0;
        for (int i = 0; i < w.Length; i++)
        {
            if (i == k) continue;
            otherYaw += w[i] * _cal.ZoneNudgeYawDeg[i];
            otherPitch += w[i] * _cal.ZoneNudgePitchDeg[i];
        }

        _cal.ZoneNudgeYawDeg[k] = Math.Clamp((targetYawDeg - baseYawDeg - otherYaw) / w[k], -limitDeg, limitDeg);
        _cal.ZoneNudgePitchDeg[k] = Math.Clamp((targetPitchDeg - basePitchDeg - otherPitch) / w[k], -limitDeg, limitDeg);
        return true;
    }

    /// <summary>Fills w (16 entries) with the weights the four control points around a position get. Position in straight-line-corrected angles.</summary>
    public void Weights(double baseYawDeg, double basePitchDeg, double[] w)
    {
        Array.Clear(w, 0, w.Length);
        Locate(_cal.ZoneYawKnotsDeg, baseYawDeg, out int c0, out int c1, out double tc);
        Locate(_cal.ZonePitchKnotsDeg, basePitchDeg, out int r0, out int r1, out double tr);
        w[r0 * Cols + c0] += (1 - tr) * (1 - tc);
        w[r0 * Cols + c1] += (1 - tr) * tc;
        w[r1 * Cols + c0] += tr * (1 - tc);
        w[r1 * Cols + c1] += tr * tc;
    }


    /// <summary>
    /// Changes the nudges of the control points around a position so that a reading taken there (given in straight-line-corrected
    /// angles) comes out exactly at the target. The change is spread over the four neighbours with the smallest total movement.
    /// Returns false (and changes nothing) if the reading is more than maxErrorDeg from the target to begin with.
    /// </summary>
    public bool HitAt(double baseYawDeg, double basePitchDeg, double targetYawDeg, double targetPitchDeg, double limitDeg, double maxErrorDeg)
    {
        var w = new double[Rows * Cols];
        Weights(baseYawDeg, basePitchDeg, w);
        double s2 = 0, curYaw = 0, curPitch = 0;
        for (int i = 0; i < w.Length; i++)
        {
            s2 += w[i] * w[i];
            curYaw += w[i] * _cal.ZoneNudgeYawDeg[i];
            curPitch += w[i] * _cal.ZoneNudgePitchDeg[i];
        }
        if (s2 < 1e-9) return false;

        double dYaw = targetYawDeg - (baseYawDeg + curYaw);
        double dPitch = targetPitchDeg - (basePitchDeg + curPitch);
        if (Math.Sqrt(dYaw * dYaw + dPitch * dPitch) > maxErrorDeg) return false;

        ShiftWith(w, s2, dYaw, dPitch, limitDeg);
        return true;
    }

    /// <summary>Moves the corrected result at a position by (dYaw, dPitch) with the smallest total change of the control points.</summary>
    public void ShiftAt(double baseYawDeg, double basePitchDeg, double dYawDeg, double dPitchDeg, double limitDeg)
    {
        var w = new double[Rows * Cols];
        Weights(baseYawDeg, basePitchDeg, w);
        double s2 = 0;
        for (int i = 0; i < w.Length; i++) s2 += w[i] * w[i];
        if (s2 < 1e-9) return;
        ShiftWith(w, s2, dYawDeg, dPitchDeg, limitDeg);
    }

    private void ShiftWith(double[] w, double s2, double dYaw, double dPitch, double limit)
    {
        for (int i = 0; i < w.Length; i++)
        {
            if (w[i] == 0) continue;
            _cal.ZoneNudgeYawDeg[i] = Math.Clamp(_cal.ZoneNudgeYawDeg[i] + w[i] * dYaw / s2, -limit, limit);
            _cal.ZoneNudgePitchDeg[i] = Math.Clamp(_cal.ZoneNudgePitchDeg[i] + w[i] * dPitch / s2, -limit, limit);
        }
    }

    private void Spread(int row, int col, double weight, double dYaw, double dPitch, double limit)
    {
        // When both neighbours are the same edge point (outside the grid) the weights add up to 1 on that point.
        int i = row * Cols + col;
        _cal.ZoneNudgeYawDeg[i] = Math.Clamp(_cal.ZoneNudgeYawDeg[i] + weight * dYaw, -limit, limit);
        _cal.ZoneNudgePitchDeg[i] = Math.Clamp(_cal.ZoneNudgePitchDeg[i] + weight * dPitch, -limit, limit);
    }

    // Finds the two neighbouring knots around v (knots run from high to low) and how far v is from the first.
    private static void Locate(double[] knots, double v, out int i0, out int i1, out double t)
    {
        int n = knots.Length;
        if (v >= knots[0])
        {
            i0 = 0; i1 = 0; t = 0;
            return;
        }
        if (v <= knots[n - 1])
        {
            i0 = n - 1; i1 = n - 1; t = 0;
            return;
        }

        int i = 0;
        while (i < n - 2 && v < knots[i + 1]) i++;
        i0 = i;
        i1 = i + 1;
        t = (knots[i] - v) / (knots[i] - knots[i + 1]);
    }

    private static double Blend(double[] grid, int r0, int r1, int c0, int c1, double tr, double tc)
    {
        double a = grid[r0 * Cols + c0] * (1 - tc) + grid[r0 * Cols + c1] * tc;
        double b = grid[r1 * Cols + c0] * (1 - tc) + grid[r1 * Cols + c1] * tc;
        return a * (1 - tr) + b * tr;
    }
}
