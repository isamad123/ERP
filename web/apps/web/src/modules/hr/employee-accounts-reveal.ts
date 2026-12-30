// One full account number on show (R-3140, R-3628; GHR-02): it lives in the state of its own row and nowhere else, no query or mutation (their caches keep an answer), no title, address or message. It goes on a
// press, after the customer's number of seconds, when the page is left and when the window is not looked at; an answer that comes afterwards is not shown. Every reveal is logged by the server.
import { useEffect, useRef, useState } from 'react';

export interface FullNumber { accountNumber: string | null; iban: string | null }

export function useFullNumber(ask: (signal: AbortSignal) => Promise<FullNumber>, seconds: number, words: (error: unknown) => string) {
  const [full, setFull] = useState<FullNumber | null>(null);
  const [asking, setAsking] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const request = useRef<AbortController | null>(null);
  useEffect(() => {
    const away = () => { if (document.hidden) { request.current?.abort(); setFull(null); } };
    document.addEventListener('visibilitychange', away);
    return () => { document.removeEventListener('visibilitychange', away); request.current?.abort(); };
  }, []);
  useEffect(() => {
    if (!full) return undefined;
    const timer = window.setTimeout(() => setFull(null), seconds * 1000);
    return () => window.clearTimeout(timer);
  }, [full, seconds]);
  const show = async () => {
    const mine = new AbortController();
    request.current = mine;
    setProblem(null);
    setAsking(true);
    try {
      const { accountNumber, iban } = await ask(mine.signal);
      if (!mine.signal.aborted) setFull({ accountNumber, iban });
    } catch (e) {
      if (!mine.signal.aborted) setProblem(words(e));
    }
    setAsking(false);
  };
  return { full, asking, problem, press: () => { if (full) setFull(null); else void show(); } };
}
