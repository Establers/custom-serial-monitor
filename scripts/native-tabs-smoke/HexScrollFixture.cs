using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

// This class is also compiled by the PS runner. Generate samples in a
// separate process from the measured app. Each row has a unique timestamp.
public static class HexScrollFixture
{
    private static readonly DateTime Start = new(2026, 12, 1);
    public static string Timestamp(long row) =>
        Start.AddMilliseconds((row - 1) * 5).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string Frame(params byte[] data)
    {
        int crc = 65535;
        foreach (var b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xa001 : crc >> 1;
        }
        return BitConverter.ToString(data).Replace('-', ' ') + $" {crc & 255:X2} {crc >> 8:X2}";
    }

    public static void Write(string path, int rows, bool wide)
    {
        var tx = Encoding.ASCII.GetBytes("] TX > " + Frame(1, 3, 0, 0, 0, 64) + "\r\n");
        var data = new byte[131];
        data[0] = 1;
        data[1] = 3;
        data[2] = 128;
        for (int i = 3; i < data.Length; i++) data[i] = (byte)i;
        var rx = Encoding.ASCII.GetBytes("] RX < " + (wide ? "55 AA " + string.Concat(System.Linq.Enumerable.Repeat("55 ", 65532)) + "AB CD" : Frame(data)) + "\r\n");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024);
        var stamp = new byte[24];
        stamp[0] = (byte)'[';
        var clock = Stopwatch.StartNew();
        long next = 0;
        for (long row = 1; row <= rows; row++)
        {
            Encoding.ASCII.GetBytes(Timestamp(row), 0, 23, stamp, 1);
            stream.Write(stamp);
            stream.Write(wide || row % 2 == 0 ? rx : tx);
            if (stream.Position < next) continue;
            // Avoid filling the OS write queue before the GUI starts.
            next = stream.Position + 4 * 1024 * 1024;
            long delay = stream.Position / 65536 - clock.ElapsedMilliseconds;
            if (delay > 0) Thread.Sleep((int)delay);
        }
        stream.Flush(true);
    }
}
