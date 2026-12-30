using System.Globalization;
using SerialMonitor.Core.Modbus;
using SerialMonitor.WinUI.Infrastructure;

namespace SerialMonitor.WinUI.Services;

public sealed partial class ModbusDeviceLibrary
{
    // Keep the cross-process catalog lease through the UI's final revision check.
    // Readers must not reuse a new GUID until the whole import has succeeded.
    public async Task ImportAsync(IReadOnlyList<ModbusSensorDefinition> products,
        Func<IReadOnlyList<ModbusDevicePreset>, Action> commit, CancellationToken token)
    {
        await using var lease = await Task.Run(() => ProfileFileLease.AcquireAsync(CatalogPath, token), token);
        var additions = new List<ModbusDevicePreset>();
        var published = 0;
        Action publish;
        try
        {
            var resolved = await Task.Run(async () =>
            {
                var catalog = (await ReadCatalogAsync(true, token)).Items.ToList();
                var selected = new List<ModbusDevicePreset>(products.Count);
                foreach (var product in products)
                {
                    token.ThrowIfCancellationRequested();
                    var match = ResolveProduct(product, catalog);
                    if (!catalog.Contains(match))
                    {
                        catalog.Add(match);
                        additions.Add(match);
                    }
                    selected.Add(match);
                }

                var count = Directory.EnumerateFiles(directory, "*.json").Take(MaximumProducts + 1).Count();
                if (additions.Count > 0 && count + additions.Count > MaximumProducts)
                    throw new IOException($"제품은 {MaximumProducts}개까지 저장할 수 있어요.");
                foreach (var item in additions)
                    await File.WriteAllTextAsync(ProductPath(item.Id) + ".tmp", item.Json, token);
                foreach (var item in additions)
                {
                    var path = ProductPath(item.Id);
                    await ProfileFileCommit.MoveNewAsync(path + ".tmp", path, token);
                    published++;
                }
                return selected;
            }, token);
            token.ThrowIfCancellationRequested();
            publish = commit(resolved);
        }
        catch
        {
            // Cancellation must not interrupt cleanup. Never delete a file changed
            // by an external editor after publication.
            await Task.Run(async () =>
            {
                for (var i = 0; i < additions.Count; i++)
                {
                    var item = additions[i];
                    var path = ProductPath(item.Id);
                    try
                    {
                        if (i < published)
                        {
                            await VerifyUnchanged(item, path, CancellationToken.None);
                            File.Delete(path);
                        }
                        else File.Delete(path + ".tmp");
                    }
                    catch (Exception ex) { RuntimeDiagnostics.RecordError("Modbus.SetupRollback", ex); }
                }
            });
            throw;
        }

        // No await between the final state check and the simulator selection.
        // Exceptions in notifications must not delete already adopted products.
        publish();
    }

    private static ModbusDevicePreset ResolveProduct(ModbusSensorDefinition source, List<ModbusDevicePreset> catalog)
    {
        var copy = ModbusSensorDefinition.Parse(Serialize(source));
        var original = copy.Name;
        var prefix = CopyNameRoot(original) + " (";
        var names = catalog.Select(p => p.Definition.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in catalog.OrderBy(p => p.Definition.Name != original))
        {
            var name = preset.Definition.Name;
            if (name != original)
            {
                if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(')') ||
                    !int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - 1),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                    number < 2 || name != $"{prefix}{number})") continue;
            }
            copy.Name = name;
            if (Serialize(copy) == Serialize(preset.Definition)) return preset;
        }
        copy.Name = UniqueName(original, names);
        return new(Guid.NewGuid().ToString("N"), Serialize(copy), copy);
    }
}
