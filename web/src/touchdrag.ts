// Drag-to-reorder for touch screens and pens. The browser's built-in HTML5
// drag-and-drop (used for the mouse) never fires on phones, so this follows the
// finger with pointer events instead. Attach it to a handle inside an <li>.

const AUTO_SCROLL_EDGE = 60; // px from the top/bottom of the scroll area
const AUTO_SCROLL_SPEED = 12; // px per frame at the very edge

function scrollParent(el: HTMLElement): HTMLElement {
  let p = el.parentElement;
  while (p) {
    const oy = getComputedStyle(p).overflowY;
    if ((oy === "auto" || oy === "scroll") && p.scrollHeight > p.clientHeight) return p;
    p = p.parentElement;
  }
  return document.scrollingElement as HTMLElement;
}

export function touchReorder(handle: HTMLElement, onMove: (from: number, to: number) => void) {
  handle.addEventListener("pointerdown", (down: PointerEvent) => {
    if (down.pointerType === "mouse" || down.button !== 0) return; // mouse keeps HTML5 drag
    const row = handle.closest("li") as HTMLElement | null;
    const list = row?.parentElement;
    if (!row || !list) return;

    down.preventDefault();
    down.stopPropagation();
    try {
      handle.setPointerCapture(down.pointerId);
    } catch {
      /* pointer already gone; the move/up listeners below still clean up */
    }

    const rows = [...list.children] as HTMLElement[];
    const from = rows.indexOf(row);
    const scroller = scrollParent(list);
    const startScroll = scroller.scrollTop;
    // Row midpoints in "list coordinates", so scrolling during the drag doesn't skew them.
    const mids = rows.map((r) => {
      const b = r.getBoundingClientRect();
      return b.top + b.height / 2 + startScroll;
    });
    // rowGap is "normal" (NaN) on lists that aren't flex/grid, which would make every shift invalid.
    const step = row.getBoundingClientRect().height + (parseFloat(getComputedStyle(list).rowGap) || 0);

    let lastY = down.clientY;
    let to = from;
    let frame = 0;

    row.classList.add("dragging");
    list.classList.add("reordering");
    navigator.vibrate?.(10);

    const update = () => {
      const scrolled = scroller.scrollTop - startScroll;
      const dy = lastY - down.clientY + scrolled;
      row.style.transform = `translateY(${dy}px)`;

      const y = mids[from] + dy;
      to = from;
      for (let i = 0; i < rows.length; i++) {
        if (i < from && y < mids[i]) { to = i; break; }
        if (i > from && y > mids[i]) to = i;
      }
      rows.forEach((r, i) => {
        if (r === row) return;
        const shift = from < to && i > from && i <= to ? -step : to < from && i >= to && i < from ? step : 0;
        r.style.transform = shift ? `translateY(${shift}px)` : "";
      });
    };

    const tick = () => {
      const box = scroller === document.scrollingElement
        ? { top: 0, bottom: window.innerHeight }
        : scroller.getBoundingClientRect();
      let v = 0;
      if (lastY < box.top + AUTO_SCROLL_EDGE) v = -AUTO_SCROLL_SPEED * (1 - (lastY - box.top) / AUTO_SCROLL_EDGE);
      else if (lastY > box.bottom - AUTO_SCROLL_EDGE) v = AUTO_SCROLL_SPEED * (1 - (box.bottom - lastY) / AUTO_SCROLL_EDGE);
      if (v) {
        scroller.scrollTop += Math.max(-AUTO_SCROLL_SPEED, Math.min(AUTO_SCROLL_SPEED, v));
        update();
      }
      frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);

    const move = (e: PointerEvent) => {
      if (e.pointerId !== down.pointerId) return;
      e.preventDefault();
      lastY = e.clientY;
      update();
    };

    const finish = (commit: boolean) => (e: PointerEvent) => {
      if (e.pointerId !== down.pointerId) return;
      cancelAnimationFrame(frame);
      handle.removeEventListener("pointermove", move);
      handle.removeEventListener("pointerup", up);
      handle.removeEventListener("pointercancel", cancel);
      rows.forEach((r) => (r.style.transform = ""));
      row.classList.remove("dragging");
      list.classList.remove("reordering");
      if (commit && to !== from) onMove(from, to);
    };
    const up = finish(true);
    const cancel = finish(false);

    handle.addEventListener("pointermove", move);
    handle.addEventListener("pointerup", up);
    handle.addEventListener("pointercancel", cancel);
  });

  // A tap on the handle must not open the note or toggle anything underneath.
  handle.addEventListener("click", (e) => e.stopPropagation());
}
