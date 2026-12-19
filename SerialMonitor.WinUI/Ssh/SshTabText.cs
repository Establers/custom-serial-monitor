using SerialMonitor.Ssh;

namespace SerialMonitor.WinUI;

internal static class SshTabText
{
    // Keep the explicit port in persisted identities and host key checks.
    internal static string DisplayAddress(this SshProfile profile)
    {
        if (profile.Port != 22) return profile.Address;
        var host = profile.Host.Contains(':') ? $"[{profile.Host}]" : profile.Host;
        return $"{profile.User}@{host}";
    }

    // Let the tab's TextBlock trim only the end when the host does not fit.
    internal static string Caption(SshProfile profile) =>
        profile.Name.Length == 0 ? profile.Host : profile.Name;
}
