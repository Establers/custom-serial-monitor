using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Tests;

public sealed class TerminalSettingTests
{
    [Fact]
    public async Task ReuseOnlySuccessfulWritesInTheSameDocument()
    {
        var setting = new TerminalSetting<int>();
        var writes = new List<int>();
        Task<bool> Write(int size)
        {
            writes.Add(size);
            return Task.FromResult(writes.Count != 1);
        }
        Assert.False(await setting.ApplyAsync(12, Write));
        Assert.True(await setting.ApplyAsync(12, Write));
        Assert.True(await setting.ApplyAsync(12, Write));
        setting.Reset();
        Assert.True(await setting.ApplyAsync(12, Write));
        Assert.Equal([12, 12, 12], writes);
    }

    [Fact]
    public async Task NavigationAndLateResponsesDoNotSuppressNewerSettings()
    {
        var setting = new TerminalSetting<int>();
        var pending = new List<TaskCompletionSource<bool>>();
        Task<bool> Write(int _)
        {
            pending.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
            return pending[^1].Task;
        }
        var first = setting.ApplyAsync(10000, Write);
        var duplicate = setting.ApplyAsync(10000, Write);
        var changed = setting.ApplyAsync(5000, Write);
        var reverted = setting.ApplyAsync(10000, Write);
        Assert.Equal(3, pending.Count);
        setting.Reset();
        var fresh = setting.ApplyAsync(10000, Write);
        Assert.Equal(4, pending.Count);
        pending[3].SetResult(true);
        pending[2].SetResult(false);
        pending[0].SetResult(true);
        pending[1].SetResult(true);
        Assert.True(await first && await duplicate && await changed && await fresh);
        Assert.False(await reverted);
        Assert.Same(fresh, setting.ApplyAsync(10000, Write));
    }
}
