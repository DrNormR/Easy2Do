using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Easy2Do.Models;
using Microsoft.Data.Sqlite;

namespace Easy2Do.Services;

/// <summary>
/// SQLite-backed storage for notes and items.
/// A legacy JSON import is supported for one-time migration.
/// </summary>
public class StorageService : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly BackupService _backupService;

    private const string DatabaseFile = "easy2do.db";
    private const string NotesFolder = "notes";
    private const string ManifestFile = "manifest.json";
    private const string LegacyFile = "notes.json";

    private bool _initialized;
    private readonly object _initLock = new();
    private string? _initializedForPath;

    private readonly string _deviceName;

    /// <summary>
    /// Fired on the thread-pool when an external change is detected for a specific note file.
    /// No-op in SQLite mode (reserved for future sync integration).
    /// </summary>
    public event Action<Guid>? NoteFileChanged;

    /// <summary>
    /// Fired when a note file is deleted externally.
    /// No-op in SQLite mode (reserved for future sync integration).
    /// </summary>
    public event Action<Guid>? NoteFileDeleted;

    /// <summary>
    /// Fired when a new note file appears externally.
    /// No-op in SQLite mode (reserved for future sync integration).
    /// </summary>
    public event Action<Guid>? NoteFileCreated;

    /// <summary>
    /// Fired when another device requests takeover for a note lock this device currently owns.
    /// No-op in SQLite mode.
    /// </summary>
    public event Action<Guid, string>? NoteLockTakeoverRequested;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };
    private static readonly HttpClient HttpClient = new();
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    // Held while the local database is changed, so a pull can't replace it halfway through a save.
    private readonly SemaphoreSlim _localGate = new(1, 1);

    public event Action<string>? SyncStatusChanged;

    public StorageService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _backupService = new BackupService(settingsService);
        _deviceName = settingsService.GetDeviceName();
        EnsureDatabaseInitialized();
    }

    public string GetDatabasePath()
    {
        var storageLocation = _settingsService.GetStorageLocation();
        return Path.Combine(storageLocation, DatabaseFile);
    }

    private void EnsureDatabaseInitialized()
    {
        lock (_initLock)
        {
            var dbPath = GetDatabasePath();
            if (_initialized && string.Equals(_initializedForPath, dbPath, StringComparison.OrdinalIgnoreCase))
                return;

            var storageLocation = _settingsService.GetStorageLocation();
            if (!Directory.Exists(storageLocation))
                Directory.CreateDirectory(storageLocation);

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE IF NOT EXISTS notes (
    id TEXT PRIMARY KEY,
    title TEXT NOT NULL,
    color TEXT NOT NULL,
    created_date TEXT NOT NULL,
    modified_date TEXT NOT NULL,
    window_x REAL NOT NULL,
    window_y REAL NOT NULL,
    window_width REAL NOT NULL,
    window_height REAL NOT NULL,
    is_pinned INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS note_items (
    id TEXT PRIMARY KEY,
    note_id TEXT NOT NULL,
    text TEXT NOT NULL,
    is_completed INTEGER NOT NULL,
    is_heading INTEGER NOT NULL,
    is_important INTEGER NOT NULL,
    text_attachment TEXT NOT NULL,
    due_date TEXT NULL,
    is_alarm_dismissed INTEGER NOT NULL,
    snooze_until TEXT NULL,
    created_at_utc TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL,
    deleted_at_utc TEXT NULL,
    position INTEGER NOT NULL,
    FOREIGN KEY (note_id) REFERENCES notes(id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS idx_note_items_note_id ON note_items(note_id);

CREATE TABLE IF NOT EXISTS note_order (
    id TEXT PRIMARY KEY,
    note_id TEXT NOT NULL,
    sort_order INTEGER NOT NULL
);
";
            command.ExecuteNonQuery();
            EnsureNoteOrderHasIdColumn(connection);
            EnsurePendingTables(connection);

            _initialized = true;
            _initializedForPath = dbPath;
        }
    }

    private static void EnsureNoteOrderHasIdColumn(SqliteConnection connection)
    {
        var hasIdColumn = false;
        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(note_order);";
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "id", StringComparison.OrdinalIgnoreCase))
                {
                    hasIdColumn = true;
                    break;
                }
            }
        }

        if (hasIdColumn) return;

        using var transaction = connection.BeginTransaction();
        using (var rename = connection.CreateCommand())
        {
            rename.Transaction = transaction;
            rename.CommandText = "ALTER TABLE note_order RENAME TO note_order_old;";
            rename.ExecuteNonQuery();
        }
        using (var create = connection.CreateCommand())
        {
            create.Transaction = transaction;
            create.CommandText = @"
CREATE TABLE note_order (
    id TEXT PRIMARY KEY,
    note_id TEXT NOT NULL,
    sort_order INTEGER NOT NULL
);";
            create.ExecuteNonQuery();
        }
        using (var copy = connection.CreateCommand())
        {
            copy.Transaction = transaction;
            copy.CommandText = @"
INSERT INTO note_order (id, note_id, sort_order)
SELECT note_id, note_id, sort_order FROM note_order_old;";
            copy.ExecuteNonQuery();
        }
        using (var drop = connection.CreateCommand())
        {
            drop.Transaction = transaction;
            drop.CommandText = "DROP TABLE note_order_old;";
            drop.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private SqliteConnection OpenConnection()
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = GetDatabasePath(),
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        var connection = new SqliteConnection(connectionString);
        connection.Open();
        return connection;
    }

    private static string ToDb(DateTime value)
    {
        return value.ToString("O", CultureInfo.InvariantCulture);
    }

    private static string? ToDb(DateTime? value)
    {
        return value?.ToString("O", CultureInfo.InvariantCulture);
    }

    private static DateTime FromDb(string value)
    {
        return DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    private static DateTime? FromDbNullable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return DateTime.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }

    // ──────────────────────────── Migration ────────────────────────────

    /// <summary>
    /// One-time migration from the legacy JSON storage format.
    /// </summary>
    public async Task MigrateIfNeededAsync()
    {
        EnsureDatabaseInitialized();

        if (await HasAnyNotesAsync())
            return;

        var storageLocation = _settingsService.GetStorageLocation();
        var legacyPath = Path.Combine(storageLocation, LegacyFile);
        var notesDir = Path.Combine(storageLocation, NotesFolder);
        var manifestPath = Path.Combine(storageLocation, ManifestFile);

        var importedNotes = new List<Note>();

        if (File.Exists(legacyPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(legacyPath);
                var notes = JsonSerializer.Deserialize<List<Note>>(json, JsonOptions) ?? new List<Note>();
                importedNotes.AddRange(notes);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Migration error (legacy): {ex.Message}");
            }
        }

        if (Directory.Exists(notesDir))
        {
            foreach (var file in Directory.GetFiles(notesDir, "*.json"))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(file);
                    var note = JsonSerializer.Deserialize<Note>(json, JsonOptions);
                    if (note != null)
                        importedNotes.Add(note);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Migration error (file {file}): {ex.Message}");
                }
            }
        }

        if (importedNotes.Count == 0)
            return;

        var manifestOrder = new List<Guid>();
        if (File.Exists(manifestPath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(manifestPath);
                var ids = JsonSerializer.Deserialize<List<Guid>>(json, JsonOptions);
                if (ids != null)
                    manifestOrder.AddRange(ids);
            }
            catch
            {
                // ignore manifest parse errors
            }
        }

        // Deduplicate by Id (prefer first)
        var uniqueNotes = new Dictionary<Guid, Note>();
        foreach (var note in importedNotes)
        {
            if (!uniqueNotes.ContainsKey(note.Id))
                uniqueNotes[note.Id] = note;
        }

        // Insert notes in manifest order, then any remaining.
        var ordered = new List<Note>();
        foreach (var id in manifestOrder)
        {
            if (uniqueNotes.TryGetValue(id, out var note))
            {
                ordered.Add(note);
                uniqueNotes.Remove(id);
            }
        }
        ordered.AddRange(uniqueNotes.Values);

        foreach (var note in ordered)
        {
            NormalizeItems(note);
            await SaveNoteAsync(note);
        }

        if (manifestOrder.Count > 0)
            await SaveManifestAsync(manifestOrder);
    }

    private async Task<bool> HasAnyNotesAsync()
    {
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(1) FROM notes;";
            var result = await command.ExecuteScalarAsync();
            return Convert.ToInt32(result) > 0;
        }
        catch (SqliteException ex) when (ex.Message.Contains("no such table: notes", StringComparison.OrdinalIgnoreCase))
        {
            EnsureDatabaseInitialized();
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(1) FROM notes;";
            var result = await command.ExecuteScalarAsync();
            return Convert.ToInt32(result) > 0;
        }
    }

    // ──────────────────────────── Load ────────────────────────────

    public async Task<List<Note>> LoadAllNotesAsync()
    {
        EnsureDatabaseInitialized();

        using var connection = OpenConnection();

        var orderedIds = new List<Guid>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT note_id FROM note_order ORDER BY sort_order;";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var idText = reader.GetString(0);
                if (Guid.TryParse(idText, out var id))
                    orderedIds.Add(id);
            }
        }

        var allIds = new List<Guid>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM notes;";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var idText = reader.GetString(0);
                if (Guid.TryParse(idText, out var id))
                    allIds.Add(id);
            }
        }

        var seen = new HashSet<Guid>();
        var result = new List<Note>();

        foreach (var id in orderedIds)
        {
            if (!seen.Add(id)) continue;
            var note = await LoadNoteAsync(connection, id);
            if (note != null)
                result.Add(note);
        }

        foreach (var id in allIds)
        {
            if (!seen.Add(id)) continue;
            var note = await LoadNoteAsync(connection, id);
            if (note != null)
                result.Add(note);
        }

        Console.WriteLine($"[Storage] Loaded {result.Count} notes from {GetDatabasePath()}");
        foreach (var note in result)
            Console.WriteLine($"[Storage] Note {note.Id} '{note.Title}'");
        return result;
    }

    public async Task<Note?> LoadNoteAsync(Guid id)
    {
        EnsureDatabaseInitialized();
        using var connection = OpenConnection();
        return await LoadNoteAsync(connection, id);
    }

    private async Task<Note?> LoadNoteAsync(SqliteConnection connection, Guid id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT id, title, color, created_date, modified_date, window_x, window_y, window_width, window_height, is_pinned
FROM notes
WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());

        using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return null;

        var note = new Note
        {
            Id = Guid.Parse(reader.GetString(0)),
            Title = reader.GetString(1),
            Color = reader.GetString(2),
            CreatedDate = FromDb(reader.GetString(3)),
            ModifiedDate = FromDb(reader.GetString(4)),
            WindowX = reader.GetDouble(5),
            WindowY = reader.GetDouble(6),
            WindowWidth = reader.GetDouble(7),
            WindowHeight = reader.GetDouble(8),
            IsPinned = reader.GetInt32(9) != 0
        };

        await reader.CloseAsync();

        using var itemsCommand = connection.CreateCommand();
        itemsCommand.CommandText = @"
SELECT id, text, is_completed, is_heading, is_important, text_attachment, due_date,
       is_alarm_dismissed, snooze_until, created_at_utc, updated_at_utc, deleted_at_utc
FROM note_items
WHERE note_id = $note_id
ORDER BY position;";
        itemsCommand.Parameters.AddWithValue("$note_id", id.ToString());

        using var itemReader = await itemsCommand.ExecuteReaderAsync();
        while (await itemReader.ReadAsync())
        {
            var item = new TodoItem
            {
                Id = Guid.Parse(itemReader.GetString(0)),
                Text = itemReader.GetString(1),
                IsCompleted = itemReader.GetInt32(2) != 0,
                IsHeading = itemReader.GetInt32(3) != 0,
                IsImportant = itemReader.GetInt32(4) != 0,
                TextAttachment = itemReader.GetString(5),
                DueDate = FromDbNullable(itemReader.IsDBNull(6) ? null : itemReader.GetString(6)),
                IsAlarmDismissed = itemReader.GetInt32(7) != 0,
                SnoozeUntil = FromDbNullable(itemReader.IsDBNull(8) ? null : itemReader.GetString(8)),
                CreatedAtUtc = FromDb(itemReader.GetString(9)),
                UpdatedAtUtc = FromDb(itemReader.GetString(10)),
                DeletedAtUtc = FromDbNullable(itemReader.IsDBNull(11) ? null : itemReader.GetString(11))
            };

            note.Items.Add(item);
        }

        return note;
    }

    // ──────────────────────────── Save ────────────────────────────

    public async Task SaveNoteAsync(Note note)
    {
        EnsureDatabaseInitialized();
        NormalizeItems(note);
        NormalizeWindowBounds(note);

        bool edited;
        await _localGate.WaitAsync();
        try
        {
            edited = await SaveNoteLocallyAsync(note);
        }
        finally
        {
            _localGate.Release();
        }

        try
        {
            var json = JsonSerializer.Serialize(note, JsonOptions);
            await _backupService.BackupNoteAsync(note.Id, json);
        }
        catch
        {
            // best-effort backup
        }

        await LogPersistedTitleAsync(note.Id);
        if (edited)
            await UploadNoteAsync(note);
    }

    /// <summary>
    /// Returns false when the note was saved without having been edited. Every edit moves
    /// ModifiedDate, and the app re-saves all notes when it closes; uploading those would
    /// overwrite newer edits from other devices.
    /// </summary>
    private async Task<bool> SaveNoteLocallyAsync(Note note)
    {
        Console.WriteLine($"[Storage] SaveNote {note.Id} '{note.Title}' to {GetDatabasePath()}");

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        bool edited;
        using (var stored = connection.CreateCommand())
        {
            stored.Transaction = transaction;
            stored.CommandText = "SELECT modified_date FROM notes WHERE id = $id;";
            stored.Parameters.AddWithValue("$id", note.Id.ToString());
            edited = await stored.ExecuteScalarAsync() is not string date || FromDb(date) != note.ModifiedDate;
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = @"
INSERT INTO notes (id, title, color, created_date, modified_date, window_x, window_y, window_width, window_height, is_pinned)
VALUES ($id, $title, $color, $created_date, $modified_date, $window_x, $window_y, $window_width, $window_height, $is_pinned)
ON CONFLICT(id) DO UPDATE SET
    title = excluded.title,
    color = excluded.color,
    created_date = excluded.created_date,
    modified_date = excluded.modified_date,
    window_x = excluded.window_x,
    window_y = excluded.window_y,
    window_width = excluded.window_width,
    window_height = excluded.window_height,
    is_pinned = excluded.is_pinned;";

            command.Parameters.AddWithValue("$id", note.Id.ToString());
            command.Parameters.AddWithValue("$title", note.Title ?? string.Empty);
            command.Parameters.AddWithValue("$color", note.Color ?? "#FFFFE680");
            command.Parameters.AddWithValue("$created_date", ToDb(note.CreatedDate));
            command.Parameters.AddWithValue("$modified_date", ToDb(note.ModifiedDate));
            command.Parameters.AddWithValue("$window_x", note.WindowX);
            command.Parameters.AddWithValue("$window_y", note.WindowY);
            command.Parameters.AddWithValue("$window_width", note.WindowWidth);
            command.Parameters.AddWithValue("$window_height", note.WindowHeight);
            command.Parameters.AddWithValue("$is_pinned", note.IsPinned ? 1 : 0);
            await command.ExecuteNonQueryAsync();
        }

        using (var deleteItems = connection.CreateCommand())
        {
            deleteItems.Transaction = transaction;
            deleteItems.CommandText = "DELETE FROM note_items WHERE note_id = $note_id;";
            deleteItems.Parameters.AddWithValue("$note_id", note.Id.ToString());
            await deleteItems.ExecuteNonQueryAsync();
        }

        for (var i = 0; i < note.Items.Count; i++)
        {
            var item = note.Items[i];
            using var insertItem = connection.CreateCommand();
            insertItem.Transaction = transaction;
            insertItem.CommandText = @"
INSERT INTO note_items (
    id, note_id, text, is_completed, is_heading, is_important, text_attachment,
    due_date, is_alarm_dismissed, snooze_until, created_at_utc, updated_at_utc, deleted_at_utc, position
) VALUES (
    $id, $note_id, $text, $is_completed, $is_heading, $is_important, $text_attachment,
    $due_date, $is_alarm_dismissed, $snooze_until, $created_at_utc, $updated_at_utc, $deleted_at_utc, $position
);";

            insertItem.Parameters.AddWithValue("$id", item.Id.ToString());
            insertItem.Parameters.AddWithValue("$note_id", note.Id.ToString());
            insertItem.Parameters.AddWithValue("$text", item.Text ?? string.Empty);
            insertItem.Parameters.AddWithValue("$is_completed", item.IsCompleted ? 1 : 0);
            insertItem.Parameters.AddWithValue("$is_heading", item.IsHeading ? 1 : 0);
            insertItem.Parameters.AddWithValue("$is_important", item.IsImportant ? 1 : 0);
            insertItem.Parameters.AddWithValue("$text_attachment", item.TextAttachment ?? string.Empty);
            insertItem.Parameters.AddWithValue("$due_date", (object?)ToDb(item.DueDate) ?? DBNull.Value);
            insertItem.Parameters.AddWithValue("$is_alarm_dismissed", item.IsAlarmDismissed ? 1 : 0);
            insertItem.Parameters.AddWithValue("$snooze_until", (object?)ToDb(item.SnoozeUntil) ?? DBNull.Value);
            insertItem.Parameters.AddWithValue("$created_at_utc", ToDb(item.CreatedAtUtc));
            insertItem.Parameters.AddWithValue("$updated_at_utc", ToDb(item.UpdatedAtUtc));
            insertItem.Parameters.AddWithValue("$deleted_at_utc", (object?)ToDb(item.DeletedAtUtc) ?? DBNull.Value);
            insertItem.Parameters.AddWithValue("$position", i);
            await insertItem.ExecuteNonQueryAsync();
        }

        using (var ensureOrder = connection.CreateCommand())
        {
            ensureOrder.Transaction = transaction;
            ensureOrder.CommandText = @"
INSERT INTO note_order (id, note_id, sort_order)
VALUES ($note_id, $note_id, COALESCE((SELECT MAX(sort_order) FROM note_order), -1) + 1)
ON CONFLICT(id) DO NOTHING;";
            ensureOrder.Parameters.AddWithValue("$note_id", note.Id.ToString());
            await ensureOrder.ExecuteNonQueryAsync();
        }

        if (edited)
        {
            // Same transaction as the note itself, so an edit can't be saved here yet forgotten for upload.
            MarkPending(connection, transaction, PendingNote, note.Id);
            ClearPending(connection, transaction, PendingDelete, note.Id);
        }

        transaction.Commit();
        return edited;
    }

    public async Task DeleteNoteFileAsync(Guid id)
    {
        EnsureDatabaseInitialized();

        await _localGate.WaitAsync();
        try
        {
            await DeleteNoteLocallyAsync(id);
        }
        finally
        {
            _localGate.Release();
        }

        _backupService.DeleteBackupsForNote(id);
        await TryDeleteNoteFromSupabaseAsync(id);
    }

    private async Task DeleteNoteLocallyAsync(Guid id)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var deleteItems = connection.CreateCommand())
        {
            deleteItems.Transaction = transaction;
            deleteItems.CommandText = "DELETE FROM note_items WHERE note_id = $note_id;";
            deleteItems.Parameters.AddWithValue("$note_id", id.ToString());
            await deleteItems.ExecuteNonQueryAsync();
        }

        using (var deleteNote = connection.CreateCommand())
        {
            deleteNote.Transaction = transaction;
            deleteNote.CommandText = "DELETE FROM notes WHERE id = $id;";
            deleteNote.Parameters.AddWithValue("$id", id.ToString());
            await deleteNote.ExecuteNonQueryAsync();
        }

        using (var deleteOrder = connection.CreateCommand())
        {
            deleteOrder.Transaction = transaction;
            deleteOrder.CommandText = "DELETE FROM note_order WHERE note_id = $note_id;";
            deleteOrder.Parameters.AddWithValue("$note_id", id.ToString());
            await deleteOrder.ExecuteNonQueryAsync();
        }

        ClearPending(connection, transaction, PendingNote, id);
        MarkPending(connection, transaction, PendingDelete, id);
        transaction.Commit();
    }

    public async Task TryDeleteNoteItemFromSupabaseAsync(Guid itemId)
    {
        if (!IsSupabaseDevSyncEnabled()) return;

        try
        {
            await DeleteAsync("note_items", itemId);
        }
        catch (Exception ex)
        {
            try
            {
                var supabaseUrl = _settingsService.GetSupabaseUrl();
                var supabaseKey = _settingsService.GetSupabaseApiKey();
                var request = new HttpRequestMessage(
                    HttpMethod.Patch,
                    $"{supabaseUrl.TrimEnd('/')}/rest/v1/note_items?id=eq.{itemId}");
                request.Headers.TryAddWithoutValidation("apikey", supabaseKey);
                request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {supabaseKey}");
                request.Headers.TryAddWithoutValidation("Prefer", "return=representation");

                var payload = new Dictionary<string, object?>
                {
                    ["deleted_at_utc"] = DateTime.UtcNow.ToString("O")
                };

                request.Content = new StringContent(
                    JsonSerializer.Serialize(payload),
                    Encoding.UTF8,
                    "application/json");

                var response = await HttpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception softDeleteEx)
            {
                var message = $"Supabase item delete failed: {softDeleteEx.Message} (primary: {ex.Message})";
                System.Diagnostics.Debug.WriteLine($"[Supabase] {message}");
                SyncStatusChanged?.Invoke(message);
            }
        }
    }

    /// <summary>
    /// Stores the note order and sends it to the other devices. Call it only when the order was
    /// changed here: anything else would replace an order set on another device with an old one.
    /// </summary>
    public async Task SaveManifestAsync(IList<Guid> noteIds)
    {
        EnsureDatabaseInitialized();

        await _localGate.WaitAsync();
        try
        {
            await SaveManifestLocallyAsync(noteIds);
        }
        finally
        {
            _localGate.Release();
        }

        await TryUpsertNoteOrderToSupabaseAsync();
    }

    private async Task SaveManifestLocallyAsync(IList<Guid> noteIds)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM note_order;";
            await clear.ExecuteNonQueryAsync();
        }

        for (var i = 0; i < noteIds.Count; i++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO note_order (id, note_id, sort_order) VALUES ($id, $note_id, $sort_order);";
            insert.Parameters.AddWithValue("$id", noteIds[i].ToString());
            insert.Parameters.AddWithValue("$note_id", noteIds[i].ToString());
            insert.Parameters.AddWithValue("$sort_order", i);
            await insert.ExecuteNonQueryAsync();
        }

        MarkPending(connection, transaction, PendingOrder, Guid.Empty);
        transaction.Commit();
    }

    /// <summary>
    /// Puts a backed-up note back, dated now so it counts as the newest version on every device.
    /// Throws if the file isn't a note backup.
    /// </summary>
    public async Task<Note> RestoreBackupAsync(string backupFilePath)
    {
        var json = await File.ReadAllTextAsync(backupFilePath);

        // A missing Id would silently become a new empty note, so check for it first.
        using (var document = JsonDocument.Parse(json))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty(nameof(Note.Id), out var id)
                || !id.TryGetGuid(out _)
                || !document.RootElement.TryGetProperty(nameof(Note.Items), out _))
                throw new InvalidDataException("This file isn't an Easy2Do note backup.");
        }

        var note = JsonSerializer.Deserialize<Note>(json, JsonOptions)
                   ?? throw new InvalidDataException("This file isn't an Easy2Do note backup.");
        note.ModifiedDate = DateTime.Now;
        await SaveNoteAsync(note);
        return note;
    }

    private static bool NormalizeItems(Note note)
    {
        if (note.Items == null || note.Items.Count == 0)
            return false;

        var changed = false;
        var nowUtc = DateTime.UtcNow;

        foreach (var item in note.Items)
        {
            if (item.Id == Guid.Empty)
            {
                item.Id = Guid.NewGuid();
                changed = true;
            }

            if (item.CreatedAtUtc == default)
            {
                item.CreatedAtUtc = nowUtc;
                changed = true;
            }

            if (item.UpdatedAtUtc == default)
            {
                item.UpdatedAtUtc = nowUtc;
                changed = true;
            }
        }

        return changed;
    }

    private static void NormalizeWindowBounds(Note note)
    {
        if (double.IsNaN(note.WindowX)) note.WindowX = 0;
        if (double.IsNaN(note.WindowY)) note.WindowY = 0;
        if (double.IsNaN(note.WindowWidth)) note.WindowWidth = 320;
        if (double.IsNaN(note.WindowHeight)) note.WindowHeight = 420;
    }

    // ──────────────────────────── File Watcher (no-op) ────────────────────────────

    public void StartWatching()
    {
    }

    public void StopWatching()
    {
    }

    // ──────────────────────────── Locks (no-op, single-device) ────────────────────────────

    public async Task<NoteLockAcquireResult> TryAcquireNoteLockAsync(Guid noteId, bool requestTakeover)
    {
        await Task.CompletedTask;
        return new NoteLockAcquireResult(true, false, null, null);
    }

    public async Task<NoteLockInfo?> GetNoteLockInfoAsync(Guid noteId)
    {
        await Task.CompletedTask;
        return null;
    }

    public bool IsOwnedByThisDevice(NoteLockInfo? info)
    {
        return true;
    }

    public string ThisDeviceName => _deviceName;

    public async Task<bool> WaitForLockAsync(Guid noteId, TimeSpan timeout, TimeSpan pollDelay)
    {
        await Task.CompletedTask;
        return true;
    }

    public async Task<bool> ForceTakeoverAsync(Guid noteId, TimeSpan minRequestAge)
    {
        await Task.CompletedTask;
        return true;
    }

    public void StartOwnedLockHeartbeat(Guid noteId)
    {
    }

    public async Task StopOwnedLockHeartbeatAsync(Guid noteId)
    {
        await Task.CompletedTask;
    }

    public async Task ReleaseNoteLockIfOwnedAsync(Guid noteId)
    {
        await Task.CompletedTask;
    }

    public void Dispose()
    {
    }

    /// <summary>
    /// Runs a merge against the current local notes and stores its result. Nothing else can change
    /// the local notes meanwhile. The merge returns null to leave them as they are.
    /// </summary>
    public async Task<bool> MergeAsync(
        Func<List<Note>, PendingChanges, (List<Note> Notes, List<Guid> Order)?> merge)
    {
        EnsureDatabaseInitialized();

        await _localGate.WaitAsync();
        try
        {
            if (merge(await LoadAllNotesAsync(), GetPendingChanges()) is not { } result)
                return false;
            await ReplaceAllNotesAsync(result.Notes, result.Order);
            return true;
        }
        finally
        {
            _localGate.Release();
        }
    }

    private async Task ReplaceAllNotesAsync(IReadOnlyList<Note> notes, IReadOnlyList<Guid> orderedIds)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        using (var clearItems = connection.CreateCommand())
        {
            clearItems.Transaction = transaction;
            clearItems.CommandText = "DELETE FROM note_items;";
            await clearItems.ExecuteNonQueryAsync();
        }

        using (var clearNotes = connection.CreateCommand())
        {
            clearNotes.Transaction = transaction;
            clearNotes.CommandText = "DELETE FROM notes;";
            await clearNotes.ExecuteNonQueryAsync();
        }

        using (var clearOrder = connection.CreateCommand())
        {
            clearOrder.Transaction = transaction;
            clearOrder.CommandText = "DELETE FROM note_order;";
            await clearOrder.ExecuteNonQueryAsync();
        }

        foreach (var note in notes)
        {
            NormalizeItems(note);
            NormalizeWindowBounds(note);

            using (var insertNote = connection.CreateCommand())
            {
                insertNote.Transaction = transaction;
                insertNote.CommandText = @"
INSERT INTO notes (id, title, color, created_date, modified_date, window_x, window_y, window_width, window_height, is_pinned)
VALUES ($id, $title, $color, $created_date, $modified_date, $window_x, $window_y, $window_width, $window_height, $is_pinned);";
                insertNote.Parameters.AddWithValue("$id", note.Id.ToString());
                insertNote.Parameters.AddWithValue("$title", note.Title ?? string.Empty);
                insertNote.Parameters.AddWithValue("$color", note.Color ?? "#FFFFE680");
                insertNote.Parameters.AddWithValue("$created_date", ToDb(note.CreatedDate));
                insertNote.Parameters.AddWithValue("$modified_date", ToDb(note.ModifiedDate));
                insertNote.Parameters.AddWithValue("$window_x", note.WindowX);
                insertNote.Parameters.AddWithValue("$window_y", note.WindowY);
                insertNote.Parameters.AddWithValue("$window_width", note.WindowWidth);
                insertNote.Parameters.AddWithValue("$window_height", note.WindowHeight);
                insertNote.Parameters.AddWithValue("$is_pinned", note.IsPinned ? 1 : 0);
                await insertNote.ExecuteNonQueryAsync();
            }

            for (var i = 0; i < note.Items.Count; i++)
            {
                var item = note.Items[i];
                using var insertItem = connection.CreateCommand();
                insertItem.Transaction = transaction;
                insertItem.CommandText = @"
INSERT INTO note_items (
    id, note_id, text, is_completed, is_heading, is_important, text_attachment,
    due_date, is_alarm_dismissed, snooze_until, created_at_utc, updated_at_utc, deleted_at_utc, position
) VALUES (
    $id, $note_id, $text, $is_completed, $is_heading, $is_important, $text_attachment,
    $due_date, $is_alarm_dismissed, $snooze_until, $created_at_utc, $updated_at_utc, $deleted_at_utc, $position
);";
                insertItem.Parameters.AddWithValue("$id", item.Id.ToString());
                insertItem.Parameters.AddWithValue("$note_id", note.Id.ToString());
                insertItem.Parameters.AddWithValue("$text", item.Text ?? string.Empty);
                insertItem.Parameters.AddWithValue("$is_completed", item.IsCompleted ? 1 : 0);
                insertItem.Parameters.AddWithValue("$is_heading", item.IsHeading ? 1 : 0);
                insertItem.Parameters.AddWithValue("$is_important", item.IsImportant ? 1 : 0);
                insertItem.Parameters.AddWithValue("$text_attachment", item.TextAttachment ?? string.Empty);
                insertItem.Parameters.AddWithValue("$due_date", (object?)ToDb(item.DueDate) ?? DBNull.Value);
                insertItem.Parameters.AddWithValue("$is_alarm_dismissed", item.IsAlarmDismissed ? 1 : 0);
                insertItem.Parameters.AddWithValue("$snooze_until", (object?)ToDb(item.SnoozeUntil) ?? DBNull.Value);
                insertItem.Parameters.AddWithValue("$created_at_utc", ToDb(item.CreatedAtUtc));
                insertItem.Parameters.AddWithValue("$updated_at_utc", ToDb(item.UpdatedAtUtc));
                insertItem.Parameters.AddWithValue("$deleted_at_utc", (object?)ToDb(item.DeletedAtUtc) ?? DBNull.Value);
                insertItem.Parameters.AddWithValue("$position", i);
                await insertItem.ExecuteNonQueryAsync();
            }
        }

        var orderSource = orderedIds.Count > 0 ? orderedIds : notes.Select(n => n.Id).ToList();
        for (var i = 0; i < orderSource.Count; i++)
        {
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO note_order (id, note_id, sort_order) VALUES ($id, $note_id, $sort_order);";
            insert.Parameters.AddWithValue("$id", orderSource[i].ToString());
            insert.Parameters.AddWithValue("$note_id", orderSource[i].ToString());
            insert.Parameters.AddWithValue("$sort_order", i);
            await insert.ExecuteNonQueryAsync();
        }

        transaction.Commit();
    }

    public async Task MergeRemoteNotesAsync(IReadOnlyList<Note> remoteNotes, IReadOnlyList<Guid> remoteOrderIds)
    {
        EnsureDatabaseInitialized();

        var localNotes = await LoadAllNotesAsync();
        var localById = localNotes.ToDictionary(n => n.Id, n => n);

        var missing = new List<Note>();
        foreach (var remote in remoteNotes)
        {
            if (!localById.ContainsKey(remote.Id))
                missing.Add(remote);
        }

        if (missing.Count == 0)
            return;

        foreach (var note in missing)
        {
            await SaveNoteAsync(note);
        }

        var localOrder = localNotes.Select(n => n.Id).ToList();
        foreach (var id in remoteOrderIds)
        {
            if (!localOrder.Contains(id))
                localOrder.Add(id);
        }

        await SaveManifestAsync(localOrder);
    }

    private bool IsSupabaseDevSyncEnabled()
    {
        if (!_settingsService.GetSyncEnabled()) return false;
        var url = _settingsService.GetSupabaseUrl();
        var key = _settingsService.GetSupabaseApiKey();
        return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(key);
    }

    // ──────────────────────────── Unsent changes ────────────────────────────
    // What the server hasn't confirmed yet. Kept in the database so it survives a restart, retried
    // on every sync, and used to tell a note that was never sent from one deleted elsewhere.

    private const string PendingNote = "note";
    private const string PendingDelete = "delete";
    private const string PendingOrder = "order";

    private void EnsurePendingTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        // An existing database that syncs already belongs to this server. With sync off, its notes
        // have never been sent, so leave the server blank and they are all sent once it is on.
        command.CommandText = @"
CREATE TABLE IF NOT EXISTS sync_pending (
    kind TEXT NOT NULL,
    id TEXT NOT NULL,
    version INTEGER NOT NULL,
    PRIMARY KEY (kind, id)
);

CREATE TABLE IF NOT EXISTS sync_state (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

INSERT OR IGNORE INTO sync_state (key, value) VALUES ('server', $server);";
        command.Parameters.AddWithValue("$server", IsSupabaseDevSyncEnabled() ? ServerKey() : string.Empty);
        command.ExecuteNonQuery();
    }

    private string ServerKey() => _settingsService.GetSupabaseUrl().Trim().TrimEnd('/').ToLowerInvariant();

    private static void MarkPending(SqliteConnection connection, SqliteTransaction transaction, string kind, Guid id)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
INSERT INTO sync_pending (kind, id, version) VALUES ($kind, $id, 1)
ON CONFLICT(kind, id) DO UPDATE SET version = version + 1;";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.ExecuteNonQuery();
    }

    /// <summary>With a version, only clears it if nothing changed since that version was read.</summary>
    private static void ClearPending(
        SqliteConnection connection, SqliteTransaction? transaction, string kind, Guid id, long? version = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "DELETE FROM sync_pending WHERE kind = $kind AND id = $id AND ($version IS NULL OR version = $version);";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$version", (object?)version ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private void ClearPending(string kind, Guid id, long version)
    {
        using var connection = OpenConnection();
        ClearPending(connection, null, kind, id, version);
    }

    private long? GetPendingVersion(string kind, Guid id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT version FROM sync_pending WHERE kind = $kind AND id = $id;";
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$id", id.ToString());
        return command.ExecuteScalar() as long?;
    }

    private PendingChanges GetPendingChanges()
    {
        var notes = new HashSet<Guid>();
        var deletes = new HashSet<Guid>();
        var order = false;

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT kind, id FROM sync_pending;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = Guid.Parse(reader.GetString(1));
            switch (reader.GetString(0))
            {
                case PendingNote: notes.Add(id); break;
                case PendingDelete: deletes.Add(id); break;
                case PendingOrder: order = true; break;
            }
        }

        return new PendingChanges(notes, deletes, order);
    }

    /// <summary>
    /// Retries everything the server hasn't confirmed. Takes the server's current note dates, so an
    /// edit made here while offline never overwrites a newer one from another device. Returns the
    /// local notes, what is still unsent, and whether anything was tried (so the dates are now old).
    /// </summary>
    public async Task<(List<Note> Notes, PendingChanges Pending, bool Tried)> SendPendingAsync(
        IReadOnlyDictionary<Guid, DateTime> remoteDates)
    {
        EnsureDatabaseInitialized();

        await _localGate.WaitAsync();
        try
        {
            await MarkUnsentNotesAsync(remoteDates);
        }
        finally
        {
            _localGate.Release();
        }

        var pending = GetPendingChanges();
        var tried = pending.Any;

        foreach (var id in pending.Deletes)
            await TryDeleteNoteFromSupabaseAsync(id);

        foreach (var id in pending.Notes)
        {
            var version = GetPendingVersion(PendingNote, id);
            var note = await LoadNoteAsync(id);
            if (version == null) continue;

            if (note == null || (remoteDates.TryGetValue(id, out var remoteDate)
                                 && PowerSyncService.IsRemoteNewer(remoteDate, note.ModifiedDate)))
                ClearPending(PendingNote, id, version.Value); // the newer remote copy wins
            else
                await UploadNoteAsync(note);
        }

        var notes = await LoadAllNotesAsync();
        if (pending.Order) // after the notes, because order rows point at them
            await TryUpsertNoteOrderToSupabaseAsync();

        return (notes, tried ? GetPendingChanges() : pending, tried);
    }

    /// <summary>
    /// Marks notes this server has never been sent: all of them after switching to another server,
    /// otherwise any whose local date is ahead (edits an older version of the app failed to send).
    /// </summary>
    private async Task MarkUnsentNotesAsync(IReadOnlyDictionary<Guid, DateTime> remoteDates)
    {
        var notes = await LoadAllNotesAsync();
        var pending = GetPendingChanges();

        using var connection = OpenConnection();
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT value FROM sync_state WHERE key = 'server';";
        var newServer = read.ExecuteScalar() as string != ServerKey();

        var unsent = notes.Where(n => !pending.Notes.Contains(n.Id) && (newServer
            || (remoteDates.TryGetValue(n.Id, out var remoteDate)
                && PowerSyncService.IsRemoteNewer(n.ModifiedDate, remoteDate)))).ToList();
        if (unsent.Count == 0 && !newServer) return;

        using var transaction = connection.BeginTransaction();
        foreach (var note in unsent)
            MarkPending(connection, transaction, PendingNote, note.Id);
        if (newServer)
        {
            if (notes.Count > 0)
                MarkPending(connection, transaction, PendingOrder, Guid.Empty);
            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "UPDATE sync_state SET value = $server WHERE key = 'server';";
            write.Parameters.AddWithValue("$server", ServerKey());
            write.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// Sends the note's new modified_date last. Other devices take a note's items when its date is
    /// newer, so a date that arrived before the items would pin the old items on them.
    /// </summary>
    private async Task UploadNoteAsync(Note note)
    {
        if (!IsSupabaseDevSyncEnabled()) return;

        await _uploadGate.WaitAsync();
        try
        {
            // Already sent by an earlier upload, or the note was deleted while this one waited.
            if (GetPendingVersion(PendingNote, note.Id) is not { } version) return;

            // Read the date before the items: the note can be edited while this runs, and the date
            // sent must never be newer than the items sent. That edit triggers its own save.
            var modifiedDate = note.ModifiedDate;
            var row = NoteRow(note, modifiedDate);

            // Items need their note to exist. This only creates it if it's new, dated slightly
            // older so the real save below still counts as newer.
            var placeholder = NoteRow(note, modifiedDate.AddSeconds(-1));
            if (await TryUpsertNoteToSupabaseAsync(placeholder, keepExisting: true)
                && await TryUpsertNoteItemsToSupabaseAsync(note)
                && await TryUpsertNoteToSupabaseAsync(row))
                ClearPending(PendingNote, note.Id, version);
        }
        finally
        {
            _uploadGate.Release();
        }
    }

    private static Dictionary<string, object?> NoteRow(Note note, DateTime modifiedDate) => new()
    {
        ["id"] = note.Id,
        ["title"] = note.Title ?? string.Empty,
        ["color"] = note.Color ?? "#FFFFE680",
        ["created_date"] = note.CreatedDate.ToString("O"),
        ["modified_date"] = modifiedDate.ToString("O"),
        ["window_x"] = double.IsNaN(note.WindowX) ? 0 : note.WindowX,
        ["window_y"] = double.IsNaN(note.WindowY) ? 0 : note.WindowY,
        ["window_width"] = double.IsNaN(note.WindowWidth) ? 320 : note.WindowWidth,
        ["window_height"] = double.IsNaN(note.WindowHeight) ? 420 : note.WindowHeight,
        ["is_pinned"] = note.IsPinned
    };

    private async Task<bool> TryUpsertNoteToSupabaseAsync(Dictionary<string, object?> row, bool keepExisting = false)
    {
        try
        {
            await PostUpsertAsync("notes", new[] { row }, keepExisting);
            return true;
        }
        catch (Exception ex)
        {
            var message = $"Supabase note upsert failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[Supabase] {message}");
            SyncStatusChanged?.Invoke(message);
            return false;
        }
    }

    private async Task<bool> TryUpsertNoteItemsToSupabaseAsync(Note note)
    {
        try
        {
            var remoteItemIds = await GetRemoteNoteItemIdsAsync(note.Id);
            var localItemIds = new HashSet<Guid>(note.Items.Select(i => i.Id));
            foreach (var remoteItemId in remoteItemIds)
            {
                if (!localItemIds.Contains(remoteItemId))
                    await DeleteAsync("note_items", remoteItemId);
            }

            var payload = new List<Dictionary<string, object?>>();
            for (var i = 0; i < note.Items.Count; i++)
            {
                var item = note.Items[i];
                payload.Add(new Dictionary<string, object?>
                {
                    ["id"] = item.Id,
                    ["note_id"] = note.Id,
                    ["text"] = item.Text ?? string.Empty,
                    ["is_completed"] = item.IsCompleted,
                    ["is_heading"] = item.IsHeading,
                    ["is_important"] = item.IsImportant,
                    ["text_attachment"] = item.TextAttachment ?? string.Empty,
                    ["due_date"] = item.DueDate?.ToString("O"),
                    ["is_alarm_dismissed"] = item.IsAlarmDismissed,
                    ["snooze_until"] = item.SnoozeUntil?.ToString("O"),
                    ["created_at_utc"] = item.CreatedAtUtc.ToString("O"),
                    ["updated_at_utc"] = item.UpdatedAtUtc.ToString("O"),
                    ["deleted_at_utc"] = item.DeletedAtUtc?.ToString("O"),
                    ["position"] = i
                });
            }

            if (payload.Count > 0)
                await PostUpsertAsync("note_items", payload);
            return true;
        }
        catch (Exception ex)
        {
            var message = $"Supabase item upsert failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[Supabase] {message}");
            SyncStatusChanged?.Invoke(message);
            return false;
        }
    }

    private async Task<List<Guid>> GetRemoteNoteItemIdsAsync(Guid noteId)
    {
        var supabaseUrl = _settingsService.GetSupabaseUrl();
        var supabaseKey = _settingsService.GetSupabaseApiKey();
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{supabaseUrl.TrimEnd('/')}/rest/v1/note_items?select=id&note_id=eq.{noteId}");
        request.Headers.TryAddWithoutValidation("apikey", supabaseKey);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {supabaseKey}");

        var response = await HttpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync();
        var rows = JsonSerializer.Deserialize<List<SupabaseIdRow>>(json) ?? new List<SupabaseIdRow>();
        var ids = new List<Guid>(rows.Count);
        foreach (var row in rows)
        {
            if (row.Id != Guid.Empty)
                ids.Add(row.Id);
        }

        return ids;
    }

    private sealed class SupabaseIdRow
    {
        [JsonPropertyName("id")]
        public Guid Id { get; set; }
    }

    private List<Guid> LoadStoredOrder()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT note_id FROM note_order WHERE note_id IN (SELECT id FROM notes) ORDER BY sort_order;";
        using var reader = command.ExecuteReader();
        var ids = new List<Guid>();
        while (reader.Read())
        {
            if (Guid.TryParse(reader.GetString(0), out var id))
                ids.Add(id);
        }
        return ids;
    }

    private async Task TryUpsertNoteOrderToSupabaseAsync()
    {
        if (!IsSupabaseDevSyncEnabled()) return;

        // One at a time, each sending the order as stored now, so two quick moves can't arrive swapped.
        await _uploadGate.WaitAsync();
        try
        {
            if (GetPendingVersion(PendingOrder, Guid.Empty) is not { } version) return;
            var noteIds = LoadStoredOrder();
            var payload = new List<Dictionary<string, object?>>();
            for (var i = 0; i < noteIds.Count; i++)
            {
                payload.Add(new Dictionary<string, object?>
                {
                    ["id"] = noteIds[i],
                    ["note_id"] = noteIds[i],
                    ["sort_order"] = i
                });
            }

            if (payload.Count > 0)
                await PostUpsertAsync("note_order", payload);
            ClearPending(PendingOrder, Guid.Empty, version);
        }
        catch (Exception ex)
        {
            var message = $"Supabase order upsert failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[Supabase] {message}");
            SyncStatusChanged?.Invoke(message);
        }
        finally
        {
            _uploadGate.Release();
        }
    }

    private async Task TryDeleteNoteFromSupabaseAsync(Guid id)
    {
        if (!IsSupabaseDevSyncEnabled()) return;

        await _uploadGate.WaitAsync(); // after any upload of this note that is still running
        try
        {
            if (GetPendingVersion(PendingDelete, id) is not { } version) return;
            try
            {
                await DeleteAsync("notes", id, requireRow: true);
            }
            catch (InvalidOperationException)
            {
                // No row was deleted: fine if it is already gone, a real failure if it is still there.
                if (await ExistsInSupabaseAsync("notes", id)) throw;
            }
            ClearPending(PendingDelete, id, version);
        }
        catch (Exception ex)
        {
            var message = $"Supabase delete failed: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[Supabase] {message}");
            SyncStatusChanged?.Invoke(message);
        }
        finally
        {
            _uploadGate.Release();
        }
    }

    private async Task<bool> ExistsInSupabaseAsync(string table, Guid id)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{_settingsService.GetSupabaseUrl().TrimEnd('/')}/rest/v1/{table}?select=id&id=eq.{id}");
        var key = _settingsService.GetSupabaseApiKey();
        request.Headers.TryAddWithoutValidation("apikey", key);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        var response = await HttpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).Trim() != "[]";
    }

    private async Task PostUpsertAsync(string table, object payload, bool keepExisting = false)
    {
        var supabaseUrl = _settingsService.GetSupabaseUrl();
        var supabaseKey = _settingsService.GetSupabaseApiKey();
        var request = new HttpRequestMessage(HttpMethod.Post, $"{supabaseUrl.TrimEnd('/')}/rest/v1/{table}");
        request.Headers.TryAddWithoutValidation("apikey", supabaseKey);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {supabaseKey}");
        request.Headers.TryAddWithoutValidation("Prefer",
            keepExisting ? "resolution=ignore-duplicates" : "resolution=merge-duplicates");
        var json = JsonSerializer.Serialize(payload);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await HttpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();
        SyncStatusChanged?.Invoke($"Supabase upsert OK ({table}).");
    }

    private async Task DeleteAsync(string table, Guid id, bool requireRow = false)
    {
        var supabaseUrl = _settingsService.GetSupabaseUrl();
        var supabaseKey = _settingsService.GetSupabaseApiKey();
        var request = new HttpRequestMessage(HttpMethod.Delete, $"{supabaseUrl.TrimEnd('/')}/rest/v1/{table}?id=eq.{id}");
        request.Headers.TryAddWithoutValidation("apikey", supabaseKey);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {supabaseKey}");
        if (requireRow)
            request.Headers.TryAddWithoutValidation("Prefer", "return=representation");

        var response = await HttpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();

        if (requireRow)
        {
            var body = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrWhiteSpace(body) || body.Trim() == "[]")
                throw new InvalidOperationException($"Supabase delete affected 0 rows in '{table}' for id={id}.");
        }

        SyncStatusChanged?.Invoke($"Supabase delete OK ({table}).");
    }

    private async Task LogPersistedTitleAsync(Guid id)
    {
        try
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT title FROM notes WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id.ToString());
            var result = await command.ExecuteScalarAsync();
            Console.WriteLine($"[Storage] Persisted title for {id}: '{result}'");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Storage] Persisted title read failed: {ex.Message}");
        }
    }
}

/// <summary>Local changes the sync server hasn't confirmed yet.</summary>
public sealed record PendingChanges(IReadOnlySet<Guid> Notes, IReadOnlySet<Guid> Deletes, bool Order)
{
    public bool Any => Notes.Count > 0 || Deletes.Count > 0 || Order;
}

public record NoteLockAcquireResult(
    bool Acquired,
    bool TakeoverRequested,
    string? OwnerDeviceId,
    string? OwnerDeviceName);

public class NoteLockInfo
{
    public Guid NoteId { get; set; }
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public DateTime LastHeartbeatUtc { get; set; }
    public string? TakeoverRequestedByDeviceId { get; set; }
    public string? TakeoverRequestedByDeviceName { get; set; }
    public DateTime? TakeoverRequestedUtc { get; set; }
}
