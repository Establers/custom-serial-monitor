using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

// Kept out of SshProfile and the closed-tab stack. Do not generate a ToString containing the secret.
internal readonly struct SshLogin(string secret, bool useSaved, bool save)
{
    internal string Secret { get; } = secret;
    internal bool UseSaved { get; } = useSaved;
    internal bool Save { get; } = save;
}

internal sealed partial class SshConnectionForm
{
    private readonly CheckBox _remember = new()
    {
        Name = "SshRememberPassword", Style = Style("CompactCheckBoxStyle")
    };
    private readonly Button _forget = Button(UiText.Get("SshForgetPassword", "Delete password"), "SshForgetPassword");
    private Grid _passwordRow = null!;
    private int _passwordVersion;
    private bool _hasPassword, _checkingPassword;

    internal bool CanConnect => Profile.IsValid() && !_checkingPassword;

    private void ConfigurePasswords()
    {
        _passwordRow = MainWindow.ConnectionField("", WithActions(_remember, _forget));
        Panel.Children.Add(_passwordRow);
        _remember.Checked += (_, _) => UpdateNotice();
        _remember.Unchecked += (_, _) => UpdateNotice();
        _secret.PasswordChanged += (_, _) =>
        {
            if (_hasPassword) UpdatePasswordControls();
        };
        _forget.Click += async (_, _) => await CheckPasswordAsync(Profile, forget: true);
    }

    internal void ClearSecret()
    {
        _secret.Password = "";
        _remember.IsChecked = false;
    }

    internal SshLogin TakeLogin()
    {
        var secret = _secret.Password;
        var password = Profile.PrivateKeyPath is null;
        var login = new SshLogin(secret, password && _hasPassword && secret.Length == 0,
            password && _remember.IsChecked == true && secret.Length > 0);
        ClearSecret();
        return login;
    }

    private void ResetPassword(SshProfile profile)
    {
        _passwordVersion++;
        _hasPassword = _checkingPassword = false;
        ClearSecret();
        _passwordRow.Visibility = profile.PrivateKeyPath is null ? Visibility.Visible : Visibility.Collapsed;
        if (profile.PrivateKeyPath is null && profile.IsValid()) _ = CheckPasswordAsync(profile);
        UpdatePasswordControls();
    }

    private async Task CheckPasswordAsync(SshProfile profile, bool forget = false)
    {
        var version = _passwordVersion;
        _checkingPassword = true;
        if (forget)
        {
            _forget.IsEnabled = false;
            Changed?.Invoke();
        }
        try
        {
            // Look up existence only. No decrypted password enters the dialog or its reveal button.
            var exists = await Task.Run(() =>
            {
                if (forget) _store.ForgetPassword(profile);
                return _store.HasPassword(profile);
            });
            if (version != _passwordVersion) return;
            _hasPassword = exists;
            UpdatePasswordControls();
        }
        catch
        {
            if (version == _passwordVersion)
                _notice.Text = UiText.Get("SshPasswordAccessFailed", "Could not access the saved password.");
        }
        finally
        {
            if (version == _passwordVersion)
            {
                _checkingPassword = false;
                _forget.IsEnabled = true;
                Changed?.Invoke();
            }
        }
    }

    private void UpdatePasswordControls()
    {
        _secret.PlaceholderText = _method.SelectedIndex == 1 ? UiText.Get("SshKeySecretHint", "Only for encrypted keys") :
            _hasPassword ? UiText.Get("SshUsePassword", "Use saved password") : "";
        _forget.Visibility = _hasPassword ? Visibility.Visible : Visibility.Collapsed;
        _remember.Content = _hasPassword ? UiText.Get("SshSaveNewPassword", "Save new password") :
            UiText.Get("SshSavePassword", "Save password");
        _remember.Visibility = _hasPassword && _secret.Password.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateNotice();
    }

    private string PasswordNotice()
    {
        if (_hasPassword && _secret.Password.Length == 0)
            return UiText.Get("SshSavedPasswordHint", "Enter a different password to use it instead.");
        if (_remember.IsChecked == true)
            return UiText.Get("SshPasswordSaveHint", "After login, save to this Windows account.");
        return _hasPassword ? UiText.Get("SshPasswordUnchanged", "The saved password will stay unchanged.") :
            UiText.Get("SshPasswordPrivacy", "The password will not be saved.");
    }
}
