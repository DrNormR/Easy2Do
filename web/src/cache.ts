// Local copies kept in this browser: the last known notes (so the app opens
// without a connection) and the outbox of changes not yet sent to Supabase.
// Both are keyed by the Supabase URL, so switching projects never mixes data.
import type { Note, TodoItem } from "./types";

export interface Outbox {
  /** noteId → edit counter; the note (and its items) must be upserted. */
  dirty: Record<string, number>;
  /** Notes created here that Supabase has never seen. */
  newNotes: string[];
  deletedItems: string[];
  deletedNotes: string[];
  /** The note order must be re-sent. */
  order: boolean;
}

export const emptyOutbox = (): Outbox => ({ dirty: {}, newNotes: [], deletedItems: [], deletedNotes: [], order: false });

export function outboxSize(o: Outbox): number {
  return Object.keys(o.dirty).length + o.deletedItems.length + o.deletedNotes.length + (o.order ? 1 : 0);
}

// ---- notes <-> plain JSON (also the backup file format) ----

const d = (v: unknown): Date | null => {
  if (typeof v !== "string" || !v) return null;
  const x = new Date(v);
  return isNaN(x.getTime()) ? null : x;
};

export function notesToJson(notes: Note[]): unknown[] {
  // Dates become ISO strings through JSON.stringify's Date.toJSON.
  return JSON.parse(JSON.stringify(notes));
}

/** Rebuilds notes from JSON, skipping anything malformed. Throws if it isn't a list at all. */
export function notesFromJson(raw: unknown): Note[] {
  if (!Array.isArray(raw)) throw new Error("Expected a list of notes.");
  const out: Note[] = [];
  for (const n of raw as Record<string, unknown>[]) {
    if (!n || typeof n.id !== "string" || !Array.isArray(n.items)) continue;
    const items: TodoItem[] = (n.items as Record<string, unknown>[])
      .filter((i) => i && typeof i.id === "string")
      .map((i) => ({
        id: i.id as string,
        text: String(i.text ?? ""),
        isCompleted: i.isCompleted === true,
        isHeading: i.isHeading === true,
        isImportant: i.isImportant === true,
        textAttachment: String(i.textAttachment ?? ""),
        dueDate: d(i.dueDate),
        isAlarmDismissed: i.isAlarmDismissed === true,
        snoozeUntil: d(i.snoozeUntil),
        createdAtUtc: d(i.createdAtUtc) ?? new Date(),
        updatedAtUtc: d(i.updatedAtUtc) ?? new Date(),
      }));
    const num = (v: unknown, f: number) => (typeof v === "number" && isFinite(v) ? v : f);
    out.push({
      id: n.id,
      title: String(n.title ?? ""),
      color: typeof n.color === "string" ? n.color : "#FFFFE680",
      createdDate: d(n.createdDate) ?? new Date(),
      modifiedDate: d(n.modifiedDate) ?? new Date(),
      isPinned: n.isPinned === true,
      windowX: num(n.windowX, 0),
      windowY: num(n.windowY, 0),
      windowWidth: num(n.windowWidth, 320),
      windowHeight: num(n.windowHeight, 420),
      items,
    });
  }
  return out;
}

// ---- localStorage ----

const key = (kind: string, url: string) => `easy2do.${kind}:${url.trim().replace(/\/+$/, "")}`;

function read<T>(k: string): T | null {
  try {
    const raw = localStorage.getItem(k);
    return raw ? (JSON.parse(raw) as T) : null;
  } catch {
    return null;
  }
}

function write(k: string, value: unknown) {
  try {
    localStorage.setItem(k, JSON.stringify(value));
  } catch (e) {
    // Storage full or blocked (private mode): the app still works online.
    console.warn("[Easy2Do] couldn't save local copy", e);
  }
}

export function loadCachedNotes(url: string): Note[] | null {
  const raw = read<unknown[]>(key("notes", url));
  if (!raw) return null;
  try {
    return notesFromJson(raw);
  } catch {
    return null;
  }
}

export const saveCachedNotes = (url: string, notes: Note[]) => write(key("notes", url), notesToJson(notes));

export function loadOutbox(url: string): Outbox {
  return { ...emptyOutbox(), ...(read<Partial<Outbox>>(key("outbox", url)) ?? {}) };
}

export const saveOutbox = (url: string, o: Outbox) => write(key("outbox", url), o);
