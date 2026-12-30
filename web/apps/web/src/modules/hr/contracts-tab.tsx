// The contracts of an employee (slice S1.21a item 4, S1.95 item 2; FR-HRM-EMP-09; R-2903, R-2904): the list, entering a contract and renewing one. A renewal is a new contract that starts after the old one ends; the old
// one is never changed (FR-XM-05). What was typed stays until it is saved or put away, also when the list cannot be read again (R-3000, R-3001). Dates that overlap, an end after the employment's and a contract that cannot be renewed are refused by the server and said at their field.
import { useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { X } from 'lucide-react';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, IconButton, ScrollRegion, Skeleton, TextField, useToast } from '@erp/ui';
import { formatDate, formatInteger, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import { contractsApi, type ContractBody, type ContractRow } from '../../api/contracts';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import { isUnclear } from '../kernel/self-answer';
import { IsoDateField } from './employee-pickers';
import { useRefusal } from './employees-common';
import './contracts-messages';
import './employees-messages';

const key = (employmentId: string) => ['hrm', 'contracts', employmentId];
const PERMISSION = 'hrm.contracts.create';

function useContracts(employmentId: string, enabled = true) {
  return useQuery({ queryKey: key(employmentId), queryFn: () => employeesApi.contracts(employmentId), enabled });
}

/** Terms as the pages write them: names and texts. Anything else (another shape, or a field the role may not see) is not shown as if it were empty. */
function pairsOf(terms: unknown): [string, string][] | null {
  if (typeof terms !== 'object' || terms === null || Array.isArray(terms)) return null;
  const pairs = Object.entries(terms as Record<string, unknown>);
  return pairs.every(([, v]) => typeof v === 'string') ? (pairs as [string, string][]) : null;
}

export default function ContractsTab({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const list = useContracts(employmentId);
  const [form, setForm] = useState<{ renews: ContractRow | null } | null>(null);
  const may = can(PERMISSION, companyId);
  const date = (d: string | null | undefined) => (d ? <bdi>{formatDate(`${d}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers)}</bdi> : '');
  if (list.isPending) return <Skeleton />;
  if (list.data === undefined) return <ErrorPanel title={t('emp.error.load')} message={refusal(list.error)} />;
  const rows = list.data.items as ContractRow[];
  const mayRenew = (c: ContractRow) => may && !!c.endDate && ['active', 'expired'].includes(c.status);
  const renewable = rows.some(mayRenew);
  const terms = rows.some((c) => (pairsOf(c.terms)?.length ?? 0) > 0);
  return (
    <div className="erp-stack">
      <h2 className="erp-emp-h3">{t('emp.tab.contracts')}</h2>
      {list.isRefetchError && <Banner tone="warning">{refusal(list.error)}</Banner>}
      {rows.length === 0 ? <EmptyState title={t('emp.contracts.empty')} /> : (
        <ScrollRegion label={t('emp.tab.contracts')}>
          <table className="erp-table erp-emp-table" aria-label={t('emp.tab.contracts')}>
            <thead><tr>
              <th scope="col">{t('emp.field.contractNo')}</th><th scope="col">{t('emp.field.startDate')}</th><th scope="col">{t('emp.field.endDate')}</th>{terms && <th scope="col">{t('con.terms')}</th>}<th scope="col">{t('emp.col.status')}</th>
              {renewable && <th scope="col"><span className="erp-visually-hidden">{t('con.renew')}</span></th>}
            </tr></thead>
            <tbody>{rows.map((c) => (
              <tr key={c.id}>
                <th scope="row"><bdi>{c.contractNo}</bdi></th><td>{date(c.startDate)}</td><td>{c.endDate === null ? t('con.openEnd') : date(c.endDate)}</td>
                {terms && <td>{(pairsOf(c.terms) ?? []).map(([name, text]) => <div key={name}><bdi>{name}</bdi>: <bdi>{text}</bdi></div>)}</td>}
                <td>{t(`emp.contract.${c.status}` as MessageKey)}</td>
                {renewable && <td>{mayRenew(c) && <Button variant="quiet" aria-label={t('con.renewOne', { no: isolate(c.contractNo) })} isDisabled={!writable} onPress={() => setForm({ renews: c })}>{t('con.renew')}</Button>}</td>}
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {may && <div><Button variant="primary" isDisabled={!writable} onPress={() => setForm({ renews: null })}>{t('con.new')}</Button></div>}
      {form && <ContractForm employmentId={employmentId} renews={form.renews} isFirst={rows.length === 0} onClose={() => setForm(null)} />}
    </div>
  );
}

/** Said once, on the way from the hire (R-2904): no contract is entered yet, and the button that opens the form. */
export function ContractAfterHire({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const [open, setOpen] = useState(false);
  const may = can(PERMISSION, companyId) && can('hrm.contracts.read', companyId) && writable;
  const list = useContracts(employmentId, may);
  const none = list.data?.items.length === 0;
  if (!may || !(none || open)) return null; // an open form stays, also when its contract turns out to be saved
  return (
    <>
      {none && <Banner tone="info" action={<div><Button onPress={() => setOpen(true)}>{t('con.hired.open')}</Button></div>}>{t('con.hired')}</Banner>}
      {open && <ContractForm employmentId={employmentId} renews={null} isFirst onClose={() => setOpen(false)} />}
    </>
  );
}

interface Term { id: number; name: string; text: string }

function ContractForm({ employmentId, renews, isFirst, onClose }: { employmentId: string; renews: ContractRow | null; isFirst: boolean; onClose: () => void }) {
  const { t, server } = useText();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const [first] = useState(isFirst); // decided when the form opens: its own contract may be in the list before an answer comes (R-3011)
  const kept = renews ? pairsOf(renews.terms) : [];
  const [start, setStart] = useState(() => (renews?.endDate ? parseDate(renews.endDate).add({ days: 1 }).toString() : ''));
  const [end, setEnd] = useState('');
  const [notice, setNotice] = useState(renews?.renewalNoticeDays ? String(renews.renewalNoticeDays) : '');
  const next = useRef(kept?.length ?? 0);
  const [terms, setTerms] = useState<Term[]>(() => (kept ?? []).map(([name, text], id) => ({ id, name, text })));
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [failed, setFailed] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  // The first contract starts with the employment, as a proposal: the joining date is known from the page.
  const employment = useQuery({ queryKey: ['hrm', 'employment', employmentId], queryFn: () => employeesApi.employment(employmentId), retry: false, enabled: first && !renews });
  const [touched, setTouched] = useState(false);
  const shownStart = start || (first && !touched ? employment.data?.joiningDate ?? '' : '');
  const change = (id: number, part: Partial<Term>) => setTerms((all) => all.map((x) => (x.id === id ? { ...x, ...part } : x)));

  // An emptied field is not sent, and a renewal then keeps the days of the old contract (R-3004); a role that may not see them is told so without the number.
  const old = renews?.renewalNoticeDays;
  const noticeHelp = typeof old === 'number' ? t('con.field.notice.keep', { n: formatInteger(old, numbers) }) : t(renews && old === undefined ? 'con.field.notice.keepOld' : 'con.field.notice.help');

  const save = async () => {
    const used = terms.filter((x) => x.name.trim() || x.text.trim());
    const found: Record<string, string> = {};
    if (!shownStart) found.startDate = t('emp.error.required');
    if (notice.trim() && !/^\d+$/.test(notice.trim())) found.renewalNoticeDays = t('con.notice.wrong');
    used.forEach((x, i) => {
      if (!x.name.trim()) found[`term${x.id}`] = t('con.term.nameNeeded');
      else if (used.findIndex((y) => y.name.trim() === x.name.trim()) < i) found[`term${x.id}`] = t('con.term.twice');
    });
    setErrors(found);
    setFailed(null);
    if (Object.keys(found).length > 0) return;
    // Terms that are not shown are not sent either: the server then keeps those of the old contract.
    const body: ContractBody = {
      startDate: shownStart, ...(end ? { endDate: end } : {}), ...(notice.trim() ? { renewalNoticeDays: Number(notice.trim()) } : {}),
      ...(kept === null ? {} : { terms: Object.fromEntries(used.map((x) => [x.name.trim(), x.text.trim()])) }), ...(renews ? { rowVersion: renews.rowVersion } : {}),
    };
    setPending(true);
    const rows = () => (client.getQueryData<{ items: ContractRow[] }>(key(employmentId))?.items ?? []);
    const before = new Set(rows().map((c) => c.id));
    let lost = false;
    try {
      const saved = await (renews ? contractsApi.renew(renews.id, body) : contractsApi.create(employmentId, body));
      toast.success(`${t('con.saved', { no: isolate(saved.contractNo) })} ${t('con.paper')}`);
      if (saved.expectedEnd === 'waiting' || saved.expectedEnd === 'not_recorded') toast.info(t(`emp.contractEnd.${saved.expectedEnd}`));
      onClose();
    } catch (e) {
      const fields = e instanceof ApiProblem ? Object.entries(e.fieldErrors) : [];
      setErrors(Object.fromEntries(fields.map(([k, keys]) => [k, keys.map((x) => server(x) ?? x).join(' ')])));
      lost = isUnclear(e, server);
      if (lost) setFailed(t('con.unsure'));
      else if (fields.length === 0) setFailed(e instanceof ApiProblem && e.key === CANCELLED ? t(CANCELLED) : refusal(e));
      setPending(false);
    }
    await client.invalidateQueries({ queryKey: key(employmentId) });
    for (const read of ['as-of', 'employment', 'timeline']) void client.invalidateQueries({ queryKey: ['hrm', read] });
    const made = lost && rows().find((c) => !before.has(c.id) && c.startDate === body.startDate);
    if (made) setFailed(t('con.unsure.found', { no: isolate(made.contractNo) }));
  };
  return (
    <Dialog title={renews ? t('con.renew.title', { no: isolate(renews.contractNo) }) : t('con.new')} isOpen onOpenChange={(open) => { if (!open && !pending) onClose(); }}
      actions={(close) => (<>
        <Button isDisabled={pending} onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={pending} onPress={() => { void save(); }}>{t('con.save')}</Button>
      </>)}>
      {renews && <p>{t('con.renew.help')}</p>}
      {failed && <Banner tone="danger">{failed}</Banner>}
      <IsoDateField label={t('con.field.start')} value={shownStart} onChange={(v) => { setTouched(true); setStart(v); }} isRequired error={errors.startDate ?? null} />
      <IsoDateField label={t('con.field.end')} value={end} onChange={setEnd} error={errors.endDate ?? null} help={t('con.field.end.help')} />
      <TextField label={t('con.field.notice')} help={noticeHelp} inputMode="numeric" maxLength={3} value={notice} onChange={setNotice} error={errors.renewalNoticeDays ?? null} />
      <h3>{t('con.terms')}</h3>
      {kept === null ? <p>{t('con.terms.kept')}</p> : (
        <>
          <p className="erp-help">{t('con.terms.help')}</p>
          {errors.terms && <p className="erp-field-error" role="alert">{errors.terms}</p>}
          {terms.map((x, i) => (
            <div key={x.id} className="erp-row erp-wrap" role="group" aria-label={`${t('con.term.name')} ${formatInteger(i + 1, numbers)}`}>
              <TextField label={t('con.term.name')} value={x.name} onChange={(name) => change(x.id, { name })} maxLength={100} error={errors[`term${x.id}`] ?? null} />
              <TextField label={t('con.term.text')} value={x.text} onChange={(text) => change(x.id, { text })} maxLength={1000} />
              <IconButton label={t('con.term.remove', { n: formatInteger(i + 1, numbers) })} icon={<X size={16} aria-hidden="true" />} onPress={() => setTerms((all) => all.filter((y) => y.id !== x.id))} />
            </div>
          ))}
          <div><Button onPress={() => { const id = next.current++; setTerms((all) => [...all, { id, name: '', text: '' }]); }}>{t('con.term.add')}</Button></div>
        </>
      )}
    </Dialog>
  );
}
