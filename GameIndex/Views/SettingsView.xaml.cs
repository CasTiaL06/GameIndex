using GameIndex.Services;
using GameIndex.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace GameIndex.Views;

public sealed partial class SettingsView : UserControl
{
    public SettingsViewModel Vm { get; private set; } = null!;
    private Window _window = null!;
    private MainViewModel _main = null!;
    private Action _close = () => { };

    public SettingsView() { }
    public void Initialize(SettingsViewModel vm, Window window, MainViewModel main, Action close) { Vm = vm; _window = window; _main = main; _close = close; InitializeComponent(); }

    private void Close_Click(object sender, RoutedEventArgs e) => _close();
    private void ResetIcon_Click(object sender, RoutedEventArgs e) => Vm.RequestResetIcon();

    private async void ImportFloatingIcon_Click(object sender, RoutedEventArgs e)
    {
        var f = await Platform.PickFileAsync(_window, IconTools.SupportedExtensions);
        if (f is null) return;
        try
        {
            var id = await Task.Run(() => IconTools.ImportFloating(f, AppHost.Instance.Paths.CustomIconsDir));
            Vm.RefreshIconStyles(id);
            Vm.SelectStyle(id);
            Vm.Message = Loc.T("Icon imported and selected.");
        }
        catch (Exception ex) { Vm.Message = Loc.T("Could not import that image: ") + ex.Message; }
    }

    private void RemoveCustomIcon_Click(object sender, RoutedEventArgs e)
    {
        if (!Vm.RemoveSelectedCustom()) Vm.Message = Loc.T("Select an imported (custom) icon first.");
    }

    private async void ChooseAppIcon_Click(object sender, RoutedEventArgs e)
    {
        var f = await Platform.PickFileAsync(_window, IconTools.SupportedExtensions);
        if (f is null) return;
        try
        {
            var dir = AppHost.Instance.Paths.CustomIconsDir;
            var old = Vm.CustomAppIcon;
            var name = await Task.Run(() => IconTools.ImportApp(f, dir));
            Vm.CustomAppIcon = name;
            if (!string.IsNullOrEmpty(old)) IconTools.DeleteApp(dir, old);
            Vm.Message = Loc.T("Icon imported and selected.");
        }
        catch (Exception ex) { Vm.Message = Loc.T("Could not import that image: ") + ex.Message; }
    }

    private void ResetAppIcon_Click(object sender, RoutedEventArgs e)
    {
        var old = Vm.CustomAppIcon;
        Vm.CustomAppIcon = "";
        if (!string.IsNullOrEmpty(old)) IconTools.DeleteApp(AppHost.Instance.Paths.CustomIconsDir, old);
    }
    private void TestSound_Click(object sender, RoutedEventArgs e) => Vm.PreviewStartupSound();

    private void AccentPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args) =>
        Vm.AccentHex = $"#{args.NewColor.R:X2}{args.NewColor.G:X2}{args.NewColor.B:X2}";

    private async void BrowseBackground_Click(object sender, RoutedEventArgs e)
    {
        var f = await Platform.PickFileAsync(_window, ".jpg", ".jpeg", ".png", ".webp", ".bmp");
        if (f is not null) Vm.CustomBackground = f;
    }

    private async void AddScanDir_Click(object sender, RoutedEventArgs e)
    {
        var d = await Platform.PickFolderAsync(_window);
        if (d is null) return;
        Vm.AddScanDirectory(d);
        Vm.Message = $"Added {d}. Scanning…";
        await _main.ScanNowAsync();
        Vm.RefreshIntegrations();
    }
    private void RemoveScanDir_Click(object sender, RoutedEventArgs e) { if (((Button)sender).Tag is string d) Vm.RemoveScanDirectory(d); }

    private void SaveKey_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SteamKeyBox.Password)) { Vm.Message = Loc.T("Enter a key first."); return; }
        Vm.SaveSteamKey(SteamKeyBox.Password);
        SteamKeyBox.Password = "";
        _ = RefreshAllSteam();
    }
    private void RemoveKey_Click(object sender, RoutedEventArgs e) { Vm.SaveSteamKey(""); Vm.Message = Loc.T("Steam API key removed."); }

    private async Task RefreshAllSteam()
    {
        Vm.Message = Loc.T("Key saved. Loading Steam achievements and playtime in the background…");
        await AppHost.Instance.Info.RefreshStaleAsync();
    }

    private async void BrowseBackup_Click(object sender, RoutedEventArgs e)
    {
        var d = await Platform.PickFolderAsync(_window);
        if (d is not null) Vm.BackupDirectory = d;
    }

    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = await Task.Run(() => AppHost.Instance.Db.Backup(string.IsNullOrEmpty(Vm.BackupDirectory) ? null : Vm.BackupDirectory));
            Vm.Message = Loc.T("Backup created: ") + file;
        }
        catch (Exception ex) { Vm.Message = Loc.T("Backup failed: ") + ex.Message; }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        var f = await Platform.PickFileAsync(_window, ".db");
        if (f is null) return;
        var ask = new ContentDialog { XamlRoot = XamlRoot, Title = Loc.T("Restore database?"), Content = Loc.T("Your current database is backed up first, then replaced by the selected file."), PrimaryButtonText = Loc.T("Restore"), CloseButtonText = Loc.T("Cancel") };
        if (await ask.ShowAsync() != ContentDialogResult.Primary) return;
        try { await Task.Run(() => AppHost.Instance.Db.Restore(f)); await _main.ReloadAsync(); AppHost.Instance.Tracker.InvalidateWatchList(); Vm.Message = Loc.T("Database restored."); }
        catch (Exception ex) { Vm.Message = Loc.T("Restore failed: ") + ex.Message; }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var f = await Platform.SaveFileAsync(_window, "GameIndex-library", "GameIndex library", ".json");
        if (f is null) return;
        try { await Task.Run(() => AppHost.Instance.Db.ExportLibrary(f)); Vm.Message = Loc.T("Library exported to ") + f; }
        catch (Exception ex) { Vm.Message = Loc.T("Export failed: ") + ex.Message; }
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var f = await Platform.PickFileAsync(_window, ".json");
        if (f is null) return;
        try { var n = await Task.Run(() => AppHost.Instance.Db.ImportLibrary(f)); await _main.ReloadAsync(); Vm.Message = $"Import finished. {n} game(s) added; existing data was kept."; }
        catch (Exception ex) { Vm.Message = Loc.T("Import failed: ") + ex.Message; }
    }

    private async void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => AppHost.Instance.Artwork.ClearAutomatic());
        await _main.ReloadAsync();
        _ = AppHost.Instance.Info.RefreshStaleAsync();
        Vm.Message = Loc.T("Cache cleared. Automatic artwork is being downloaded again; custom artwork was kept.");
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{AppHost.Instance.Paths.Root}\"") { UseShellExecute = true });
}
