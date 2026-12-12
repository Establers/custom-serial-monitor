using SerialMonitor.Core.Modbus;

namespace SerialMonitor.WinUI.Models;

// Build a draft from complete points. A gap is not evidence that a device accepts a read across it.
internal static class ModbusProductGroups
{
    public static List<ModbusPollingGroup> Create(ModbusSensorDefinition product, int unitId)
    {
        if (unitId is < 1 or > 247) throw new ArgumentException("장치 ID는 1–247로 입력하세요.");
        var result = new List<ModbusPollingGroup>();
        var name = string.Concat(product.Name.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        ModbusMonitorSettings? range = null;
        foreach (var point in product.Points.OrderBy(p => p.Area).ThenBy(p => p.Address))
        {
            var item = point.Item();
            // A simulator's writable flag does not grant write access to a physical device.
            item.Access = ModbusItemAccess.ReadOnly;
            if (range is null || range.Function != point.Area || range.Address + range.Quantity != point.Address ||
                range.Quantity + item.RegisterCount > (point.Area <= 2 ? 2000 : 125))
            {
                range = new() { UnitId = unitId, Function = (byte)point.Area, Address = point.Address, Quantity = 0 };
                var suffix = $" · FC{point.Area:00} · {point.Address}";
                var length = Math.Min(name.Length, ModbusPollingGroup.MaximumNameLength - suffix.Length);
                if (length > 0 && char.IsHighSurrogate(name[length - 1])) length--;
                result.Add(new() { Name = name[..length] + suffix, Settings = range, Enabled = false });
            }
            range.Items.Add(item);
            range.Quantity += item.RegisterCount;
        }
        if (result.Count > ModbusPollingSettings.MaximumGroups)
            throw new ArgumentException($"주소가 {result.Count}개 범위로 나뉘어요. 제품을 32개 범위 이내로 나눠 주세요.");
        return result;
    }
}
