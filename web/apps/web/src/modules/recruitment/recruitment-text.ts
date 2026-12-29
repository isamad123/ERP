// The text of a job advert as HR types it (G15, CR-245, B49; FR-HRM-REC-02): plain lines with a few signs, turned into the simple HTML the server keeps, and back. An empty line starts a paragraph,
// "# " a heading, "## " a smaller one, "- " a list, "1. " a numbered list, **bold**, *italic*, __underlined__ and [a link](https://…). Nothing here makes a text safe: the server's sanitiser does (R-695),
// and the page draws it element by element (rich-text.tsx).

const escapeHtml = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');

/** The signs inside a line. A sign after a backslash is an ordinary character. */
function inline(line: string): string {
  const kept: string[] = [];
  let s = escapeHtml(line.replace(/\\([\\*_[\]#-])/g, (_, c: string) => { kept.push(c); return `\uE000${kept.length - 1}\uE001`; }));
  s = s.replace(/\[([^\]]+)\]\(((?:https?:\/\/|mailto:)[^\s()]+)\)/g, '<a href="$2">$1</a>')
    .replace(/\*\*(\S(?:.*?\S)?)\*\*/g, '<strong>$1</strong>').replace(/__(\S(?:.*?\S)?)__/g, '<u>$1</u>').replace(/\*(\S(?:.*?\S)?)\*/g, '<em>$1</em>');
  return s.replace(/\uE000(\d+)\uE001/g, (_, i: string) => escapeHtml(kept[Number(i)] ?? ''));
}

/** What HR typed as the simple HTML of an advert. */
export function textToHtml(text: string): string {
  const out: string[] = [];
  for (const block of text.replace(/\r\n?/g, '\n').replace(/[\uE000\uE001]/g, '').split(/\n[ \t]*\n+/)) {
    let para: string[] = [];
    let list: { tag: 'ul' | 'ol'; items: string[] } | null = null;
    const flush = () => {
      if (para.length > 0) out.push(`<p>${para.join('<br>')}</p>`);
      if (list) out.push(`<${list.tag}>${list.items.map((i) => `<li>${i}</li>`).join('')}</${list.tag}>`);
      para = []; list = null;
    };
    for (const line of block.split('\n').map((l) => l.trim()).filter(Boolean)) {
      const heading = /^(##?)\s+(.+)$/.exec(line);
      const item = /^(?:-|(\d{1,2})\.)\s+(.+)$/.exec(line);
      if (heading) { flush(); out.push(`<h${heading[1] === '#' ? 3 : 4}>${inline(heading[2] ?? '')}</h${heading[1] === '#' ? 3 : 4}>`); continue; }
      if (item) {
        const tag = item[1] ? 'ol' : 'ul';
        const open = list as { tag: 'ul' | 'ol'; items: string[] } | null;
        if (open?.tag !== tag) { flush(); list = { tag, items: [] }; }
        (list as unknown as { items: string[] }).items.push(inline(item[2] ?? ''));
        continue;
      }
      if (list) flush();
      para.push(inline(line));
    }
    flush();
  }
  return out.join('');
}

const plain = (s: string) => s.replace(/\s+/g, ' ').replace(/([\\*[\]])/g, '\\$1').replace(/__/g, '\\_\\_');

function words(node: Node): string {
  if (node.nodeType === Node.TEXT_NODE) return plain(node.textContent ?? '');
  if (node.nodeType !== Node.ELEMENT_NODE) return '';
  const el = node as Element;
  const inner = () => Array.from(el.childNodes).map(words).join('');
  const wrap = (sign: string) => { const s = inner(); const core = s.trim(); return core ? s.replace(core, () => `${sign}${core}${sign}`) : s; };
  switch (el.tagName.toLowerCase()) {
    case 'br': return '\n';
    case 'strong': case 'b': return wrap('**');
    case 'em': case 'i': return wrap('*');
    case 'u': return wrap('__');
    case 'a': { const href = el.getAttribute('href') ?? ''; return /^(https?:\/\/|mailto:)[^\s()]+$/i.test(href) ? `[${inner().trim()}](${href})` : inner(); }
    case 'script': case 'style': return '';
    default: return inner();
  }
}

/** An advert as lines to edit. What this way of typing cannot say (a list inside a list) becomes plain lines, so a text nobody changed is never sent back. */
export function htmlToText(html: string): string {
  const doc = new DOMParser().parseFromString(`<body>${html}</body>`, 'text/html');
  const blocks: string[] = [];
  let loose = '';
  const flush = () => { if (loose.trim()) blocks.push(loose.trim()); loose = ''; };
  const guard = (s: string) => s.split('\n').map((l) => l.trim().replace(/^(#{1,2}|-)(?=\s)/, '\\$1')).filter(Boolean).join('\n');
  for (const node of Array.from(doc.body.childNodes)) {
    const tag = node.nodeType === Node.ELEMENT_NODE ? (node as Element).tagName.toLowerCase() : '';
    if (['p', 'h3', 'h4', 'ul', 'ol'].includes(tag)) {
      flush();
      const one = (n: Node) => guard(words(n));
      const text = tag === 'p' ? one(node) : tag === 'h3' ? `# ${words(node).trim()}` : tag === 'h4' ? `## ${words(node).trim()}`
        : Array.from((node as Element).children).map((li, i) => `${tag === 'ol' ? `${i + 1}.` : '-'} ${words(li).replace(/\s*\n\s*/g, ' ').trim()}`).join('\n');
      if (text.trim()) blocks.push(text);
    } else loose += words(node);
  }
  flush();
  return blocks.join('\n\n');
}
