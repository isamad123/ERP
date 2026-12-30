// One-time pay inputs (slice S1.86 item 5; FR-HRM-PAY-07, GHR-06, FR-XM-32): the inputs of a pay group's period, one typed by hand, cancelling one no run has used, and the way to the import from a file.
// The server decides what may be entered (the component, the period, the pay group, never one's own pay) and says why not.
import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, PageHeader, ScrollRegion, SelectField, StatusChip, TextField, useToast, type Option, type Status } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { payApi, type CalendarPeriod } from '../../api/pay';
import { salaryApi, type InputRow, type InputsWaiting, type PersonOf } from '../../api/salary';
import { useAnswerWords, useChange } from '../../app/answer';
import { companyName, useShell } from '../../shell/context';
import { EmployeePicker } from '../hr/employee-pickers';
import { decimalText } from './salary-model';
import { ChangeDialog, CONFIDENTIAL, LoadProblem, Loading, SALARY_KEY, useCode, useShown, useTodayIso } from './salary-parts';

const CHIP: Record<string, Status> = { pending: 'pending', consumed: 'approved', cancelled: 'inactive' };
const ALL = 'all';

export default function InputsScreen() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me, can, writable } = useShell();
  const navigate = useNavigate();
  const shown = useShown();
  const today = useTodayIso();
  useDocumentTitle(t('sal.in.title'));
  const [groupId, setGroupId] = useState<string | null>(null);
  const [periodId, setPeriodId] = useState<string | null>(null);
  const [status, setStatus] = useState(ALL);
  const [adding, setAdding] = useState(false);
  const groups = useQuery({ queryKey: ['hrm', 'pay', 'groups'], queryFn: () => payApi.groups(), retry: false });
  // Two companies may both have a group MONTHLY: then each is named with its company (review L5).
  const companies = new Set(groups.data?.items.map((g) => g.companyId));
  const companyOf = (id: string | undefined) => { const c = me.companies.find((x) => x.id === id); return c ? companyName(c, locale) : ''; };
  const group = groups.data?.items.find((g) => g.id === groupId) ?? groups.data?.items.find((g) => g.isActive) ?? null;
  const calendar = useQuery({ queryKey: ['hrm', 'pay', 'calendar', group?.id, null], queryFn: () => payApi.calendar(group?.id ?? null, null), enabled: group !== null, retry: false });
  const periods = calendar.data?.items ?? [];
  // The period people work on: the one of today, else the first that is not closed.
  const period = periods.find((p) => p.id === periodId) ?? periods.find((p) => p.startDate <= today && p.endDate >= today) ?? periods.find((p) => p.status !== 'closed') ?? periods[0] ?? null;
  const span = (p: CalendarPeriod) => t('sal.fromTo', { from: shown.day(p.startDate), to: shown.day(p.endDate) });
  const mayAdd = writable && group !== null && can('hrm.pay_inputs.create', group.companyId);
  const failed = groups.error ?? calendar.error;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('sal.in.title')} description={t('sal.in.description')} actions={mayAdd && period ? (
        <div className="erp-row erp-wrap">
          {can('itg.imports.manage') && <Button variant="secondary" onPress={() => { void navigate('/admin/imports?type=hrm.pay_inputs'); }}>{t('sal.in.import')}</Button>}
          <Button variant="primary" onPress={() => setAdding(true)}>{t('sal.in.add')}</Button>
        </div>) : undefined} />
      {failed ? <LoadProblem error={failed} retry={() => { void groups.refetch(); void calendar.refetch(); }} /> : groups.isPending || (group && calendar.isPending) ? <Loading /> : (
        <>
          {mayAdd && can('itg.imports.manage') && <p className="erp-muted">{t('sal.in.import.help')}</p>}
          <div className="erp-row erp-wrap">
            <SelectField label={t('sal.in.group')} options={(groups.data?.items ?? []).map((g) => ({ id: g.id, label: companies.size > 1 ? `${g.code} · ${companyOf(g.companyId)}` : g.code }))} value={group?.id ?? null} onChange={(id) => { setGroupId(id); setPeriodId(null); }} />
            <SelectField label={t('sal.in.period')} options={periods.map((p) => ({ id: p.id, label: span(p) }))} value={period?.id ?? null} onChange={setPeriodId} />
            <SelectField label={t('sal.in.status')} options={[ALL, 'pending', 'consumed', 'cancelled'].map((s) => ({ id: s, label: t(`sal.status.${s as 'all'}`) }))} value={status} onChange={setStatus} />
          </div>
          {!period ? <EmptyState title={t('sal.in.noPeriods')} /> : <Inputs key={`${period.id}-${status}`} periodId={period.id} status={status === ALL ? '' : status} companyId={period.companyId} />}
          {adding && period && <AddDialog period={period} span={span(period)} onClose={() => setAdding(false)} />}
        </>
      )}
    </div>
  );
}

const fullName = (p: PersonOf | undefined) => [p?.person?.firstName, p?.person?.middleName, p?.person?.lastName].filter(Boolean).join(' ');

function Inputs({ periodId, status, companyId }: { periodId: string; status: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const shown = useShown();
  const code = useCode();
  const [cancelling, setCancelling] = useState<{ row: InputRow; who: string } | null>(null);
  const list = useInfiniteQuery({
    queryKey: [...SALARY_KEY, 'inputs', periodId, status], initialPageParam: '', ...CONFIDENTIAL,
    queryFn: async ({ pageParam, signal }) => {
      const page = await salaryApi.inputs({ payPeriodId: periodId, status, after: pageParam }, signal);
      const ids = [...new Set(page.items.map((r) => r.employmentId))];
      const people = ids.length > 0 && can('hrm.employments.read') ? (await salaryApi.people(ids, signal)).items : [];
      return { ...page, people };
    },
    getNextPageParam: (last) => last.next ?? undefined,
  });
  const components = useQuery({ queryKey: [...SALARY_KEY, 'components', companyId], queryFn: ({ signal }) => salaryApi.components(companyId, signal), enabled: can('hrm.pay_components.read', companyId) });
  const waiting = useQuery({ queryKey: [...SALARY_KEY, 'inputs', periodId, 'waiting'], queryFn: ({ signal }) => salaryApi.inputsWaiting(periodId, signal), retry: false });
  if (list.isPending) return <Loading />;
  if (list.isError) return <LoadProblem error={list.error} retry={() => { void list.refetch(); }} />;
  const rows = list.data.pages.flatMap((p) => p.items);
  const people = new Map(list.data.pages.flatMap((p) => p.people).map((p) => [p.id, p]));
  const mayCancel = writable && can('hrm.pay_inputs.cancel', companyId);
  const waits = waiting.data && waiting.data.requests + waiting.data.ended > 0 ? <Waiting waiting={waiting.data} /> : null;
  if (rows.length === 0) return <>{waits}<EmptyState title={t('sal.in.none')} /></>;
  return (
    <>
      {waits}
      <ScrollRegion label={t('sal.in.table')}>
        <table className="erp-table erp-run-table" aria-label={t('sal.in.table')}>
          <thead><tr>
            <th scope="col">{t('sal.col.employee')}</th><th scope="col">{t('sal.col.component')}</th><th scope="col" className="erp-run-num">{t('sal.col.amount')}</th><th scope="col" className="erp-run-num">{t('sal.col.units')}</th>
            <th scope="col">{t('sal.in.source')}</th><th scope="col">{t('sal.in.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('sal.col.actions')}</span></th>
          </tr></thead>
          <tbody>{rows.map((r) => {
            const person = people.get(r.employmentId);
            const who = [person?.employeeNo, fullName(person)].filter(Boolean).join(' ');
            return (
              <tr key={r.id}>
                <th scope="row"><bdi>{who}</bdi></th>
                <td><bdi className="erp-code">{components.data?.find((c) => c.id === r.componentId)?.code}</bdi></td>
                <td className="erp-run-num">{r.amount === undefined ? t('sal.hidden') : r.amount === null ? '' : shown.money(r.amount, r.currencyCode)}</td>
                <td className="erp-run-num">{r.units === null ? '' : shown.decimal(r.units)}</td>
                <td>{code('source', r.sourceType)}</td>
                <td><StatusChip status={CHIP[r.status] ?? 'info'} label={code('status', r.status)} /></td>
                <td>{waiting.data?.cancelling.includes(r.id) ? <span className="erp-muted">{t('sal.in.cancel.asked')}</span> : mayCancel && r.status === 'pending' && <Button variant="secondary" aria-label={t('sal.in.cancel.of', { who })} onPress={() => setCancelling({ row: r, who })}>{t('sal.in.cancel')}</Button>}</td>
              </tr>
            );
          })}</tbody>
        </table>
      </ScrollRegion>
      {list.hasNextPage && <div><Button variant="secondary" isPending={list.isFetchingNextPage} onPress={() => { void list.fetchNextPage(); }}>{t('sal.in.more')}</Button></div>}
      {cancelling && <CancelDialog {...cancelling} onClose={() => setCancelling(null)} />}
    </>
  );
}

/** A change of the period's inputs: sent once, its answer in words, and the page read again (`app/answer.tsx`); `done` says what happened. */
function useInputsChange() {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const reread = () => queryClient.invalidateQueries({ queryKey: [...SALARY_KEY, 'inputs'] });
  return { ...useChange(useAnswerWords(t('sal.error')), reread), done: (text: Parameters<typeof t>[0]) => { toast.success(t(text)); return reread(); } };
}

/** What nobody has decided in the period (it waits for a payroll manager, or ended by age), and the reader's own requests, each with the way back while nobody has decided it. */
function Waiting({ waiting }: { waiting: InputsWaiting }) {
  const { t } = useText();
  const { writable } = useShell();
  const shown = useShown();
  const change = useInputsChange();
  return (
    <Banner tone="info">
      {waiting.requests > 0 && <p>{t('sal.in.waiting', { count: waiting.requests })}</p>}
      {waiting.ended > 0 && <p>{t('sal.in.ended', { count: waiting.ended })}</p>}
      {waiting.own.length > 0 && (
        <ul aria-label={t('sal.in.own')} className="erp-stack">{waiting.own.map((r) => {
          const asked = t(`sal.in.own.${r.kind}`, { lines: r.lines, when: shown.moment(r.requestedAt) });
          const what = r.ended ? t('sal.in.own.ended', { what: asked }) : asked;
          return <li key={r.requestId} className="erp-row erp-wrap"><span>{what}</span>{writable && <Button variant="secondary" isDisabled={change.busy} aria-label={`${t('sal.in.takeBack')}: ${what}`} onPress={() => { void change.run(() => salaryApi.takeBack(r.requestId), () => change.done('sal.in.takenBack')); }}>{t('sal.in.takeBack')}</Button>}</li>;
        })}</ul>
      )}
      {change.problem && <p role="alert">{change.problem}</p>}
    </Banner>
  );
}

function CancelDialog({ row, who, onClose }: { row: InputRow; who: string; onClose: () => void }) {
  const { t } = useText();
  const change = useInputsChange();
  const cancel = () => change.run(() => salaryApi.cancelInput(row.id), (answer) => { onClose(); return change.done(answer?.status === 'pending' ? 'sal.in.waits' : 'sal.in.cancelled'); });
  return (
    <Dialog title={t('sal.in.cancel.title')} role="alertdialog" isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => <><Button variant="secondary" isDisabled={change.busy} onPress={onClose}>{t('sal.in.keep')}</Button><Button variant="danger" isPending={change.busy} onPress={() => { void cancel(); }}>{t('sal.in.cancel')}</Button></>}>
      <p>{t('sal.in.cancel.body', { who })}</p>
      {change.problem && <Banner tone="danger">{change.problem}</Banner>}
    </Dialog>
  );
}

function AddDialog({ period, span, onClose }: { period: CalendarPeriod; span: string; onClose: () => void }) {
  const { t } = useText();
  const code = useCode();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [who, setWho] = useState<Option | null>(null);
  const [componentId, setComponentId] = useState<string | null>(null);
  const [amount, setAmount] = useState('');
  const [units, setUnits] = useState('');
  const [source, setSource] = useState('manual');
  const [tried, setTried] = useState(false);
  const components = useQuery({ queryKey: [...SALARY_KEY, 'components', period.companyId], queryFn: ({ signal }) => salaryApi.components(period.companyId, signal) });
  const versions = useQuery({ queryKey: [...SALARY_KEY, 'versions', period.endDate], queryFn: ({ signal }) => salaryApi.versions(period.endDate, signal) });
  // What the server takes: a component that allows one-time amounts or is entered by hand, and is not worked out by law.
  const choices = (components.data ?? []).filter((c) => {
    const v = versions.data?.find((x) => x.componentId === c.id);
    return c.isActive && v && !v.statutoryFlags.statutory && (c.isOneTimeAllowed || v.method === 'manual');
  });
  const bad = (x: string) => x.trim() !== '' && decimalText(x) === null;
  const neither = amount.trim() === '' && units.trim() === '';
  const both = amount.trim() !== '' && units.trim() !== '';
  return (
    <ChangeDialog title={t('sal.in.add')} action={t('sal.save')} help={t('sal.in.add.help', { period: span })} onClose={onClose}
      ready={() => { setTried(true); return who !== null && componentId !== null && !neither && !both && !bad(amount) && !bad(units); }}
      send={() => salaryApi.addInput({
        employmentId: who?.id ?? '', payPeriodId: period.id, componentId: componentId ?? '', sourceType: source as 'manual' | 'bonus',
        ...(amount.trim() ? { amount: decimalText(amount) ?? '' } : {}), ...(units.trim() ? { units: decimalText(units) ?? '' } : {}),
      })}
      onDone={async (answer) => { toast.success(t(answer?.status === 'pending' ? 'sal.in.waits' : 'sal.in.added')); onClose(); await queryClient.invalidateQueries({ queryKey: [...SALARY_KEY, 'inputs'] }); }}>
      <EmployeePicker label={t('sal.col.employee')} mode="employment" value={who} onChange={setWho} isRequired error={tried && who === null ? t('sal.need.choice') : null} />
      <SelectField label={t('sal.col.component')} isRequired options={choices.map((c) => ({ id: c.id, label: c.code }))} value={componentId} onChange={setComponentId} error={tried && componentId === null ? t('sal.need.choice') : null}
        help={t(versions.isSuccess && components.isSuccess && choices.length === 0 ? 'sal.in.noComponents' : 'sal.in.component.help')} />
      <TextField label={t('sal.col.amount')} autoComplete="off" maxLength={24} value={amount} onChange={setAmount} error={tried && (bad(amount) || neither) ? t(neither ? 'sal.in.need' : 'sal.need.number') : null} />
      <TextField label={t('sal.col.units')} autoComplete="off" maxLength={24} value={units} onChange={setUnits} help={t('sal.in.units.help')} error={tried && (bad(units) || both) ? t(both ? 'sal.in.either' : 'sal.need.number') : null} />
      <SelectField label={t('sal.in.source')} options={['manual', 'bonus'].map((s) => ({ id: s, label: code('source', s) }))} value={source} onChange={setSource} />
    </ChangeDialog>
  );
}
