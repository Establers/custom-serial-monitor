using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using SerialMonitor.Core.Automation;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class SerialCtlInspection
{
    // Reading metadata never executes a path discovered or pasted into the guide.
    internal static string Inspect(string path)
    {
        if (!McpClientConfiguration.TryNormalizePath(path, out var normalized) || path != normalized ||
            !string.Equals(Path.GetFileName(path), "serialctl.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("serialctl.exe 절대 경로를 입력하세요.");
        if (!File.Exists(path)) throw new FileNotFoundException();
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        if (pe.PEHeaders.PEHeader is null || pe.PEHeaders.IsDll)
            throw new InvalidDataException("Windows 실행 파일이 아닙니다.");
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.ProductName != "serialctl" || string.IsNullOrWhiteSpace(info.ProductVersion))
            throw new InvalidDataException("serialctl 제품 정보 또는 버전을 확인할 수 없습니다.");
        return info.ProductVersion.Split('+')[0];
    }

    // Explicit user action only. describe uses no GUI instance or serial port.
    internal static async Task<string> DescribeAsync(string path, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = Path.GetDirectoryName(path)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "describe", "--json" }
        };
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        deadline.Token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        try
        {
            var line = await new BoundedLineReader(process.StandardOutput, 512 * 1024)
                .ReadAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || line is null) throw new InvalidDataException();
            return Compare(line);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    internal static string Compare(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = doc.RootElement;
        if (!result.GetProperty("success").GetBoolean()) throw new InvalidDataException();
        var data = result.GetProperty("data");
        var api = data.GetProperty("controlApiVersion").GetString();
        var cli = data.GetProperty("cliVersion").GetString();
        var features = data.GetProperty("features").EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
        var missing = AutomationContract.Features.Count(feature => !features.Contains(feature));
        var prefix = $"serialctl {cli} · GUI API {AutomationContract.Version} / CLI API {api}";
        if (string.IsNullOrWhiteSpace(cli) || string.IsNullOrWhiteSpace(api)) throw new InvalidDataException();
        if (api != AutomationContract.Version) return $"{prefix} · API 불일치";
        return missing == 0 ? $"{prefix} · GUI 기능 {AutomationContract.Features.Count}개 호환"
            : $"{prefix} · 부분 호환 · CLI에 GUI 기능 {missing}개 누락";
    }
}
