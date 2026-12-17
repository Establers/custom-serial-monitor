using System.Net;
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

    internal static string Caption(SshProfile profile, IEnumerable<SshProfile> tabs)
    {
        if (profile.Name.Length > 0) return profile.Name;

        // A COM-sized tab has room for only a few characters. Prefer the part
        // that identifies this session instead of repeating "worker@" in every tab.
        var host = profile.Host.TrimEnd('.');
        var start = 0;
        var end = host.IndexOf('.');
        foreach (var other in tabs)
        {
            if (other.Name.Length > 0) continue;
            var peer = other.Host.TrimEnd('.');
            if (host.Equals(peer, StringComparison.OrdinalIgnoreCase))
            {
                if (profile.User != other.User) return profile.User;
                if (profile.Port != 22 && profile.Port != other.Port) return $":{profile.Port}";
                continue;
            }
            while (end >= 0 && (peer.Equals(host[..end], StringComparison.OrdinalIgnoreCase) ||
                peer.StartsWith(host[..(end + 1)], StringComparison.OrdinalIgnoreCase)))
            {
                start = end + 1;
                end = host.IndexOf('.', start);
            }
        }
        if (IPAddress.TryParse(host, out _))
        {
            var last = host.LastIndexOfAny(['.', ':']) + 1;
            return last > 0 && last < host.Length ? "…" + host[last..] : host;
        }
        return end > start ? host[start..end] : host[start..];
    }
}
