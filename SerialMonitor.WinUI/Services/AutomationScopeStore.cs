using SerialMonitor.Core.Automation;

namespace SerialMonitor.WinUI.Services;

// Kept outside importable device profiles. A bad policy must not grant control.
internal sealed class AutomationScopeStore(string path)
{
    public static AutomationScopeStore Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SerialMonitor", "automation", "access.txt"));

    public AutomationScope Load()
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > 32) throw new InvalidDataException();
            using var reader = new StreamReader(input);
            var name = reader.ReadToEnd().Trim();
            return Enum.TryParse<AutomationScope>(name, out var scope) && name == Enum.GetName(scope)
                ? scope : throw new InvalidDataException("Invalid automation scope.");
        }
        catch (FileNotFoundException) { return AutomationScope.Full; }
        catch (DirectoryNotFoundException) { return AutomationScope.Full; }
    }

    public void Save(AutomationScope scope)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, scope.ToString());
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
