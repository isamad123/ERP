// What a link of an approval request or a notice asks a page to open (S1.74d, R-2694): one parameter of the address, read when the page opens. Only an id or a code is taken; anything else is no value.
export function linked(name: string): string | null {
  return /^[\w-]{1,80}$/.exec(new URLSearchParams(window.location.search).get(name) ?? '')?.[0] ?? null;
}
