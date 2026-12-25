// Initials of a person in a small circle (redesign S1.79b). Decoration only: the name is always beside it or on the control.
export function initialsOf(name: string): string {
  const words = name.trim().split(/\s+/).filter(Boolean);
  const first = (word: string | undefined) => (word ? Array.from(word)[0] ?? '' : '');
  return (first(words[0]) + (words.length > 1 ? first(words[words.length - 1]) : '')).toLocaleUpperCase();
}

export function Avatar({ name, tone = 'quiet' }: { name: string; tone?: 'quiet' | 'gold' }) {
  return <span className="erp-avatar" data-tone={tone} aria-hidden="true">{initialsOf(name)}</span>;
}
