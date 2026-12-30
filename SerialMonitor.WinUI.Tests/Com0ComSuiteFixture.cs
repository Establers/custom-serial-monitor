using SerialMonitor.Tools;

[assembly: AssemblyFixture(typeof(SerialMonitor.WinUI.Tests.Com0ComSuiteFixture))]

namespace SerialMonitor.WinUI.Tests;

public sealed class Com0ComSuiteFixture : IAsyncLifetime
{
    private Com0ComTestLease? _lease;
    internal bool HasLease => _lease is not null;

    public async ValueTask InitializeAsync()
    {
        if (!NeedsPorts(Environment.GetEnvironmentVariable)) return;
        _lease = await Com0ComTestLease.AcquireAsync(TestContext.Current.CancellationToken,
            message => TestContext.Current.SendDiagnosticMessage(message));
    }

    internal static bool NeedsPorts(Func<string, string?> value) =>
        value("SERIAL_MONITOR_TEST_COM0COM_PAIR0") == "1" ||
        value("SERIAL_MONITOR_TEST_COM0COM_PAIR1") == "1" ||
        value("SERIAL_COM0COM_ROUTING_TEST") == "1" ||
        value("SERIAL_COM0COM_TEST") == "1" ||
        value("SERIAL_COM0COM_STRESS_TEST") == "1" ||
        value("SERIAL_COM0COM_SOAK_TEST") == "1";

    public ValueTask DisposeAsync()
    {
        _lease?.Dispose();
        return ValueTask.CompletedTask;
    }
}
