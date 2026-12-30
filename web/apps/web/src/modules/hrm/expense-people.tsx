// Whose a claim, a trip or a loan is, in the lists the engine makes (gap part G29, line B135; R-3939): the lists hold an employment id only. The cells of one page ask together, a hundred rows in one call,
// and the server answers for the rows the person may read, with each name by its own field rules. A name the person may not read leaves the employee number standing.
import { useQuery } from '@tanstack/react-query';
import { useLocaleSettings } from '@erp/i18n';
import type { Row } from '@erp/engine';
import type { RecordPerson } from '../../api/expenses';

/** Asks for the people of some rows: the address of the list's own module (`loansApi.people`, `expensesApi.people`, `travelApi.people`). */
type Read = (ids: string[]) => Promise<{ items: RecordPerson[] }>;

const MOST = 100;
const asking = new Map<Read, { ids: string[]; answer: Promise<Map<string, RecordPerson>> }>();

function ask(read: Read, id: string): Promise<RecordPerson | null> {
  let batch = asking.get(read);
  if (!batch || batch.ids.length === MOST) {
    const ids: string[] = [];
    batch = {
      ids,
      answer: new Promise((go) => { setTimeout(go, 0); }).then(async () => {
        if (asking.get(read)?.ids === ids) asking.delete(read);
        const { items } = await read(ids);
        return new Map(items.map((x) => [x.id, x]));
      }),
    };
    asking.set(read, batch);
  }
  batch.ids.push(id);
  return batch.answer.then((found) => found.get(id) ?? null);
}

const usePerson = (read: Read, id: string) => useQuery({ queryKey: ['hrm', 'people-of', id], queryFn: () => ask(read, id), staleTime: 60_000, retry: false }).data;

function PersonCell({ read, id }: { read: Read; id: string }) {
  const p = usePerson(read, id);
  return p ? <><bdi>{p.employeeNo}</bdi>{p.name && <span className="erp-muted"> · <bdi>{p.name}</bdi></span>}</> : null;
}

function TypeCell({ read, id }: { read: Read; id: string }) {
  const { locale } = useLocaleSettings();
  const type = usePerson(read, id)?.loanType;
  return type ? <bdi>{type.name[locale] ?? type.name.en ?? type.code}</bdi> : null;
}

/** The cells of a list of claims, trips or loans that name the person; a loan's kind comes with the same answer. */
export const peopleCells = (read: Read, kinds = false) => ({
  employmentId: (row: Row) => <PersonCell read={read} id={String(row.id)} />,
  ...(kinds ? { loanTypeId: (row: Row) => <TypeCell read={read} id={String(row.id)} /> } : {}),
});
