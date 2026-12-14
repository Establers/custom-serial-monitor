namespace SerialMonitor.WinUI.Infrastructure;

internal static class InspectorTabNavigation
{
    public static int Move(int current, int count, bool previous)
    {
        if (count <= 0) return -1;
        if (current < 0 || current >= count) return previous ? count - 1 : 0;
        return (current + (previous ? count - 1 : 1)) % count;
    }
}
