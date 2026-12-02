import "./style.css";
import { h, formatDate, formatDue, toLocalInput, autoGrow } from "./dom";
import { Store, REFRESH_INTERVAL_MS } from "./store";
import { loadSettings, saveSettings, isConfigured, type Settings } from "./settings";
import { Api } from "./api";
import { renderMarkdown } from "./markdown";
import { touchReorder } from "./touchdrag";
import { notesFromJson, notesToJson } from "./cache";
import { NOTE_COLORS, cssColor, type Note, type TodoItem } from "./types";

const app = document.getElementById("app")!;
let settings = loadSettings();
let store: Store | null = null;
let refreshTimer = 0;

// ---------- routing ----------

function currentNoteId(): string | null {
  const m = location.hash.match(/^#\/note\/([\w-]+)/);
  return m ? m[1] : null;
}

let renderedRoute = "";

/** Renders the new route immediately, so focus can be set right after. */
function openNote(id: string | null) {
  location.hash = id ? `#/note/${id}` : "#/";
  render();
}

window.addEventListener("hashchange", () => {
  if (location.hash !== renderedRoute) render();
});

// ---------- shell ----------

const statusEl = h("span", { class: "status" });

function renderStatus() {
  if (!store) {
    statusEl.textContent = "";
    return;
  }
  const s = store.syncState;
  const waiting = store.pendingCount;
  statusEl.className = `status ${s}`;
  statusEl.title =
    s === "offline"
      ? "No connection. Changes are saved on this device and sent when you're back online."
      : store.lastError || "";
  statusEl.textContent =
    s === "loading"
      ? "Loading…"
      : s === "saving"
        ? "Saving…"
        : s === "offline"
          ? waiting
            ? `Offline · ${waiting} change${waiting === 1 ? "" : "s"} waiting`
            : "Offline"
          : s === "error"
            ? "Sync error"
            : store.lastSynced
              ? `Synced ${formatDate(store.lastSynced)}`
              : "";
}

const header = h(
  "header",
  { class: "topbar" },
  h("a", { class: "brand", href: "#/" }, h("img", { src: "/icon.png", alt: "" }), "Easy2Do"),
  statusEl,
  h("span", { class: "spacer" }),
  h("button", { class: "ghost", title: "Refresh notes", onclick: () => void manualRefresh() }, "⟳"),
  h("button", { class: "ghost", title: "Settings", onclick: () => openSettings() }, "⚙"),
);

const body = h("main", { class: "layout" });
const toastHost = h("div", { class: "toast-host" });
const trayEl = h("div", { class: "alarm-tray" });
app.append(header, body, h("div", { class: "bottom-stack" }, toastHost, trayEl));

// ---------- undo bar ----------

const UNDO_MS = 7000;
let toastTimer = 0;

/** Shows "message · Undo" at the bottom for a few seconds. A newer toast replaces it (its delete stands). */
function showUndo(message: string, undo: () => void) {
  clearTimeout(toastTimer);
  const close = () => {
    clearTimeout(toastTimer);
    toastHost.replaceChildren();
  };
  toastHost.replaceChildren(
    h(
      "div",
      { class: "toast", role: "status" },
      h("span", {}, message),
      h(
        "button",
        {
          class: "toast-undo",
          onclick: () => {
            close();
            undo();
          },
        },
        "Undo",
      ),
      h("button", { class: "ghost toast-close", title: "Dismiss", onclick: close }, "✕"),
    ),
  );
  toastTimer = window.setTimeout(close, UNDO_MS);
}

// ---------- render ----------

function render() {
  renderStatus();
  renderedRoute = location.hash;
  updateFooter = null;
  body.replaceChildren();
  if (!isConfigured(settings) || !store) {
    body.append(welcome());
    return;
  }
  const noteId = currentNoteId();
  const note = noteId ? store.getNote(noteId) : undefined;
  body.classList.toggle("has-note", !!note);
  sidebarEl = renderList(note?.id ?? null);
  body.append(sidebarEl, note ? renderNote(note) : emptyDetail());
}

let sidebarEl: HTMLElement | null = null;
let updateFooter: (() => void) | null = null;

/** Cheap refresh after every edit: status, note cards and note footer — never the field being typed in. */
function refreshChrome() {
  renderStatus();
  if (!store || !sidebarEl?.isConnected) return;
  refreshList();
  updateFooter?.();
}

function welcome() {
  return h(
    "section",
    { class: "welcome" },
    h("h1", {}, "Welcome to Easy2Do"),
    h(
      "p",
      {},
      "Connect to the same Supabase project your desktop app syncs with, and your notes will show up here.",
    ),
    h("button", { class: "primary", onclick: () => openSettings() }, "Connect"),
  );
}

function emptyDetail() {
  return h(
    "section",
    { class: "detail empty" },
    h("p", {}, store && store.notes.length ? "Pick a note, or create a new one." : "No notes yet."),
  );
}

// ---------- search ----------

let searchQuery = "";

/** Lower-cased words of the search box; every word must appear somewhere in a note. */
function searchWords(): string[] {
  return searchQuery.toLowerCase().split(/\s+/).filter(Boolean);
}

const itemHaystack = (i: TodoItem) => `${i.text}\n${i.textAttachment}`.toLowerCase();

function noteMatches(note: Note, words: string[]) {
  const all = `${note.title}\n${note.items.map(itemHaystack).join("\n")}`.toLowerCase();
  return words.every((w) => all.includes(w));
}

function itemMatches(item: TodoItem, words: string[]) {
  const text = itemHaystack(item);
  return words.length > 0 && words.some((w) => text.includes(w));
}

/** The first item that matches, shown under the card so you can see why the note matched. */
function matchSnippet(note: Note, words: string[]): string | null {
  if (words.every((w) => note.title.toLowerCase().includes(w))) return null;
  const hit = note.items.find((i) => itemMatches(i, words));
  if (!hit) return null;
  const inText = words.some((w) => hit.text.toLowerCase().includes(w));
  return inText ? hit.text : `${hit.text || "item"} · 📎 ${hit.textAttachment.replace(/\s+/g, " ").slice(0, 80)}`;
}

const searchInput = h("input", {
  class: "search",
  type: "search",
  placeholder: "Search notes…",
  enterkeyhint: "search",
  "aria-label": "Search notes",
  oninput: () => {
    searchQuery = searchInput.value;
    refreshList();
    highlightOpenNote();
  },
  onkeydown: (e: KeyboardEvent) => {
    if (e.key === "Escape" && searchInput.value) {
      e.preventDefault();
      searchInput.value = "";
      searchInput.dispatchEvent(new Event("input"));
    }
  },
});

/** Marks the open note's items that match the search, without re-rendering anything. */
function highlightOpenNote() {
  const note = store && currentNoteId() ? store.getNote(currentNoteId()!) : undefined;
  if (!note) return;
  const words = searchWords();
  for (const item of note.items) {
    document.querySelector(`.item[data-id="${item.id}"]`)?.classList.toggle("match", itemMatches(item, words));
  }
}

// ---------- notes list ----------

let dragNoteIndex = -1;
let listHost: HTMLElement | null = null;

function renderList(activeId: string | null) {
  const s = store!;
  listHost = h("div", { class: "note-list-host" });
  fillList(listHost, activeId);
  return h(
    "section",
    { class: "sidebar" },
    h(
      "div",
      { class: "sidebar-actions" },
      h(
        "button",
        {
          class: "primary",
          onclick: () => {
            if (searchInput.value) {
              searchInput.value = "";
              searchQuery = "";
            }
            const n = s.createNote();
            openNote(n.id);
            const t = document.querySelector<HTMLInputElement>(".note-title");
            t?.focus();
            t?.select();
          },
        },
        "+ New Note",
      ),
      s.notes.length || searchQuery ? searchInput : null,
    ),
    listHost,
  );
}

/** Rebuilds just the cards, leaving the search box (and its focus) alone. */
function refreshList() {
  if (!listHost?.isConnected || !sidebarEl) return;
  const scroll = sidebarEl.scrollTop;
  fillList(listHost, currentNoteId());
  sidebarEl.scrollTop = scroll;
}

function fillList(host: HTMLElement, activeId: string | null) {
  const s = store!;
  const words = searchWords();
  const searching = words.length > 0;
  const shown = searching ? s.notes.filter((n) => noteMatches(n, words)) : s.notes;

  if (!s.notes.length) {
    host.replaceChildren(h("p", { class: "muted pad" }, "No notes yet."));
    return;
  }
  if (searching && !shown.length) {
    host.replaceChildren(h("p", { class: "muted pad" }, `No notes match “${searchQuery.trim()}”.`));
    return;
  }

  const list = h("ul", { class: "note-list" });
  shown.forEach((note, index) => {
    const open = note.items.filter((i) => !i.isCompleted && !i.isHeading).length;
    const total = note.items.filter((i) => !i.isHeading).length;
    const snippet = searching ? matchSnippet(note, words) : null;
    const li = h(
      "li",
      {
        // Reordering is off while searching: positions in a filtered list aren't real positions.
        class: `note-card${note.id === activeId ? " active" : ""}`,
        draggable: searching ? "false" : "true",
        tabindex: "0",
        onclick: () => openNote(note.id),
        onkeydown: (e: KeyboardEvent) => {
          if (e.key === "Enter") openNote(note.id);
        },
        ondragstart: (e: DragEvent) => {
          dragNoteIndex = index;
          e.dataTransfer?.setData("text/plain", note.id);
        },
        ondragover: (e: DragEvent) => {
          if (dragNoteIndex >= 0) e.preventDefault();
        },
        ondrop: (e: DragEvent) => {
          e.preventDefault();
          if (dragNoteIndex >= 0 && !searching) void s.moveNote(dragNoteIndex, index).then(render);
          dragNoteIndex = -1;
        },
      },
      h("div", { class: "note-card-title" }, note.isPinned ? "📌 " : "", note.title || "Untitled"),
      snippet ? h("div", { class: "note-card-snippet" }, "↳ ", snippet) : null,
      h(
        "div",
        { class: "note-card-meta" },
        total ? `${open} of ${total} left` : "Empty",
        " · ",
        formatDate(note.modifiedDate),
      ),
    );
    li.style.setProperty("--note", cssColor(note.color));
    if (!searching) {
      // Touch screens: drag this handle to reorder (mouse users drag the whole card).
      const grip = h("span", { class: "note-handle", title: "Drag to reorder", "aria-hidden": "true" }, "⋮⋮");
      touchReorder(grip, (from, to) => void s.moveNote(from, to).then(render));
      li.append(grip);
    }
    list.append(li);
  });

  const children: Node[] = [];
  if (searching) {
    children.push(h("p", { class: "muted small search-count" }, `${shown.length} of ${s.notes.length} notes`));
  }
  children.push(list);
  host.replaceChildren(...children);
}

// ---------- note detail ----------

let dragItemIndex = -1;

function renderNote(note: Note) {
  const s = store!;
  const itemsEl = h("ul", { class: "items" });

  const rerenderItems = (focusId?: string) => {
    itemsEl.replaceChildren(...note.items.map((it, i) => renderItem(note, it, i, rerenderItems)));
    // Measure after the panel is attached to the page, or scrollHeight is 0.
    requestAnimationFrame(() => {
      itemsEl.querySelectorAll("textarea").forEach((t) => autoGrow(t));
      if (focusId) itemsEl.querySelector<HTMLTextAreaElement>(`[data-id="${focusId}"] textarea`)?.focus();
    });
  };

  const title = h("input", {
    class: "note-title",
    value: note.title,
    placeholder: "Note title…",
    oninput: (e: Event) => {
      note.title = (e.target as HTMLInputElement).value;
      s.touch(note);
    },
  });

  const isCustom = !NOTE_COLORS.some((c) => c.value.toUpperCase() === note.color.toUpperCase());
  const colorMenu = h(
    "div",
    { class: "color-menu", hidden: true },
    ...NOTE_COLORS.map((c) =>
      h("button", {
        class: `swatch${c.value.toUpperCase() === note.color.toUpperCase() ? " selected" : ""}`,
        title: c.name,
        style: { background: cssColor(c.value) },
        onclick: () => {
          note.color = c.value;
          s.touch(note);
          render();
        },
      }),
    ),
    h(
      "button",
      {
        class: `swatch custom${isCustom ? " selected" : ""}`,
        title: isCustom ? `Custom color (${note.color})` : "Custom color…",
        style: isCustom ? { background: cssColor(note.color) } : {},
        onclick: () => pickCustomColor(note),
      },
      isCustom ? "" : "+",
    ),
  );

  const newItem = h("input", {
    class: "new-item",
    placeholder: "Add new item…",
    enterkeyhint: "enter",
    onkeydown: (e: KeyboardEvent) => {
      if (e.key !== "Enter") return;
      const text = newItem.value.trim();
      if (!text) return;
      s.addItem(note, text);
      newItem.value = "";
      rerenderItems();
    },
  });

  const footerText = h("span");
  const clearBtn = h(
    "button",
    {
      class: "link",
      onclick: () => {
        const removed = s.deleteItems(note, note.items.filter((i) => i.isCompleted));
        rerenderItems();
        showUndo(`Cleared ${removed.length} completed item${removed.length === 1 ? "" : "s"}`, () => {
          s.restoreItems(note, removed);
          if (currentNoteId() === note.id) render();
        });
      },
    },
    "Clear completed",
  );
  updateFooter = () => {
    const done = note.items.filter((i) => i.isCompleted).length;
    footerText.textContent = `${done}/${note.items.length} done · edited ${formatDate(note.modifiedDate)}`;
    clearBtn.hidden = done === 0;
  };
  updateFooter();

  const panel = h(
    "section",
    { class: "detail" },
    h(
      "div",
      { class: "note", style: { background: cssColor(note.color) } },
      h(
        "div",
        { class: "note-toolbar" },
        h("button", { class: "ghost back", title: "Back to notes", onclick: () => openNote(null) }, "←"),
        title,
        h(
          "button",
          {
            class: `ghost${note.isPinned ? " on" : ""}`,
            title: note.isPinned ? "Unpin" : "Pin to top of desktop",
            onclick: () => {
              note.isPinned = !note.isPinned;
              s.touch(note);
              render();
            },
          },
          "📌",
        ),
        h(
          "button",
          { class: "ghost", title: "Color", onclick: () => (colorMenu.hidden = !colorMenu.hidden) },
          "🎨",
        ),
        h(
          "button",
          {
            class: "ghost",
            title: "Duplicate note",
            onclick: async () => openNote((await s.duplicateNote(note)).id),
          },
          "⧉",
        ),
        h(
          "button",
          {
            class: "ghost danger",
            title: "Delete note",
            onclick: () => {
              const at = s.deleteNote(note);
              openNote(null);
              showUndo(`Deleted “${note.title || "Untitled"}”`, () => {
                s.restoreNote(note, at);
                openNote(note.id);
              });
            },
          },
          "🗑",
        ),
      ),
      colorMenu,
      itemsEl,
      h(
        "div",
        { class: "add-row" },
        newItem,
        h(
          "button",
          {
            class: "add",
            title: "Add item",
            onclick: () => newItem.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter" })),
          },
          "+",
        ),
      ),
      h("div", { class: "note-footer" }, footerText, clearBtn),
    ),
  );
  rerenderItems();
  return panel;
}

function renderItem(note: Note, item: TodoItem, index: number, rerender: (focusId?: string) => void) {
  const s = store!;

  const text = h("textarea", {
    rows: 1,
    value: item.text,
    oninput: (e: Event) => {
      const t = e.target as HTMLTextAreaElement;
      autoGrow(t);
      s.updateItem(note, item, { text: t.value });
    },
    onkeydown: (e: KeyboardEvent) => {
      if (e.key === "Enter" && !e.shiftKey) {
        e.preventDefault();
        const added = s.addItem(note, "", index + 1);
        rerender(added.id);
      }
    },
  });

  const overdue =
    item.dueDate && !item.isCompleted && item.dueDate.getTime() <= Date.now() && !item.isAlarmDismissed;

  const itemHandle = h("span", {
    class: "handle",
    title: "Drag to reorder",
    draggable: "true",
    ondragstart: (e: DragEvent) => {
      dragItemIndex = index;
      e.dataTransfer?.setData("text/plain", item.id);
      e.dataTransfer?.setDragImage(row, 10, 10);
    },
  }, "⋮⋮");
  touchReorder(itemHandle, (from, to) => {
    s.moveItem(note, from, to);
    rerender();
  });

  const row = h(
    "li",
    {
      class: [
        "item",
        item.isCompleted && "done",
        item.isHeading && "heading",
        item.isImportant && "important",
        itemMatches(item, searchWords()) && "match",
      ]
        .filter(Boolean)
        .join(" "),
      "data-id": item.id,
      ondragover: (e: DragEvent) => {
        if (dragItemIndex >= 0) e.preventDefault();
      },
      ondrop: (e: DragEvent) => {
        e.preventDefault();
        if (dragItemIndex >= 0) {
          s.moveItem(note, dragItemIndex, index);
          rerender();
        }
        dragItemIndex = -1;
      },
    },
    itemHandle,
    item.isHeading
      ? h("span", { class: "check-spacer" })
      : h("input", {
          type: "checkbox",
          checked: item.isCompleted,
          onchange: (e: Event) => {
            s.updateItem(note, item, { isCompleted: (e.target as HTMLInputElement).checked });
            row.classList.toggle("done", item.isCompleted);
          },
        }),
    h(
      "div",
      { class: "item-body" },
      text,
      item.dueDate || item.textAttachment
        ? h(
            "div",
            { class: "item-meta" },
            item.dueDate
              ? h("span", { class: `due${overdue ? " overdue" : ""}` }, `📅 ${formatDue(item.dueDate)}`)
              : null,
            item.textAttachment
              ? h(
                  "button",
                  { class: "link", onclick: () => editAttachment(note, item, rerender) },
                  "📎 note",
                )
              : null,
          )
        : null,
    ),
    h(
      "div",
      { class: "item-actions" },
      h(
        "button",
        {
          class: `ghost${item.isImportant ? " on" : ""}`,
          title: "Important",
          onclick: () => {
            s.updateItem(note, item, { isImportant: !item.isImportant });
            rerender();
          },
        },
        "🚨",
      ),
      h(
        "button",
        {
          class: `ghost${item.isHeading ? " on" : ""}`,
          title: "Heading",
          onclick: () => {
            s.updateItem(note, item, { isHeading: !item.isHeading });
            rerender();
          },
        },
        "H",
      ),
      h(
        "button",
        { class: `ghost${item.dueDate ? " on" : ""}`, title: "Due date / alarm", onclick: () => editDue(note, item, rerender) },
        "📅",
      ),
      h(
        "button",
        {
          class: `ghost${item.textAttachment ? " on" : ""}`,
          title: "Text attachment",
          onclick: () => editAttachment(note, item, rerender),
        },
        "📎",
      ),
      h(
        "button",
        {
          class: "ghost danger",
          title: "Delete item",
          onclick: () => {
            const removed = s.deleteItems(note, [item]);
            rerender();
            showUndo(`Deleted “${(item.text || "item").slice(0, 40)}”`, () => {
              s.restoreItems(note, removed);
              if (currentNoteId() === note.id) render();
            });
          },
        },
        "✕",
      ),
    ),
    h(
      "button",
      { class: "ghost more", title: "More", onclick: () => row.classList.toggle("open") },
      "⋯",
    ),
  );
  return row;
}

// ---------- dialogs ----------

function dialog(
  titleText: string,
  content: Node,
  actions: { label: string; cls?: string; run: () => boolean | void | Promise<boolean | void> }[],
  onClose?: () => void,
) {
  const dlg = h("dialog", { class: "dlg" });
  const close = () => {
    dlg.close();
    dlg.remove(); // removed at once, so a "close" event listener would never run — use onClose
    onClose?.();
  };
  dlg.append(
    h("h2", {}, titleText),
    content,
    h(
      "div",
      { class: "dlg-actions" },
      ...actions.map((a) =>
        h(
          "button",
          {
            class: a.cls ?? "",
            onclick: async () => {
              if ((await a.run()) !== false) close();
            },
          },
          a.label,
        ),
      ),
    ),
  );
  dlg.addEventListener("cancel", close);
  document.body.append(dlg);
  dlg.showModal();
  return dlg;
}

function editDue(note: Note, item: TodoItem, rerender: () => void) {
  const input = h("input", {
    type: "datetime-local",
    value: item.dueDate ? toLocalInput(item.dueDate) : toLocalInput(new Date(Date.now() + 3600_000)),
  });
  dialog("Due date", h("label", { class: "field" }, "Remind me at", input), [
    {
      label: "Clear",
      run: () => {
        store!.updateItem(note, item, { dueDate: null, isAlarmDismissed: false, snoozeUntil: null });
        rerender();
      },
    },
    { label: "Cancel", run: () => {} },
    {
      label: "Save",
      cls: "primary",
      run: () => {
        if (!input.value) return false;
        store!.updateItem(note, item, {
          dueDate: new Date(input.value),
          isAlarmDismissed: false,
          snoozeUntil: null,
        });
        rerender();
      },
    },
  ]);
}

/** "#RGB", "#RRGGBB" or "#AARRGGBB" (with or without #) → "#RRGGBB", or null. Alpha is ignored, like the desktop picker. */
function parseHex(input: string): string | null {
  let hex = input.trim().replace(/^#/, "");
  if (/^[0-9a-f]{3}$/i.test(hex)) hex = [...hex].map((c) => c + c).join("");
  if (/^[0-9a-f]{8}$/i.test(hex)) hex = hex.slice(2);
  return /^[0-9a-f]{6}$/i.test(hex) ? `#${hex.toUpperCase()}` : null;
}

/** Same as the desktop "Custom..." color: any opaque color, stored as #FFRRGGBB. */
function pickCustomColor(note: Note) {
  const noteEl = document.querySelector<HTMLElement>(".note");
  const original = cssColor(note.color);
  const start = parseHex(note.color) ?? "#FFE680";

  const picker = h("input", { type: "color", class: "color-input", value: start.toLowerCase() });
  const hexInput = h("input", {
    class: "hex-input",
    value: start,
    maxlength: 9,
    spellcheck: false,
    autocapitalize: "characters",
    "aria-label": "Hex color",
  });
  const sample = h("div", { class: "color-sample" }, h("strong", {}, "Sample item"), h("span", {}, "How your note will look"));
  let current = start;
  const show = (rgb: string, from: "picker" | "hex" | "init") => {
    current = rgb;
    if (from !== "picker") picker.value = rgb.toLowerCase();
    if (from !== "hex") hexInput.value = rgb;
    sample.style.background = rgb;
    if (noteEl) noteEl.style.background = rgb; // live preview on the open note
    hexInput.classList.remove("invalid");
  };
  picker.addEventListener("input", () => show(picker.value.toUpperCase(), "picker"));
  hexInput.addEventListener("input", () => {
    const rgb = parseHex(hexInput.value);
    if (rgb) show(rgb, "hex");
    else hexInput.classList.add("invalid");
  });
  show(start, "init");

  let applied = false;
  dialog(
    "Custom color",
    h(
      "div",
      { class: "form" },
      h("div", { class: "color-row" }, picker, h("label", { class: "field" }, "Hex", hexInput)),
      sample,
    ),
    [
      { label: "Cancel", run: () => {} },
      {
        label: "Apply",
        cls: "primary",
        run: () => {
          applied = true;
          note.color = `#FF${current.slice(1)}`;
          store!.touch(note);
          render();
        },
      },
    ],
    // Cancel or Escape puts the note's color back.
    () => {
      if (!applied && noteEl) noteEl.style.background = original;
    },
  );
}

function editAttachment(note: Note, item: TodoItem, rerender: () => void) {
  const ta = h("textarea", {
    class: "attachment",
    rows: 10,
    value: item.textAttachment,
    placeholder: "Markdown works here: **bold**, # Heading, - list, - [ ] task, [link](https://…)",
  });
  const preview = h("div", { class: "attachment md" });
  const editTab = h("button", { class: "ghost", type: "button" }, "Edit");
  const previewTab = h("button", { class: "ghost", type: "button" }, "Preview");
  const show = (mode: "edit" | "preview") => {
    const editing = mode === "edit";
    if (!editing) {
      preview.innerHTML = ta.value.trim()
        ? renderMarkdown(ta.value)
        : '<p class="muted">Nothing here yet.</p>';
    }
    ta.hidden = !editing;
    preview.hidden = editing;
    editTab.classList.toggle("on", editing);
    previewTab.classList.toggle("on", !editing);
    if (editing) requestAnimationFrame(() => ta.focus());
  };
  editTab.onclick = () => show("edit");
  previewTab.onclick = () => show("preview");
  const content = h("div", {}, h("div", { class: "md-tabs" }, editTab, previewTab), ta, preview);
  dialog(`Attachment — ${item.text || "item"}`, content, [
    {
      label: "Remove",
      cls: "danger",
      run: () => {
        store!.updateItem(note, item, { textAttachment: "" });
        rerender();
      },
    },
    { label: "Cancel", run: () => {} },
    {
      label: "Save",
      cls: "primary",
      run: () => {
        store!.updateItem(note, item, { textAttachment: ta.value });
        rerender();
      },
    },
  ]);
  // Open on the formatted view when there is something to read.
  show(item.textAttachment.trim() ? "preview" : "edit");
}

function openSettings() {
  const url = h("input", { type: "url", value: settings.supabaseUrl, placeholder: "https://xxxx.supabase.co" });
  const key = h("input", { type: "password", value: settings.supabaseApiKey, autocomplete: "off" });
  const msg = h("p", { class: "muted small" });
  const notifyBtn =
    "Notification" in window && Notification.permission !== "granted"
      ? h(
          "button",
          {
            onclick: async () => {
              const p = await Notification.requestPermission();
              notifyBtn!.textContent = p === "granted" ? "Notifications on" : "Notifications blocked";
            },
          },
          "Enable due-date notifications",
        )
      : null;

  const content = h(
    "div",
    { class: "form" },
    h("label", { class: "field" }, "Supabase URL", url),
    h("label", { class: "field" }, "Supabase API key", key),
    h(
      "p",
      { class: "muted small" },
      "Use the same URL and key as in the desktop app's Settings. They're stored only in this browser.",
    ),
    notifyBtn,
    store ? backupSection() : null,
    msg,
  );

  dialog("Settings", content, [
    { label: "Cancel", run: () => {} },
    {
      label: "Save & connect",
      cls: "primary",
      run: async () => {
        const next: Settings = { supabaseUrl: url.value.trim(), supabaseApiKey: key.value.trim() };
        if (!next.supabaseUrl || !next.supabaseApiKey) {
          msg.textContent = "Both fields are required.";
          return false;
        }
        msg.textContent = "Connecting…";
        try {
          await new Api(next).fetchAll();
        } catch (e) {
          msg.textContent = `Couldn't connect: ${(e as Error).message}`;
          return false;
        }
        saveSettings(next);
        settings = next;
        await connect();
      },
    },
  ]);
}

// ---------- backup ----------

const BACKUP_FORMAT = "easy2do-backup";

function downloadBackup() {
  const s = store!;
  const data = {
    format: BACKUP_FORMAT,
    version: 1,
    exportedAt: new Date().toISOString(),
    noteCount: s.notes.length,
    notes: notesToJson(s.notes),
  };
  const stamp = new Date().toISOString().slice(0, 10);
  const blob = new Blob([JSON.stringify(data, null, 2)], { type: "application/json" });
  const a = h("a", { href: URL.createObjectURL(blob), download: `easy2do-backup-${stamp}.json` });
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(a.href), 10_000);
}

async function restoreBackup(file: File): Promise<string> {
  let parsed: { format?: string; exportedAt?: string; notes?: unknown };
  try {
    parsed = JSON.parse(await file.text());
  } catch {
    return "That file isn't a valid backup (it isn't JSON).";
  }
  if (parsed?.format !== BACKUP_FORMAT) return "That file isn't an Easy2Do backup.";
  let notes: Note[];
  try {
    notes = notesFromJson(parsed.notes);
  } catch (e) {
    return `That backup can't be read: ${(e as Error).message}`;
  }
  if (!notes.length) return "That backup has no notes in it.";

  const s = store!;
  const replacing = notes.filter((n) => s.getNote(n.id)).length;
  const when = parsed.exportedAt ? new Date(parsed.exportedAt).toLocaleString() : "an unknown date";
  const ok = confirm(
    `Restore ${notes.length} note${notes.length === 1 ? "" : "s"} from the backup made ${when}?\n\n` +
      (replacing
        ? `${replacing} note${replacing === 1 ? "" : "s"} you already have will be replaced by the backup copy. `
        : "") +
      "Notes that aren't in the backup are left alone. The restored notes sync to your other devices.",
  );
  if (!ok) return "Restore cancelled.";
  const { added, replaced } = s.importNotes(notes);
  render();
  return `Restored: ${added} added, ${replaced} replaced.`;
}

function backupSection() {
  const status = h("p", { class: "muted small" });
  const file = h("input", {
    type: "file",
    accept: ".json,application/json",
    hidden: true,
    onchange: async () => {
      const f = file.files?.[0];
      if (!f) return;
      status.textContent = await restoreBackup(f);
      file.value = "";
    },
  });
  return h(
    "div",
    { class: "backup" },
    h("h3", {}, "Backup"),
    h(
      "p",
      { class: "muted small" },
      "Download a copy of all your notes as a file, or restore notes from one.",
    ),
    h(
      "div",
      { class: "backup-actions" },
      h("button", { type: "button", onclick: downloadBackup }, "Download backup"),
      h("button", { type: "button", onclick: () => file.click() }, "Restore from backup…"),
    ),
    file,
    status,
  );
}

// ---------- alarms (mirrors AlarmService rules) ----------

const notified = new Set<string>();

function dueAlarms(): { note: Note; item: TodoItem }[] {
  if (!store) return [];
  const now = Date.now();
  const out: { note: Note; item: TodoItem }[] = [];
  for (const note of store.notes)
    for (const item of note.items) {
      if (!item.dueDate || item.isCompleted || item.isAlarmDismissed) continue;
      if (item.dueDate.getTime() > now) continue;
      if (item.snoozeUntil && item.snoozeUntil.getTime() > now) continue;
      out.push({ note, item });
    }
  return out;
}

function checkAlarms() {
  const alarms = dueAlarms();
  trayEl.replaceChildren(
    ...alarms.map(({ note, item }) =>
      h(
        "div",
        { class: "alarm" },
        h("div", {}, h("strong", {}, item.text || "(untitled)"), h("div", { class: "muted small" }, `${note.title} · due ${formatDue(item.dueDate!)}`)),
        h("button", { onclick: () => openNote(note.id) }, "Open"),
        h(
          "button",
          {
            onclick: () => {
              store!.updateItem(note, item, { snoozeUntil: new Date(Date.now() + 10 * 60_000) });
              checkAlarms();
            },
          },
          "Snooze 10m",
        ),
        h(
          "button",
          {
            class: "primary",
            onclick: () => {
              store!.updateItem(note, item, { isAlarmDismissed: true });
              checkAlarms();
              render();
            },
          },
          "Dismiss",
        ),
      ),
    ),
  );
  if ("Notification" in window && Notification.permission === "granted") {
    for (const { note, item } of alarms) {
      const key = `${item.id}:${item.dueDate!.getTime()}:${item.snoozeUntil?.getTime() ?? 0}`;
      if (notified.has(key)) continue;
      notified.add(key);
      new Notification(item.text || "Easy2Do reminder", { body: note.title, tag: item.id, icon: "/icon.png" });
    }
  }
}

// ---------- sync loop ----------

function editingNow() {
  const a = document.activeElement;
  return !!a && (a.tagName === "TEXTAREA" || a.tagName === "INPUT") || !!document.querySelector("dialog[open]");
}

async function manualRefresh() {
  if (!store) return;
  await store.flushAll();
  if (await store.refresh()) render();
  renderStatus();
}

async function connect() {
  clearInterval(refreshTimer);
  store = new Store(settings);
  store.subscribe(refreshChrome);
  render();
  try {
    await store.load();
  } catch {
    /* status shows the error */
  }
  render();
  checkAlarms();
  refreshTimer = window.setInterval(async () => {
    if (!store || document.hidden) return;
    if (!editingNow() && (await store.refresh())) render();
    checkAlarms();
  }, REFRESH_INTERVAL_MS);
}

document.addEventListener("visibilitychange", () => {
  if (!store) return;
  if (document.hidden) void store.flushAll();
  else if (!editingNow()) void store.refresh().then((c) => c && render());
});
// Edits are already saved on this device, so leaving never loses them; just try to send them now.
window.addEventListener("pagehide", () => void store?.flushAll());
// Back online: send what's waiting, then pull.
window.addEventListener("online", () => {
  if (store) void store.refresh(true).then((c) => (c && !editingNow() ? render() : renderStatus()));
});
window.addEventListener("offline", () => {
  if (store && store.syncState !== "saving") {
    store.syncState = "offline";
    renderStatus();
  }
});

// Keeps the app itself on the device so it opens without a connection (production builds only).
if ("serviceWorker" in navigator && import.meta.env.PROD) {
  window.addEventListener("load", () => {
    navigator.serviceWorker.register("/sw.js").catch((e) => console.warn("[Easy2Do] service worker", e));
  });
}

if (isConfigured(settings)) void connect();
else render();
