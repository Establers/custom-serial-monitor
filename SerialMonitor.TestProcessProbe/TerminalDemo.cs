internal static class TerminalDemo
{
    internal static int Run()
    {
        if (!OperatingSystem.IsWindows()) return 1;
        Console.Clear();
        Console.WriteLine("FieldBench v2.4    Type ? for help");
        Console.Write("bench> ");
        if (Console.ReadLine() != "?") return 2;
        Console.WriteLine("Choose a test using Up, Down and Enter");
        var top = Console.CursorTop;
        var selected = 0;
        while (true)
        {
            for (var row = 0; row < 2; row++)
            {
                Console.SetCursorPosition(0, top + row);
                if (row == selected) Console.BackgroundColor = ConsoleColor.DarkBlue;
                Console.Write(row == 0 ? "  Status     " : "  Version    ");
                Console.ResetColor();
            }
            Console.SetCursorPosition(0, top + 2);
            var key = Console.ReadKey(true).Key;
            if (key == ConsoleKey.Enter) break;
            if (key == ConsoleKey.DownArrow) selected = 1;
            else if (key == ConsoleKey.UpArrow) selected = 0;
            else return 3;
        }
        Console.WriteLine(selected == 1 ? "Firmware v7.42" : "Ready");
        Console.Write("Label> ");
        Console.WriteLine("Saved label = " + Console.ReadLine());
        Console.WriteLine("Press Esc to exit");
        if (Console.ReadKey(true).Key != ConsoleKey.Escape) return 4;
        Console.WriteLine("FieldBench finished");
        return 0;
    }
}
