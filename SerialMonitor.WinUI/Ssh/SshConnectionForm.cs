using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SshConnectionForm
{
    private readonly SshProfileStore _store;
    private readonly TextBox _name = Input("SshName", max: 64);
    private readonly TextBox _host = Input("SshHost", max: 253);
    private readonly TextBox _port = Input("SshPort", "22", 5);
    private readonly TextBox _user = Input("SshUser", max: 128);
    private readonly ComboBox _method = MainWindow.TabSelector("SshMethod");
    private readonly TextBox _path = Input("SshKeyPath", max: 4096);
    private readonly PasswordBox _secret = PasswordInput("SshSecret");
    private readonly TextBlock _notice = new()
    {
        Name = "SshNotice", FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.WrapWholeWords,
        VerticalAlignment = VerticalAlignment.Center
    };
    internal StackPanel Panel { get; } = new() { Spacing = 8 };
    internal event Action? Changed;

    internal SshProfile Profile => new(_name.Text.Trim(), _host.Text.Trim(),
        int.TryParse(_port.Text, out var port) ? port : 0, _user.Text.Trim(), _method.SelectedIndex == 1 ? _path.Text : null);

    internal void ClearSecret() => _secret.Password = "";

    internal string TakeSecret()
    {
        var secret = _secret.Password;
        ClearSecret();
        return secret;
    }

    internal SshConnectionForm(Window window, SshProfileStore store, SshProfile? initial = null)
    {
        _store = store;
        // Keep the two-column form stable as the validation hint changes.
        Panel.MinWidth = Math.Clamp(window.Content.XamlRoot.Size.Width - 72, 320, 448);
        ConfigureShortcuts();
        _host.PlaceholderText = UiText.Get("SshHostHint", "IP address or host name");
        _user.PlaceholderText = UiText.Get("SshUserHint", "Login account");
        _name.PlaceholderText = UiText.Get("SshNameHint", "Use connection address");
        _port.Width = 82;
        var address = WithActions(MainWindow.CreateDialogField(UiText.Get("SshHost", "Host"), _host),
            MainWindow.CreateDialogField(UiText.Get("TabPortLabel", "Port"), _port));
        address.ColumnSpacing = 10;
        Panel.Children.Add(address);

        var password = UiText.Get("SshPassword", "Password");
        var passphrase = UiText.Get("SshPassphrase", "Passphrase (optional)");
        var secretCaption = new TextBlock { Text = password };
        _method.ItemsSource = new[] { password, UiText.Get("SshPrivateKey", "Private key") };
        Panel.Children.Add(MainWindow.TabFieldPair(
            MainWindow.CreateDialogField(UiText.Get("SshUser", "User"), _user),
            MainWindow.CreateDialogField(UiText.Get("SshAuth", "Authentication"), _method)));

        var browse = Button(UiText.Get("SshBrowse", "Browse"), "SshBrowse");
        browse.Click += async (_, _) =>
        {
            try
            {
                if (await OpenPicker(window).PickSingleFileAsync() is { } file) _path.Text = file.Path;
            }
            catch (Exception ex) { _notice.Text = ex.Message; }
        };
        _path.PlaceholderText = UiText.Get("SshKeyHint", "Choose id_ed25519 or id_rsa");
        var keyLabel = UiText.Get("SshKeyFileTypes", "Private key file (Ed25519, RSA, …)");
        AutomationProperties.SetName(_path, keyLabel);
        var key = MainWindow.CreateDialogField(keyLabel, WithActions(_path, browse));
        key.Visibility = Visibility.Collapsed;
        Panel.Children.Add(key);
        _method.SelectionChanged += (_, _) =>
        {
            var useKey = _method.SelectedIndex == 1;
            key.Visibility = useKey ? Visibility.Visible : Visibility.Collapsed;
            secretCaption.Text = useKey ? passphrase : password;
            Edit(clearSecret: true);
        };
        Panel.Children.Add(MainWindow.TabFieldPair(
            MainWindow.CreateDialogField(secretCaption, _secret),
            MainWindow.CreateDialogField(UiText.Get("SshNameOptional", "Tab name (optional)"), _name)));
        Panel.Children.Add(WithActions(_notice, _favorite));

        foreach (var field in new[] { _name, _host, _port, _user, _path })
            field.TextChanged += (_, _) => Edit(field != _name);
        Load(initial ?? new("", "", 22, "", null));
        _ = RefreshProfilesAsync();
    }

    private void Edit(bool clearSecret)
    {
        if (clearSecret) ClearSecret();
        var profile = Profile;
        UpdateFavorite(profile);
        _notice.Text = profile.InvalidField() switch
        {
            nameof(SshProfile.Host) when profile.Host.Length == 0 && profile.User.Length == 0 =>
                UiText.Get("SshNeedLogin", "Enter a host and user."),
            nameof(SshProfile.Host) => UiText.Get("SshCheckHost", "Enter an IP address or host name."),
            nameof(SshProfile.Port) => UiText.Get("SshCheckPort", "Enter a port from 1 to 65535."),
            nameof(SshProfile.User) => UiText.Get("SshCheckUser", "Enter a user name without spaces."),
            nameof(SshProfile.PrivateKeyPath) => UiText.Get("SshCheckKey", "Choose your private key file."),
            _ when profile.PrivateKeyPath?.EndsWith(".pub", StringComparison.OrdinalIgnoreCase) == true =>
                UiText.Get("SshPublicKeyHint", "Select the private key that matches this .pub file."),
            nameof(SshProfile.Name) => UiText.Get("SshCheckName", "Use a single line for the tab name."),
            _ when profile.PrivateKeyPath is not null => UiText.Get("SshKeyPrivacy", "The passphrase is never saved."),
            _ => UiText.Get("SshPasswordPrivacy", "The password is never saved.")
        };
        Changed?.Invoke();
    }

    private void Load(SshProfile profile)
    {
        ClearSecret();
        _name.Text = profile.Name;
        _host.Text = profile.Host;
        _port.Text = profile.Port.ToString();
        _user.Text = profile.User;
        _method.SelectedIndex = profile.PrivateKeyPath is null ? 0 : 1;
        _path.Text = profile.PrivateKeyPath ?? "";
        Edit(clearSecret: false);
    }
}
