// Final settlements (slice S1.43; FR-HRM-PAY-26, -27, FR-XM-29, FR-XM-32, GHR-06): the list, opening a settlement from an accepted separation, and the settlement page: its lines with
// how each was worked out, the leaver's open items with the three ways to close each (recovered, written off with a reason and an approval, reassigned to a named person), HR's own
// lines and unreturned assets, what still stops completion, the run that pays it, sending for approval, cancelling, and the statement and letter. Every figure and every refusal is
// the server's; nothing is worked out here.
import { useState } from 'react';
import { Link, Route, Routes, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Option, type Status } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { settlementApi, type SettlementDetail, type SettlementItem } from '../../api/settlements';
import { useShell } from '../../shell/context';
import { useAmount, useDay } from './offcycle-support';
import { PersonPicker } from '../admin/users-parts';
import { useRefusal } from './run-support';
import './settlements-messages';
import './runs.css';

export const SETTLEMENTS_PATH = '/payroll/settlements';
const MONEY = /^\d{1,15}(\.\d{1,4})?$/;
const CHIP: Record<string, Status> = { draft: 'draft', calculated: 'info', blocked: 'blocked', submitted: 'pending', approved: 'approved', paid: 'active', cancelled: 'inactive' };
const STATUSES = ['draft', 'calculated', 'blocked', 'submitted', 'approved', 'paid', 'cancelled'];
const KINDS = ['pending_salary', 'leave_encashment', 'gratuity', 'notice_pay', 'notice_recovery', 'loan_recovery', 'advance_recovery', 'bond_recovery', 'bonus', 'tax_adjustment', 'pf_payout', 'other', 'asset_recovery', 'early_salary_recovery'];
const MANUAL = ['asset_recovery', 'bonus', 'tax_adjustment', 'pf_payout', 'other'];
const SOURCES = ['clearance', 'approval', 'loans', 'expenses', 'assets', 'tasks', 'compliance', 'travel_advances', 'early_salary', 'benefit_claims', 'field_tasks'];

export default function SettlementsScreen() {
  return (
    <Routes>
      <Route index element={<SettlementList />} />
      <Route path=":id" element={<SettlementPage />} />
    </Routes>
  );
}

/** Text of a code this screen knows, or the code itself (never hidden). */
function useCodes() {
  const { t, server } = useText();
  return {
    status: (s: string) => (STATUSES.includes(s) ? t(`stl.status.${s}` as MessageKey) : s),
    kind: (k: string) => (KINDS.includes(k) ? t(`stl.kind.${k}` as MessageKey) : k),
    source: (s: string) => (SOURCES.includes(s) ? t(`stl.source.${s}` as MessageKey) : s),
    key: (k: string | null) => (k ? server(k) ?? k : ''),
  };
}

function Loading() {
  const { t } = useText();
  return <div className="erp-page"><Skeleton lines={6} /><span className="erp-visually-hidden" role="status">{t('stl.loading')}</span></div>;
}

function Failure({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return (
    <div className="erp-page">
      <ErrorPanel level={1} message={denied ? t('stl.denied') : t('stl.error')} reference={error instanceof ApiProblem ? error.reference : null}
        action={denied ? undefined : <Button variant="secondary" onPress={retry}>{t('stl.retry')}</Button>} />
    </div>
  );
}

function SettlementList() {
  const { t } = useText();
  const navigate = useNavigate();
  const { can, writable } = useShell();
  const codes = useCodes();
  const day = useDay();
  const amount = useAmount();
  const [status, setStatus] = useState('');
  const [opening, setOpening] = useState(false);
  useDocumentTitle(t('stl.title'));
  const list = useQuery({ queryKey: ['hrm', 'settlements', status], queryFn: ({ signal }) => settlementApi.list({ status: status || undefined }, signal) });
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failure error={list.error} retry={() => { void list.refetch(); }} />;
  const options: Option[] = [{ id: '', label: t('stl.status.any') }, ...STATUSES.map((s) => ({ id: s, label: codes.status(s) }))];
  const items = list.data.items;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('stl.title')} description={t('stl.description')}
        actions={writable && can('hrm.settlement.manage') ? <Button variant="primary" onPress={() => setOpening(true)}>{t('stl.open')}</Button> : undefined} />
      <SelectField label={t('stl.filter.status')} options={options} value={status} onChange={setStatus} />
      {items.length === 0 ? <EmptyState title={t('stl.empty')}>{t('stl.empty.help')}</EmptyState> : (
        <ScrollRegion label={t('stl.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('stl.table')}</caption>
            <thead>
              <tr>
                <th scope="col">{t('stl.col.employee')}</th><th scope="col">{t('stl.col.lastDay')}</th><th scope="col">{t('stl.col.status')}</th>
                <th scope="col">{t('stl.col.clearance')}</th><th scope="col">{t('stl.col.net')}</th>
              </tr>
            </thead>
            <tbody>
              {items.map((s) => (
                <tr key={s.id}>
                  <td><Link to={`${SETTLEMENTS_PATH}/${s.id}`}><bdi>{s.employeeNo}</bdi> <bdi>{s.employeeName}</bdi></Link></td>
                  <td>{day(s.lastWorkingDay)}</td>
                  <td><StatusChip status={CHIP[s.status] ?? 'info'} label={codes.status(s.status)} /></td>
                  <td>{t(`stl.clearance.${s.clearanceStatus}` as MessageKey)}</td>
                  <td>{s.amountsShown ? amount(s.netAmount, s.currencyCode) : <span className="erp-muted">{t('stl.hidden')}</span>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {opening && <OpenDialog onClose={() => setOpening(false)} onDone={(id) => { void navigate(`${SETTLEMENTS_PATH}/${id}`); }} />}
    </div>
  );
}

function OpenDialog({ onClose, onDone }: { onClose: () => void; onDone: (id: string) => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const day = useDay();
  const [picked, setPicked] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const separations = useQuery({ queryKey: ['hrm', 'settlements', 'separations'], queryFn: ({ signal }) => settlementApi.separations(signal) });
  const open = useMutation({ mutationFn: () => settlementApi.open(picked ?? ''), onSuccess: (r) => onDone(r.id), onError: (e) => setProblem(refusal(e)) });
  const options: Option[] = (separations.data?.items ?? []).map((s) => ({ id: s.id, label: `${s.employeeNo} ${s.employeeName ?? ''}`.trim(), detail: day(s.lastWorkingDay) }));
  return (
    <Dialog title={t('stl.open.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('stl.cancel')}</Button>
          <Button variant="primary" isPending={open.isPending} isDisabled={!picked} onPress={() => open.mutate()}>{t('stl.open')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {problem && <Banner tone="danger">{problem}</Banner>}
        <p>{t('stl.open.help')}</p>
        {separations.isPending ? <Skeleton lines={2} /> : options.length === 0 ? <EmptyState title={t('stl.open.none')} />
          : <SelectField label={t('stl.open.separation')} options={options} value={picked} onChange={setPicked} isRequired />}
      </div>
    </Dialog>
  );
}

function SettlementPage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const { can, writable } = useShell();
  const codes = useCodes();
  const day = useDay();
  const amount = useAmount();
  const [dialog, setDialog] = useState<'line' | 'asset' | 'cancel' | null>(null);
  const [resolving, setResolving] = useState<SettlementItem | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const detail = useQuery({ queryKey: ['hrm', 'settlements', id], queryFn: ({ signal }) => settlementApi.get(id, signal) });
  useDocumentTitle(detail.data ? t('stl.page.title', { employee: detail.data.employeeNo }) : t('stl.title'));
  const refresh = async () => { setProblem(null); await queryClient.invalidateQueries({ queryKey: ['hrm', 'settlements'] }); };
  const act = useMutation({
    mutationFn: async (what: 'calculate' | 'submit' | 'documents'): Promise<unknown> => what === 'calculate' ? settlementApi.calculate(id, detail.data?.rowVersion ?? 0)
      : what === 'submit' ? settlementApi.submit(id, detail.data?.rowVersion ?? 0) : settlementApi.documents(id),
    onSuccess: async (_, what) => { toast.success(t(`stl.done.${what}` as MessageKey)); await refresh(); },
    onError: (e) => setProblem(refusal(e)),
  });
  if (detail.isPending) return <Loading />;
  if (detail.isError) return <Failure error={detail.error} retry={() => { void detail.refetch(); }} />;
  const s: SettlementDetail = detail.data;
  const drafting = ['draft', 'calculated', 'blocked'].includes(s.status);
  const manage = writable && can('hrm.settlement.manage') && !s.mine;
  const money = (v: number | null) => (s.amountsShown ? amount(v, s.currencyCode) : t('stl.hidden'));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('stl.page.title', { employee: s.employeeNo })} description={s.employeeName}
        actions={<Button variant="secondary" onPress={() => { void navigate(SETTLEMENTS_PATH); }}>{t('stl.back')}</Button>} />
      {problem && <Banner tone="danger">{problem}</Banner>}
      <dl className="erp-run-facts">
        <dt>{t('stl.col.status')}</dt><dd><StatusChip status={CHIP[s.status] ?? 'info'} label={codes.status(s.status)} /></dd>
        <dt>{t('stl.col.lastDay')}</dt><dd>{day(s.lastWorkingDay)}</dd>
        <dt>{t('stl.col.clearance')}</dt><dd>{t(`stl.clearance.${s.clearanceStatus}` as MessageKey)}</dd>
        {s.attendanceClosedThrough && <><dt>{t('stl.closed')}</dt><dd>{t('stl.closed.through', { day: day(s.attendanceClosedThrough) })}</dd></>}
        <dt>{t('stl.run')}</dt><dd>{s.payRun ? t('stl.run.text', { run: s.payRun.runNo, status: s.payRun.status }) : ''}</dd>
        <dt>{t('stl.col.net')}</dt><dd>{s.result ? money(s.result.net) : s.netAmount !== null ? money(s.netAmount) : t('stl.net.waiting')}</dd>
      </dl>
      {(s.fundsNotPaidOut?.length ?? 0) > 0 && (
        <Banner tone="info">{t('stl.fund.open')} {can('hrm.provident_fund_accounts.read') && <Link className="erp-link" to="/payroll/fund"><bdi>{s.fundsNotPaidOut?.join(', ')}</bdi></Link>}</Banner>
      )}
      {s.problems.length > 0 && (
        <Banner tone="warning">
          <p>{t('stl.problems')}</p>
          <ul>{s.problems.map((p) => <li key={p}>{codes.key(p)}</li>)}</ul>
        </Banner>
      )}
      {manage && (
        <div className="erp-cluster">
          {drafting && <Button variant="secondary" isPending={act.isPending && act.variables === 'calculate'} onPress={() => act.mutate('calculate')}>{t('stl.calculate')}</Button>}
          {drafting && <Button variant="secondary" onPress={() => setDialog('line')}>{t('stl.line.add')}</Button>}
          {drafting && <Button variant="secondary" onPress={() => setDialog('asset')}>{t('stl.asset.add')}</Button>}
          {drafting && <Button variant="primary" isDisabled={s.problems.length > 0} isPending={act.isPending && act.variables === 'submit'} onPress={() => act.mutate('submit')}>{t('stl.submit')}</Button>}
          {['approved', 'paid'].includes(s.status) && !(s.documents.statementLetterId && s.documents.finalLetterId) && (
            <Button variant="primary" isPending={act.isPending && act.variables === 'documents'} onPress={() => act.mutate('documents')}>{t('stl.documents')}</Button>
          )}
          {(drafting || s.status === 'approved') && <Button variant="danger" onPress={() => setDialog('cancel')}>{t('stl.cancelSettlement')}</Button>}
        </div>
      )}
      <section className="erp-stack" aria-labelledby="stl-lines">
        <h2 id="stl-lines">{t('stl.lines')}</h2>
        {s.lines.length === 0 ? <EmptyState title={t('stl.lines.empty')} /> : (
          <ScrollRegion label={t('stl.lines')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('stl.lines')}</caption>
              <thead><tr><th scope="col">{t('stl.col.kind')}</th><th scope="col">{t('stl.col.component')}</th><th scope="col">{t('stl.col.amount')}</th><th scope="col">{t('stl.col.how')}</th><th scope="col"><span className="erp-visually-hidden">{t('stl.col.actions')}</span></th></tr></thead>
              <tbody>
                {s.lines.map((l) => (
                  <tr key={l.id}>
                    <td>{codes.kind(l.kind)}{l.note && <><br /><span className="erp-muted"><bdi>{l.note}</bdi></span></>}</td>
                    <td><bdi>{l.componentCode ?? ''}</bdi></td>
                    <td>{l.status === 'rule_missing' ? <StatusChip status="blocked" label={t('stl.line.ruleMissing')} /> : l.status === 'incomplete' ? <StatusChip status="blocked" label={t('stl.line.incomplete')} /> : money(l.amount)}</td>
                    <td>
                      {l.reasonKey && <span>{codes.key(l.reasonKey)}</span>}
                      {l.steps && l.steps.length > 0 && <details><summary>{t('stl.steps')}</summary><ol>{l.steps.map((step, i) => <li key={i}><bdi>{step}</bdi></li>)}</ol></details>}
                    </td>
                    <td>{manage && drafting && l.source === 'manual' && (
                      <Button variant="secondary" aria-label={t('stl.line.remove.aria', { kind: codes.kind(l.kind) })}
                        onPress={() => { settlementApi.removeLine(id, l.id).then(refresh, (e: unknown) => setProblem(refusal(e))); }}>{t('stl.line.remove')}</Button>
                    )}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      </section>
      <section className="erp-stack" aria-labelledby="stl-items">
        <h2 id="stl-items">{t('stl.items')}</h2>
        <p className="erp-muted">{t('stl.items.help')}</p>
        {s.items.length === 0 ? <EmptyState title={t('stl.items.empty')} /> : (
          <ScrollRegion label={t('stl.items')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('stl.items')}</caption>
              <thead><tr><th scope="col">{t('stl.col.source')}</th><th scope="col">{t('stl.col.item')}</th><th scope="col">{t('stl.col.status')}</th><th scope="col">{t('stl.col.resolution')}</th><th scope="col"><span className="erp-visually-hidden">{t('stl.col.actions')}</span></th></tr></thead>
              <tbody>
                {s.items.map((i) => (
                  <tr key={i.id}>
                    <td>{codes.source(i.source)}</td>
                    <td><bdi>{(i.title?.[locale] ?? i.title?.en) ?? codes.key(i.titleKey)}</bdi>{i.detail && <> <bdi className="erp-muted">{i.detail}</bdi></>}{i.amount !== null && s.amountsShown && <> ({money(i.amount)})</>}</td>
                    <td>{t(`stl.item.${i.status}` as MessageKey)}</td>
                    <td>{i.resolution ? t(`stl.resolution.${i.resolution}` as MessageKey) : ''}{i.reason && <><br /><span className="erp-muted"><bdi>{i.reason}</bdi></span></>}</td>
                    <td>{manage && drafting && i.status === 'open' && (
                      <Button variant="secondary" aria-label={t('stl.resolve.aria', { item: i.title?.[locale] ?? i.title?.en ?? i.detail ?? codes.source(i.source) })} onPress={() => setResolving(i)}>{t('stl.resolve')}</Button>
                    )}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
      </section>
      {dialog === 'line' && <LineDialog id={id} onClose={() => setDialog(null)} onDone={async () => { setDialog(null); await refresh(); }} />}
      {dialog === 'asset' && <AssetDialog id={id} onClose={() => setDialog(null)} onDone={async () => { setDialog(null); await refresh(); }} />}
      {dialog === 'cancel' && <CancelDialog id={id} mayOpen={s.canOpenAttendance === true} onClose={() => setDialog(null)} onDone={async () => { setDialog(null); await refresh(); }} />}
      {resolving && <ResolveDialog id={id} item={resolving} onClose={() => setResolving(null)} onDone={async (pending) => { setResolving(null); toast.success(t(pending ? 'stl.resolve.pending' : 'stl.resolve.done')); await refresh(); }} />}
    </div>
  );
}

function FormDialog({ title, action, ready, send, onClose, onDone, children }: {
  title: string; action: string; ready: boolean; send: () => Promise<unknown>; onClose: () => void; onDone: (answer: unknown) => Promise<void> | void; children: React.ReactNode;
}) {
  const { t } = useText();
  const refusal = useRefusal();
  const [problem, setProblem] = useState<string | null>(null);
  const request = useMutation({ mutationFn: send, onSuccess: onDone, onError: (e) => setProblem(refusal(e)) });
  return (
    <Dialog title={title} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('stl.cancel')}</Button>
          <Button variant="primary" isPending={request.isPending} isDisabled={!ready} onPress={() => request.mutate()}>{action}</Button>
        </>
      )}>
      <div className="erp-stack">{problem && <Banner tone="danger">{problem}</Banner>}{children}</div>
    </Dialog>
  );
}

function LineDialog({ id, onClose, onDone }: { id: string; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const codes = useCodes();
  const [kind, setKind] = useState<string | null>(null);
  const [value, setValue] = useState('');
  const [note, setNote] = useState('');
  const valid = MONEY.test(value.trim()) && Number(value) > 0;
  return (
    <FormDialog title={t('stl.line.add')} action={t('stl.line.add')} ready={!!kind && valid && note.trim().length > 0}
      send={() => settlementApi.addLine(id, { kind: kind ?? '', amount: value.trim(), note: note.trim() })} onClose={onClose} onDone={onDone}>
      <p>{t('stl.line.help')}</p>
      <SelectField label={t('stl.col.kind')} options={MANUAL.map((k) => ({ id: k, label: codes.kind(k) }))} value={kind} onChange={setKind} isRequired />
      <TextField label={t('stl.col.amount')} help={t('stl.amount.help')} value={value} onChange={setValue} inputMode="numeric" isRequired
        error={value && !valid ? t('stl.amount.invalid') : undefined} />
      <TextAreaField label={t('stl.note')} value={note} onChange={setNote} maxLength={500} isRequired />
    </FormDialog>
  );
}

function AssetDialog({ id, onClose, onDone }: { id: string; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const [title, setTitle] = useState('');
  const [value, setValue] = useState('');
  const valid = value.trim() === '' || MONEY.test(value.trim());
  return (
    <FormDialog title={t('stl.asset.add')} action={t('stl.asset.add')} ready={title.trim().length > 0 && valid}
      send={() => settlementApi.addAsset(id, title.trim(), value.trim() === '' ? null : value.trim())} onClose={onClose} onDone={onDone}>
      <p>{t('stl.asset.help')}</p>
      <TextField label={t('stl.asset.title')} value={title} onChange={setTitle} maxLength={200} isRequired />
      <TextField label={t('stl.asset.value')} help={t('stl.amount.help')} value={value} onChange={setValue} inputMode="numeric" error={!valid ? t('stl.amount.invalid') : undefined} />
    </FormDialog>
  );
}

function CancelDialog({ id, mayOpen, onClose, onDone }: { id: string; mayOpen: boolean; onClose: () => void; onDone: () => Promise<void> }) {
  const { t } = useText();
  const [again, setAgain] = useState(false);
  const [reason, setReason] = useState('');
  return (
    <FormDialog title={t('stl.cancelSettlement')} action={t('stl.cancelSettlement')} ready={reason.trim().length > 0} send={() => settlementApi.cancel(id, reason.trim(), mayOpen && again)} onClose={onClose} onDone={onDone}>
      <p>{t('stl.cancel.help')}</p>
      {mayOpen && <CheckboxField label={t('stl.cancel.open')} help={t('stl.cancel.open.help')} isSelected={again} onChange={setAgain} />}
      <TextAreaField label={t('stl.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />
    </FormDialog>
  );
}

/** The ways an item of a source may be closed (the server decides; this only offers what it accepts, CR-099 S1.43 detail b). */
function waysOf(item: SettlementItem): string[] {
  switch (item.source) {
    case 'loans': case 'assets': case 'expenses': case 'early_salary': return ['recovered', 'written_off'];
    case 'benefit_claims': return ['recovered'];
    case 'clearance': case 'tasks': case 'compliance': return ['reassigned', 'written_off'];
    case 'approval': return item.titleKey === 'hrm.separation.open.approval_request' ? ['written_off'] : ['reassigned', 'written_off'];
    default: return ['written_off'];
  }
}

function ResolveDialog({ id, item, onClose, onDone }: { id: string; item: SettlementItem; onClose: () => void; onDone: (pending: boolean) => Promise<void> }) {
  const { t } = useText();
  const { can } = useShell();
  const ways = waysOf(item).filter((w) => w !== 'written_off' || can('hrm.settlement.writeoff'));
  const [way, setWay] = useState<string | null>(ways[0] ?? null);
  const [reason, setReason] = useState('');
  const [person, setPerson] = useState<Option | null>(null);
  const needsReason = way === 'written_off' || way === 'reassigned';
  const ready = !!way && (!needsReason || reason.trim().length > 0) && (way !== 'reassigned' || person !== null);
  return (
    <FormDialog title={t('stl.resolve.title')} action={t('stl.resolve')} ready={ready}
      send={() => settlementApi.resolve(id, item.id, { resolution: way ?? '', reason: reason.trim() || undefined, toUserId: way === 'reassigned' ? person?.id ?? null : null })}
      onClose={onClose} onDone={(answer) => onDone((answer as { status?: string } | undefined)?.status === 'pending')}>
      <p>{t('stl.resolve.help')}</p>
      <SelectField label={t('stl.col.resolution')} options={ways.map((w) => ({ id: w, label: t(`stl.resolution.${w}` as MessageKey) }))} value={way} onChange={setWay} isRequired />
      {way === 'written_off' && <Banner tone="info">{t('stl.resolve.writeoff.help')}</Banner>}
      {way === 'reassigned' && <PersonPicker label={t('stl.resolve.person')} help={t('stl.resolve.person.help')} value={person} onChange={setPerson} isRequired />}
      {needsReason && <TextAreaField label={t('stl.reason')} value={reason} onChange={setReason} maxLength={500} isRequired />}
    </FormDialog>
  );
}
