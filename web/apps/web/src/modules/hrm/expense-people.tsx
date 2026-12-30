// Whose a claim, a trip or a loan is, in the lists the engine makes (gap part G29, line B135; R-3939): the lists hold an employment id only. The cells of one page ask together, a hundred rows in one call,
// and the server answers for the rows the person may read, with each name by its own field rules. A name the person may not read leaves the employee number standing.
import { useQuery } from '@tanstack/react-query';
import { useLocaleSettings } from '@erp/i18n';
import type { Row } from '@erp/engine';
import { requestJson } from '../../api/client';

type Kind = 'expense-claims' | 'travel-requests' | 'loans';
export interface RecordPerson { id: string; employeeNo: string | null; name: string | null; loanType: { code: string; name: Record<string, string> } | null }

const MOST = 100;
const asking = new Map<Kind, { ids: string[]; answer: Promise<Map<string, RecordPerson>> }>();

function ask(kind: Kind, id: string): Promise<RecordPerson | null> {
  let batch = asking.get(kind);
  if (!batch || batch.ids.length === MOST) {
    const ids: string[] = [];
    batch = {
      ids,
      answer: new Promise((go) => { setTimeout(go, 0); }).then(async () => {
        if (asking.get(kind)?.ids === ids) asking.delete(kind);
        const { items } = await requestJson<{ items: RecordPerson[] }>('GET', `/api/hrm/${kind}/people?${ids.map((x) => `ids=${encodeURIComponent(x)}`).join('&')}`);
        return new Map(items.map((x) => [x.id, x]));
      }),
    };
    asking.set(kind, batch);
  }
  batch.ids.push(id);
  return batch.answer.then((found) => found.get(id) ?? null);
}

const usePerson = (kind: Kind, id: string) => useQuery({ queryKey: ['hrm', 'people-of', kind, id], queryFn: () => ask(kind, id), staleTime: 60_000, retry: false }).data;

function PersonCell({ kind, id }: { kind: Kind; id: string }) {
  const p = usePerson(kind, id);
  return p ? <><bdi>{p.employeeNo}</bdi>{p.name && <span className="erp-muted"> · <bdi>{p.name}</bdi></span>}</> : null;
}

function TypeCell({ id }: { id: string }) {
  const { locale } = useLocaleSettings();
  const type = usePerson('loans', id)?.loanType;
  return type ? <bdi>{type.name[locale] ?? type.name.en ?? type.code}</bdi> : null;
}

/** The cells of a list of claims, trips or loans that name the person; a loan's kind comes with the same answer. */
export const peopleCells = (kind: Kind) => ({
  employmentId: (row: Row) => <PersonCell kind={kind} id={String(row.id)} />,
  ...(kind === 'loans' ? { loanTypeId: (row: Row) => <TypeCell id={String(row.id)} /> } : {}),
});
