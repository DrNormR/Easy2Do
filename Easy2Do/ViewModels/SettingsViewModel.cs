using System;
using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Easy2Do.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isAboutVisible = false;

    [ObservableProperty]
    private string _storageLocation = string.Empty;

    [ObservableProperty]
    private string _restoreStatus = string.Empty;

    [ObservableProperty]
    private bool _syncEnabled;

    [ObservableProperty]
    private string _powerSyncUrl = string.Empty;

    [ObservableProperty]
    private string _powerSyncDevToken = string.Empty;

    [ObservableProperty]
    private string _syncBackendUrl = string.Empty;

    [ObservableProperty]
    private string _supabaseUrl = string.Empty;

    [ObservableProperty]
    private string _supabaseApiKey = string.Empty;

    public SettingsViewModel()
    {
        System.Diagnostics.Debug.WriteLine("SettingsViewModel constructed");
        StorageLocation = App.SettingsService.GetStorageLocation();
        SyncEnabled = App.SettingsService.GetSyncEnabled();
        PowerSyncUrl = App.SettingsService.GetPowerSyncUrl();
        PowerSyncDevToken = App.SettingsService.GetPowerSyncDevToken();
        SyncBackendUrl = App.SettingsService.GetSyncBackendUrl();
        SupabaseUrl = App.SettingsService.GetSupabaseUrl();
        SupabaseApiKey = App.SettingsService.GetSupabaseApiKey();
        _restoreBackupCommand = new AsyncRelayCommand(RestoreBackup);
        _reconnectSyncCommand = new AsyncRelayCommand(ReconnectSyncAsync);
        App.StorageService.SyncStatusChanged += OnSyncStatusChanged;
    }

    [RelayCommand]
    private void ShowAbout()
    {
        IsAboutVisible = true;
    }

    [RelayCommand]
    private void CloseAbout()
    {
        IsAboutVisible = false;
    }

    [RelayCommand]
    private async Task BrowseStorageLocation()
    {
        if (App.MainWindow != null)
        {
            var topLevel = TopLevel.GetTopLevel(App.MainWindow);
            if (topLevel != null)
            {
                var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                {
                    Title = "Select Storage Location",
                    AllowMultiple = false
                });

                if (folders.Count > 0)
                {
                    var selectedPath = folders[0].Path.LocalPath;
                    StorageLocation = selectedPath;
                    App.SettingsService.SetStorageLocation(selectedPath);
                }
            }
        }
    }

    [RelayCommand]
    private void OpenStorageFolder()
    {
        var location = App.SettingsService.GetStorageLocation();
        if (Directory.Exists(location))
        {
            if (OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = location,
                    UseShellExecute = true
                });
            }
            else if (OperatingSystem.IsMacOS())
            {
                System.Diagnostics.Process.Start("open", location);
            }
            else if (OperatingSystem.IsLinux())
            {
                System.Diagnostics.Process.Start("xdg-open", location);
            }
        }
    }

    public IRelayCommand RestoreBackupCommand {
        get {
            System.Diagnostics.Debug.WriteLine("RestoreBackupCommand property getter called");
            return _restoreBackupCommand;
        }
    }
    private readonly IRelayCommand _restoreBackupCommand;
    private readonly IRelayCommand _reconnectSyncCommand;

    public IRelayCommand ReconnectSyncCommand => _reconnectSyncCommand;

    partial void OnSyncEnabledChanged(bool value)
    {
        App.SettingsService.SetSyncEnabled(value);
        if (value)
            _ = App.PowerSyncService.StartAsync();
    }

    partial void OnPowerSyncUrlChanged(string value) => App.SettingsService.SetPowerSyncUrl(value);
    partial void OnPowerSyncDevTokenChanged(string value) => App.SettingsService.SetPowerSyncDevToken(value);
    partial void OnSyncBackendUrlChanged(string value) => App.SettingsService.SetSyncBackendUrl(value);
    partial void OnSupabaseUrlChanged(string value) => App.SettingsService.SetSupabaseUrl(value);
    partial void OnSupabaseApiKeyChanged(string value) => App.SettingsService.SetSupabaseApiKey(value);

    private async Task ReconnectSyncAsync()
    {
        Console.WriteLine("[Sync] Reconnect requested.");
        var result = await App.PowerSyncService.TryStartAsync();
        Console.WriteLine($"[Sync] {result.Message}");
    }

    private void OnSyncStatusChanged(string message)
    {
        Console.WriteLine($"[Sync] {message}");
    }

    private async Task RestoreBackup()
    {
        if (App.MainWindow is null || App.MainViewModel is not { } mainVm) return;

        try
        {
            var storage = App.MainWindow.StorageProvider;
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Backup File",
                AllowMultiple = false,
                SuggestedStartLocation = await storage.TryGetFolderFromPathAsync(App.BackupService.GetBackupsDirectory()),
                FileTypeFilter = new[] { new FilePickerFileType("Backup Files") { Patterns = new[] { "*.json" } } }
            });
            if (files.Count == 0) return;

            var note = await mainVm.RestoreBackupAsync(files[0].Path.LocalPath);
            RestoreStatus = $"Restored \"{note.Title}\".";
        }
        catch (Exception ex)
        {
            RestoreStatus = $"Couldn't restore: {ex.Message}";
        }
    }
}

