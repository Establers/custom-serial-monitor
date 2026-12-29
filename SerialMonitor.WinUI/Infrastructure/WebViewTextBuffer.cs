using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Web.WebView2.Core;

namespace SerialMonitor.WinUI.Infrastructure;

// The caller owns the mapping until it is posted. Each script receives its
// own read-only view and must release it, even if the request has expired.
internal static class WebViewTextBuffer
{
    internal static CoreWebView2SharedBuffer? TryCreate(CoreWebView2 core, int bytes)
    {
        if (bytes < 4096) return null;
        try { return core.Environment.CreateSharedBuffer((ulong)bytes); }
        catch (Exception ex) when (ex is NotImplementedException or NotSupportedException ||
            ex.HResult == unchecked((int)0x80004002)) // E_NOINTERFACE on older WebView2 runtimes
        {
            return null;
        }
    }

    internal static async Task WriteAsync(CoreWebView2SharedBuffer mapping, byte[] bytes, int count,
        CancellationToken cancellationToken = default)
    {
        using var stream = mapping.OpenStream();
        var written = await stream.WriteAsync(bytes.AsBuffer(0, count)).AsTask(cancellationToken);
        if (written != count) throw new IOException("Incomplete WebView2 buffer write.");
    }
}
