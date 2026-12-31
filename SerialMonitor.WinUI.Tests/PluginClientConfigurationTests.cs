using Microsoft.UI.Xaml;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using SerialMonitor.WinUI.ViewModels;

namespace SerialMonitor.WinUI.Tests;

public sealed class PluginClientConfigurationTests
{
    [Theory]
    [InlineData(0, "codex", LinuxSkillDestination.Agents)]
    [InlineData(1, "claude", LinuxSkillDestination.Claude)]
    [InlineData(2, "copilot", LinuxSkillDestination.Agents)]
    public void LinuxGuidePackagesBothSkillsAndOffersTheSelectedClientFallback(int index, string tool, LinuxSkillDestination destination)
    {
        var model = new PluginGuideViewModel
        {
            SelectedClientIndex = (int)PluginClient.CodexVsCode,
            LinuxClientIndex = index,
            SelectedPageIndex = PluginGuideViewModel.LinuxSkillPage
        };
        Assert.Equal(Visibility.Visible, model.LinuxSkillVisibility);
        Assert.Equal(Visibility.Collapsed, model.LinuxShortcutVisibility);
        Assert.Equal(Visibility.Collapsed, model.SetupVisibility);
        Assert.Equal(Visibility.Collapsed, model.ToolPathVisibility);
        Assert.Empty(model.Sections);
        var client = index switch { 0 => PluginClient.Codex, 1 => PluginClient.ClaudeCode, _ => PluginClient.CopilotCli };
        var snippets = model.SetupSteps;
        Assert.Equal(2, snippets.Count);
        Assert.All(snippets, step => Assert.False(string.IsNullOrWhiteSpace(step.Hint)));
        Assert.StartsWith($"{tool} plugin marketplace add https://", snippets[0].Text);
        Assert.Contains($"\n{tool} plugin {(index == 0 ? "add" : "install")} serial-monitor@serial-monitor-tools", snippets[0].Text);
        Assert.Equal(PluginClientConfiguration.InstallCommands(client), snippets[0].Text);
        Assert.DoesNotContain("$serial-monitor", snippets[1].Text);
        Assert.Contains("Serial Monitor", snippets[1].Text);
        Assert.Equal(index switch { 0 => "AGENTS.md", 1 => "CLAUDE.md", _ => ".github/copilot-instructions.md" }, model.LinuxRule.Title);
        Assert.Contains("serial-monitor-ssh", model.LinuxRule.Text);
        Assert.StartsWith($"{tool} plugin ", model.LinuxUpdate.Text);
        Assert.Equal(PluginClientConfiguration.UpdateCommands(client), model.LinuxUpdate.Text);
        Assert.Equal(destination, model.LinuxDestination);
        var notified = new List<string?>();
        model.PropertyChanged += (_, args) => notified.Add(args.PropertyName);
        model.LinuxClientIndex = (index + 1) % 3;
        Assert.Contains(nameof(model.SetupSteps), notified);
        Assert.Contains(nameof(model.LinuxRule), notified);
        Assert.Contains(nameof(model.LinuxUpdate), notified);
        Assert.NotEqual(snippets[0].Text, model.SetupSteps[0].Text);
        Assert.Equal((int)PluginClient.CodexVsCode, model.SelectedClientIndex);
        model.SelectedPageIndex = 0;
        Assert.Equal(Visibility.Collapsed, model.LinuxSkillVisibility);
        Assert.Equal(Visibility.Visible, model.LinuxShortcutVisibility);
        Assert.Equal(Visibility.Visible, model.ToolPathVisibility);
    }

    [Fact]
    public void LinuxExampleReflectsActiveShareWithoutChangingInstallationOrPermission()
    {
        var model = new PluginGuideViewModel { SelectedPageIndex = PluginGuideViewModel.LinuxSkillPage };
        var install = model.SetupSteps[0];
        var original = model.SetupSteps[1];
        Assert.NotEqual(install.CopyLabel, original.CopyLabel);
        var changes = 0;
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(model.SetupSteps)) changes++; };
        model.RefreshInspection();
        Assert.Equal(0, changes);
        model.SharedPortReadOnly = true;
        var readOnly = model.SetupSteps[1];
        Assert.NotEqual(original.Title, readOnly.Title);
        Assert.NotEqual(original.Text, readOnly.Text);
        Assert.Contains("RX", readOnly.Text);
        model.SharedPortReadOnly = true;
        Assert.Equal(1, changes);
        model.SharedPortReadOnly = false;
        Assert.Equal(original.Text, model.SetupSteps[1].Text);
        Assert.NotEqual(readOnly.Hint, model.SetupSteps[1].Hint);
        Assert.Equal(install, model.SetupSteps[0]);
        model.SharedPortReadOnly = null;
        Assert.Equal(original, model.SetupSteps[1]);
        Assert.Equal(3, changes);
        model.SelectedPageIndex = 0;
        Assert.Equal(4, changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExistingEditorSessionUsesLinuxCliWithTheSelectedConnectionAndScope(bool readOnly)
    {
        var target = new SerialAgentTarget("instance-example", "COM52", 17, readOnly);
        var prompt = EditorAgentPrompt.Create(target);
        const string tool = "env PATH=\"$PATH:$HOME/.cache/serial-monitor-runtime/python/bin\" python3 -I \"$HOME/.cache/serial-monitor-ssh/client-v2.py\" --target instance-example:17";
        Assert.Contains(tool + " status", prompt);
        Assert.Contains(tool + " read --capture-id", prompt);
        Assert.Contains("nextOffset", prompt);
        Assert.Contains("instanceId=instance-example", prompt);
        Assert.Contains("port=COM52", prompt);
        Assert.Contains("sessionGeneration=17", prompt);
        Assert.DoesNotContain("mcp add", prompt);
        Assert.DoesNotContain("serialctl.exe", prompt);
        Assert.Contains(" captures", prompt);
        Assert.DoesNotContain("quick list", prompt);
        var extended = EditorAgentPrompt.Create(target with { IncludeLibrary = true });
        Assert.Contains(tool + " quick list", extended);
        Assert.Contains(tool + " rule list", extended);
        Assert.Contains(tool + " events stats", extended);
        Assert.Equal(!readOnly, extended.Contains("--dry-run"));
        if (readOnly) Assert.DoesNotContain(" request ", prompt);
        else
        {
            Assert.Contains(tool + " request --text=\"$COMMAND\"", prompt);
            Assert.Contains("data.page.text", prompt);
            Assert.Contains("captures --request-id", prompt);
        }
    }

    private const string ToolPath = "C:\\Serial Monitor\\한글 $tools\u0060 O'Brien\\serialctl.exe";

    [Theory]
    [InlineData(0, "claude plugin marketplace add", "claude plugin install")]
    [InlineData(1, "codex plugin marketplace add", "codex plugin add")]
    [InlineData(2, "copilot plugin marketplace add", "copilot plugin install")]
    [InlineData(3, "/plugin marketplace add", "/plugin install")]
    [InlineData(5, "/plugin marketplace add", "/plugin install")]
    public void GitInstallation_UsesClientCommandsAndStableIdentity(int clientValue, string marketplace, string install)
    {
        var client = (PluginClient)clientValue;
        var command = PluginClientConfiguration.InstallCommands(client);
        Assert.StartsWith(marketplace + " ", command);
        Assert.Contains(PluginClientConfiguration.GitRepositoryUrl, command);
        Assert.Contains(install + " " + PluginClientConfiguration.PluginId, command);
        Assert.DoesNotContain("mcp add", command);
        Assert.DoesNotContain("SetEnvironmentVariable", command);
    }

    [Fact]
    public void EnvironmentAndDiscoveryCommands_PreserveExecutablePathAsLiteral()
    {
        Assert.Equal("$env:SERIAL_MONITOR_CLI = 'C:\\Serial Monitor\\한글 $tools\u0060 O''Brien\\serialctl.exe'",
            PluginClientConfiguration.TemporaryCliEnvironment(ToolPath));
        Assert.Equal("& 'C:\\Serial Monitor\\한글 $tools\u0060 O''Brien\\serialctl.exe' describe --json",
            PluginClientConfiguration.DiscoveryCommand(ToolPath));
    }

    [Fact]
    public void CodexIdeExtension_ProvidesMcpFallbackInsteadOfUnsupportedPluginCommands()
    {
        Assert.False(PluginClientConfiguration.SupportsPlugin(PluginClient.CodexVsCode));
        Assert.Throws<ArgumentOutOfRangeException>(() => PluginClientConfiguration.InstallCommands(PluginClient.CodexVsCode));
        Assert.Throws<ArgumentOutOfRangeException>(() => PluginClientConfiguration.UpdateCommands(PluginClient.CodexVsCode));
    }

    [Fact]
    public void UpdateCommands_DistinguishMarketplaceRefreshFromPluginUpdate()
    {
        Assert.Equal("codex plugin marketplace upgrade serial-monitor-tools\ncodex plugin list",
            PluginClientConfiguration.UpdateCommands(PluginClient.Codex));
        Assert.Equal("claude plugin marketplace update serial-monitor-tools\nclaude plugin update serial-monitor@serial-monitor-tools",
            PluginClientConfiguration.UpdateCommands(PluginClient.ClaudeCode));
        Assert.Equal("copilot plugin marketplace update serial-monitor-tools\ncopilot plugin update serial-monitor@serial-monitor-tools",
            PluginClientConfiguration.UpdateCommands(PluginClient.CopilotCli));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void QuickStartAlwaysUsesGitHubWithoutRequiringAnExecutablePath(int clientIndex)
    {
        var model = new PluginGuideViewModel { SelectedClientIndex = clientIndex, ToolPath = "missing.exe" };
        Assert.Empty(model.Sections);
        var steps = model.SetupSteps;
        Assert.Equal(2, steps.Count);
        Assert.Contains(PluginClientConfiguration.GitRepositoryUrl, steps[0].Text);
        Assert.Contains("serialctl", steps[1].Text);
        Assert.NotEqual(steps[0].CopyLabel, steps[1].CopyLabel);
        model.SelectedPageIndex = 1;
        Assert.Empty(model.SetupSteps);
        Assert.NotEmpty(model.Sections);
        Assert.Equal(Visibility.Collapsed, model.ToolPathVisibility);
        Assert.DoesNotContain(model.Sections.SelectMany(section => section.Snippets), snippet => snippet.Text.Contains("SetEnvironmentVariable"));
    }

    [Fact]
    public void ExecutablePathGuidanceAppearsOnlyInTroubleshootingOrIdeFallback()
    {
        var model = new PluginGuideViewModel { SelectedClientIndex = (int)PluginClient.Codex };
        model.SelectedPageIndex = 1;
        Assert.Equal(Visibility.Collapsed, model.ToolPathVisibility);
        model.SelectedPageIndex = 3;
        Assert.Equal(Visibility.Visible, model.ToolPathVisibility);
        model.SelectedPageIndex = 0;
        model.SelectedClientIndex = (int)PluginClient.CodexVsCode;
        Assert.Empty(model.SetupSteps);
        Assert.NotEmpty(model.Sections);
        Assert.Equal(Visibility.Visible, model.ToolPathVisibility);
    }
}
