using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;

namespace SerialMonitor.WinUI.Tests;

public sealed class PluginControlTests
{
    [Fact]
    public void ScopeIsSeparateFromDeviceProfilesAndOnlyMissingPolicyDefaultsToFull()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "access.txt");
            var store = new AutomationScopeStore(file);
            Assert.Equal(AutomationScope.Full, store.Load());
            store.Save(AutomationScope.ReadOnly);
            Assert.Equal(AutomationScope.ReadOnly, new AutomationScopeStore(file).Load());
            store.Save(AutomationScope.Blocked);
            Assert.Equal(AutomationScope.Blocked, store.Load());
            File.WriteAllText(file, "123");
            Assert.Throws<InvalidDataException>(() => store.Load());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void CompatibilityChecksGuiContractAndFeaturesRatherThanProductVersion()
    {
        static string Check(string api, IEnumerable<string> features) => SerialCtlInspection.Compare(
            JsonSerializer.Serialize(new { success = true, data = new { cliVersion = "9.9", controlApiVersion = api, features } }));
        Assert.Contains("개 호환", Check(AutomationContract.Version, AutomationContract.Features.Append("doctor")));
        Assert.Contains("부분 호환", Check(AutomationContract.Version, AutomationContract.Features.Skip(1)));
        Assert.Contains("API 불일치", Check("0.0", AutomationContract.Features));
    }

    [Fact]
    public void AnExeSuffixAndFileExistenceDoNotProveTheToolIsInstalled()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "serialctl.exe");
            Assert.Throws<FileNotFoundException>(() => SerialCtlInspection.Inspect(path));
            File.WriteAllText(path, "invalid");
            Assert.Throws<BadImageFormatException>(() => SerialCtlInspection.Inspect(path));
            File.Copy(typeof(PluginControlTests).Assembly.Location, path, true);
            Assert.Throws<InvalidDataException>(() => SerialCtlInspection.Inspect(path));
        }
        finally { root.Delete(true); }
    }
}
