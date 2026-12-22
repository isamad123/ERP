// The small readers the functions of slice S1.71a share: an answer is data from the server, read member by member, and anything missing or of the wrong kind is absent, never guessed.
export const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
export const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
export const yes = (v: unknown): boolean => v === true;
export const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
export const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
export const names = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));

/** The last part of an error code when it is one the screens have words for, else `generic`. */
export function reasonOf(code: string | null, known: readonly string[]): string {
  const last = (code ?? '').split('.').pop() ?? '';
  return known.includes(last) ? last : 'generic';
}
