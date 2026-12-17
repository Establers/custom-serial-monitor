using System.Text.Json;
using SerialMonitor.Core.Automation;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.Services;
using SerialMonitor.WinUI.ViewModels;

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LockedPolicyCanRetryBlockedWithoutChangingAccess(bool useButton)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "access.txt");
            var store = new AutomationScopeStore(file);
            store.Save(AutomationScope.Full);
            var cancellations = 0;
            var model = new PluginControlViewModel(new(store), () => cancellations++);
            await model.Loaded;
            Assert.Equal(AutomationScope.Full, model.Access.Scope);
            Assert.False(model.RetrySaveCommand.CanExecute(null));

            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                model.ScopeIndex = (int)AutomationScope.Blocked;
                await model.PendingSave;
                Assert.Equal(AutomationScope.Blocked, model.Access.Scope);
                Assert.Equal(AutomationScope.Full, store.Load());
                Assert.Contains("모두 차단", model.Notice);
                Assert.Contains("저장 실패", model.Notice);
                Assert.True(model.RetrySaveCommand.CanExecute(null));
                Assert.Equal(Microsoft.UI.Xaml.Visibility.Visible, model.RetryVisibility);
            }

            if (useButton) model.RetrySaveCommand.Execute(null);
            else model.ScopeIndex = (int)AutomationScope.Blocked;
            Assert.Equal(AutomationScope.Blocked, model.Access.Scope);
            await model.PendingSave;
            Assert.Equal(1, cancellations);
            Assert.Contains("저장 완료", model.Notice);
            Assert.False(model.RetrySaveCommand.CanExecute(null));
            Assert.Equal(Microsoft.UI.Xaml.Visibility.Collapsed, model.RetryVisibility);
            var reopened = new PluginControlViewModel(new WindowAutomationPolicy(store), () => { });
            await reopened.Loaded;
            Assert.Equal(AutomationScope.Blocked, reopened.Access.Scope);
            Assert.False(reopened.RetrySaveCommand.CanExecute(null));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task InvalidPolicyCanBeRepairedWithoutLeavingBlockedScope()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "access.txt");
            File.WriteAllText(file, "invalid");
            var store = new AutomationScopeStore(file);
            var model = new PluginControlViewModel(new(store), () => Assert.Fail("Retry must not change access."));
            await model.Loaded;
            Assert.Equal(AutomationScope.Blocked, model.Access.Scope);
            Assert.Equal("invalid", File.ReadAllText(file));
            Assert.Contains("읽기 실패", model.Notice);
            Assert.True(model.RetrySaveCommand.CanExecute(null));

            model.RetrySaveCommand.Execute(null);
            await model.PendingSave;
            Assert.Equal(AutomationScope.Blocked, model.Access.Scope);
            Assert.Equal(AutomationScope.Blocked, store.Load());
            Assert.False(model.RetrySaveCommand.CanExecute(null));
            var reopened = new PluginControlViewModel(new WindowAutomationPolicy(store), () => { });
            await reopened.Loaded;
            Assert.Equal(AutomationScope.Blocked, reopened.Access.Scope);
            Assert.False(reopened.RetrySaveCommand.CanExecute(null));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task TabsOpenedDuringAndAfterFailedSaveKeepLiveScopeAndShareRetry()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(root.FullName, "access.txt");
            var store = new AutomationScopeStore(file);
            store.Save(AutomationScope.Full);
            var window = new WindowAutomationPolicy(store);
            int firstCanceled = 0, secondCanceled = 0;
            var first = new PluginControlViewModel(window, () => firstCanceled++);
            var second = new PluginControlViewModel(window, () => secondCanceled++);
            await first.Loaded;
            Assert.NotSame(first.Access, second.Access);
            Assert.NotEqual(first.InstanceId, second.InstanceId);
            PluginControlViewModel? added = null;
            first.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(first.Notice) && !first.Ready)
                    added ??= new PluginControlViewModel(window, () => { });
            };
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                second.ScopeIndex = (int)AutomationScope.Blocked;
                await second.PendingSave;
                Assert.Equal(AutomationScope.Full, store.Load());
                Assert.NotNull(added);
                var reopened = new PluginControlViewModel(window, () => { });
                foreach (var tab in new[] { first, second, added, reopened })
                {
                    Assert.Same(window.Loaded, tab.Loaded);
                    Assert.Equal(AutomationScope.Blocked, tab.Access.Scope);
                    Assert.Equal("permission_denied", Assert.Throws<AutomationException>(() => tab.Access.Demand("status")).Code);
                    Assert.True(tab.RetrySaveCommand.CanExecute(null));
                }
            }
            added.RetrySaveCommand.Execute(null);
            await first.PendingSave;
            Assert.Equal(AutomationScope.Blocked, store.Load());
            Assert.False(second.RetrySaveCommand.CanExecute(null));
            first.Detach();
            second.ScopeIndex = (int)AutomationScope.Full;
            await second.PendingSave;
            added.ScopeIndex = (int)AutomationScope.ReadOnly;
            await added.PendingSave;
            Assert.Equal(1, firstCanceled);
            Assert.Equal(2, secondCanceled);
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
