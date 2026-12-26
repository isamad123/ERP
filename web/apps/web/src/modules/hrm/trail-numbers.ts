// Employee numbers of the work-trail forms (slice S1.81d, review M1; R-2332): the server's answer names the people an assignment or the protected list already holds, so only
// numbers typed for somebody else are looked up, each exactly, never a first page of the company. Until every answer is there a form must not be saved; whom the answer
// does not name the viewer may not read: counted, so they are kept and said, never dropped.
import { useEffect, useState } from 'react';
import { useQueries } from '@tanstack/react-query';
import { employeesApi } from '../../api/employees';
import type { TrailNumber } from '../../api/trails';
import { TRAILS_KEY } from './trail-parts';

const DEBOUNCE_MS = 300;

/** Arabic and Urdu digits read as the ones the numbers are written in. */
const digits = (text: string) => text.replace(/[٠-٩۰-۹]/g, (d) => String((d.charCodeAt(0) - (d >= '۰' ? 0x6f0 : 0x660))));
export const numbersIn = (text: string) => digits(text).split(/[,،\s]+/).filter(Boolean);

async function idOfNumber(companyId: string, number: string, signal: AbortSignal): Promise<string | null> {
  const wanted = number.toLowerCase();
  let after: string | undefined;
  do {
    const page = await employeesApi.list({ companyId, employeeNo: number, sort: 'employeeNo', limit: 200, ...(after ? { after } : {}) }, signal);
    const hit = page.items.find((r) => r.employeeNo.toLowerCase() === wanted);
    if (hit) return hit.id;
    after = page.next ?? undefined;
  } while (after);
  return null;
}

export function useEmployeeNumbers(company: string, text: string, ids: readonly string[], named: readonly TrailNumber[]) {
  const [settled, setSettled] = useState(text);
  useEffect(() => {
    const timer = setTimeout(() => setSettled(text), DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [text]);

  const idByNumber = new Map(named.map((p) => [p.employeeNo.toLowerCase(), p.employmentId] as const));
  const wanted = [...new Set(numbersIn(settled).filter((n) => !idByNumber.has(n.toLowerCase())))];
  const lookups = useQueries({ queries: wanted.map((n) => ({ queryKey: [...TRAILS_KEY, 'lookup-no', company, n.toLowerCase()], queryFn: ({ signal }: { signal: AbortSignal }) => idOfNumber(company, n, signal), retry: false, enabled: !!company })) });

  const found: string[] = [];
  const unknown: string[] = [];
  let pending = false;
  for (const n of numbersIn(text)) {
    const at = wanted.findIndex((w) => w.toLowerCase() === n.toLowerCase());
    const id = idByNumber.get(n.toLowerCase()) ?? lookups[at]?.data;
    if (id) found.push(id);
    else if (lookups[at]?.data === null) unknown.push(n);
    else pending = true;
  }
  const error: unknown = lookups.find((q) => q.isError)?.error ?? null;
  return {
    /** The ids of the numbers typed that are known. */
    found: [...new Set(found)],
    unknown,
    /** Ids held already that the viewer may not read: kept as they are and said. */
    hidden: ids.filter((id) => !named.some((p) => p.employmentId === id)),
    pending: pending && error === null,
    error,
  };
}
