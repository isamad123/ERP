// Shows a posting's description (slice S1.66a, FR-HRM-REC-02): the server sanitises the text on every write and every public output; this second allow-list turns it into
// React elements tag by tag (paragraphs, breaks, emphasis, lists, two heading levels, safe links), so no HTML string is ever put into the page as it is.
import { Fragment, type ReactNode } from 'react';

const KEPT = new Set(['p', 'br', 'strong', 'b', 'em', 'i', 'u', 'ul', 'ol', 'li', 'h3', 'h4', 'a']);
/** Elements whose content is never shown, not even as text. */
const DROPPED = new Set(['script', 'style', 'template', 'iframe', 'object', 'embed', 'noscript', 'svg', 'math', 'textarea', 'select']);

function safeHref(value: string | null): string | null {
  if (!value) return null;
  const v = value.trim();
  return /^(https?:\/\/|mailto:)/i.test(v) && !/[\s<>"']/.test(v) ? v : null;
}

function render(node: Node, key: number): ReactNode {
  if (node.nodeType === Node.TEXT_NODE) return node.textContent;
  if (node.nodeType !== Node.ELEMENT_NODE) return null;
  const el = node as Element;
  const tag = el.tagName.toLowerCase();
  if (DROPPED.has(tag)) return null;
  const children = Array.from(el.childNodes).map((child, i) => render(child, i));
  if (!KEPT.has(tag)) return <Fragment key={key}>{children}</Fragment>;
  switch (tag) {
    case 'br': return <br key={key} />;
    case 'a': {
      const href = safeHref(el.getAttribute('href'));
      return href ? <a key={key} href={href} rel="nofollow noopener noreferrer">{children}</a> : <Fragment key={key}>{children}</Fragment>;
    }
    case 'b': return <strong key={key}>{children}</strong>;
    case 'i': return <em key={key}>{children}</em>;
    default: {
      const Tag = tag as 'p';
      return <Tag key={key}>{children}</Tag>;
    }
  }
}

export function RichTextView({ html, className }: { html: string; className?: string }) {
  const doc = new DOMParser().parseFromString(`<body>${html}</body>`, 'text/html');
  return <div className={className}>{Array.from(doc.body.childNodes).map((n, i) => render(n, i))}</div>;
}
