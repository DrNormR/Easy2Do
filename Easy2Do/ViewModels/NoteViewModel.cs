using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Easy2Do.Models;
using Easy2Do.Views;

namespace Easy2Do.ViewModels;

public partial class NoteViewModel : ViewModelBase
{
    [ObservableProperty]
    private Note _note;

    [ObservableProperty]
    private string _newItemText = string.Empty;

    [ObservableProperty]
    private bool _newItemIsHeading;

    [ObservableProperty]
    private bool _isLocked; // nothing locks notes at the moment, so they must open editable

    [ObservableProperty]
    private string _lockOwnerName = string.Empty;

    [ObservableProperty]
    private string _lockMessage = "Checking lock state...";

    public ObservableCollection<string> AvailableColors { get; } = new()
    {
        "#FFFFE680", // Yellow
        "#FFFF9999", // Light Red
        "#FF99FF99", // Light Green
        "#FF99CCFF", // Light Blue
        "#FFFFCC99", // Light Orange
        "#FFFF99FF", // Light Pink
        "#FFCCCCCC"  // Light Gray
    };

    public NoteViewModel(Note note)
    {
        _note = note;
        _note.Items.CollectionChanged += OnItemsChanged;
        WatchItems();
    }

    /// <summary>Call when the note is closed. The note itself lives on in the main list.</summary>
    public void Detach()
    {
        Note.Items.CollectionChanged -= OnItemsChanged;
        foreach (var item in _watchedItems)
            item.PropertyChanged -= OnItemChanged;
        _watchedItems.Clear();
        _undoTimer?.Stop();
    }

    // ──────────────────────────── Clear completed ────────────────────────────

    private static readonly TimeSpan UndoTime = TimeSpan.FromSeconds(10);
    private readonly List<TodoItem> _watchedItems = new();
    private readonly List<(int Index, TodoItem Item)> _cleared = new();
    private DispatcherTimer? _undoTimer;

    public bool HasCompleted => Note.Items.Any(i => i.IsCompleted);
    public bool CanUndoClear => _cleared.Count > 0;
    public bool ShowClearBar => HasCompleted || CanUndoClear;

    public string ClearBarText => CanUndoClear
        ? $"Cleared {_cleared.Count} completed item{(_cleared.Count == 1 ? "" : "s")}"
        : $"{Note.Items.Count(i => i.IsCompleted)}/{Note.Items.Count} done";

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => WatchItems();

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TodoItem.IsCompleted))
            UpdateClearBar();
    }

    private void WatchItems()
    {
        foreach (var item in _watchedItems)
            item.PropertyChanged -= OnItemChanged;
        _watchedItems.Clear();
        _watchedItems.AddRange(Note.Items);
        foreach (var item in _watchedItems)
            item.PropertyChanged += OnItemChanged;
        UpdateClearBar();
    }

    private void UpdateClearBar()
    {
        OnPropertyChanged(nameof(HasCompleted));
        OnPropertyChanged(nameof(CanUndoClear));
        OnPropertyChanged(nameof(ShowClearBar));
        OnPropertyChanged(nameof(ClearBarText));
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        var done = Note.Items.Select((item, index) => (index, item)).Where(x => x.item.IsCompleted).ToList();
        if (done.Count == 0) return;

        foreach (var (_, item) in done)
            Note.Items.Remove(item);
        Note.ModifiedDate = DateTime.Now;

        _cleared.Clear();
        _cleared.AddRange(done);
        _undoTimer?.Stop();
        _undoTimer = new DispatcherTimer(UndoTime, DispatcherPriority.Background, (_, _) => ForgetCleared());
        _undoTimer.Start();
        UpdateClearBar();
    }

    [RelayCommand]
    private void UndoClear()
    {
        var cleared = _cleared.ToList();
        ForgetCleared();
        foreach (var (index, item) in cleared)
        {
            if (Note.Items.All(i => i.Id != item.Id))
                Note.Items.Insert(Math.Min(index, Note.Items.Count), item);
        }
        Note.ModifiedDate = DateTime.Now;
    }

    private void ForgetCleared()
    {
        _undoTimer?.Stop();
        _cleared.Clear();
        UpdateClearBar();
    }

    public bool IsEditable => !IsLocked;

    partial void OnIsLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditable));
    }

    public void SetLockState(bool locked, string? ownerName)
    {
        IsLocked = locked;
        LockOwnerName = ownerName ?? string.Empty;
        LockMessage = locked
            ? string.IsNullOrWhiteSpace(ownerName)
                ? "This note is locked on another device."
                : $"Locked by {ownerName}"
            : "Unlocked";
    }

    [RelayCommand]
    private void AddItem()
    {
        if (!string.IsNullOrWhiteSpace(NewItemText))
        {
            var item = new TodoItem { Text = NewItemText, IsHeading = NewItemIsHeading };
            Note.Items.Add(item);
            NewItemText = string.Empty;
            NewItemIsHeading = false;
            Note.ModifiedDate = DateTime.Now;
        }
    }

    [RelayCommand]
    private async Task RemoveItem(TodoItem item)
    {
        if (item == null) return;

        try
        {
            // Delete remotely first (with soft-delete fallback inside storage service).
            await Easy2Do.App.StorageService.TryDeleteNoteItemFromSupabaseAsync(item.Id);

            // Remote delete/tombstone succeeded; now remove locally.
            Note.Items.Remove(item);
            Note.ModifiedDate = DateTime.Now;

            // Avoid stale-save conflicts after background sync writes.
            if (Easy2Do.App.MainViewModel is MainViewModel mainVm)
            {
                mainVm.CancelPendingSave(Note.Id);
            }

            var latest = await Easy2Do.App.StorageService.LoadNoteAsync(Note.Id);
            if (latest != null)
            {
                Note.LastWriteTimeUtc = latest.LastWriteTimeUtc;
            }

            await Easy2Do.App.StorageService.SaveNoteAsync(Note);
        }
        catch
        {
            // Keep local state unchanged on failure.
        }
    }

    [RelayCommand]
    private void ChangeColor(string color)
    {
        Note.Color = color;
        Note.ModifiedDate = DateTime.Now;
    }

    [RelayCommand]
    private void TogglePin()
    {
        Note.IsPinned = !Note.IsPinned;
        Note.ModifiedDate = DateTime.Now;
    }

    [RelayCommand]
    private async Task RefreshNote()
    {
        if (Easy2Do.App.MainViewModel is { } mainVm)
            await mainVm.ReloadNoteFromDiskAsync(Note.Id);
    }
}
