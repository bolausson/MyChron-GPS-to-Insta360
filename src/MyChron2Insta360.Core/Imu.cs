namespace MyChron2Insta360.Core;

/// <summary>One inertial sample: 3-axis accelerometer (g) and 3-axis gyroscope (deg/s), on a common
/// timebase. Both the MyChron and Insta360 sources normalize to these units so the IMU CSV is identical.
/// Either sensor is NaN where it took no reading at this moment; writers leave such a value out.</summary>
public sealed class ImuSample
{
    public double ElapsedS;    // seconds from the start of the recording
    public DateTime? Utc;      // absolute UTC when known (MyChron always; Insta360 after time alignment)
    public double Ax, Ay, Az;  // accelerometer, g; NaN where not sampled
    public double Gx, Gy, Gz;  // gyroscope, deg/s; NaN where not sampled

    /// <summary>Whether this sample carries an accelerometer reading.</summary>
    public bool HasAccel => !double.IsNaN(Ax);

    /// <summary>Whether this sample carries a gyroscope reading.</summary>
    public bool HasGyro => !double.IsNaN(Gx);
}

/// <summary>Builds an <see cref="ImuSample"/> stream from separately logged accelerometer and gyroscope
/// series. Shared by the CSV and the xrk readers so both join the two the same way.</summary>
public static class ImuBuilder
{
    public readonly record struct Triax(double T, double X, double Y, double Z);

    /// <summary>
    /// Join the gyroscope onto the accelerometer by timestamp. The logger writes the two on slightly
    /// different grids, usually 0 to 2 ms apart, for stretches up to 14 ms of a 20 ms period, so an exact
    /// timestamp match would miss many. Each gyro reading goes to the nearer of the two accelerometer
    /// rows around it, within 0.8 of the accelerometer's sample interval (short of the next slot's
    /// reading), and to one row only: a reading clearly closer to a row takes it over, and the one it
    /// displaces moves to its other neighbour if that row is free. A row no reading reaches has a NaN
    /// gyro, rather than a reading from another moment: on a MyChron 6 the gyro starts 200 ms after the
    /// accelerometer, and either can skip a sample. A reading no row takes (the gyro's last 200 ms, or
    /// one inside a gap in the accelerometer) gets a row of its own, its accelerometer NaN, in time order.
    /// Both lists must be in time order, as the sources are.
    /// </summary>
    public static List<ImuSample> Join(IReadOnlyList<Triax> accel, IReadOnlyList<Triax> gyro)
    {
        var imu = new List<ImuSample>(Math.Max(accel.Count, gyro.Count));
        if (accel.Count == 0)
        {
            foreach (var g in gyro) imu.Add(GyroOnly(g));
            return imu;
        }

        double reach = 0.8 * MedianInterval(accel);
        const double Tie = 1e-6;   // seconds: nearer than this counts as equally near, whatever the rounding
        var owner = new int[accel.Count];
        var ownerDist = new double[accel.Count];
        Array.Fill(owner, -1);
        var near = new int[gyro.Count];
        var far = new int[gyro.Count];

        int lo = -1;   // the last accelerometer row at or before the reading
        for (int j = 0; j < gyro.Count; j++)
        {
            double t = gyro[j].T;
            while (lo + 1 < accel.Count && accel[lo + 1].T <= t) lo++;
            int hi = lo + 1;
            if (lo < 0) (near[j], far[j]) = (hi, -1);
            else if (hi >= accel.Count) (near[j], far[j]) = (lo, -1);
            else if (accel[hi].T - t < t - accel[lo].T - Tie) (near[j], far[j]) = (hi, lo);
            else (near[j], far[j]) = (lo, hi);   // nearer, or a tie: the earlier row
            if (!Seat(j, near[j])) Seat(j, far[j]);
        }

        bool Seat(int j, int row)
        {
            if (row < 0) return false;
            double d = Math.Abs(accel[row].T - gyro[j].T);
            if (d >= reach) return false;
            if (owner[row] < 0) { owner[row] = j; ownerDist[row] = d; return true; }
            if (d >= ownerDist[row] - Tie) return false;   // the row has a reading as near already
            int displaced = owner[row];
            owner[row] = j; ownerDist[row] = d;
            int other = near[displaced] == row ? far[displaced] : near[displaced];
            if (other >= 0 && owner[other] < 0)
            {
                double od = Math.Abs(accel[other].T - gyro[displaced].T);
                if (od < reach) { owner[other] = displaced; ownerDist[other] = od; }
            }
            return true;
        }

        var taken = new bool[gyro.Count];
        foreach (int j in owner) if (j >= 0) taken[j] = true;

        // The rows in time order: every accelerometer sample, with its gyro reading if it has one, and
        // every gyro reading no row took, on its own.
        int next = 0;   // the next gyro reading to consider for a row of its own
        for (int r = 0; r < accel.Count; r++)
        {
            var a = accel[r];
            for (; next < gyro.Count && gyro[next].T < a.T; next++)
                if (!taken[next]) imu.Add(GyroOnly(gyro[next]));

            var s = new ImuSample
            {
                ElapsedS = a.T, Ax = a.X, Ay = a.Y, Az = a.Z,
                Gx = double.NaN, Gy = double.NaN, Gz = double.NaN,
            };
            if (owner[r] >= 0) (s.Gx, s.Gy, s.Gz) = (gyro[owner[r]].X, gyro[owner[r]].Y, gyro[owner[r]].Z);
            imu.Add(s);
        }
        for (; next < gyro.Count; next++)
            if (!taken[next]) imu.Add(GyroOnly(gyro[next]));
        return imu;
    }

    private static ImuSample GyroOnly(Triax g) => new()
    {
        ElapsedS = g.T, Ax = double.NaN, Ay = double.NaN, Az = double.NaN, Gx = g.X, Gy = g.Y, Gz = g.Z,
    };

    /// <summary>The typical spacing of a series; 20 ms (50 Hz) when it has too few samples to tell.</summary>
    private static double MedianInterval(IReadOnlyList<Triax> x)
    {
        if (x.Count < 2) return 0.020;
        var d = new double[x.Count - 1];
        for (int i = 1; i < x.Count; i++) d[i - 1] = x[i].T - x[i - 1].T;
        Array.Sort(d);
        return d[d.Length / 2] > 0 ? d[d.Length / 2] : 0.020;
    }
}
