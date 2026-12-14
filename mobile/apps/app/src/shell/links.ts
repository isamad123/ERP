import { hasControl } from './text';

// Optional links the policy answer may carry for the settings screen (S1.65c item 18): a help address. Only an https address is opened; anything else is dropped.
export function readHelpUrl(raw: unknown): string | null {
  const links = typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>).links : null;
  const help = typeof links === 'object' && links !== null ? (links as Record<string, unknown>).help : null;
  if (typeof help !== 'string' || help.length > 300 || hasControl(help) || /\s/u.test(help)) return null;
  try {
    const url = new URL(help);
    return url.protocol === 'https:' && url.username === '' && url.password === '' ? url.toString() : null;
  } catch {
    return null;
  }
}
