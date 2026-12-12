using Windows.Storage.Pickers;

namespace SerialMonitor.WinUI.Infrastructure;

internal static class ModbusProductFilePicker
{
    public static async Task<string?> PickAsync(nint windowHandle)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".json");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
        return (await picker.PickSingleFileAsync())?.Path;
    }
}
