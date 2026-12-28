// The case record of one privacy request (slice S1.89 part b; FR-ADM-SEC-06, FR-HRM-PRV-04, FR-XM-32) at `/people/privacy/:id`: what was asked and why, the plan at that time, who asked and who decided, and what was
// done and what was refused. An approved one is carried out here (or, an erasure, by the nightly run): the plan is worked out again first and shown, and an erasure takes the typed number of the request.
import { useState } from 'react';
import { useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, PageHeader, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { isolate, useText, type MessageKey } from '@erp/i18n';
import { privacyApi, type Outcome, type PlannedSubject, type PrivacyRequest } from '../../api/privacy';
import { useShell } from '../../shell/context';
import { BackLink, CONFIDENTIAL, Facts, PRIVACY_KEY, PlanTable, PrivacyProblem, RequestChip, StoredPlan, save, useNames, usePrivacyFormat, usePrivacyRefusal, useReadAgain } from './privacy-parts';

export default function PrivacyCase() {
  const { id = '' } = useParams();
  const { t } = useText();
  useDocumentTitle(t('prv.one')); // never the number or the person
  const request = useQuery({ queryKey: [...PRIVACY_KEY, 'one', id], queryFn: ({ signal }) => privacyApi.one(id, signal), ...CONFIDENTIAL });
  if (request.data) return <Record r={request.data} {...(request.isError ? { again: () => { void request.refetch(); } } : {})} />;
  return (
    <div className="erp-page"><PageHeader title={t('prv.one')} actions={<BackLink />} />
      {request.isError ? <PrivacyProblem error={request.error} retry={() => { void request.refetch(); }} /> : <Skeleton lines={8} />}</div>
  );
}

function Record({ r, again }: { r: PrivacyRequest; again?: () => void }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  const { me, can } = useShell();
  const name = useNames([r.employmentId]);
  const subjects = r.plan?.subjects ?? [];
  const mine = r.createdBy === me.userId;
  const who = r.kind === 'retention' ? t('prv.people', { count: f.count(subjects.length) }) : name(r.employmentId) || subjects[0]?.personNo || '';
  return (
    <div className="erp-page">
      <PageHeader title={r.requestNo} description={t(`prv.kind.${r.kind}` as MessageKey)} actions={<BackLink />} />
      {again && <Banner tone="warning" action={<Button onPress={again}>{t('common.retry')}</Button>}>{t('prv.stale')}</Banner>}
      <dl className="erp-case-facts">
        <div><dt>{t('prv.col.status')}</dt><dd><RequestChip status={r.status} /></dd></div>
        <div><dt>{t('prv.col.person')}</dt><dd><bdi>{who}</bdi></dd></div>
        <div><dt>{t('prv.col.received')}</dt><dd>{f.day(r.receivedOn)}</dd></div>
        <div><dt>{t('prv.reason')}</dt><dd><bdi className="erp-case-text">{r.reason}</bdi></dd></div>
        {r.completedAt && <div><dt>{t('prv.done.on')}</dt><dd>{f.when(r.completedAt)}</dd></div>}
        {r.expiresOn && <div><dt>{t(r.status === 'expired' ? 'prv.copy.was' : 'prv.copy.until')}</dt><dd>{f.day(r.expiresOn)}</dd></div>}
      </dl>
      {r.status === 'submitted' && <Waiting r={r} mine={mine} />}
      {r.status === 'approved' && (can('hrm.privacy_requests.manage', r.companyId) ? <CarryOut r={r} who={who} /> : <Banner tone="info">{t(r.kind === 'access' ? 'prv.approved.access' : 'prv.approved.erasure')}</Banner>)}
      {r.status === 'rejected' && mine && r.workflowInstanceId && <Words instanceId={r.workflowInstanceId} />}
      {r.outcome && <Result r={r} outcome={r.outcome} subjects={subjects} />}
      <section className="erp-stack" aria-labelledby="prv-plan">
        <h2 id="prv-plan">{t(r.kind === 'access' ? 'prv.plan.copy' : 'prv.plan.then')}</h2>
        <StoredPlan subjects={subjects} />
      </section>
      {can('aud.history.view') && <Trail id={r.id} />}
    </div>
  );
}

/** The words of the person who refused it or sent it back; the approval request itself is open to the one who asked. */
function Words({ instanceId, children }: { instanceId: string; children?: (returned: boolean) => React.ReactNode }) {
  const { t } = useText();
  const trail = useQuery({ queryKey: [...PRIVACY_KEY, 'trail', instanceId], queryFn: ({ signal }) => privacyApi.trail(instanceId, signal), ...CONFIDENTIAL });
  if (!trail.data) return null;
  const last = trail.data.history.filter((h) => h.event === 'rejected' || h.event === 'returned').at(-1);
  const reason = typeof last?.details.reason === 'string' ? last.details.reason : '';
  const returned = trail.data.request.status === 'returned';
  return <>
    {(returned || trail.data.request.status === 'rejected') && <Banner tone="warning" title={t(returned ? 'prv.returned' : 'prv.rejected')}>{reason && <bdi>{reason}</bdi>}</Banner>}
    {children?.(returned)}
  </>;
}

function Waiting({ r, mine }: { r: PrivacyRequest; mine: boolean }) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = usePrivacyRefusal();
  const readAgain = useReadAgain();
  const { writable } = useShell();
  const [open, setOpen] = useState(false);
  const [reason, setReason] = useState('');
  const withdraw = useMutation({
    mutationFn: () => privacyApi.withdraw(r.workflowInstanceId ?? '', reason.trim()),
    onSuccess: async () => { setOpen(false); toast.success(t('prv.withdrawn')); await client.invalidateQueries({ queryKey: PRIVACY_KEY }); },
    onError: (e) => readAgain<PrivacyRequest>(e, ['one', r.id], (now) => now.status !== r.status),
  });
  return (
    <div className="erp-stack">
      <Banner tone="info">{t(mine ? 'prv.waiting.mine' : 'prv.waiting')}</Banner>
      {mine && r.workflowInstanceId && <Words instanceId={r.workflowInstanceId}>{(returned) => returned && <p>{t('prv.returned.next')}</p>}</Words>}
      {mine && r.workflowInstanceId && <div className="erp-row"><Button isDisabled={!writable} onPress={() => { withdraw.reset(); setOpen(true); }}>{t('prv.withdraw')}</Button></div>}
      <Dialog title={t('prv.withdraw')} isOpen={open} onOpenChange={setOpen} actions={(close) => (<>
        <Button onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={withdraw.isPending} isDisabled={!reason.trim()} onPress={() => withdraw.mutate()}>{t('prv.withdraw')}</Button></>)}>
        <div className="erp-stack">
          {withdraw.isError && <Banner tone="danger">{refusal(withdraw.error, true)}</Banner>}
          <TextAreaField label={t('prv.withdraw.reason')} isRequired maxLength={500} value={reason} onChange={setReason} />
        </div>
      </Dialog>
    </div>
  );
}

const allowedOf = (s: PlannedSubject | undefined) => (s?.items ?? []).filter((i) => i.outcome === 'allowed').map((i) => i.category);

/** The step after the approval. What the server would refuse now (a request about oneself, a person outside the reader's companies, no user to give the copy to) is asked first, and then no button is there. */
function CarryOut({ r, who }: { r: PrivacyRequest; who: string }) {
  const { t } = useText();
  const refusal = usePrivacyRefusal();
  const { writable } = useShell();
  const [open, setOpen] = useState(false);
  const subject = r.plan?.subjects?.[0];
  const person = r.kind === 'retention' ? '' : r.personId ?? '';
  const now = useQuery({ queryKey: [...PRIVACY_KEY, 'now', r.id], queryFn: ({ signal }) => privacyApi.preview(person, r.kind === 'erasure' ? allowedOf(subject) : [], signal), enabled: person !== '', ...CONFIDENTIAL });
  const copy = r.kind === 'access';
  return (
    <section className="erp-stack" aria-labelledby="prv-next">
      <h2 id="prv-next">{t('prv.next')}</h2>
      <p>{t(copy ? 'prv.approved.access' : 'prv.approved.erasure')}</p>
      {person === '' && <p>{t('prv.plan.old')}</p>}
      {person !== '' && now.isPending && <Skeleton lines={3} />}
      {now.isError && <Banner tone="warning">{refusal(now.error)}</Banner>}
      {copy && now.data && !now.data.hasUser && <Banner tone="warning">{t('prv.access.noUser')}</Banner>}
      {!copy && now.data && <><h3>{t('prv.now')}</h3><PlanTable items={now.data.items} label={t('prv.now')} /></>}
      {(person === '' || (now.data && (!copy || now.data.hasUser))) && (
        <div className="erp-row"><Button variant={copy ? 'primary' : 'danger'} isDisabled={!writable} onPress={() => setOpen(true)}>{t(copy ? 'prv.access.make' : 'prv.erasure.do')}</Button></div>)}
      {open && <Complete r={r} who={who} nothing={!copy && !!now.data && now.data.items.every((i) => i.outcome !== 'allowed')} onClose={() => setOpen(false)} />}
    </section>
  );
}

function Complete({ r, who, nothing, onClose }: { r: PrivacyRequest; who: string; nothing: boolean; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = usePrivacyRefusal();
  const readAgain = useReadAgain();
  const [typed, setTyped] = useState('');
  const copy = r.kind === 'access';
  const run = useMutation({
    mutationFn: () => privacyApi.complete(r.id), gcTime: 0,
    onSuccess: async () => { toast.success(t(copy ? 'prv.access.made' : 'prv.erasure.did')); onClose(); await client.invalidateQueries({ queryKey: PRIVACY_KEY }); },
    onError: (e) => readAgain<PrivacyRequest>(e, ['one', r.id], (now) => now.status !== r.status),
  });
  const title = t(copy ? 'prv.access.make' : 'prv.erasure.do');
  return (
    <Dialog title={title} isOpen role={copy ? 'dialog' : 'alertdialog'} onOpenChange={(o) => { if (!o && !run.isPending) onClose(); }} actions={() => (<>
      <Button isDisabled={run.isPending} onPress={onClose}>{t('common.cancel')}</Button>
      <Button variant={copy ? 'primary' : 'danger'} isPending={run.isPending} isDisabled={!copy && typed.trim() !== r.requestNo} onPress={() => run.mutate()}>{title}</Button></>)}>
      <div className="erp-stack">
        {run.isError && <Banner tone="danger">{refusal(run.error, true)}</Banner>}
        <p><strong>{t('prv.about', { who: isolate(who) })}</strong></p>
        {copy ? <p>{t('prv.access.make.body')}</p> : (<>
          <p><strong>{t(nothing ? 'prv.erasure.nothing' : 'prv.erasure.final')}</strong></p>
          <p>{t('prv.erasure.again')}</p>
          <TextField label={t('prv.erasure.type', { no: r.requestNo })} isRequired isCode autoComplete="off" value={typed} onChange={setTyped} /></>)}
      </div>
    </Dialog>
  );
}

/**
 * What was done, kind by kind, which steps were interrupted once, and what was refused on the day although it was approved. An erasure that has begun and is not finished (`progress`; S1.93, R-2858) says so, with
 * what is gone, what was under way and what is still to come: never that nothing was done.
 */
function Result({ r, outcome, subjects }: { r: PrivacyRequest; outcome: Outcome; subjects: PlannedSubject[] }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  const toast = useToast();
  const refusal = usePrivacyRefusal();
  const { can } = useShell();
  const file = useMutation({ mutationFn: (id: string) => privacyApi.file(id), gcTime: 0, onSuccess: (b) => save(b, 'summary.pdf'), onError: (e) => toast.error(refusal(e)) });
  const summary = r.status === 'completed' ? outcome.files?.[0] : undefined;
  const half = outcome.progress;
  const people = half ? Object.entries(half).map(([personId, e]) => ({ personId, done: e.done, interrupted: [...e.running, ...e.interrupted], refused: [] })) : outcome.subjects ?? [];
  const done = new Map<string, { deleted: number; anonymised: number }>();
  for (const d of people.flatMap((s) => s.done ?? [])) {
    const sum = done.get(d.category) ?? { deleted: 0, anonymised: 0 };
    done.set(d.category, { deleted: sum.deleted + d.deleted, anonymised: sum.anonymised + d.anonymised });
  }
  const names = (codes: string[]) => [...new Set(codes)].map(f.category).join('; ');
  const cut = names(people.flatMap((s) => s.interrupted ?? []));
  const open = half ? names(subjects.flatMap((s) => {
    const seen = people.find((x) => x.personId === s.personId);
    return allowedOf(s).filter((c) => !seen?.interrupted?.includes(c) && !seen?.done?.some((d) => d.category === c));
  })) : '';
  const title = t(half ? 'prv.half' : 'prv.result');
  const refused = people.flatMap((s) => (s.refused ?? []).map((i) => ({ i, no: subjects.find((x) => x.personId === s.personId)?.personNo ?? '' })));
  return (
    <section className="erp-stack" aria-labelledby="prv-result">
      <h2 id="prv-result">{title}</h2>
      {half && <Banner tone="warning">{t('prv.half.body')}</Banner>}
      {r.kind === 'access' ? (<>
        <p>{r.status === 'expired' ? t('prv.copy.gone') : t('prv.copy.where')} {t('prv.copy.size', { rows: f.count(outcome.rows ?? 0), tables: f.count(outcome.tables ?? 0) })}</p>
        {summary && can('hrm.employee_documents.read') && <div className="erp-row"><Button isPending={file.isPending} onPress={() => file.mutate(summary)}>{t('prv.copy.summary')}</Button></div>}
      </>) : <>
        {done.size > 0 && (
          <Facts label={title} head={[t('prv.col.data'), t('prv.result.deleted'), t('prv.result.anonymised')]}>
            {[...done].map(([category, d]) => <tr key={category}><th scope="row">{f.category(category)}</th><td>{f.count(d.deleted)}</td><td>{f.count(d.anonymised)}</td></tr>)}
          </Facts>)}
        {cut && <p>{t('prv.result.cut', { data: cut })}</p>}
        {open && <p>{t('prv.half.open', { data: open })}</p>}
        {!half && !cut && done.size === 0 && <p>{t('prv.result.none')}</p>}</>}
      {refused.length > 0 && (<>
        <h3>{t('prv.result.refused')}</h3>
        <ul>{refused.slice(0, 100).map(({ i, no }) => <li key={`${no}-${i.category}`}>{refusedLine(people.length > 1 ? no : '', f.category(i.category), f.why(i))}</li>)}</ul></>)}
    </section>
  );
}

const refusedLine = (no: string, data: string, why: string) => <>{no && <><bdi>{no}</bdi> · </>}{data}: {why}</>;

/** Who moved the request on and when, from the change log. */
function Trail({ id }: { id: string }) {
  const { t } = useText();
  const f = usePrivacyFormat();
  const history = useQuery({ queryKey: [...PRIVACY_KEY, 'history', id], queryFn: ({ signal }) => privacyApi.history(id, signal), ...CONFIDENTIAL });
  const steps = (history.data ?? []).flatMap((h) => { const s = h.changes.find((c) => c.field === 'status'); return typeof s?.after === 'string' ? [{ h, status: s.after }] : []; }).reverse();
  return (
    <section className="erp-stack" aria-labelledby="prv-trail">
      <h2 id="prv-trail">{t('prv.trail')}</h2>
      {history.isPending && <Skeleton lines={2} />}
      {history.isError && <PrivacyProblem error={history.error} retry={() => { void history.refetch(); }} />}
      {steps.length > 0 && <ol className="erp-case-list">{steps.map(({ h, status }) => (
        <li key={h.id}><strong>{t(`prv.step.${status}` as MessageKey)}</strong> {t('prv.trail.by', { who: h.actorName ? isolate(h.actorName) : t(h.actorKind === 'user' ? 'prv.trail.someone' : 'prv.trail.system'), when: f.when(h.occurredAt) })}</li>))}</ol>}
    </section>
  );
}
