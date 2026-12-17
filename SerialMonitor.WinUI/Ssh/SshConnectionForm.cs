using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed class SshConnectionForm
{
    private readonly SshProfileStore _store;
    private readonly ComboBox _favorites = MainWindow.TabSelector("SshFavorites");
    private readonly TextBox _name = Input("SshName", max: 64);
    private readonly TextBox _host = Input("SshHost");
    private readonly TextBox _port = Input("SshPort", "22", 5);
    private readonly TextBox _user = Input("SshUser", max: 128);
    private readonly ComboBox _method = MainWindow.TabSelector("SshMethod");
    private readonly TextBox _path = Input("SshKeyPath", max: 4096);
    private readonly PasswordBox _secret = new() { Name = "SshSecret", MaxLength = 4096 };
    private readonly TextBlock _notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button _save = Button(UiText.Get("SshSave", "Save"));
    private readonly Button _remove = Button(UiText.Get("SshRemove", "Remove"));
    private bool _saving;
    private IReadOnlyList<SshProfile> _saved = [];
    internal StackPanel Panel { get; } = new() { MinWidth = 320, Spacing = 6, Padding = new Thickness(0, 0, 8, 0) };
    internal event Action? Changed;

    internal SshProfile Profile => new(_name.Text.Trim(), _host.Text.Trim(),
        int.TryParse(_port.Text, out var port) ? port : 0, _user.Text.Trim(), _method.SelectedIndex == 1 ? _path.Text : null);

    internal string TakeSecret()
    {
        var secret = _secret.Password;
        _secret.Password = "";
        return secret;
    }

    internal SshConnectionForm(Window window, SshProfileStore store, SshProfile? initial = null)
    {
        _store = store;
        _favorites.PlaceholderText = UiText.Get("SshFavorite", "Connection favorites");
        _favorites.SelectionChanged += (_, _) =>
        {
            var i = _favorites.SelectedIndex;
            if (i >= 0 && i < _saved.Count) Load(_saved[i]);
            _remove.IsEnabled = _favorites.SelectedIndex >= 0;
        };
        _save.Click += async (_, _) => await UpdateFavoritesAsync(save: true);
        _remove.Click += async (_, _) => await UpdateFavoritesAsync(remove: true);
        Panel.Children.Add(WithActions(_favorites, _save, _remove));
        _host.PlaceholderText = "192.168.0.100";
        _user.PlaceholderText = "root";
        var password = UiText.Get("SshPassword", "Password");
        _method.ItemsSource = new[] { password, UiText.Get("SshPrivateKey", "Private key") };
        var browse = Button(UiText.Get("SshBrowse", "Browse"));
        browse.Click += async (_, _) =>
        {
            try
            {
                if (await OpenPicker(window).PickSingleFileAsync() is { } file) _path.Text = file.Path;
            }
            catch (Exception ex) { _notice.Text = ex.Message; }
        };
        var key = MainWindow.CreateDialogField(UiText.Get("SshKeyFile", "Private key file"), WithActions(_path, browse));
        _method.SelectionChanged += (_, _) =>
        {
            var useKey = _method.SelectedIndex == 1;
            key.Visibility = useKey ? Visibility.Visible : Visibility.Collapsed;
            _secret.Header = useKey ? UiText.Get("SshPassphrase", "Passphrase (optional)") : password;
            Edit(clearSecret: true);
        };
        Panel.Children.Add(MainWindow.CreateDialogField(UiText.Get("DialogName", "Name"), _name));
        _port.Width = 82;
        Panel.Children.Add(WithActions(MainWindow.CreateDialogField(UiText.Get("SshHost", "Host"), _host),
            MainWindow.CreateDialogField(UiText.Get("TabPortLabel", "Port"), _port)));
        Panel.Children.Add(MainWindow.TabFieldPair(
            MainWindow.CreateDialogField(UiText.Get("SshUser", "User"), _user),
            MainWindow.CreateDialogField(UiText.Get("SshAuth", "Authentication"), _method)));
        Panel.Children.Add(key);
        Panel.Children.Add(_secret);
        Panel.Children.Add(_notice);
        foreach (var field in new[] { _name, _host, _port, _user, _path })
            field.TextChanged += (_, _) => Edit(field != _name);
        Load(initial ?? new("", "", 22, "", null));
        _ = UpdateFavoritesAsync();
    }

    private void Edit(bool clearSecret)
    {
        if (clearSecret) _secret.Password = "";
        var valid = Profile.IsValid();
        _save.IsEnabled = !_saving && valid;
        _notice.Text = valid ? UiText.Get("SshNoSecrets", "Passwords and passphrases are never saved.") :
            UiText.Get("SshRequired", "Check the host, port (1–65535), user and private key path if selected.");
        Changed?.Invoke();
    }

    private void Load(SshProfile profile)
    {
        _name.Text = profile.Name;
        _host.Text = profile.Host;
        _port.Text = profile.Port.ToString();
        _user.Text = profile.User;
        _method.SelectedIndex = profile.PrivateKeyPath is null ? 0 : 1;
        _path.Text = profile.PrivateKeyPath ?? "";
        Edit(clearSecret: true);
    }

    private async Task UpdateFavoritesAsync(bool save = false, bool remove = false)
    {
        if (_saving) return;
        _saving = true;
        var profile = Profile;
        var selected = _favorites.SelectedIndex;
        _favorites.IsEnabled = _save.IsEnabled = _remove.IsEnabled = false;
        try
        {
            var items = await Task.Run(async () =>
            {
                if (remove && selected >= 0) _store.RemoveFavorite(_saved[selected]);
                if (save) await _store.SaveFavoriteAsync(profile, CancellationToken.None);
                return await _store.FavoritesAsync(CancellationToken.None);
            });
            _saved = items;
            _favorites.ItemsSource = items.Select(p => p.Name.Length == 0 ? p.Address : $"{p.Name} · {p.Address}").ToArray();
            if (save) _notice.Text = UiText.Get("SshSaved", "Added to favorites.");
        }
        catch (Exception ex) { _notice.Text = ex.Message; }
        finally
        {
            _saving = false;
            _favorites.IsEnabled = true;
            _remove.IsEnabled = _favorites.SelectedIndex >= 0;
            _save.IsEnabled = !_saving && Profile.IsValid();
        }
    }
}
