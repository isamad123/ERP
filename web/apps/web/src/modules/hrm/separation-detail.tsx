// One separation (slice S1.25b Build items 5 to 7, 9; FR-HRM-ONB-03, -06, -13, -14, FR-XM-29, FR-XM-32): the facts, the approval it waits for, the clearance (everything still open before the person
// leaves, grouped by who owns it, so a final settlement does not wait for something unseen), HR's exit data (reason, rehire eligibility and note, a notice shortfall waived with a reason), the
// withdrawal of an accepted separation (a second person approves it) and the letters proposed for the exit. The server decides what each person may see and do and answers with keys.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { separationsApi, type LeaverSignIn, type OpenItems, type ProposedLetter, type Separation } from '../../api/separations';
import { useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import { textIn } from './checklists-model';
import { NOTE_MAX, STATUS_TONE, canAskReverse, groupItems, itemTitle } from './separations-model';
import { useCatalogue, useDay, useGeneral, useLang, useRefusal } from './separations-parts';
import './separations-messages';

const detailKey = (id: string) => ['hrm', 'separations', 'detail', id] as const;

export default function SeparationDetailScreen() {
  const { t } = useText();
  const { can } = useShell();
  const { id = '' } = useParams();
  const refusal = useRefusal();
  const allowed = can('hrm.separations.read');
  const detail = useQuery({ queryKey: detailKey(id), queryFn: ({ signal }) => separationsApi.get(id, signal), enabled: allowed && id !== '' });
  const s = detail.data?.separation;
  useDocumentTitle(s ? t('sep.det.title', { no: s.employeeNo }) : t('sep.list.title'));
  if (!allowed) return <div className="erp-page"><PageHeader title={t('sep.list.title')} /><EmptyState title={t('sep.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={s ? t('sep.det.title', { no: s.employeeNo }) : t('sep.list.title')} breadcrumbs={[{ label: t('sep.det.back'), href: '/people/separations' }]}
        actions={s ? <StatusChip status={STATUS_TONE[s.status]} label={t(`sep.status.${s.status}` as MessageKey)} /> : undefined} />
      <div className="erp-stack">
        {detail.isPending && <Skeleton />}
        {detail.isError && <ErrorPanel title={t('sep.det.loadError')} message={refusal(detail.error)} />}
        {detail.data && s && (
          <>
            <Facts separation={s} />
            {detail.data.leaverSignIn && <SignInBlock id={id} signIn={detail.data.leaverSignIn} reread={() => detail.refetch()} />}
            <Clearance items={detail.data.openItems} />
            {can('hrm.separations.exit_data') && <ExitDataForm key={s.rowVersion} separation={s} />}
            {can('hrm.separations.reverse') && s.status === 'accepted' && <ReverseBlock separation={s} />}
            <Letters separation={s} letters={detail.data.letters} />
            <p><Link href="/people/onboarding">{t('sep.det.checklist')}</Link></p>
          </>)}
      </div>
    </div>
  );
}

function Facts({ separation: s }: { separation: Separation }) {
  const { t } = useText();
  const day = useDay();
  const lang = useLang();
  const exit = useCatalogue();
  const reason = s.exitReasonCode ? textIn(exit.data?.exitReasons.find((r) => r.code === s.exitReasonCode)?.label, lang) || s.exitReasonCode : null;
  return (
    <section className="erp-card erp-stack" aria-label={t('sep.det.facts')}>
      <h2>{t('sep.det.facts')}</h2>
      <dl className="erp-facts">
        <dt>{t('sep.fact.employee')}</dt><dd><bdi>{s.employeeNo}</bdi>{s.employeeName ? <> · <bdi>{s.employeeName}</bdi></> : null}</dd>
        <dt>{t('sep.fact.kind')}</dt><dd>{t(`sep.kind.${s.kind}` as MessageKey)}</dd>
        <dt>{t('sep.fact.status')}</dt><dd>{t(`sep.status.${s.status}` as MessageKey)}</dd>
        <dt>{t('sep.fact.submittedOn')}</dt><dd>{day(s.submittedOn)}</dd>
        <dt>{t('sep.fact.notice')}</dt><dd>{t('sep.fact.noticeDays', { days: s.noticePeriodDays })}</dd>
        {s.requestedLastDay && <><dt>{t('sep.fact.requestedLastDay')}</dt><dd>{day(s.requestedLastDay)}</dd></>}
        {s.lastWorkingDay && <><dt>{t('sep.fact.lastWorkingDay')}</dt><dd>{day(s.lastWorkingDay)}</dd></>}
        {(s.noticeShortfallDays ?? 0) > 0 && <><dt>{t('sep.fact.shortfall')}</dt><dd>{t('sep.fact.shortfallDays', { days: s.noticeShortfallDays ?? 0 })}</dd></>}
        {s.shortfallWaivedReason && <><dt>{t('sep.fact.shortfallWaived')}</dt><dd>{s.shortfallWaivedReason}</dd></>}
        {reason && <><dt>{t('sep.fact.exitReason')}</dt><dd>{reason}</dd></>}
        {s.reasonNote && <><dt>{t('sep.fact.note')}</dt><dd>{s.reasonNote}</dd></>}
      </dl>
      {s.status === 'submitted' && <p><Link href="/approvals">{t('sep.det.approval')}</Link></p>}
    </section>
  );
}

/** What is still open for the leaver, grouped by owner; a blocking item holds the final settlement (FR-XM-29). */
function Clearance({ items }: { items: OpenItems | null }) {
  const { t, server } = useText();
  const lang = useLang();
  const day = useDay();
  if (!items) return <section className="erp-card erp-stack" aria-label={t('sep.det.clearance')}><h2>{t('sep.det.clearance')}</h2><p className="erp-muted">{t('sep.det.clearance.hidden')}</p></section>;
  const groups = groupItems(items.items);
  const sourceName = (source: string) => ((SOURCES as readonly string[]).includes(source) ? t(`sep.src.${source}` as MessageKey) : source);
  return (
    <section className="erp-card erp-stack" aria-label={t('sep.det.clearance')}>
      <h2>{t('sep.det.clearance')}</h2>
      {items.complete && <Banner tone="success" title={t('sep.det.clearance.complete')}>{null}</Banner>}
      {groups.length > 0 && (
        <ScrollRegion label={t('sep.det.clearance.region')}>
          <div className="erp-stack">
            {groups.map((g) => (
              <section key={g.source} className="erp-stack" aria-label={sourceName(g.source)}>
                <h3>{sourceName(g.source)}</h3>
                <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
                  {g.items.map((i) => (
                    <li key={`${i.source}:${i.key}`} className="erp-row erp-wrap">
                      <span><bdi>{itemTitle(i, lang, server)}</bdi></span>
                      {i.blocking && <StatusChip status="blocked" label={t('sep.det.clearance.blocking')} />}
                      {i.dueDate && <span className="erp-muted">{t('sep.det.clearance.due')} {day(i.dueDate)}</span>}
                      {i.link && <Link href={i.link}>{t('sep.det.clearance.open')}</Link>}
                    </li>))}
                </ul>
              </section>))}
          </div>
        </ScrollRegion>)}
    </section>
  );
}
const SOURCES = ['clearance', 'approval', 'loans', 'expenses', 'benefit_claims'] as const;

/** HR's exit data: the exit reason, rehire eligibility with a note, and (only while days are short of the notice) the reason to waive the shortfall. */
function ExitDataForm({ separation: s }: { separation: Separation }) {
  const { t, server } = useText();
  const { writable } = useShell();
  const lang = useLang();
  const toast = useToast();
  const queryClient = useQueryClient();
  const catalogue = useCatalogue();
  const [reason, setReason] = useState(s.exitReasonCode ?? '');
  const [rehire, setRehire] = useState(s.isRehireEligible === null || s.isRehireEligible === undefined ? '' : s.isRehireEligible ? 'yes' : 'no');
  const [note, setNote] = useState(s.rehireNote ?? '');
  const [waive, setWaive] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const shortfall = (s.noticeShortfallDays ?? 0) > 0 && !s.shortfallWaivedReason;
  const save = useMutation({
    mutationFn: () => separationsApi.exitData(s.id, {
      exitReasonCode: reason || null, isRehireEligible: rehire === '' ? null : rehire === 'yes', rehireNote: note.trim() || null, ...(shortfall && waive.trim() ? { waiveShortfallReason: waive.trim() } : {}), rowVersion: s.rowVersion,
    }),
    onSuccess: async () => { setProblem(null); toast.success(t('sep.exit.saved')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const forbidden = problem?.status === 403;
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = useGeneral()(forbidden ? null : problem, ['exitReasonCode', 'isRehireEligible', 'rehireNote', 'waiveShortfallReason']);
  return (
    <section className="erp-card erp-stack" aria-label={t('sep.exit.title')}>
      <h2>{t('sep.exit.title')}</h2>
      {forbidden && <Banner tone="danger" title={t('sep.exit.denied')}>{null}</Banner>}
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <SelectField label={t('sep.exit.reason')} value={reason} onChange={setReason} error={field('exitReasonCode')}
        options={[{ id: '', label: t('sep.reason.none') }, ...(catalogue.data?.exitReasons ?? []).map((r) => ({ id: r.code, label: textIn(r.label, lang) || r.code }))]} />
      <SelectField label={t('sep.exit.rehire')} value={rehire} onChange={setRehire} error={field('isRehireEligible')}
        options={[{ id: '', label: t('sep.exit.rehire.unknown') }, { id: 'yes', label: t('sep.yes') }, { id: 'no', label: t('sep.no') }]} />
      <TextAreaField label={t('sep.exit.rehireNote')} maxLength={NOTE_MAX} value={note} onChange={setNote} error={field('rehireNote')} />
      {shortfall && <TextAreaField label={t('sep.exit.waive')} help={t('sep.exit.waive.help')} maxLength={NOTE_MAX} value={waive} onChange={setWaive} error={field('waiveShortfallReason')} />}
      <div className="erp-row"><Button variant="primary" isPending={save.isPending} isDisabled={!writable} onPress={() => save.mutate()}>{t('sep.exit.save')}</Button></div>
    </section>
  );
}

/** The limited sign-in of the person who left (G24): until which day, and HR's end at once, said once more before it is done. */
function SignInBlock({ id, signIn, reread }: { id: string; signIn: LeaverSignIn; reread: () => Promise<unknown> }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const day = useDay();
  const change = useChange(useAnswerWords(t('sep.error.generic')), reread);
  const [asking, setAsking] = useState(false);
  const close = () => { if (!change.busy) { setAsking(false); change.clear(); } };
  return (
    <section className="erp-card erp-stack" aria-label={t('sep.signIn.title')}>
      <h2>{t('sep.signIn.title')}</h2>
      <p>{signIn.open ? <>{t('sep.signIn.until')} {day(signIn.until)}</> : t('sep.signIn.over')}</p>
      {signIn.open && signIn.mayEnd && <div className="erp-row"><Button variant="secondary" isDisabled={!writable} onPress={() => setAsking(true)}>{t('sep.signIn.end')}</Button></div>}
      {asking && (
        <Dialog title={t('sep.signIn.end')} isOpen onOpenChange={(o) => { if (!o) close(); }}
          actions={() => (<>
            <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('sep.cancel')}</Button>
            <Button variant="danger" isPending={change.busy} isDisabled={!writable || !signIn.open}
              onPress={() => { void change.run(() => separationsApi.endSignIn(id), async () => { toast.success(t('sep.signIn.over')); await reread(); setAsking(false); }); }}>{t('sep.signIn.end')}</Button>
          </>)}>
          <p>{t('sep.signIn.help')}</p>
          {change.problem && <Banner tone="danger">{change.problem}</Banner>}
        </Dialog>
      )}
    </section>
  );
}

/** Asks to withdraw an accepted separation before its last working day; a second person approves (202), and until then the page says so. */
function ReverseBlock({ separation: s }: { separation: Separation }) {
  const { t } = useText();
  const { writable } = useShell();
  const [open, setOpen] = useState(false);
  return (
    <section className="erp-card erp-stack" aria-label={t('sep.reverse.title')}>
      <h2>{t('sep.reverse.title')}</h2>
      {s.reversePending && <StatusChip status="on_hold" label={t('sep.reverse.waiting')} />}
      {canAskReverse(s) && <div className="erp-row"><Button variant="secondary" isDisabled={!writable} onPress={() => setOpen(true)}>{t('sep.reverse.button')}</Button></div>}
      {open && <ReverseDialog separation={s} onOpenChange={setOpen} />}
    </section>
  );
}

function ReverseDialog({ separation: s, onOpenChange }: { separation: Separation; onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const send = useMutation({
    mutationFn: () => separationsApi.reverse(s.id, reason.trim(), s.rowVersion),
    onSuccess: async () => { toast.success(t('sep.reverse.sent')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); onOpenChange(false); },
    onError: (e) => setMessage(refusal(e)),
  });
  return (
    <Dialog title={t('sep.reverse.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('sep.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || reason.trim() === ''} onPress={() => send.mutate()}>{t('sep.reverse.send')}</Button>
      </>)}>
      <p>{t('sep.reverse.help')}</p>
      {message && <Banner tone="danger" title={message}>{null}</Banner>}
      <TextAreaField label={t('sep.reverse.reason')} isRequired maxLength={NOTE_MAX} value={reason} onChange={setReason} />
    </Dialog>
  );
}

/** The letters proposed for this kind of exit: HR drafts one (it opens in the letters screen), or opens the draft already made. */
function Letters({ separation: s, letters }: { separation: Separation; letters: ProposedLetter[] }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const lang = useLang();
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const draft = useMutation({
    mutationFn: (letterType: string) => separationsApi.draftLetter(s.id, letterType),
    onSuccess: async () => { toast.success(t('sep.letters.drafted')); await queryClient.invalidateQueries({ queryKey: detailKey(s.id) }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('hrm.employee_letters.create') && letters.length === 0) return null;
  return (
    <section className="erp-card erp-stack" aria-label={t('sep.letters.title')}>
      <h2>{t('sep.letters.title')}</h2>
      {letters.length === 0 && <p className="erp-muted">{t('sep.letters.none')}</p>}
      <ul className="erp-stack" style={{ listStyle: 'none', padding: 0, margin: 0 }}>
        {letters.map((l) => (
          <li key={l.letterType} className="erp-row erp-wrap">
            <strong><bdi>{textIn(l.label, lang) || l.letterType}</bdi></strong>
            {l.draftLetterId
              ? <Link href={`/people/letters?letter=${l.draftLetterId}`}>{t('sep.letters.open')}</Link>
              : <Button variant="secondary" isDisabled={!writable || draft.isPending} onPress={() => draft.mutate(l.letterType)}>{t('sep.letters.draft')}</Button>}
          </li>))}
      </ul>
    </section>
  );
}
