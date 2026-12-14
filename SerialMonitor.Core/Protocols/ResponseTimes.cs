namespace SerialMonitor.Core.Protocols;

public readonly record struct ResponseTimes(int Count, double Minimum, double Average, double Maximum, double P95)
{
    // All metrics use the same bounded sample, with nearest-rank P95.
    public static ResponseTimes Summarize(IEnumerable<double> milliseconds)
    {
        var values = milliseconds.Where(ms => double.IsFinite(ms) && ms > 0).Order().ToArray();
        return values.Length == 0 ? default : new(values.Length, values[0], values.Average(), values[^1],
            values[(int)Math.Ceiling(values.Length * 0.95) - 1]);
    }
}

public interface IObservedResponseTimes
{
    ResponseTimes GetResponseTimes();
}
