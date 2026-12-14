using SerialMonitor.WinUI.Models;

namespace SerialMonitor.WinUI.Services;

// Accessed on the UI thread. A reset is a preview until Settings > Save or Load succeeds.
internal sealed class ProfileResetSession
{
    public string? BackupPath { get; private set; }
    public bool Pending => BackupPath is not null;

    public async Task BeginAsync(string path, AppProfile snapshot, CancellationToken token)
    {
        if (Pending) throw new InvalidOperationException("A profile reset is already pending.");
        BackupPath = await Task.Run(() => ProfileService.BackupBeforeResetAsync(path, snapshot, token), token);
    }

    public async Task<bool> SaveAsync(Func<Task> save, bool explicitSave = false)
    {
        if (Pending && !explicitSave) return false;
        await save();
        if (explicitSave) BackupPath = null;
        return true;
    }

    public void Loaded() => BackupPath = null;
}
