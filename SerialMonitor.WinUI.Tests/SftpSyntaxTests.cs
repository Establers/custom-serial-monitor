namespace SerialMonitor.WinUI.Tests;

public sealed class SftpSyntaxTests
{
    [Theory]
    [InlineData("board.c", "c")]
    [InlineData("pins.H", "cpp")]
    [InlineData("server.hpp", "cpp")]
    [InlineData("sketch.ino", "cpp")]
    [InlineData("driver.CS", "csharp")]
    [InlineData("sensor.Py", "python")]
    [InlineData("tool.mjs", "js")]
    [InlineData("types.d.ts", "ts")]
    [InlineData("Badge.tsx", "tsx")]
    [InlineData("App.jsx", "jsx")]
    [InlineData("Main.java", "java")]
    [InlineData("build.gradle.kts", "kotlin")]
    [InlineData("gateway.go", "go")]
    [InlineData("lib.rs", "rust")]
    [InlineData("view.php", "php")]
    [InlineData("page.html", "html")]
    [InlineData("style.css", "css")]
    [InlineData("update.sql", "sql")]
    [InlineData("test.ps1", "powerShell")]
    [InlineData("build.cmd", "batch")]
    [InlineData("startup.S", "gasArm")]
    [InlineData("analysis.m", "octave")]
    [InlineData("settings.YML", "yaml")]
    [InlineData(".bashrc", "sh")]
    [InlineData("CMakeLists.txt", "cmake")]
    [InlineData("Dockerfile.release", "dockerFile")]
    [InlineData("Makefile", "make")]
    [InlineData("config.json", "json")]
    [InlineData("app.conf", "ini")]
    [InlineData("boot.log", "log")]
    [InlineData("main.c.bak", "txt")]
    [InlineData("notes.txt", "txt")]
    public void UsesActualFilenameAndFinalExtension(string name, string kind)
    {
        Assert.Equal(kind, SftpSyntax.Detect(name).Kind);
    }

    [Theory]
    [InlineData("run", "#!/usr/bin/env python3 -u\nprint('hello')", "python")]
    [InlineData("start", "#!/bin/sh\nsleep 3", "sh")]
    [InlineData("collector", "#!/usr/bin/python3.12\nimport serial", "python")]
    [InlineData("script", "#!/usr/bin/env -S node --no-warnings", "js")]
    [InlineData("tool", "#!/bin/notpython\n", "txt")]
    [InlineData("readme", "Command:\n#!/bin/bash\n", "txt")]
    [InlineData("notes.txt", "#!/bin/bash\n", "txt")]
    public void OnlyExtensionlessScriptsUseTheirInterpreter(string name, string text, string kind)
    {
        Assert.Equal(kind, SftpSyntax.Detect(name, text).Kind);
    }

    [Fact]
    public void ObjectiveCAndMatlabShareAnExtension()
    {
        Assert.Equal("objectiveC", SftpSyntax.Detect("Board.m", "// Board\n#import <Foundation/Foundation.h>").Kind);
        Assert.Equal("octave", SftpSyntax.Detect("sample.m", "% sample\nplot(1:50)").Kind);
    }
}
