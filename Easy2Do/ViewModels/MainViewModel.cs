using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Easy2Do.Models;
using Easy2Do.Views;

namespace Easy2Do.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private static readonly string[] NoteColors = new[]
    {
        "#FFFFE680", "#FFFF9999", "#FF99FF99", "#FF99CCFF", "#FFFFCC99", "#FFFF99FF", "#FFCCCCCC",
        "#FFFFF3E0", "#FFE8F5E9", "#FFE3F2FD", "#FFF3E5F5", "#FFFCE4EC", "#FFFFF8E1", "#FFE0F7FA"
    };
    private static readonly Random _random = new();
    [ObservableProperty]
    private ObservableCollection<Note> _notes = new();

    [ObservableProperty]
    private Note? _selectedNote;

    [ObservableProperty]
    private ViewModelBase? _activeDetailViewModel;

    public bool HasActiveDetail => ActiveDetailViewModel != null;

    partial void OnActiveDetailViewModelChanged(ViewModelBase? oldValue, ViewModelBase? newValue)
    {
        (oldValue as NoteViewModel)?.Detach();
        OnPropertyChanged(nameof(HasActiveDetail));
    }

    [RelayCommand]
    private void CloseDetail()
    {
        ActiveDetailViewModel = null;
    }

    private bool _isLoading;
    private readonly Dictionary<Guid, CancellationTokenSource> _saveCtsMap = new();
    // New notes on screen whose first save is still running, so a reload can't find them yet.
    private readonly HashSet<Guid> _creating = new();
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(1200);
    // Moves made here, and how many of them are still being saved.
    private int _moves;
    private int _movesSaving;

    public MainViewModel()
    {
        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        await LoadNotesAsync();

        // Start watching for external file changes (OneDrive / Dropbox)
        App.StorageService.NoteFileChanged += OnExternalNoteChanged;
        App.StorageService.NoteFileCreated += OnExternalNoteCreated;
        App.StorageService.NoteFileDeleted += OnExternalNoteDeleted;
        App.StorageService.StartWatching();
    }

    // ──────────────────────────── Load ────────────────────────────

    public async Task LoadNotesAsync()
    {
        _isLoading = true;
        try
        {
            await App.StorageService.MigrateIfNeededAsync();
            var moves = _moves;
            var settled = _movesSaving == 0;
            var loadedNotes = await App.StorageService.LoadAllNotesAsync();
            System.Diagnostics.Debug.WriteLine($"LoadNotesAsync: loaded {loadedNotes.Count} notes.");
            ApplyLoadedNotes(loadedNotes);
            // A note moved while this was loading: the order it read is already out of date.
            if (settled && moves == _moves)
                ApplyLoadedOrder(loadedNotes);
        }
        finally
        {
            _isLoading = false;
        }
    }

    private void ApplyLoadedNotes(IReadOnlyList<Note> loadedNotes)
    {
        var existingById = Notes.ToDictionary(n => n.Id, n => n);
        var loadedIds = new HashSet<Guid>();

        foreach (var note in loadedNotes)
        {
            loadedIds.Add(note.Id);
            System.Diagnostics.Debug.WriteLine($"Loaded note: {note.Id} - {note.Title}");

            if (existingById.TryGetValue(note.Id, out var existing))
            {
                // Every edit moves ModifiedDate, so the same or a later date on screen means there
                // is nothing newer to show, and edits not saved yet must not be overwritten.
                if (note.ModifiedDate.ToUniversalTime() > existing.ModifiedDate.ToUniversalTime())
                    UpdateExistingNote(existing, note);
                continue;
            }

            SubscribeNote(note);
            Notes.Add(note);
        }

        var toRemove = Notes.Where(n => !loadedIds.Contains(n.Id) && !_creating.Contains(n.Id)).ToList();
        foreach (var note in toRemove)
        {
            UnsubscribeNote(note);
            Notes.Remove(note);
            if (SelectedNote?.Id == note.Id)
                SelectedNote = null;
        }
    }

    private void ApplyLoadedOrder(IReadOnlyList<Note> loadedNotes)
    {
        var position = 0;
        foreach (var loaded in loadedNotes)
        {
            for (var i = position; i < Notes.Count; i++)
            {
                if (Notes[i].Id != loaded.Id) continue;
                if (i != position) Notes.Move(i, position);
                position++;
                break;
            }
        }
    }

    private void UpdateExistingNote(Note target, Note incoming)
    {
        target.IsReloading = true;
        try
        {
            target.Title = incoming.Title;
            target.Color = incoming.Color;
            target.CreatedDate = incoming.CreatedDate;
            target.ModifiedDate = incoming.ModifiedDate;
            target.WindowX = incoming.WindowX;
            target.WindowY = incoming.WindowY;
            target.WindowWidth = incoming.WindowWidth;
            target.WindowHeight = incoming.WindowHeight;
            target.IsPinned = incoming.IsPinned;

            ApplyItems(target, incoming);
        }
        finally
        {
            target.IsReloading = false;
        }
    }

    private void ApplyItems(Note target, Note incoming)
    {
        var existingItems = target.Items.ToList();
        var existingById = existingItems.ToDictionary(i => i.Id, i => i);
        var desired = new List<TodoItem>();

        foreach (var incomingItem in incoming.Items)
        {
            if (existingById.TryGetValue(incomingItem.Id, out var existing))
            {
                existing.Text = incomingItem.Text;
                existing.IsCompleted = incomingItem.IsCompleted;
                existing.IsHeading = incomingItem.IsHeading;
                existing.IsImportant = incomingItem.IsImportant;
                existing.TextAttachment = incomingItem.TextAttachment;
                existing.DueDate = incomingItem.DueDate;
                existing.IsAlarmDismissed = incomingItem.IsAlarmDismissed;
                existing.SnoozeUntil = incomingItem.SnoozeUntil;
                existing.CreatedAtUtc = incomingItem.CreatedAtUtc;
                existing.UpdatedAtUtc = incomingItem.UpdatedAtUtc;
                existing.DeletedAtUtc = incomingItem.DeletedAtUtc;
                desired.Add(existing);
            }
            else
            {
                desired.Add(incomingItem);
            }
        }

        // The note's collection handler is off during a reload, so track the items here: one that
        // arrives untracked would never have its edits saved.
        foreach (var item in existingItems.Except(desired))
            item.PropertyChanged -= OnItemPropertyChanged;
        foreach (var item in desired.Except(existingItems))
            item.PropertyChanged += OnItemPropertyChanged;

        target.Items.Clear();
        foreach (var item in desired)
        {
            target.Items.Add(item);
        }
    }

    // ──────────────────────────── Subscriptions ────────────────────────────

    private void SubscribeNote(Note note)
    {
        note.PropertyChanged += OnNotePropertyChanged;
        note.Items.CollectionChanged += OnNoteItemsChanged;
        foreach (var item in note.Items)
            item.PropertyChanged += OnItemPropertyChanged;
    }

    private void UnsubscribeNote(Note note)
    {
        note.PropertyChanged -= OnNotePropertyChanged;
        note.Items.CollectionChanged -= OnNoteItemsChanged;
        foreach (var item in note.Items)
            item.PropertyChanged -= OnItemPropertyChanged;
    }

    // ──────────────────────────── Change handlers ────────────────────────────

    private void OnNotePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // IsReloading changes when a reload ends; counting that as an edit would date the note "now".
        if (e.PropertyName is nameof(Note.ModifiedDate) or nameof(Note.IsReloading)) return;
        if (sender is Note note)
        {
            if (note.IsReloading) return;
            note.ModifiedDate = DateTime.Now;
            RequestSaveNote(note);
        }
    }

    private void OnNoteItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (sender is not ObservableCollection<TodoItem> items) return;

        var note = Notes.FirstOrDefault(n => n.Items == items);
        if (note is null) return;
        if (note.IsReloading) return;

        if (e.NewItems != null)
            foreach (TodoItem item in e.NewItems)
                item.PropertyChanged += OnItemPropertyChanged;

        if (e.OldItems != null)
            foreach (TodoItem item in e.OldItems)
                item.PropertyChanged -= OnItemPropertyChanged;

        note.ModifiedDate = DateTime.Now;
        RequestSaveNote(note);
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TodoItem item) return;
        if (e.PropertyName is nameof(TodoItem.UpdatedAtUtc) or nameof(TodoItem.CreatedAtUtc) or nameof(TodoItem.DeletedAtUtc) or nameof(TodoItem.Id))
            return;
        var note = Notes.FirstOrDefault(n => n.Items.Contains(item));
        if (note is null) return;
        if (note.IsReloading) return;

        note.ModifiedDate = DateTime.Now;
        RequestSaveNote(note);
    }

    // ──────────────────────────── Per-note debounced save ────────────────────────────

    private void RequestSaveNote(Note note)
    {
        if (_isLoading) return;

        CancellationTokenSource? oldCts = null;
        var cts = new CancellationTokenSource();

        lock (_saveCtsMap)
        {
            // Cancel any pending debounce for this note
            if (_saveCtsMap.TryGetValue(note.Id, out oldCts))
                oldCts.Cancel();

            _saveCtsMap[note.Id] = cts;
        }

        _ = DebouncedSaveNoteAsync(note, cts);
    }

    private async Task DebouncedSaveNoteAsync(Note note, CancellationTokenSource cts)
    {
        try
        {
            System.Diagnostics.Debug.WriteLine($"[Save] Debounce start {note.Id} '{note.Title}'");
            await Task.Delay(DebounceDelay, cts.Token);
            await App.StorageService.SaveNoteAsync(note);
            System.Diagnostics.Debug.WriteLine($"[Save] Debounce done {note.Id} '{note.Title}'");
        }
        catch (TaskCanceledException) { }
        catch (InvalidOperationException ex)
        {
            // Version conflict detected
            await ShowConflictMessageAsync(note, ex.Message);
            await ReloadNoteFromDiskAsync(note.Id);
        }
        finally
        {
            lock (_saveCtsMap)
            {
                if (_saveCtsMap.TryGetValue(note.Id, out var currentCts) && ReferenceEquals(currentCts, cts))
                    _saveCtsMap.Remove(note.Id);
            }
        }
    }

    /// <summary>
    /// Saves just the manifest (note ordering).
    /// </summary>
    private async Task SaveManifestAsync()
    {
        var ids = Notes.Select(n => n.Id).ToList();
        await App.StorageService.SaveManifestAsync(ids);
    }

    // ──────────────────────────── File watcher handlers ────────────────────────────

    private void OnExternalNoteChanged(Guid id)
    {
        Dispatcher.UIThread.Post(() => _ = ReloadNoteFromDiskAsync(id));
    }

    private void OnExternalNoteCreated(Guid id)
    {
        Dispatcher.UIThread.Post(() => _ = HandleExternalCreateAsync(id));
    }

    private void OnExternalNoteDeleted(Guid id)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var existing = Notes.FirstOrDefault(n => n.Id == id);
            if (existing != null)
            {
                UnsubscribeNote(existing);
                Notes.Remove(existing);
            }
        });
    }

    public async Task ReloadNoteFromDiskAsync(Guid id)
    {
        CancelPendingSave(id);
        var freshNote = await App.StorageService.LoadNoteAsync(id);
        if (freshNote is null) return;

        var index = -1;
        for (var i = 0; i < Notes.Count; i++)
        {
            if (Notes[i].Id == id) { index = i; break; }
        }

        if (index < 0) return;

        _isLoading = true;
        try
        {
            var old = Notes[index];
            UnsubscribeNote(old);

            // Copy data into the existing Note so open NoteWindows stay connected
            old.Title = freshNote.Title;
            old.Color = freshNote.Color;
            old.CreatedDate = freshNote.CreatedDate;
            old.ModifiedDate = freshNote.ModifiedDate;
            old.LastWriteTimeUtc = freshNote.LastWriteTimeUtc;
            old.WindowX = freshNote.WindowX;
            old.WindowY = freshNote.WindowY;
            old.WindowWidth = freshNote.WindowWidth;
            old.WindowHeight = freshNote.WindowHeight;
            old.IsPinned = freshNote.IsPinned;

            // Replace items
            foreach (var item in old.Items)
                item.PropertyChanged -= OnItemPropertyChanged;
            old.Items.Clear();
            foreach (var item in freshNote.Items)
                old.Items.Add(item);

            SubscribeNote(old);
        }
        finally
        {
            _isLoading = false;
        }
    }

    public void CancelPendingSave(Guid noteId)
    {
        lock (_saveCtsMap)
        {
            if (_saveCtsMap.TryGetValue(noteId, out var cts))
            {
                cts.Cancel();
                _saveCtsMap.Remove(noteId);
            }
        }
    }

    private async Task HandleExternalCreateAsync(Guid id)
    {
        // Skip if we already have it
        if (Notes.Any(n => n.Id == id)) return;

        var note = await App.StorageService.LoadNoteAsync(id);
        if (note is null) return;

        _isLoading = true;
        try
        {
            SubscribeNote(note);
            Notes.Add(note);
        }
        finally
        {
            _isLoading = false;
        }
    }

    // ──────────────────────────── Commands ────────────────────────────

    [RelayCommand]
    private async Task CreateNewNote()
    {
        var newNote = new Note
        {
            Title = "New Note",
            Color = NoteColors[_random.Next(NoteColors.Length)]
        };

        await AddAndSaveNoteAsync(newNote);
        OpenNote(newNote);
    }

    [RelayCommand]
    private async Task DeleteNote(Note? note)
    {
        if (note != null && Notes.Contains(note))
        {
            // Prevent a queued debounced save from re-creating the note after deletion.
            CancelPendingSave(note.Id);

            UnsubscribeNote(note);
            Notes.Remove(note);
            await App.StorageService.DeleteNoteFileAsync(note.Id);
        }
    }

    [RelayCommand]
    private async Task DuplicateNote(Note? note)
    {
        if (note is null) return;

        var dup = new Note
        {
            Title = note.Title + " (Copy)",
            Color = note.Color
        };

        foreach (var item in note.Items)
        {
            dup.Items.Add(new TodoItem
            {
                Text = item.Text,
                IsCompleted = item.IsCompleted,
                IsHeading = item.IsHeading,
                IsImportant = item.IsImportant,
                TextAttachment = item.TextAttachment
            });
        }

        await AddAndSaveNoteAsync(dup);
    }

    private async Task AddAndSaveNoteAsync(Note note)
    {
        _creating.Add(note.Id);
        try
        {
            SubscribeNote(note);
            Notes.Add(note);
            note.ModifiedDate = DateTime.Now;
            await App.StorageService.SaveNoteAsync(note);
        }
        finally
        {
            _creating.Remove(note.Id);
        }
        await SaveManifestAsync();
    }

    /// <summary>Restores one of this app's backup files and shows it. Throws if the file isn't one.</summary>
    public async Task<Note> RestoreBackupAsync(string backupFilePath)
    {
        // So an edit waiting to be saved can't land on top of the restored version.
        await FlushAllPendingSavesAsync();
        var restored = await App.StorageService.RestoreBackupAsync(backupFilePath);
        await LoadNotesAsync();
        await SaveManifestAsync();
        return restored;
    }

    [RelayCommand]
    private void OpenNote(Note? note)
    {
        if (note != null)
        {
            var noteViewModel = new NoteViewModel(note);
            if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
            {
                ActiveDetailViewModel = noteViewModel;
            }
            else
            {
                var noteWindow = new NoteWindow { DataContext = noteViewModel };
                noteWindow.Show();
            }
        }
    }

    [RelayCommand]
    private void OpenSettings()
    {
        var settingsViewModel = new SettingsViewModel();
        if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
        {
            ActiveDetailViewModel = settingsViewModel;
        }
        else
        {
            var settingsWindow = new SettingsWindow { DataContext = settingsViewModel };
            if (App.MainWindow != null)
                settingsWindow.ShowDialog(App.MainWindow);
            else
                settingsWindow.Show();
        }
    }

    [RelayCommand]
    private async Task RefreshMain()
    {
        await LoadNotesAsync();
    }
    private async Task ShowConflictMessageAsync(Note note, string message)
    {
        // This is a simple Avalonia dialog. You can replace it with a more advanced dialog if desired.
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var window = Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
                ? desktop.Windows.FirstOrDefault(w => w.DataContext is NoteViewModel vm && vm.Note.Id == note.Id)
                : null;
            if (window != null)
            {
                var dlg = new Avalonia.Controls.Window
                {
                    Title = "Sync Conflict",
                    Width = 350,
                    Height = 120,
                    Content = new Avalonia.Controls.StackPanel
                    {
                        Margin = new Avalonia.Thickness(20),
                        Children =
                        {
                            new Avalonia.Controls.TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                            new Avalonia.Controls.Button { Content = "OK", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0,10,0,0), MinWidth = 60 }
                        }
                    }
                };
                var okButton = ((Avalonia.Controls.StackPanel)dlg.Content).Children.OfType<Avalonia.Controls.Button>().First();
                okButton.Click += (_, __) => dlg.Close();
                await dlg.ShowDialog(window);
            }
        });
    }

    public async Task FlushNoteAsync(Guid noteId)
    {
        var note = Notes.FirstOrDefault(n => n.Id == noteId);
        if (note == null) return;
        CancelPendingSave(noteId);
        await App.StorageService.SaveNoteAsync(note);
    }

    public async Task FlushAllPendingSavesAsync()
    {
        List<Guid> pendingIds;
        lock (_saveCtsMap)
        {
            pendingIds = _saveCtsMap.Keys.ToList();
        }

        if (pendingIds.Count == 0)
            return;

        foreach (var noteId in pendingIds)
            CancelPendingSave(noteId);

        foreach (var noteId in pendingIds)
        {
            var note = Notes.FirstOrDefault(n => n.Id == noteId);
            if (note != null)
                await App.StorageService.SaveNoteAsync(note);
        }
    }

    /// <summary>Moves a note to another place in the list, here and on the other devices.</summary>
    public async Task MoveNoteAsync(Note note, int newIndex)
    {
        var index = Notes.IndexOf(note);
        if (index < 0 || newIndex < 0 || newIndex >= Notes.Count || newIndex == index) return;

        Notes.Move(index, newIndex);
        _moves++;
        _movesSaving++;
        try
        {
            await SaveManifestAsync();
        }
        finally
        {
            _movesSaving--;
        }
    }
}

