// Travel requests (slice S1.75d; FR-HRM-EXP-04, FR-XM-29, FR-XM-32, GHR-06): the list at `/travel-requests`, the form at `/travel-requests/new` and one trip at `/travel-requests/:id`, the link of
// the approvals inbox. A draft has its itinerary, estimate and, when needed, an advance. Finance records the payout and the return of the advance here; the trip's claims use it when they are
// approved. Nothing is deducted from salary. Amounts the person may not see are shown as "hidden". The server checks everything again and its words are shown as they come.
import { useState } from 'react';
import { Route, Routes, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { EngineProvider, ListPage, useDocumentTitle, type EngineApi, type Row, type TableMetadata } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import metadataJson from '@erp/generated/metadata/hrm.travel_requests.json';
import { ApiProblem, sendText } from '../../api/client';
import { useAnswerWords, useChange } from '../../app/answer';
import { expensesApi, isPositive } from '../../api/expenses';
import { MODES, travelApi, type TravelMode, type TripBody, type TripStatus, type TripView } from '../../api/travel';
import { useShell } from '../../shell/context';
import { trimZeros } from './expense-model';
import { Money, useExpenseRefusal } from './expense-parts';
import { peopleCells } from './expense-people';
import { useCompanyOptions } from './expenses';
import './expenses.css';
import './trips-messages';

const api: EngineApi = { send: sendText };
const cells = peopleCells(travelApi.people);
export const TRIPS_PATH = '/travel-requests';
const CHIP: Record<TripStatus, Status> = { draft: 'draft', submitted: 'pending', approved: 'approved', rejected: 'rejected', cancelled: 'inactive', closed: 'inactive' };

export default function TripsScreen() {
  return (
    <EngineProvider api={api}>
      <Routes><Route index element={<TripList />} /><Route path="new" element={<NewTrip />} /><Route path=":id" element={<TripPage />} /></Routes>
    </EngineProvider>
  );
}

function TripList() {
  const navigate = useNavigate();
  const { can, writable, activeCompany } = useShell();
  const { t } = useText();
  return (
    <ListPage metadata={metadataJson as TableMetadata} cells={cells} columns={['requestNo', 'employmentId', 'purpose', 'startDate', 'endDate', 'status', 'currencyCode', 'estimatedCost', 'advanceApproved']}
      companies={{ activeId: activeCompany?.id ?? null, options: useCompanyOptions() }} canCreate={writable && can('hrm.travel_requests.create')} canShare={can('cfg.saved_views.share')}
      canExport={can('itg.exports.run')} description={t('trip.list.description')} onCreate={() => { void navigate(`${TRIPS_PATH}/new`); }}
      onOpen={(row: Row) => { void navigate(`${TRIPS_PATH}/${String(row.id)}`); }} rowLabel={(row) => String(row.requestNo ?? '')} />
  );
}

export function useDay() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (iso: string) => formatDate(`${iso}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

function Denied() {
  const { t } = useText();
  return <EmptyState title={t('trip.denied')}>{t('trip.denied.body')}</EmptyState>;
}

function NewTrip() {
  const { t } = useText();
  const { can } = useShell();
  const refusal = useExpenseRefusal();
  useDocumentTitle(t('trip.new.title'));
  const allowed = can('hrm.travel_requests.create');
  const context = useQuery({ queryKey: ['hrm', 'expenses', 'context', ''], queryFn: ({ signal }) => expensesApi.context(undefined, signal), enabled: allowed && can('hrm.expense_claims.create') });
  const heading = <PageHeader title={t('trip.new.title')} description={t('trip.new.description')} actions={<Link href={TRIPS_PATH}>{t('trip.back')}</Link>} />;
  return (
    <div className="erp-page">{heading}
      {!allowed ? <Denied /> : context.isLoading ? <Skeleton lines={6} />
        : context.isError ? <ErrorPanel title={t('trip.loadError')} message={refusal(context.error)} action={<Button onPress={() => { void context.refetch(); }}>{t('trip.retry')}</Button>} />
          : <TripEditor view={null} currency={context.data?.currencyCode ?? ''} />}
    </div>
  );
}

interface LegDraft { key: number; fromPlace: string; toPlace: string; travelOn: string; mode: TravelMode; notes: string }
const day = (iso: string) => (iso ? parseDate(iso) : null);

function TripEditor({ view, currency }: { view: TripView | null; currency: string }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const queryClient = useQueryClient();
  const [purpose, setPurpose] = useState(view?.purpose ?? '');
  const [start, setStart] = useState(view?.startDate ?? '');
  const [end, setEnd] = useState(view?.endDate ?? '');
  const [cost, setCost] = useState(trimZeros(view?.estimatedCost ?? ''));
  const [advance, setAdvance] = useState(trimZeros(view?.advanceRequested ?? ''));
  const [legs, setLegs] = useState<LegDraft[]>(() => (view?.legs ?? [{ fromPlace: '', toPlace: '', travelOn: '', mode: 'air' as TravelMode }]).map((l, i) => ({ ...l, notes: l.notes ?? '', key: i })));
  const [problem, setProblem] = useState<unknown>(null);
  const fields = problem instanceof ApiProblem ? problem.fieldErrors : {};
  const error = (name: string) => (fields[name]?.[0] ? server(fields[name][0]) ?? t('trip.error') : null);
  const patch = (key: number, change: Partial<LegDraft>) => setLegs((all) => all.map((l) => (l.key === key ? { ...l, ...change } : l)));
  const save = useMutation({
    mutationFn: async (submit: boolean) => {
      const body: TripBody = {
        purpose, startDate: start, endDate: end, estimatedCost: cost.trim(), ...(advance.trim() ? { advanceRequested: advance.trim() } : {}), submit,
        legs: legs.map(({ fromPlace, toPlace, travelOn, mode, notes }) => ({ fromPlace, toPlace, travelOn, mode, ...(notes.trim() ? { notes } : {}) })), ...(view ? { rowVersion: view.rowVersion } : {}),
      };
      // An empty date is left out, so the server names the field that is missing.
      const clean = JSON.parse(JSON.stringify(body, (_k, v: unknown) => (v === '' ? undefined : v))) as TripBody;
      return view ? await travelApi.update(view.id, clean) : await travelApi.create(clean);
    },
    onSuccess: async (saved, submitted) => {
      setProblem(null);
      toast.success(t(submitted ? 'trip.submitted' : 'trip.saved', { no: saved.requestNo }));
      await queryClient.invalidateQueries({ queryKey: ['hrm', 'trips'] });
      await queryClient.invalidateQueries({ queryKey: ['engine', 'hrm.travel_requests'] });
      void navigate(`${TRIPS_PATH}/${saved.id}`, { replace: true });
    },
    onError: setProblem,
  });
  return (
    <div className="erp-stack">
      {view?.returned && <Banner tone="warning">{t('trip.returned')}</Banner>}
      {problem !== null && <Banner tone="danger">{Object.keys(fields).length > 0 ? t('trip.fix') : refusal(problem)}</Banner>}
      <div className="erp-exp-head">
        <TextField label={t('trip.purpose')} isRequired maxLength={500} value={purpose} onChange={setPurpose} error={error('purpose')} />
        <div className="erp-exp-fields">
          <DateField label={t('trip.start')} isRequired value={day(start)} onChange={(v) => setStart(v ? v.toString() : '')} error={error('startDate')} />
          <DateField label={t('trip.end')} isRequired value={day(end)} onChange={(v) => setEnd(v ? v.toString() : '')} error={error('endDate')} />
          <TextField label={t('trip.cost', { currency })} isRequired value={cost} onChange={setCost} error={error('estimatedCost')} />
          <TextField label={t('trip.advance', { currency })} help={t('trip.advance.help')} value={advance} onChange={setAdvance} error={error('advanceRequested')} />
        </div>
      </div>
      <h2>{t('trip.legs')}</h2>
      {error('legs') && <p role="alert">{error('legs')}</p>}
      <ol className="erp-exp-lines">
        {legs.map((l, i) => (
          <li key={l.key} className="erp-card erp-exp-line" aria-label={t('trip.leg.n', { n: i + 1 })}>
            <div className="erp-exp-fields">
              <TextField label={t('trip.leg.from')} isRequired maxLength={120} value={l.fromPlace} onChange={(v) => patch(l.key, { fromPlace: v })} error={error(`legs[${i}].fromPlace`)} />
              <TextField label={t('trip.leg.to')} isRequired maxLength={120} value={l.toPlace} onChange={(v) => patch(l.key, { toPlace: v })} error={error(`legs[${i}].toPlace`)} />
              <DateField label={t('trip.leg.on')} isRequired value={day(l.travelOn)} onChange={(v) => patch(l.key, { travelOn: v ? v.toString() : '' })} error={error(`legs[${i}].travelOn`)} />
              <SelectField label={t('trip.leg.mode')} isRequired value={l.mode} onChange={(v) => patch(l.key, { mode: v as TravelMode })} options={MODES.map((m) => ({ id: m, label: t(`trip.mode.${m}` as MessageKey) }))} />
              <TextField label={t('trip.leg.notes')} maxLength={500} value={l.notes} onChange={(v) => patch(l.key, { notes: v })} error={error(`legs[${i}].notes`)} />
            </div>
            {legs.length > 1 && <Button variant="quiet" onPress={() => setLegs((all) => all.filter((x) => x.key !== l.key))}>{t('trip.leg.remove', { n: i + 1 })}</Button>}
          </li>))}
      </ol>
      <div className="erp-row erp-wrap">
        <Button variant="quiet" onPress={() => setLegs((all) => [...all, { key: Math.max(...all.map((x) => x.key)) + 1, fromPlace: all[all.length - 1]?.toPlace ?? '', toPlace: '', travelOn: '', mode: 'air', notes: '' }])}>{t('trip.leg.add')}</Button>
      </div>
      <div className="erp-row erp-wrap">
        <Button variant="secondary" isDisabled={!writable} isPending={save.isPending && !save.variables} onPress={() => save.mutate(false)}>{t('trip.save')}</Button>
        <Button variant="primary" isDisabled={!writable} isPending={save.isPending && save.variables} onPress={() => save.mutate(true)}>{t('trip.submit')}</Button>
      </div>
    </div>
  );
}

export function useTrip(id: string) {
  return useQuery({ queryKey: ['hrm', 'trips', id], queryFn: ({ signal }) => travelApi.detail(id, signal), enabled: !!id, retry: false });
}

function TripPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const refusal = useExpenseRefusal();
  const trip = useTrip(id);
  useDocumentTitle(trip.data ? t('trip.title', { no: trip.data.requestNo }) : t('trip.titleLoading'));
  const v = trip.data;
  return (
    <div className="erp-page">
      <PageHeader title={v ? t('trip.title', { no: v.requestNo }) : t('trip.titleLoading')} actions={<Link href={TRIPS_PATH}>{t('trip.back')}</Link>} />
      {trip.isPending ? <Skeleton lines={8} /> : trip.isError
        ? (trip.error instanceof ApiProblem && trip.error.status === 404 ? <EmptyState title={t('trip.gone')}>{t('trip.gone.body')}</EmptyState> : trip.error instanceof ApiProblem && trip.error.status === 403 ? <Denied />
          : <ErrorPanel title={t('trip.loadError')} message={refusal(trip.error)} action={<Button onPress={() => { void trip.refetch(); }}>{t('trip.retry')}</Button>} />)
        : v && (v.canEdit ? <><TripEditor key={v.rowVersion} view={v} currency={v.currencyCode} />{!v.returned && <div className="erp-row"><Ending view={v} /></div>}</> : <TripRead view={v} />)}
    </div>
  );
}

/** Facts, itinerary, money and claims of a trip; shared with the approvals card. */
export function TripFacts({ view }: { view: TripView }) {
  const { t } = useText();
  const f = useDay();
  const money = (v: string | null) => <Money value={v} currency={view.currencyCode} />;
  return (
    <div className="erp-stack">
      <dl className="erp-facts">
        <dt>{t('trip.status')}</dt><dd><StatusChip status={CHIP[view.status]} label={t(`trip.status.${view.status}` as MessageKey)} /></dd>
        <dt>{t('trip.employee')}</dt><dd><bdi>{view.employeeNo ?? ''}</bdi></dd>
        <dt>{t('trip.purpose')}</dt><dd><bdi>{view.purpose}</bdi></dd>
        <dt>{t('trip.dates')}</dt><dd>{t('trip.dates.range', { from: f(view.startDate), to: f(view.endDate) })}</dd>
        <dt>{t('trip.facts.cost')}</dt><dd>{money(view.estimatedCost)}</dd>
        {view.hasAdvance && <><dt>{t('trip.facts.asked')}</dt><dd>{money(view.advanceRequested)}</dd></>}
        {view.hasAdvance && view.status !== 'submitted' && <><dt>{t('trip.facts.allowed')}</dt><dd>{view.amountsHidden || view.advanceApproved !== null ? money(view.advanceApproved) : t('trip.none')}</dd></>}
        {view.entries.length > 0 && <><dt>{t('trip.facts.open')}</dt><dd><strong>{money(view.advanceOpen)}</strong></dd></>}
      </dl>
      {view.legsHidden ? <p className="erp-muted">{t('trip.legs.hidden')}</p> : (
        <ScrollRegion label={t('trip.legs')}>
          <table className="erp-table erp-exp-table">
            <caption>{t('trip.legs')}</caption>
            <thead><tr><th scope="col">{t('trip.leg.on')}</th><th scope="col">{t('trip.leg.from')}</th><th scope="col">{t('trip.leg.to')}</th><th scope="col">{t('trip.leg.mode')}</th><th scope="col">{t('trip.leg.notes')}</th></tr></thead>
            <tbody>{view.legs.map((l, i) => <tr key={i}><td>{f(l.travelOn)}</td><td><bdi>{l.fromPlace}</bdi></td><td><bdi>{l.toPlace}</bdi></td><td>{t(`trip.mode.${l.mode}` as MessageKey)}</td><td><bdi>{l.notes ?? ''}</bdi></td></tr>)}</tbody>
          </table>
        </ScrollRegion>)}
    </div>
  );
}

function TripRead({ view }: { view: TripView }) {
  const { t } = useText();
  const f = useDay();
  const { writable, can } = useShell();
  const [record, setRecord] = useState<'paid' | 'returned' | 'written_off' | null>(null);
  const settle = view.canSettle && writable;
  const money = (v: string | null) => <Money value={v} currency={view.currencyCode} />;
  return (
    <div className="erp-stack">
      {view.status === 'submitted' && <p className="erp-muted" role="status">{t('trip.waiting')} <Link href="/approvals">{t('trip.approvals')}</Link></p>}
      <TripFacts view={view} />
      {view.writeOffWaiting && <Banner tone="info">{t('trip.writeOff.waiting')}</Banner>}
      {view.entries.length > 0 && (
        <ScrollRegion label={t('trip.ledger')}>
          <table className="erp-table erp-exp-table">
            <caption>{t('trip.ledger')}</caption>
            <thead><tr><th scope="col">{t('trip.entry.date')}</th><th scope="col">{t('trip.entry.kind')}</th><th scope="col">{t('trip.entry.amount')}</th><th scope="col">{t('trip.entry.reference')}</th></tr></thead>
            <tbody>{view.entries.map((e, i) => (
              <tr key={i}><td>{f(e.entryDate)}</td><td>{t(`trip.entry.${e.kind}` as MessageKey)}</td><td>{money(e.amount)}</td>
                <td>{e.claimId ? <Link href={`/expenses/claims/${e.claimId}`}><bdi>{view.claims.find((c) => c.id === e.claimId)?.claimNo ?? t('trip.claim')}</bdi></Link> : <bdi>{e.reference}</bdi>}</td></tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
      {view.claims.length > 0 && <section aria-label={t('trip.claims')}><h2>{t('trip.claims')}</h2><ul>{view.claims.map((c) => <li key={c.id}><Link href={`/expenses/claims/${c.id}`}><bdi>{c.claimNo}</bdi></Link> {t(`trip.claimStatus.${c.status}` as MessageKey)}</li>)}</ul></section>}
      {view.status === 'approved' && !view.canSettle && <p className="erp-muted">{t('trip.next')} {can('hrm.expense_claims.create') && <Link href={`/expenses/new?trip=${view.id}`}>{t('trip.next.claim')}</Link>}</p>}
      {settle && view.hasAdvance && !view.canPayOut && <p className="erp-muted" role="note">{t('trip.pay.other')}</p>}
      <div className="erp-row erp-wrap">
        {settle && view.hasAdvance && view.canPayOut && <Button variant="primary" onPress={() => setRecord('paid')}>{t('trip.pay')}</Button>}
        {settle && view.entries.length > 0 && <Button variant="secondary" onPress={() => setRecord('returned')}>{t('trip.return')}</Button>}
        {settle && !view.writeOffWaiting && isPositive(view.advanceOpen ?? '') && <Button variant="secondary" onPress={() => setRecord('written_off')}>{t('trip.writeOff')}</Button>}
        {(settle || view.status === 'approved') && <Ending view={view} />}
      </div>
      {record === 'written_off' ? <WriteOffDialog view={view} onClose={() => setRecord(null)} /> : record && <RecordDialog view={view} kind={record} onClose={() => setRecord(null)} />}
    </div>
  );
}

/** Close (finance) or give up (the traveller) a trip, with the server's reason when it cannot be done yet. */
function Ending({ view }: { view: TripView }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const queryClient = useQueryClient();
  const [open, setOpen] = useState(false);
  const closing = view.canSettle;
  const end = useMutation({
    mutationFn: () => (closing ? travelApi.close(view.id) : travelApi.cancel(view.id)),
    onSuccess: async () => { setOpen(false); toast.success(t(closing ? 'trip.closed' : 'trip.cancelled')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'trips'] }); await queryClient.invalidateQueries({ queryKey: ['engine', 'hrm.travel_requests'] }); },
  });
  if (!closing && !can('hrm.travel_requests.create')) return null;
  return (
    <>
      <Button variant={closing ? 'secondary' : 'danger'} isDisabled={!writable} onPress={() => { end.reset(); setOpen(true); }}>{t(closing ? 'trip.close' : 'trip.cancel')}</Button>
      {open && (
        <Dialog title={t(closing ? 'trip.close' : 'trip.cancel')} isOpen onOpenChange={setOpen} actions={(close) => <>
          <Button variant="quiet" onPress={close}>{t('trip.keep')}</Button>
          <Button variant={closing ? 'primary' : 'danger'} isPending={end.isPending} onPress={() => end.mutate()}>{t(closing ? 'trip.close' : 'trip.cancel')}</Button></>}>
          <p>{t(closing ? 'trip.close.body' : 'trip.cancel.body')}</p>
          {end.isError && <Banner tone="danger">{refusal(end.error)}</Banner>}
        </Dialog>)}
    </>
  );
}

/** What is left of an advance and does not come back (B133): asked for with a reason, decided by a second person; the trip can be closed after that. */
function WriteOffDialog({ view, onClose }: { view: TripView; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const change = useChange(useAnswerWords(t('trip.error')), () => queryClient.invalidateQueries({ queryKey: ['hrm', 'trips'] }));
  const send = () => change.run(() => travelApi.writeOff(view.id, reason.trim()), async () => {
    toast.success(t('trip.writeOff.sent'));
    onClose();
    await queryClient.invalidateQueries({ queryKey: ['hrm', 'trips'] });
  });
  return (
    <Dialog title={t('trip.writeOff')} isOpen onOpenChange={(o) => { if (!o && !change.busy) onClose(); }} actions={(close) => <>
      <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('trip.keep')}</Button>
      <Button variant="primary" isDisabled={!reason.trim()} isPending={change.busy} onPress={() => { void send(); }}>{t('trip.writeOff.ask')}</Button></>}>
      <div className="erp-stack">
        <p>{t('trip.writeOff.body')} <strong><Money value={view.advanceOpen} currency={view.currencyCode} /></strong></p>
        {change.problem && <Banner tone="danger">{change.problem}</Banner>}
        <TextAreaField label={t('trip.writeOff.reason')} help={t('trip.writeOff.reason.help')} isRequired maxLength={500} value={reason} onChange={setReason} />
      </div>
    </Dialog>
  );
}

function RecordDialog({ view, kind, onClose }: { view: TripView; kind: 'paid' | 'returned'; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const refusal = useExpenseRefusal();
  const queryClient = useQueryClient();
  const [amount, setAmount] = useState('');
  const [date, setDate] = useState('');
  const [reference, setReference] = useState('');
  const save = useMutation({
    mutationFn: () => travelApi.record(view.id, { kind, amount: amount.trim(), date, reference: reference.trim() }),
    onSuccess: async () => { toast.success(t('trip.recorded')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'trips'] }); onClose(); },
  });
  const fields = save.error instanceof ApiProblem ? save.error.fieldErrors : {};
  const error = (name: string) => (fields[name]?.[0] ? server(fields[name][0]) ?? t('trip.error') : null);
  return (
    <Dialog title={t(kind === 'paid' ? 'trip.pay' : 'trip.return')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} actions={(close) => <>
      <Button variant="quiet" onPress={close}>{t('trip.keep')}</Button>
      <Button variant="primary" isDisabled={!isPositive(amount) || !date || !reference.trim()} isPending={save.isPending} onPress={() => save.mutate()}>{t('trip.record')}</Button></>}>
      <div className="erp-stack">
        <p>{t(kind === 'paid' ? 'trip.pay.body' : 'trip.return.body')}</p>
        {save.isError && Object.keys(fields).length === 0 && <Banner tone="danger">{refusal(save.error)}</Banner>}
        <TextField label={t('trip.entry.amountIn', { currency: view.currencyCode })} isRequired value={amount} onChange={setAmount} error={error('amount')} />
        <DateField label={t('trip.entry.date')} isRequired value={day(date)} onChange={(v) => setDate(v ? v.toString() : '')} error={error('date')} />
        <TextField label={t('trip.entry.reference')} isRequired maxLength={120} value={reference} onChange={setReference} error={error('reference')} />
      </div>
    </Dialog>
  );
}
