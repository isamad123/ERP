// Many employees at once (slice S1.87b, gap part G3 line B2; FR-HRM-EMP-12, FR-HRM-PAY-01, R-2590 to R-2595): what changes (pay group, unit, manager, grade, place of work or position), who, and from when; then who would change, the approval of a second person, and the change itself.
// It is the bulk update of S1.73a (its preview, approval, apply and rollback); this page only chooses its values by name. The server decides every step again. `BulkSummary` is also what the approver sees.
import { useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { bulkUpdateItems, bulkUpdates, type BulkUpdate } from '@erp/generated/api/hrm';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast, type Option, type Status } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, viaGenerated } from '../../api/employees';
import { companyName, useShell } from '../../shell/context';
import { BulkValue, BulkValuePicker, useBulkFields, type BulkFieldCode } from './employee-bulk-value';
import { EmployeePicker, IsoDateField, personName, useCompanyOptions } from './employee-pickers';
import { BULK_PATH, EMPLOYEES_PATH, useDay, useRefusal } from './employees-common';
import './employee-changes-messages';
import '../kernel/approvals.css';
import './employees.css';
import { everyPage } from '../../api/every-page';
import { RecordPicker } from '../organization/org-record-picker';

const KEY = ['hrm', 'bulk-updates'];
const CHIP: Record<string, Status> = {
  draft: 'draft', pending_approval: 'pending', approved: 'approved', applying: 'pending', applied: 'active', rollback_pending: 'pending', rollback_approved: 'approved', rolling_back: 'pending',
  rolled_back: 'inactive', rejected: 'inactive', cancelled: 'inactive',
};
const ALL = '__all';

/** Whom the change reached, also after it was put back or left as it is because of a later change. */
const changed = (b: BulkUpdate): number => b.appliedCount + b.rolledBackCount + b.changedSinceCount;

function useShown() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  return {
    day: useDay(),
    count: (n: number) => formatInteger(n, numbers),
    status: (s: string) => <StatusChip status={CHIP[s] ?? 'info'} label={t(`blk.status.${s}` as MessageKey)} />,
  };
}

export default function EmployeeBulkScreen() {
  return <Routes><Route index element={<BulkStart />} /><Route path=":id" element={<BulkPage />} /></Routes>;
}

/** Every bulk update, newest first (the generated list is oldest first). */
async function allBatches(signal?: AbortSignal): Promise<BulkUpdate[]> {
  const all = await everyPage<BulkUpdate>((page) => { signal?.throwIfAborted(); return viaGenerated(bulkUpdates.list(page)); });
  return all.reverse();
}

function BulkStart() {
  const { t } = useText();
  const { can, writable, me, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const navigate = useNavigate();
  const refusal = useRefusal();
  const shown = useShown();
  useDocumentTitle(t('blk.title'));
  const companies = me.companies.filter((c) => can('hrm.bulk_updates.create', c.id));
  const [companyId, setCompanyId] = useState((companies.find((c) => c.id === activeCompany?.id) ?? companies[0])?.id ?? '');
  const offered = useBulkFields(companyId);
  const [chosen, setChosen] = useState<BulkFieldCode>('pay_group_id');
  const field = offered.find((f) => f.code === chosen) ?? offered[0];
  const isGroup = field?.code === 'pay_group_id';
  const units = useCompanyOptions('units', companyId);
  const [value, setValue] = useState('');
  const [unit, setUnit] = useState(ALL);
  const [theirManager, setTheirManager] = useState<Option | null>(null);
  const [without, setWithout] = useState(true);
  const [from, setFrom] = useState('');
  const [reason, setReason] = useState('');
  const [missing, setMissing] = useState(false);
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const batches = useQuery({ queryKey: [...KEY, 'all'], enabled: can('hrm.bulk_updates.read'), queryFn: ({ signal }) => allBatches(signal) });
  if (!can('hrm.bulk_updates.read')) return <div className="erp-page"><PageHeader title={t('blk.title')} /><EmptyState title={t('blk.denied')} /></div>;
  // Everybody at once is never asked by accident (R-955): a unit, the people of one manager, or (for a pay group) those without one.
  const onlyWithout = isGroup && without;
  const nobody = unit === ALL && !theirManager && !onlyWithout;
  const preview = async () => {
    setMissing(true);
    if (!field || !value || !from || nobody) return;
    setBusy(true);
    setProblem(null);
    try {
      const made = await employeesApi.bulkCreate({
        companyId, field: field.name, value, kind: field.kind, reasonCode: field.reason, effectiveDate: from, ...(reason.trim() ? { reason: reason.trim() } : {}),
        selection: { mode: 'filter', filter: { ...(unit === ALL ? {} : { orgUnitId: unit }), ...(theirManager ? { managerEmploymentId: theirManager.id } : {}), ...(onlyWithout ? { withoutPayGroup: true } : {}) } },
      });
      void navigate(`${BULK_PATH}/${made.id}`);
    } catch (e) { setProblem(refusal(e)); setBusy(false); }
  };
  const need = (empty: boolean) => (missing && empty ? t('emp.error.required') : null);
  return (
    <div className="erp-page">
      <PageHeader title={t('blk.title')} description={t('blk.description')} />
      {companies.length > 0 && writable && (!field ? <Banner tone="info">{t('blk.noGroups')}</Banner> : (
        <section className="erp-card erp-emp-filter-card erp-stack" aria-label={t('blk.new')}>
          {problem && <Banner tone="danger">{problem}</Banner>}
          <div className="erp-emp-grid">
            {companies.length > 1 && <SelectField label={t('emp.field.company')} options={companies.map((c) => ({ id: c.id, label: companyName(c, lang), detail: c.code }))} value={companyId} onChange={(v) => { setCompanyId(v); setValue(''); setUnit(ALL); setTheirManager(null); }} />}
            <SelectField label={t('blk.what')} options={offered.map((f) => ({ id: f.code, label: t(`chg.field.${f.code}` as MessageKey) }))} value={field.code} onChange={(v) => { setChosen(v as BulkFieldCode); setValue(''); }} />
            <BulkValuePicker key={`${companyId} ${field.code}`} field={field.code} companyId={companyId} value={value} onChange={setValue} asOf={from} error={need(!value)} />
            <RecordPicker emptyId={ALL} label={t('emp.col.unit')} isDisabled={units.isPending} options={[{ id: ALL, label: t('blk.unit.all') }, ...units.options]} value={unit} onChange={setUnit} help={t('blk.unit.help')} error={missing && nobody ? t(isGroup ? 'blk.nobody' : 'blk.nobody.other') : null} />
            <EmployeePicker label={t('blk.theirManager')} mode="employment" companyId={companyId} value={theirManager} onChange={setTheirManager} />
            <IsoDateField label={t('blk.from')} isRequired value={from} onChange={setFrom} error={need(!from)} />
            <TextField label={t('blk.reason')} value={reason} onChange={setReason} maxLength={500} />
          </div>
          {isGroup && <CheckboxField label={t('blk.without')} isSelected={without} onChange={setWithout} />}
          {isGroup && <p className="erp-muted">{t('blk.from.help')}</p>}
          <div><Button variant="primary" isPending={busy} onPress={() => { void preview(); }}>{t('blk.preview')}</Button></div>
        </section>
      ))}
      <h2 className="erp-emp-h3">{t('blk.list')}</h2>
      {batches.isPending && <Skeleton lines={4} />}
      {batches.isError && <ErrorPanel title={t('emp.error.load')} message={refusal(batches.error)} />}
      {batches.data && (batches.data.length === 0 ? <EmptyState title={t('blk.list.empty')} /> : (
        <ScrollRegion label={t('blk.list')}>
          <table className="erp-table erp-table-stack" aria-label={t('blk.list')}>
            <thead><tr><th scope="col">{t('blk.col.made')}</th><th scope="col">{t('blk.what')}</th><th scope="col">{t('blk.col.value')}</th><th scope="col">{t('blk.from')}</th><th scope="col">{t('blk.col.people')}</th><th scope="col">{t('emp.col.status')}</th></tr></thead>
            <tbody>{batches.data.map((b) => (
              <tr key={b.id}>
                <th scope="row"><Link href={`${BULK_PATH}/${b.id}`} aria-label={t('blk.open', { day: shown.day(b.createdAt.slice(0, 10)) })}>{shown.day(b.createdAt.slice(0, 10))}</Link></th>
                <td>{t(`chg.field.${b.fieldCode}` as MessageKey)}</td><td><BulkValue field={b.fieldCode} value={b.newValue} companyId={b.companyId} /></td><td>{shown.day(b.effectiveDate)}</td><td>{shown.count(b.plannedCount + changed(b) + b.failedCount)}</td><td>{shown.status(b.status)}</td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      ))}
    </div>
  );
}

/** What a bulk update changes and for whom, by name: on its page and under the approver's task. Another field than the pay group shows the server's words for it. */
export function BulkSummary({ id }: { id: string }) {
  const { t, server } = useText();
  const { can } = useShell();
  const refusal = useRefusal();
  const shown = useShown();
  const batch = useQuery({ queryKey: [...KEY, id], queryFn: () => viaGenerated(bulkUpdates.get(id)), retry: false });
  const people = useInfiniteQuery({
    queryKey: [...KEY, id, 'people'], initialPageParam: undefined as string | undefined, retry: false,
    queryFn: async ({ pageParam, signal }) => {
      const page = await viaGenerated(bulkUpdateItems.list({ bulkUpdateId: id, limit: 50, ...(pageParam ? { after: pageParam } : {}) }));
      const named = page.items.length > 0 && can('hrm.employments.read') ? (await employeesApi.byIds(page.items.map((i) => i.employmentId), signal)).items : [];
      return { next: page.next, items: page.items.map((i) => ({ ...i, person: named.find((p) => p.id === i.employmentId) ?? null })) };
    },
    getNextPageParam: (last) => last.next ?? undefined,
  });
  if (batch.isPending) return <Skeleton lines={5} />;
  if (batch.isError) return <ErrorPanel title={t('emp.error.load')} message={refusal(batch.error)} />;
  const b = batch.data;
  const value = (v: string | null | undefined) => <BulkValue field={b.fieldCode} value={v} companyId={b.companyId} />;
  const rows = people.data?.pages.flatMap((p) => p.items) ?? [];
  const facts: [string, React.ReactNode][] = [
    [t(`chg.field.${b.fieldCode}` as MessageKey), value(b.newValue)], [t('blk.from'), shown.day(b.effectiveDate)],
    [t('blk.fact.change'), shown.count(b.plannedCount + changed(b))], [t('blk.item.unchanged'), shown.count(b.unchangedCount)], [t('blk.fact.blocked'), shown.count(b.blockedCount + b.failedCount)],
    ...(b.reason ? [[t('blk.reason'), <bdi key="r">{b.reason}</bdi>] as [string, React.ReactNode]] : []),
  ];
  return (
    <div className="erp-stack">
      {b.status === 'rollback_pending' && <p>{t('blk.back.explain')}</p>}
      <dl className="erp-facts">{facts.map(([k, v]) => <div key={k}><dt>{k}</dt><dd>{v}</dd></div>)}</dl>
      {people.isPending && <Skeleton lines={4} />}
      {people.isError && <ErrorPanel title={t('emp.error.load')} message={refusal(people.error)} />}
      {rows.length > 0 && (
        <ScrollRegion label={t('blk.people')}>
          <table className="erp-table erp-table-stack" aria-label={t('blk.people')}>
            <thead><tr><th scope="col">{t('emp.col.name')}</th><th scope="col">{t('emp.col.number')}</th><th scope="col">{t('blk.col.before')}</th><th scope="col">{t('blk.col.result')}</th></tr></thead>
            <tbody>{rows.map((r) => (
              <tr key={r.id}>
                <th scope="row"><bdi>{r.person ? personName(r.person) || r.person.employeeNo : t('blk.person.hidden')}</bdi></th><td><bdi>{r.person?.employeeNo ?? ''}</bdi></td><td>{value(r.replacedAt ? r.replacedValue : r.oldValue)}</td>
                <td>{t(`blk.item.${r.status === 'failed' ? 'blocked' : r.status === 'applied' && r.message ? 'rollback_failed' : r.status}` as MessageKey)}{r.message ? <>: {server(r.message) ?? r.message}{r.possibleFrom && <> {t('chg.possibleFrom', { day: shown.day(r.possibleFrom) })}</>}</> : null}</td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollRegion>
      )}
      {people.hasNextPage && <div><Button variant="secondary" isPending={people.isFetchingNextPage} onPress={() => { void people.fetchNextPage(); }}>{t('emp.more')}</Button></div>}
    </div>
  );
}

function BulkPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { can, writable } = useShell();
  const client = useQueryClient();
  const toast = useToast();
  const refusal = useRefusal();
  const shown = useShown();
  useDocumentTitle(t('blk.title'));
  const [busy, setBusy] = useState(false);
  const [left, setLeft] = useState<number | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [asking, setAsking] = useState(false);
  const [day, setDay] = useState('');
  const batch = useQuery({ queryKey: [...KEY, id], queryFn: () => viaGenerated(bulkUpdates.get(id)), retry: false });
  if (batch.isPending) return <div className="erp-page"><Skeleton /></div>;
  if (batch.isError) return <div className="erp-page"><PageHeader title={t('blk.title')} /><ErrorPanel title={t('emp.error.load')} message={refusal(batch.error)} /></div>;
  const b = batch.data;
  const act = async (work: () => Promise<unknown>) => {
    setBusy(true);
    setProblem(null);
    try { await work(); toast.success(t('chg.saved')); } catch (e) {
      const from = e instanceof ApiProblem && e.extensions['possibleFrom']; // R-2635
      setProblem(refusal(e) + (typeof from === 'string' ? ` ${t('chg.possibleFrom', { day: shown.day(from) })}` : ''));
    } finally {
      setBusy(false); setLeft(null); setAsking(false);
      await client.invalidateQueries({ queryKey: KEY });
    }
  };
  // The server takes 50 people at a time, those tried longest ago first, so this many calls try everybody once. Leaving the page loses nothing: the same button goes on.
  const all = (action: 'apply' | 'rollback', people: number) => async () => {
    for (let calls = Math.ceil(people / 50); calls > 0; calls--) setLeft((await employeesApi.bulkAction(b.id, action, { limit: 50 })).remaining ?? 0);
  };
  const mayMake = writable && can('hrm.bulk_updates.create', b.companyId);
  const mayApply = writable && can('hrm.bulk_updates.apply', b.companyId);
  const nothing = b.status === 'draft' && b.plannedCount === 0;
  return (
    <div className="erp-page">
      <PageHeader title={t('blk.title')} breadcrumbs={[{ label: t('emp.title'), href: EMPLOYEES_PATH }, { label: t('blk.title'), href: BULK_PATH }]} actions={<>
        {b.status === 'draft' && mayMake && !nothing && <Button variant="primary" isPending={busy} onPress={() => { void act(() => employeesApi.bulkAction(b.id, 'submit')); }}>{t('blk.submit')}</Button>}
        {['approved', 'applying'].includes(b.status) && mayApply && <Button variant="primary" isPending={busy} onPress={() => { void act(all('apply', b.plannedCount)); }}>{t('blk.apply')}</Button>}
        {['rollback_approved', 'rolling_back'].includes(b.status) && mayApply && <Button variant="primary" isPending={busy} onPress={() => { void act(all('rollback', b.appliedCount)); }}>{t('blk.rollback.run')}</Button>}
        {b.status === 'applied' && mayApply && b.appliedCount > 0 && <Button variant="secondary" isDisabled={busy} onPress={() => setAsking(true)}>{t('blk.rollback')}</Button>}
        {['draft', 'approved'].includes(b.status) && mayMake && <Button variant="quiet" isDisabled={busy} onPress={() => { void act(() => employeesApi.bulkAction(b.id, 'cancel')); }}>{t('blk.cancel')}</Button>}
      </>} />
      <p>{shown.status(b.status)}</p>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {left !== null && left > 0 && <p role="status">{t('blk.left', { count: shown.count(left) })}</p>}
      {nothing && <Banner tone="info">{t('blk.nothing')}</Banner>}
      {['pending_approval', 'rollback_pending'].includes(b.status) && <Banner tone="info">{t('blk.waiting')}</Banner>}
      {!busy && (b.failedCount > 0 || b.status === 'rolling_back') && <Banner tone="warning">{t('blk.failed')}</Banner>}
      <BulkSummary id={b.id} />
      {asking && (
        <Dialog title={t('blk.rollback')} isOpen onOpenChange={(o) => { if (!o) setAsking(false); }} actions={() => <>
          <Button variant="secondary" onPress={() => setAsking(false)}>{t('common.back')}</Button>
          <Button variant="primary" isPending={busy} onPress={() => { void act(() => employeesApi.bulkAction(b.id, 'rollback', { reasonCode: b.reasonCode, ...(day ? { effectiveDate: day } : {}) })); }}>{t('blk.submit')}</Button>
        </>}>
          <div className="erp-stack"><p>{t('blk.rollback.help')}</p><IsoDateField label={t('blk.rollback.from')} value={day} onChange={setDay} /></div>
        </Dialog>
      )}
    </div>
  );
}
