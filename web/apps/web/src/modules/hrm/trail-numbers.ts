// Employee numbers of the work-trail forms (slice S1.81d, review M1): exactly the numbers typed and the ids an assignment or the protected list already holds are looked
// up through the employee list and the employment read, never a first page of the company. Until every answer is there a form must not be saved; what the viewer may
// not read is counted, so it is kept and said, never dropped.
import { useEffect, useState } from 'react';
import { useQueries } from '@tanstack/react-query';
import { ApiProblem, requestJson } from '../../api/client';
import { employeesApi } from '../../api/employees';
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

async function numberOfId(id: string, signal: AbortSignal): Promise<string | null> {
  try {
    return (await requestJson<{ employeeNo: string }>('GET', `/api/hrm/employments/${encodeURIComponent(id)}`, { signal })).employeeNo;
  } catch (error) {
    if (error instanceof ApiProblem && (error.status === 403 || error.status === 404)) return null;
    throw error;
  }
}

export function useEmployeeNumbers(company: string, text: string, ids: readonly string[], known: ReadonlyMap<string, string>) {
  const [settled, setSettled] = useState(text);
  useEffect(() => {
    const timer = setTimeout(() => setSettled(text), DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [text]);

  const unnamed = ids.filter((id) => !known.has(id));
  const names = useQueries({ queries: unnamed.map((id) => ({ queryKey: [...TRAILS_KEY, 'lookup-id', id], queryFn: ({ signal }: { signal: AbortSignal }) => numberOfId(id, signal), retry: false })) });
  const numberById = new Map(known);
  unnamed.forEach((id, i) => { const found = names[i]?.data; if (found) numberById.set(id, found); });
  const idByNumber = new Map([...numberById].map(([id, no]) => [no.toLowerCase(), id] as const));

  const wanted = [...new Set(numbersIn(settled).filter((n) => !idByNumber.has(n.toLowerCase())))];
  const lookups = useQueries({ queries: wanted.map((n) => ({ queryKey: [...TRAILS_KEY, 'lookup-no', company, n.toLowerCase()], queryFn: ({ signal }: { signal: AbortSignal }) => idOfNumber(company, n, signal), retry: false, enabled: !!company })) });

  const found: string[] = [];
  const unknown: string[] = [];
  let pending = names.some((q) => q.isPending);
  for (const n of numbersIn(text)) {
    const at = wanted.findIndex((w) => w.toLowerCase() === n.toLowerCase());
    const id = idByNumber.get(n.toLowerCase()) ?? lookups[at]?.data;
    if (id) found.push(id);
    else if (lookups[at]?.data === null) unknown.push(n);
    else pending = true;
  }
  const error: unknown = names.find((q) => q.isError)?.error ?? lookups.find((q) => q.isError)?.error ?? null;
  return {
    numberById,
    /** The ids of the numbers typed that are known. */
    found: [...new Set(found)],
    unknown,
    /** Ids held already that the viewer may not read: kept as they are and said. */
    hidden: unnamed.filter((_, i) => names[i]?.data === null),
    idsPending: names.some((q) => q.isPending),
    pending: pending && error === null,
    error,
  };
}
