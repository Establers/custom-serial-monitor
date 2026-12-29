namespace SerialMonitor.WinUI;

// The identifiers are keys in the offline editor bundle. Never use a remote
// filename as a module path, or run the interpreter named in a script.
internal readonly record struct SftpSyntax(string Kind, string Label)
{
    internal static readonly SftpSyntax Plain = new("txt", "TXT");

    internal static SftpSyntax Detect(string name, string text = "")
    {
        var file = name.ToLowerInvariant();
        if (file is "dockerfile" or "containerfile" || file.StartsWith("dockerfile.", StringComparison.Ordinal))
            return new("dockerFile", "Dockerfile");
        if (file is "makefile" or "gnumakefile") return new("make", "Makefile");
        if (file == "cmakelists.txt") return new("cmake", "CMake");
        if (file == "nginx.conf") return new("nginx", "Nginx");
        if (file is ".bashrc" or ".zshrc" or ".profile" or ".bash_profile") return new("sh", "SH");
        if (file == ".env" || file.StartsWith(".env.", StringComparison.Ordinal)) return new("ini", "ENV");

        var extension = Path.GetExtension(file);
        if (extension.Length == 0) extension = ScriptExtension(text);
        return extension switch
        {
            ".c" => new("c", "C"),
            ".h" => new("cpp", "C/C++"),
            ".cc" or ".cpp" or ".cxx" or ".hpp" or ".hxx" or ".hh" or ".inl" or ".ino" or ".ipp" or ".cu" or ".cuh" => new("cpp", "C++"),
            ".cs" or ".csx" => new("csharp", "C#"),
            ".java" => new("java", "Java"),
            ".kt" or ".kts" => new("kotlin", "Kotlin"),
            ".scala" or ".sc" => new("scala", "Scala"),
            ".groovy" or ".gradle" => new("groovy", "Groovy"),
            ".swift" => new("swift", "Swift"),
            ".m" when IsObjectiveC(text) => new("objectiveC", "Objective-C"),
            ".m" or ".octave" => new("octave", "MATLAB / Octave"),
            ".mm" => new("objectiveCpp", "Objective-C++"),
            ".dart" => new("dart", "Dart"),
            ".py" or ".pyi" or ".pyw" => new("python", "Python"),
            ".go" => new("go", "Go"),
            ".rs" => new("rust", "Rust"),
            ".rb" or ".rake" => new("ruby", "Ruby"),
            ".pl" or ".pm" => new("perl", "Perl"),
            ".lua" => new("lua", "Lua"),
            ".r" => new("r", "R"),
            ".jl" => new("julia", "Julia"),
            ".hs" => new("haskell", "Haskell"),
            ".fs" or ".fsx" or ".fsi" => new("fSharp", "F#"),
            ".vb" => new("vb", "VB"),
            ".js" or ".mjs" or ".cjs" => new("js", "JavaScript"),
            ".jsx" => new("jsx", "JSX"),
            ".ts" or ".mts" or ".cts" => new("ts", "TypeScript"),
            ".tsx" => new("tsx", "TSX"),
            ".php" or ".phtml" => new("php", "PHP"),
            ".html" or ".htm" => new("html", "HTML"),
            ".vue" => new("html", "Vue"),
            ".svelte" => new("html", "Svelte"),
            ".xml" or ".xaml" or ".svg" or ".xhtml" or ".csproj" or ".props" or ".targets" => new("xml", "XML"),
            ".css" => new("css", "CSS"),
            ".scss" => new("sCSS", "SCSS"),
            ".less" => new("less", "Less"),
            ".sass" => new("sass", "Sass"),
            ".md" or ".markdown" => new("markdown", "Markdown"),
            ".sql" => new("sql", "SQL"),
            ".sh" or ".bash" or ".zsh" or ".ksh" => new("sh", "SH"),
            ".ps1" or ".psm1" or ".psd1" => new("powerShell", "PowerShell"),
            ".bat" or ".cmd" => new("batch", "Batch"),
            ".json" or ".jsonl" or ".ndjson" => new("json", "JSON"),
            ".jsonc" or ".json5" => new("js", "JSONC"),
            ".cfg" or ".ini" or ".conf" or ".properties" or ".service" or ".timer" => new("ini", "INI"),
            ".toml" => new("toml", "TOML"),
            ".yaml" or ".yml" => new("yaml", "YAML"),
            ".proto" => new("protobuf", "Protobuf"),
            ".cmake" => new("cmake", "CMake"),
            ".mk" or ".mak" => new("make", "Makefile"),
            ".dockerfile" => new("dockerFile", "Dockerfile"),
            ".patch" or ".diff" => new("diff", "Diff"),
            ".s" => new("gasArm", "ASM"),
            ".asm" => new("gas", "ASM"),
            ".glsl" or ".vert" or ".frag" => new("shader", "GLSL"),
            ".v" or ".vh" or ".sv" or ".svh" => new("verilog", "Verilog"),
            ".vhd" or ".vhdl" => new("vhdl", "VHDL"),
            ".tcl" => new("tcl", "Tcl"),
            ".log" => new("log", "LOG"),
            _ => Plain
        };
    }

    private static bool IsObjectiveC(string text)
    {
        var header = text.AsSpan(0, Math.Min(4096, text.Length));
        return header.Contains("#import", StringComparison.Ordinal) || header.Contains("@interface", StringComparison.Ordinal)
            || header.Contains("@implementation", StringComparison.Ordinal);
    }

    private static string ScriptExtension(string text)
    {
        if (!text.StartsWith("#!", StringComparison.Ordinal)) return "";
        var line = text.AsSpan(2, Math.Min(text.Length - 2, 256));
        var end = line.IndexOfAny('\r', '\n');
        var words = (end < 0 ? line : line[..end]).ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "";
        var command = Path.GetFileName(words[0]);
        if (command == "env")
            command = words.Skip(1).FirstOrDefault(w => !w.StartsWith('-') && !w.Contains('=')) ?? "";
        if (command.StartsWith("python3.", StringComparison.Ordinal) && command.Length > 8 && command[8..].All(char.IsAsciiDigit))
            return ".py";
        return command switch
        {
            "bash" or "sh" or "dash" or "ksh" or "zsh" => ".sh",
            "python" or "python2" or "python3" => ".py",
            "node" or "nodejs" => ".js",
            "ruby" => ".rb", "perl" => ".pl", "lua" => ".lua",
            "php" => ".php", "pwsh" => ".ps1", "Rscript" => ".r",
            _ => ""
        };
    }
}
