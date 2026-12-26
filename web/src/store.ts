import { Api } from "./api";
import type { Note, TodoItem } from "./types";
import { randomNoteColor } from "./types";
import type { Settings } from "./settings";
import {
  type Outbox,
  loadCachedNotes,
  loadOutbox,
  outboxSize,
  saveCachedNotes,
  saveOutbox,
} from "./cache";

const SAVE_DELAY_MS = 700;
export const REFRESH_INTERVAL_MS = 30_000;

export type SyncState = "idle" | "loading" | "saving" | "offline" | "error";

/** fetch() rejects with a TypeError when there's no connection; HTTP errors come back as plain Errors. */
const isNetworkError = (e: unknown) => e instanceof TypeError || !navigator.onLine;

/**
 * Holds the notes in memory, keeps a copy in this browser, and sends changes to
 * Supabase through an outbox. Every edit lands locally first (memory + storage),
 * so it survives a dropped connection or a closed tab; sync() sends the outbox
 * whenever there's a connection. Every save bumps the note's modified_date,
 * because the desktop app only pulls a note when the remote copy is newer.
 */
export class Store {
  notes: Note[] = [];
  syncState: SyncState = "idle";
  lastError = "";
  lastSynced: Date | null = null;
  /** True when notes came from this browser's saved copy rather than the server. */
  readonly startedFromCache: boolean;

  private api: Api;
  private url: string;
  private outbox: Outbox;
  private timer = 0;
  private syncing: Promise<void> | null = null;
  private again = false;
  private listeners = new Set<() => void>();

  constructor(settings: Settings) {
    this.api = new Api(settings);
    this.url = settings.supabaseUrl;
    this.outbox = loadOutbox(this.url);
    const cached = loadCachedNotes(this.url);
    this.notes = cached ?? [];
    this.startedFromCache = !!cached;
  }

  subscribe(fn: () => void): () => void {
    this.listeners.add(fn);
    return () => this.listeners.delete(fn);
  }

  private emit() {
    for (const fn of this.listeners) fn();
  }

  /** Changes waiting to be sent. */
  get pendingCount() {
    return outboxSize(this.outbox);
  }

  get hasPendingWork() {
    return this.timer !== 0 || this.syncing !== null || this.pendingCount > 0;
  }

  getNote(id: string) {
    return this.notes.find((n) => n.id === id);
  }

  private persist() {
    saveOutbox(this.url, this.outbox);
    saveCachedNotes(this.url, this.notes);
  }

  // ---- talking to Supabase ----

  /** First load: show the saved copy at once, then send queued changes and pull. */
  async load(): Promise<void> {
    if (!this.startedFromCache) {
      this.syncState = "loading";
      this.emit();
    }
    await this.refresh(true);
  }

  /**
   * Sends anything queued, then pulls. Like the desktop merge: take a remote note
   * if it is new or its modified_date is newer; drop local notes the server no
   * longer has. Skipped while edits are waiting, so a pull never overwrites typing.
   */
  async refresh(force = false): Promise<boolean> {
    if (!force && (this.timer || this.syncing)) return false;
    if (this.pendingCount) {
      await this.sync();
      if (this.pendingCount) return false; // still offline or failing
    }

    let remote: Note[];
    try {
      // Ask for ids and dates first; download the notes only if something differs.
      const index = await this.api.fetchIndex();
      const same =
        index.length === this.notes.length &&
        index.every((r, i) => {
          const local = this.notes[i];
          return local.id === r.id && r.modifiedDate.getTime() <= local.modifiedDate.getTime();
        });
      remote = same ? this.notes : await this.api.fetchAll();
    } catch (e) {
      this.setProblem(e);
      return false;
    }
    if (this.hasPendingWork) return false; // edited while we were fetching

    const localById = new Map(this.notes.map((n) => [n.id, n]));
    let changed = remote.length !== this.notes.length;
    const merged = remote.map((r) => {
      const local = localById.get(r.id);
      if (!local || r.modifiedDate.getTime() > local.modifiedDate.getTime()) {
        changed = true;
        return r;
      }
      return local;
    });
    if (!changed) changed = merged.some((n, i) => this.notes[i]?.id !== n.id);

    this.lastSynced = new Date();
    if (this.syncState !== "idle") {
      this.syncState = "idle";
      this.lastError = "";
      changed = true;
    }
    if (changed) {
      this.notes = merged;
      saveCachedNotes(this.url, this.notes);
      this.emit();
    }
    return changed;
  }

  private setProblem(e: unknown) {
    if (isNetworkError(e)) {
      this.syncState = "offline";
      this.lastError = "";
    } else {
      this.syncState = "error";
      this.lastError = e instanceof Error ? e.message : String(e);
      console.error("[Easy2Do]", e);
    }
    this.emit();
  }

  private schedule(delay = SAVE_DELAY_MS) {
    if (this.timer) clearTimeout(this.timer);
    this.timer = window.setTimeout(() => {
      this.timer = 0;
      void this.sync();
    }, delay);
  }

  /** Sends queued changes now (also used when the page is being hidden). */
  flushAll(): Promise<void> {
    if (this.timer) {
      clearTimeout(this.timer);
      this.timer = 0;
    }
    return this.sync();
  }

  /** Sends the outbox. One run at a time; a change made mid-run triggers another pass. */
  sync(): Promise<void> {
    if (this.syncing) {
      this.again = true;
      return this.syncing;
    }
    this.syncing = (async () => {
      do {
        this.again = false;
        if (!(await this.pushOnce())) break;
      } while (this.again);
    })().finally(() => {
      this.syncing = null;
      this.emit();
    });
    return this.syncing;
  }

  private async pushOnce(): Promise<boolean> {
    const o = this.outbox;
    if (!outboxSize(o)) return true;
    this.syncState = "saving";
    this.emit();
    try {
      // Deletes first, so a queued save can never bring a deleted item back.
      for (const id of [...o.deletedItems]) {
        await this.api.deleteItem(id);
        o.deletedItems = o.deletedItems.filter((x) => x !== id);
        saveOutbox(this.url, o);
      }
      for (const id of [...o.deletedNotes]) {
        await this.api.deleteNote(id);
        o.deletedNotes = o.deletedNotes.filter((x) => x !== id);
        saveOutbox(this.url, o);
      }
      for (const [id, version] of Object.entries(o.dirty)) {
        const note = this.getNote(id);
        if (note) await this.api.saveNote(note);
        // Only clear it if nobody edited the note while it was being sent.
        if (o.dirty[id] === version) delete o.dirty[id];
        o.newNotes = o.newNotes.filter((x) => x !== id);
        saveOutbox(this.url, o);
      }
      // After the notes, because note_order rows point at notes.
      if (o.order) {
        o.order = false;
        try {
          await this.api.saveOrder(this.notes.map((n) => n.id));
        } catch (e) {
          o.order = true;
          throw e;
        }
        saveOutbox(this.url, o);
      }
      this.syncState = "idle";
      this.lastError = "";
      this.lastSynced = new Date();
      return true;
    } catch (e) {
      saveOutbox(this.url, o);
      this.setProblem(e);
      return false;
    }
  }

  // ---- note-level operations (all local first, then queued) ----

  private markDirty(noteId: string) {
    this.outbox.dirty[noteId] = (this.outbox.dirty[noteId] ?? 0) + 1;
  }

  /** Call after mutating a note in place. Re-renders now, saves shortly. */
  touch(note: Note) {
    note.modifiedDate = new Date();
    this.markDirty(note.id);
    this.persist();
    this.emit();
    this.schedule();
  }

  private queueOrder() {
    this.outbox.order = true;
    this.persist();
    this.emit();
    this.schedule();
  }

  createNote(): Note {
    const now = new Date();
    const note: Note = {
      id: crypto.randomUUID(),
      title: "New Note",
      color: randomNoteColor(this.notes[0]?.color),
      createdDate: now,
      modifiedDate: now,
      isPinned: false,
      windowX: 0,
      windowY: 0,
      windowWidth: 320,
      windowHeight: 420,
      items: [],
    };
    this.notes.unshift(note);
    this.outbox.newNotes.push(note.id);
    this.markDirty(note.id);
    this.queueOrder();
    return note;
  }

  async duplicateNote(source: Note): Promise<Note> {
    const now = new Date();
    const copy: Note = {
      ...source,
      id: crypto.randomUUID(),
      title: `${source.title} (Copy)`,
      createdDate: now,
      modifiedDate: now,
      items: source.items.map((i) => ({ ...i, id: crypto.randomUUID(), createdAtUtc: now, updatedAtUtc: now })),
    };
    this.notes.splice(this.notes.indexOf(source) + 1, 0, copy);
    this.outbox.newNotes.push(copy.id);
    this.markDirty(copy.id);
    this.queueOrder();
    return copy;
  }

  /** Removes the note at once; returns where it was, for undo. */
  deleteNote(note: Note): number {
    const at = this.notes.indexOf(note);
    if (at < 0) return -1;
    this.notes.splice(at, 1);
    const o = this.outbox;
    delete o.dirty[note.id];
    if (o.newNotes.includes(note.id)) {
      o.newNotes = o.newNotes.filter((x) => x !== note.id); // never reached the server
    } else if (!o.deletedNotes.includes(note.id)) {
      o.deletedNotes.push(note.id);
    }
    this.queueOrder();
    return at;
  }

  /** Undo for deleteNote: puts it back and re-saves it (recreating it if the delete already went out). */
  restoreNote(note: Note, index: number) {
    if (this.getNote(note.id)) return;
    this.notes.splice(Math.min(Math.max(index, 0), this.notes.length), 0, note);
    this.outbox.deletedNotes = this.outbox.deletedNotes.filter((x) => x !== note.id);
    note.modifiedDate = new Date();
    this.markDirty(note.id);
    this.queueOrder();
  }

  async moveNote(fromIndex: number, toIndex: number) {
    if (fromIndex === toIndex) return;
    const [n] = this.notes.splice(fromIndex, 1);
    this.notes.splice(toIndex, 0, n);
    this.queueOrder();
  }

  /** Restore from a backup: notes with the same id are replaced, the rest are added at the end. */
  importNotes(incoming: Note[]): { added: number; replaced: number } {
    let added = 0;
    let replaced = 0;
    for (const n of incoming) {
      n.modifiedDate = new Date(); // so other devices take the restored copy
      const i = this.notes.findIndex((x) => x.id === n.id);
      if (i >= 0) {
        // Items added since the backup would come back from the server on the next pull.
        const keep = new Set(n.items.map((x) => x.id));
        for (const old of this.notes[i].items) {
          if (!keep.has(old.id) && !this.outbox.deletedItems.includes(old.id)) this.outbox.deletedItems.push(old.id);
        }
        this.notes[i] = n;
        replaced++;
      } else {
        this.notes.push(n);
        added++;
      }
      this.outbox.deletedNotes = this.outbox.deletedNotes.filter((x) => x !== n.id);
      this.markDirty(n.id);
    }
    this.queueOrder();
    return { added, replaced };
  }

  // ---- item-level operations ----

  addItem(note: Note, text: string, index = note.items.length): TodoItem {
    const now = new Date();
    const item: TodoItem = {
      id: crypto.randomUUID(),
      text,
      isCompleted: false,
      isHeading: false,
      isImportant: false,
      textAttachment: "",
      dueDate: null,
      isAlarmDismissed: false,
      snoozeUntil: null,
      createdAtUtc: now,
      updatedAtUtc: now,
    };
    note.items.splice(index, 0, item);
    this.touch(note);
    return item;
  }

  updateItem(note: Note, item: TodoItem, patch: Partial<TodoItem>) {
    Object.assign(item, patch, { updatedAtUtc: new Date() });
    this.touch(note);
  }

  /**
   * Removes items at once and queues their remote delete, which runs before any
   * save (the desktop fix for "deleted items come back"). Returns what undo needs.
   */
  deleteItems(note: Note, items: TodoItem[]): { item: TodoItem; index: number }[] {
    const removed = items
      .map((item) => ({ item, index: note.items.indexOf(item) }))
      .filter((r) => r.index >= 0)
      .sort((a, b) => a.index - b.index);
    const ids = new Set(removed.map((r) => r.item.id));
    note.items = note.items.filter((i) => !ids.has(i.id));
    for (const id of ids) if (!this.outbox.deletedItems.includes(id)) this.outbox.deletedItems.push(id);
    this.touch(note);
    return removed;
  }

  /** Undo for deleteItems. Re-saving the note re-creates any item whose delete already went out. */
  restoreItems(note: Note, removed: { item: TodoItem; index: number }[]) {
    if (!this.getNote(note.id)) return;
    for (const { item, index } of removed) {
      if (note.items.some((i) => i.id === item.id)) continue;
      note.items.splice(Math.min(index, note.items.length), 0, item);
      this.outbox.deletedItems = this.outbox.deletedItems.filter((x) => x !== item.id);
    }
    this.touch(note);
  }

  moveItem(note: Note, fromIndex: number, toIndex: number) {
    if (fromIndex === toIndex) return;
    const [it] = note.items.splice(fromIndex, 1);
    note.items.splice(toIndex, 0, it);
    this.touch(note);
  }
}
