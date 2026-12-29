// Employee numbers typed or pasted many at a time (documents, field journeys, work trails; review M1, R-2332, gap part G2): each number is looked up exactly on the server, never in a first page of
// the company. Until every answer is there a form must not be sent. Whom an answer the page already has names are not asked again; ids held that the viewer may not read are counted and kept.
import { useEffect, useState } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import { employeesApi } from '../../api/employees';

const DEBOUNCE_MS = 300;

/** How a list names people it holds by id (gap line A3): the number and then the name, asked by id so that nobody is left out however large the company. */
export function useEmployeeLabels(ids: readonly string[], enabled: boolean): Map<string, string> {
  const asked = [...new Set(ids)].sort();
  const people = useQuery({
    queryKey: ['hrm', 'employee-labels', asked], enabled: enabled && asked.length > 0, staleTime: 60_000,
    queryFn: async ({ signal }) => (await employeesApi.byIds(asked, signal)).items,
  });
  return new Map((people.data ?? []).map((r) => [r.id, [r.employeeNo, r.person?.firstName, r.person?.middleName, r.person?.lastName].filter((x) => x && x.trim() !== '').join(' ')] as const));
}

/** Arabic and Urdu digits read as the ones the numbers are written in. */
const digits = (text: string) => text.replace(/[٠-٩۰-۹]/g, (d) => String((d.charCodeAt(0) - (d >= '۰' ? 0x6f0 : 0x660))));
export const numbersIn = (text: string) => digits(text).split(/[,،;؛\s]+/).filter(Boolean);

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

export function useEmployeeNumbers(company: string, text: string, ids: readonly string[], named: readonly { employmentId: string; employeeNo: string }[], key: readonly unknown[] = ['hrm', 'employee-numbers']) {
  const [settled, setSettled] = useState(text);
  useEffect(() => {
    const timer = setTimeout(() => setSettled(text), DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [text]);

  const idByNumber = new Map(named.map((p) => [p.employeeNo.toLowerCase(), p.employmentId] as const));
  const wanted = [...new Set(numbersIn(settled).filter((n) => !idByNumber.has(n.toLowerCase())))];
  const lookups = useQueries({ queries: wanted.map((n) => ({ queryKey: [...key, 'lookup-no', company, n.toLowerCase()], queryFn: ({ signal }: { signal: AbortSignal }) => idOfNumber(company, n, signal), retry: false, enabled: !!company })) });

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
