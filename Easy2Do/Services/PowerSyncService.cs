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

        // Outside the try: giving up here must not release the gate held by the refresh in progress.
        if (!await _refreshGate.WaitAsync(0))
            return;

        try
        {
            if (App.MainViewModel != null)
                await App.MainViewModel.FlushAllPendingSavesAsync();

            // Ask only for ids, dates and the list order first. Downloading every note and item
            // each time costs several GB a month per running app, and almost always finds no change.
            var (remoteDates, remoteOrder) = await GetRemoteIndexAsync(supabaseUrl, supabaseKey);

            // Send what the server hasn't got before pulling, then look again at what it has.
            var (local, pending, tried) = await _storageService.SendPendingAsync(remoteDates);
            if (tried)
                (remoteDates, remoteOrder) = await GetRemoteIndexAsync(supabaseUrl, supabaseKey);
            if (!RemoteHasChanges(remoteDates, local, pending))
            {
                // The notes match. A list rearranged on another device needs no download.
                if (await _storageService.MergeAsync((localNotes, unsent) =>
                        MergeOrder(remoteOrder, localNotes, local, pending, localNotes, unsent) is { } newOrder
                            ? (localNotes, newOrder)
                            : null))
                    DataRefreshed?.Invoke();
                return;
            }

            var notesJson  = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, "notes?select=*");
            var itemsJson  = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, "note_items?select=*&deleted_at_utc=is.null&order=position.asc");
            var orderJson  = await GetSupabaseRawAsync(supabaseUrl, supabaseKey, OrderQuery);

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

            var orderedIds = ParseOrder(orderArray);

            if (!await _storageService.MergeAsync((localNotes, unsent) =>
                    Merge(notesById, orderedIds, local, pending, localNotes, unsent)))
            {
                Console.WriteLine("[Sync] Remote snapshot is not newer than local state; skipping merge.");
                return;
            }

            Console.WriteLine("[Sync] Merged remote snapshot into local state.");
            DataRefreshed?.Invoke();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sync] Supabase refresh failed: {ex.Message}");
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Takes remote notes that are new or newer, and drops local notes the server no longer has.
    /// Notes not sent yet are kept (missing there doesn't mean deleted), and notes deleted here
    /// are not brought back. Returns null when that changes nothing.
    /// The "before" values are from just before the download. A note created or deleted here since
    /// then may be fully sent by now, yet the downloaded snapshot can't know about it.
    /// </summary>
    private static (List<Note> Notes, List<Guid> Order)? Merge(
        Dictionary<Guid, Note> remoteById, List<Guid> remoteOrder,
        List<Note> localBefore, PendingChanges pendingBefore,
        List<Note> localNotes, PendingChanges pending)
    {
        var idsBefore = localBefore.Select(n => n.Id).ToHashSet();
        var localById = localNotes.ToDictionary(n => n.Id);
        var merged = new Dictionary<Guid, Note>(localById);
        var changed = false;

        foreach (var remote in remoteById.Values)
        {
            if (pending.Deletes.Contains(remote.Id) || pendingBefore.Deletes.Contains(remote.Id)) continue;
            if (localById.TryGetValue(remote.Id, out var local)
                    ? !IsRemoteNewer(remote.ModifiedDate, local.ModifiedDate)
                    : idsBefore.Contains(remote.Id)) continue; // deleted here during the download
            merged[remote.Id] = remote;
            changed = true;
        }

        foreach (var local in localNotes)
        {
            if (!remoteById.ContainsKey(local.Id)
                && idsBefore.Contains(local.Id)
                && !pendingBefore.Notes.Contains(local.Id)
                && !pending.Notes.Contains(local.Id))
            {
                merged.Remove(local.Id);
                changed = true;
            }
        }

        var order = MergeOrder(remoteOrder, merged.Values, localBefore, pendingBefore, localNotes, pending);
        if (order == null && !changed) return null;
        return (merged.Values.ToList(), order ?? localNotes.Select(n => n.Id).ToList());
    }

    /// <summary>
    /// The order to list the merged notes in, or null if that is how they already are. Follows the
    /// server, unless the order was changed here and the server's copy doesn't include that yet.
    /// </summary>
    private static List<Guid>? MergeOrder(
        List<Guid> remoteOrder, IReadOnlyCollection<Note> merged,
        List<Note> localBefore, PendingChanges pendingBefore,
        List<Note> localNotes, PendingChanges pending)
    {
        var localOrder = localNotes.Select(n => n.Id).ToList();
        var changedHere = pending.Order || pendingBefore.Order
                          || !localOrder.SequenceEqual(localBefore.Select(n => n.Id));

        var kept = merged.Select(n => n.Id).ToHashSet();
        var order = (changedHere ? localOrder.Concat(remoteOrder) : remoteOrder.Concat(localOrder))
            .Concat(merged.Select(n => n.Id)) // notes with no place in either list go last
            .Where(kept.Contains).Distinct().ToList();
        return order.SequenceEqual(localOrder) ? null : order;
    }

    /// <summary>
    /// True when Merge would change something. Every client bumps modified_date on every edit,
    /// item edits included, so ids and dates are enough to tell.
    /// </summary>
    internal static bool RemoteHasChanges(
        IReadOnlyDictionary<Guid, DateTime> remoteDates, IReadOnlyCollection<Note> localNotes, PendingChanges pending)
    {
        var localDates = localNotes.ToDictionary(n => n.Id, n => n.ModifiedDate);

        return remoteDates.Any(r => !pending.Deletes.Contains(r.Key)
                   && (!localDates.TryGetValue(r.Key, out var localDate) || IsRemoteNewer(r.Value, localDate)))
               || localDates.Keys.Any(id => !remoteDates.ContainsKey(id) && !pending.Notes.Contains(id));
    }

    // The id settles ties, which would otherwise come back in a different order each time.
    private const string OrderQuery = "note_order?select=note_id&order=sort_order.asc,note_id.asc";

    private static List<Guid> ParseOrder(JsonArray rows)
    {
        var ids = new List<Guid>();
        foreach (var node in rows)
        {
            if (node is JsonObject obj && TryGetGuid(obj, "note_id", out var id))
                ids.Add(id);
        }
        return ids;
    }

    private static async Task<(Dictionary<Guid, DateTime> Dates, List<Guid> Order)> GetRemoteIndexAsync(
        string supabaseUrl, string supabaseKey)
    {
        var orderTask = GetSupabaseRawAsync(supabaseUrl, supabaseKey, OrderQuery);
        var datesTask = GetSupabaseRawAsync(supabaseUrl, supabaseKey, "notes?select=id,modified_date");
        await Task.WhenAll(orderTask, datesTask);

        var json = datesTask.Result;
        // Anything but a list is an error page, not "the server has no notes".
        if (JsonNode.Parse(json) is not JsonArray rows)
            throw new InvalidOperationException("Unexpected reply from the sync server.");

        var dates = new Dictionary<Guid, DateTime>();
        foreach (var node in rows)
        {
            if (node is JsonObject obj && TryGetGuid(obj, "id", out var id))
                dates[id] = ParseDate(obj["modified_date"]?.GetValue<string>()) ?? DateTime.Now;
        }

        if (JsonNode.Parse(orderTask.Result) is not JsonArray orderRows)
            throw new InvalidOperationException("Unexpected reply from the sync server.");
        return (dates, ParseOrder(orderRows));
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

    internal static bool IsRemoteNewer(DateTime remoteValue, DateTime localValue)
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
