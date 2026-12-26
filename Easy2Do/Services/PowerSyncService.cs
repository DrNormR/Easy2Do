using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Easy2Do.Models;

namespace Easy2Do.Services;

/// <summary>
/// Lightweight sync bootstrap service.
/// Periodically pulls from Supabase and merges newer remote notes into local state.
/// Uses JsonNode for all JSON parsing — fully AOT-safe for iOS.
/// </summary>
public sealed class PowerSyncService
{
    private readonly SettingsService _settingsService;
    private readonly StorageService _storageService;
    private readonly object _stateLock = new();
    private bool _started;
    private CancellationTokenSource? _refreshCts;
    private Task? _refreshLoopTask;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly HttpClient HttpClient = CreateHttpClient();

    public event Action? DataRefreshed;

    public PowerSyncService(SettingsService settingsService, StorageService storageService)
    {
        _settingsService = settingsService;
        _storageService = storageService;
    }

    public async Task StartAsync()
    {
        _ = await TryStartAsync();
    }

    public Task<PowerSyncStartResult> TryStartAsync()
    {
        try
        {
            if (!_settingsService.GetSyncEnabled())
                return Task.FromResult(PowerSyncStartResult.Failed("Sync is disabled."));

            var powerSyncUrl = _settingsService.GetPowerSyncUrl();
            if (string.IsNullOrWhiteSpace(powerSyncUrl))
                return Task.FromResult(PowerSyncStartResult.Failed("PowerSync URL is not configured."));

            var dbPath = _storageService.GetDatabasePath();
            if (string.IsNullOrWhiteSpace(dbPath))
                return Task.FromResult(PowerSyncStartResult.Failed("Storage path is unavailable."));

            lock (_stateLock)
            {
                if (_started)
                {
                    _ = RefreshFromSupabaseAsync();
                    return Task.FromResult(PowerSyncStartResult.Success("Sync already running; refreshing."));
                }

                _started = true;
                _refreshCts = new CancellationTokenSource();
                _refreshLoopTask = Task.Run(() => RefreshLoopAsync(_refreshCts.Token));
            }

            _ = RefreshFromSupabaseAsync();
            return Task.FromResult(PowerSyncStartResult.Success($"Sync bootstrap ready for '{powerSyncUrl}'."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(PowerSyncStartResult.Failed($"Sync start failed: {ex.Message}"));
        }
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            _refreshCts?.Cancel();
            _started = false;
        }
    }

    private async Task RefreshLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(RefreshInterval, token);
                if (token.IsCancellationRequested) break;
                await RefreshFromSupabaseAsync();
            }
            catch (TaskCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sync] Refresh loop error: {ex.Message}");
            }
        }
    }

    private async Task RefreshFromSupabaseAsync()
    {
        var supabaseUrl = _settingsService.GetSupabaseUrl();
        var supabaseKey = _settingsService.GetSupabaseApiKey();
        if (string.IsNullOrWhiteSpace(supabaseUrl) || string.IsNullOrWhiteSpace(supabaseKey))
            return;

        try
        {
            if (!await _refreshGate.WaitAsync(0))
                return;

            if (App.MainViewModel != null)
                await App.MainViewModel.FlushAllPendingSavesAsync();

            // Ask only for ids and dates first. Downloading every note and item each time
            // costs several GB a month per running app, and almost always finds no change.
            var indexJson = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, "notes?select=id,modified_date");
            if (!RemoteHasChanges(JsonNode.Parse(indexJson) as JsonArray ?? new JsonArray(),
                                  await _storageService.LoadAllNotesAsync()))
                return;

            var notesJson  = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, "notes?select=*");
            var itemsJson  = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, "note_items?select=*&deleted_at_utc=is.null&order=position.asc");
            var orderJson  = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, "note_order?select=note_id,sort_order&order=sort_order.asc");

            var notesArray  = JsonNode.Parse(notesJson)  as JsonArray ?? new JsonArray();
            var itemsArray  = JsonNode.Parse(itemsJson)  as JsonArray ?? new JsonArray();
            var orderArray  = JsonNode.Parse(orderJson)  as JsonArray ?? new JsonArray();

            Console.WriteLine($"[Sync] Pulled {notesArray.Count} notes, {itemsArray.Count} items, {orderArray.Count} order rows.");

            var notesById = new Dictionary<Guid, Note>();
            foreach (var noteNode in notesArray)
            {
                if (noteNode is not JsonObject obj) continue;
                if (!TryGetGuid(obj, "id", out var id))
                {
                    Console.WriteLine($"[Sync] Skipping note — missing/unparseable id: raw={obj["id"]}");
                    continue;
                }
                if (notesById.ContainsKey(id))
                {
                    Console.WriteLine($"[Sync] Duplicate note id={id}, skipping.");
                    continue;
                }

                var note = new Note
                {
                    Id            = id,
                    Title         = obj["title"]?.GetValue<string>() ?? "New Note",
                    Color         = obj["color"]?.GetValue<string>()  ?? "#FFFFE680",
                    CreatedDate   = ParseDate(obj["created_date"]?.GetValue<string>()) ?? DateTime.Now,
                    ModifiedDate  = ParseDate(obj["modified_date"]?.GetValue<string>()) ?? DateTime.Now,
                    WindowX       = obj["window_x"]?.GetValue<double>() ?? double.NaN,
                    WindowY       = obj["window_y"]?.GetValue<double>() ?? double.NaN,
                    WindowWidth   = obj["window_width"]?.GetValue<double>()  ?? double.NaN,
                    WindowHeight  = obj["window_height"]?.GetValue<double>() ?? double.NaN,
                    IsPinned      = obj["is_pinned"]?.GetValue<bool>()  ?? false
                };
                notesById[note.Id] = note;
            }

            foreach (var itemNode in itemsArray)
            {
                if (itemNode is not JsonObject obj) continue;
                if (!TryGetGuid(obj, "id",      out var itemId)   || itemId  == Guid.Empty) continue;
                if (!TryGetGuid(obj, "note_id", out var noteId)) continue;
                if (!notesById.TryGetValue(noteId, out var note)) continue;
                if (ParseDate(obj["deleted_at_utc"]?.GetValue<string>()).HasValue) continue;

                var item = new TodoItem
                {
                    Id               = itemId,
                    Text             = obj["text"]?.GetValue<string>()          ?? string.Empty,
                    IsCompleted      = obj["is_completed"]?.GetValue<bool>()    ?? false,
                    IsHeading        = obj["is_heading"]?.GetValue<bool>()      ?? false,
                    IsImportant      = obj["is_important"]?.GetValue<bool>()    ?? false,
                    TextAttachment   = obj["text_attachment"]?.GetValue<string>() ?? string.Empty,
                    DueDate          = ParseDate(obj["due_date"]?.GetValue<string>()),
                    IsAlarmDismissed = obj["is_alarm_dismissed"]?.GetValue<bool>() ?? false,
                    SnoozeUntil      = ParseDate(obj["snooze_until"]?.GetValue<string>()),
                    CreatedAtUtc     = ParseDate(obj["created_at_utc"]?.GetValue<string>()) ?? DateTime.UtcNow,
                    UpdatedAtUtc     = ParseDate(obj["updated_at_utc"]?.GetValue<string>()) ?? DateTime.UtcNow,
                    DeletedAtUtc     = ParseDate(obj["deleted_at_utc"]?.GetValue<string>())
                };
                note.Items.Add(item);
            }

            var orderedIds = new List<Guid>();
            foreach (var orderNode in orderArray)
            {
                if (orderNode is not JsonObject obj) continue;
                if (TryGetGuid(obj, "note_id", out var oid))
                    orderedIds.Add(oid);
            }

            var localNotes = await _storageService.LoadAllNotesAsync();
            var localById = new Dictionary<Guid, Note>();
            foreach (var note in localNotes)
                localById[note.Id] = note;

            var mergedNotes = new Dictionary<Guid, Note>(localById);
            var changed = false;

            foreach (var remoteNote in notesById.Values)
            {
                if (!localById.TryGetValue(remoteNote.Id, out var localNote))
                {
                    mergedNotes[remoteNote.Id] = remoteNote;
                    changed = true;
                    continue;
                }

                if (IsRemoteNewer(remoteNote.ModifiedDate, localNote.ModifiedDate))
                {
                    mergedNotes[remoteNote.Id] = remoteNote;
                    changed = true;
                }
            }

            foreach (var localNote in localNotes)
            {
                if (!notesById.ContainsKey(localNote.Id) && mergedNotes.Remove(localNote.Id))
                    changed = true;
            }

            var mergedOrder = localNotes
                .Where(n => mergedNotes.ContainsKey(n.Id))
                .Select(n => n.Id)
                .ToList();
            foreach (var noteId in orderedIds)
            {
                if (mergedNotes.ContainsKey(noteId) && !mergedOrder.Contains(noteId))
                {
                    mergedOrder.Add(noteId);
                    changed = true;
                }
            }

            if (!changed)
            {
                Console.WriteLine("[Sync] Remote snapshot is not newer than local state; skipping merge.");
                return;
            }

            Console.WriteLine("[Sync] Merging remote snapshot into local state.");
            await _storageService.ReplaceAllNotesAsync(new List<Note>(mergedNotes.Values), mergedOrder);
            DataRefreshed?.Invoke();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sync] Supabase refresh failed: {ex.Message}");
        }
        finally
        {
            if (_refreshGate.CurrentCount == 0)
                _refreshGate.Release();
        }
    }

    /// <summary>
    /// True when the merge in RefreshFromSupabaseAsync would change something: a remote note is
    /// missing here or newer, or a local note is gone from the server. Every client bumps
    /// modified_date on every edit, item edits included, so ids and dates are enough to tell.
    /// </summary>
    internal static bool RemoteHasChanges(JsonArray remoteIndex, IReadOnlyCollection<Note> localNotes)
    {
        var localDates = new Dictionary<Guid, DateTime>();
        foreach (var note in localNotes)
            localDates[note.Id] = note.ModifiedDate;

        var remoteIds = new HashSet<Guid>();
        foreach (var node in remoteIndex)
        {
            if (node is not JsonObject obj || !TryGetGuid(obj, "id", out var id)) continue;
            remoteIds.Add(id);
            if (!localDates.TryGetValue(id, out var localDate)) return true;
            var remoteDate = ParseDate(obj["modified_date"]?.GetValue<string>());
            if (remoteDate == null || IsRemoteNewer(remoteDate.Value, localDate)) return true;
        }

        return localDates.Keys.Any(id => !remoteIds.Contains(id));
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler();
        // Not available on every platform (the browser build does its own decompression).
        if (handler.SupportsAutomaticDecompression)
            handler.AutomaticDecompression = DecompressionMethods.All;
        return new HttpClient(handler);
    }

    private static async Task<string> GetSupabaseRawAsync(string supabaseUrl, string supabaseKey, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{supabaseUrl.TrimEnd('/')}/rest/v1/{path}");
        request.Headers.TryAddWithoutValidation("apikey", supabaseKey);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {supabaseKey}");
        var response = await HttpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static bool TryGetGuid(JsonObject obj, string key, out Guid result)
    {
        result = Guid.Empty;
        var node = obj[key];
        if (node == null) return false;
        // GetValue<string>() fails if the JSON node is not a string token (e.g. a UUID
        // type returned as a raw JSON value). Fall back to ToString() in that case.
        string? val;
        try { val = node.GetValue<string>(); }
        catch { val = node.ToString(); }
        return val != null && Guid.TryParse(val, out result);
    }

    private static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParse(value, out var dt)) return dt;
        return null;
    }

    private static bool IsRemoteNewer(DateTime remoteValue, DateTime localValue)
    {
        // Postgres rounds to microseconds while .NET keeps 100 ns ticks, so our own save can come
        // back up to half a microsecond "newer". Ignore that, or every other edit re-downloads everything.
        return remoteValue.ToUniversalTime() - localValue.ToUniversalTime() > TimeSpan.FromTicks(10);
    }
}

public sealed record PowerSyncStartResult(bool IsSuccess, string Message)
{
    public static PowerSyncStartResult Success(string message) => new(true, message);
    public static PowerSyncStartResult Failed(string message) => new(false, message);
}
