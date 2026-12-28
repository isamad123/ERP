// What an answer of the server means after something was sent (slice S1.95, R-3001; the rule of R-2810). Refused: the server said so in words this application knows. Unclear: no answer, or one nobody understands;
// nobody knows then whether the change was made, and the page says that instead of "that did not work".
import { ApiProblem, CANCELLED } from '../../api/client';

type Server = (key: string) => string | null | undefined;

/** The server's own words: the texts of its list, else its title. */
export const wordsOf = (e: ApiProblem, server: Server) => e.errors.map((k) => server(k)).filter(Boolean).join(' ') || server(e.key) || null;

/** A person who chose not to change production sent nothing; 503 with words is a server that is busy or in maintenance and did nothing. */
export function isUnclear(e: unknown, server: Server): boolean {
  if (!(e instanceof ApiProblem)) return true;
  if (e.key === CANCELLED) return false;
  const said = Object.keys(e.fieldErrors).length > 0 || !!wordsOf(e, server);
  return e.status === 0 || !said || (e.status >= 500 && e.status !== 503);
}
