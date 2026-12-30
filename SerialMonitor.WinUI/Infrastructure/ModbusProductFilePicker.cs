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

    internal static Task<string?> PickSetupAsync(nint windowHandle, bool importing) =>
        importing ? PickAsync(windowHandle) : SaveAsync(windowHandle, "modbus-rtu");

    internal static Task<string?> PickDeviceExportAsync(nint windowHandle, int unitId) =>
        SaveAsync(windowHandle, $"modbus-device-{unitId}");

    private static async Task<string?> SaveAsync(nint windowHandle, string name)
    {
        var picker = new FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add("Modbus RTU JSON", new List<string> { ".json" });
        WinRT.Interop.InitializeWithWindow.Initialize(picker, windowHandle);
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
