using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class ModbusProductFilePicker
{
    public static async Task<string?> PickAsync(nint windowHandle)
    {
        var picker = new FileOpenPicker();
        foreach (var extension in new[] { ".json", ".xlsx", ".csv", ".tsv" }) picker.FileTypeFilter.Add(extension);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
        return (await picker.PickSingleFileAsync())?.Path;
    }
}
