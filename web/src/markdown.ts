// Renders item attachments as markdown. Attachments sync from other devices,
// so the HTML is always sanitized before it reaches the page.
import { marked } from "marked";
import DOMPurify from "dompurify";

marked.setOptions({ gfm: true, breaks: true });

// Links open in a new tab and never get access to this page.
DOMPurify.addHook("afterSanitizeAttributes", (node) => {
  if (node instanceof HTMLAnchorElement) {
    node.target = "_blank";
    node.rel = "noopener noreferrer";
  }
});

/**
 * Older attachments made with the desktop app's "• List" button start lines
 * with "• ". Treat those as markdown bullets so they still render as a list.
 */
export function normalizeAttachment(text: string): string {
  return text.replace(/^(\s*)• /gm, "$1- ");
}

export function renderMarkdown(text: string): string {
  const html = marked.parse(normalizeAttachment(text), { async: false }) as string;
  return DOMPurify.sanitize(html);
}
