using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SerialMonitor.Ssh;
using SerialMonitor.WinUI.Infrastructure;
using static SerialMonitor.WinUI.SshUi;

namespace SerialMonitor.WinUI;

internal sealed partial class SshConnectionForm
{
    private readonly Button _favorite = Button("", "SshFavoriteToggle");
    private readonly FontIcon _star = new() { FontSize = 12 };
    private readonly TextBlock _favoriteText = new() { FontSize = 12 };
    private IReadOnlyList<SshProfile> _saved = [];
    private IReadOnlyList<RecentConnection> _recent = [];
    private bool _saving;
    internal StackPanel Shortcuts { get; } = new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4
    };

    private void ConfigureShortcuts()
    {
        void Add(string name, string label, string glyph, bool recent)
        {
            var button = Button(label, name);
            AutomationProperties.SetName(button, label);
            button.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = glyph, FontSize = 12 },
                    new TextBlock { Text = label, FontSize = 12 },
                    new FontIcon { Glyph = "\uE70D", FontSize = 9 }
                }
            };
            var menu = new MenuFlyout();
            menu.Opening += (_, _) => PopulateMenu(menu, recent);
            button.Flyout = menu;
            Shortcuts.Children.Add(button);
        }
        Add("SshRecent", UiText.Get("SshRecent", "Recent"), "\uE81C", true);
        Add("SshFavorites", UiText.Get("SshFavorites", "Favorites"), "\uE734", false);
        _favorite.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5, Children = { _star, _favoriteText }
        };
        _favorite.Click += async (_, _) =>
        {
            var profile = Profile;
            if (!profile.IsValid() || _saving) return;
            var remove = _saved.Contains(profile);
            await RefreshProfilesAsync(async () =>
            {
                if (remove) _store.RemoveFavorite(profile);
                else await _store.SaveFavoriteAsync(profile, CancellationToken.None);
            });
        };
    }

    private void PopulateMenu(MenuFlyout menu, bool recent)
    {
        menu.Items.Clear();
        void Add(SshProfile profile, string? time = null)
        {
            var address = profile.DisplayAddress();
            var text = profile.Name.Length == 0 ? address : $"{profile.Name} · {address}";
            var item = new MenuFlyoutItem { Text = time is null ? text : $"{text}   {time}" };
            AppToolTipService.SetToolTip(item, item.Text);
            item.Click += (_, _) =>
            {
                Load(profile);
                _secret.Focus(FocusState.Programmatic);
            };
            menu.Items.Add(item);
        }
        if (recent)
        {
            foreach (var item in _recent) Add(item.Profile, item.ConnectedAt.ToLocalTime().ToString("MM/dd HH:mm"));
            if (_recent.Count > 0)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                var clear = new MenuFlyoutItem { Text = UiText.Get("SshClearRecent", "Clear recent connections") };
                clear.Click += async (_, _) => await RefreshProfilesAsync(() => _store.ClearRecentAsync(CancellationToken.None));
                menu.Items.Add(clear);
            }
        }
        else foreach (var item in _saved) Add(item);

        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuFlyoutItem
            {
                IsEnabled = false,
                Text = recent ? UiText.Get("SshRecentEmpty", "No successful connections yet.") :
                    UiText.Get("SshFavoritesEmpty", "No saved favorites.")
            });
    }

    private void UpdateFavorite(SshProfile profile)
    {
        var exists = _saved.Contains(profile);
        var update = !exists && _saved.Any(p => p.Address == profile.Address && p.Name == profile.Name);
        _star.Glyph = exists ? "\uE735" : "\uE734";
        _favoriteText.Text = exists ? UiText.Get("SshUnfavorite", "Remove favorite") :
            update ? UiText.Get("SshUpdateFavorite", "Update favorite") :
            UiText.Get("SshAddFavorite", "Add favorite");
        AutomationProperties.SetName(_favorite, _favoriteText.Text);
        _favorite.IsEnabled = !_saving && profile.IsValid();
    }

    private async Task RefreshProfilesAsync(Func<Task>? change = null)
    {
        if (_saving) return;
        _saving = true;
        _favorite.IsEnabled = false;
        foreach (var button in Shortcuts.Children.OfType<Button>()) button.IsEnabled = false;
        try
        {
            (_saved, _recent) = await Task.Run(async () =>
            {
                if (change is not null) await change();
                return (await _store.FavoritesAsync(CancellationToken.None), await _store.RecentAsync(CancellationToken.None));
            });
        }
        catch (Exception ex) { _notice.Text = ex.Message; }
        finally
        {
            _saving = false;
            foreach (var button in Shortcuts.Children.OfType<Button>()) button.IsEnabled = true;
            UpdateFavorite(Profile);
        }
    }
}
