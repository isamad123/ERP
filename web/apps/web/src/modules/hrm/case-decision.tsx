// The steps of a case only its owner takes (slice S1.72e; FR-HRM-ERL-01, -02, FR-XM-05, -32): moving the stage, proposing a decision to the named decider(s), recording the one
// appeal, withdrawing and closing; and the tab with the decision and the actions an outcome proposed. A decision is made in the approvals inbox by the decider, never here, and
// nothing a decision proposes is applied by the case: HR starts it in its own screen and the owner records which one.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, SelectField, Skeleton, StatusChip, TextAreaField, TextField, type Option, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { CASE_FILES, RESOLUTION_KINDS, caseFilesApi, casesApi, type CaseAction } from '../../api/cases';
import { employeesApi } from '../../api/employees';
import { lettersApi } from '../../api/letters';
import { separationsApi } from '../../api/separations';
import { useCase } from './case-context';
import './separations-messages';
import { nextStage } from './cases-model';
import { ActionDialog, CASES_KEY, CONFIDENTIAL, FileChoice, MAX_REASON, MAX_TEXT, useCaseFormat, useCaseRefusal } from './cases-parts';

type Step = 'stage' | 'decision' | 'appeal' | 'withdraw' | 'close';

export function CaseSteps() {
  const { t } = useText();
  const { c, writable } = useCase();
  const [step, setStep] = useState<Step | null>(null);
  const button = (which: Step, primary = false) => <Button key={which} variant={primary ? 'primary' : 'secondary'} isDisabled={!writable} onPress={() => setStep(which)}>{t(`cas.step.${which}` as MessageKey)}</Button>;
  const open = c.status === 'open';
  const decided = c.status === 'decided';
  if (!open && !decided) return null;
  const close = () => setStep(null);
  return (
    <div className="erp-case-row">
      {open && [button('stage'), button('decision', true), ...(c.appealedAt ? [] : [button('withdraw')])]}
      {decided && [...(c.appealStage && !c.appealedAt ? [button('appeal')] : []), button('close', true)]}
      {step === 'stage' && <MoveStage onClose={close} />}
      {step === 'decision' && <ProposeDecision onClose={close} />}
      {step === 'appeal' && <RecordAppeal onClose={close} />}
      {(step === 'withdraw' || step === 'close') && <EndCase end={step} onClose={close} />}
    </div>
  );
}

function MoveStage({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const { c } = useCase();
  const next = nextStage(c.stages, c.stage.code);
  const [to, setTo] = useState(next?.code ?? '');
  const [reason, setReason] = useState('');
  const other = to !== '' && to !== next?.code;
  return (
    <ActionDialog title={t('cas.step.stage')} submit={t('cas.stage.move')} isDisabled={to === '' || (other && reason.trim() === '')} done={t('cas.stage.moved')} onClose={onClose}
      send={() => casesApi.moveStage(c.id, { to, rowVersion: c.rowVersion, ...(reason.trim() ? { reason: reason.trim() } : {}) })}>
      <SelectField label={t('cas.stage.to')} isRequired options={c.stages.filter((s) => s.code !== c.stage.code).map((s) => ({ id: s.code, label: f.name(s.name, s.code) }))} value={to} onChange={setTo} />
      <TextAreaField label={t('cas.reason')} isRequired={other} {...(other ? { help: t('cas.stage.reason.help') } : {})} value={reason} onChange={setReason} maxLength={MAX_REASON} />
    </ActionDialog>
  );
}

function ProposeDecision({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const { c, members, me, nameOf } = useCase();
  const [outcome, setOutcome] = useState('');
  const [reasons, setReasons] = useState('');
  const [first, setFirst] = useState('');
  const [second, setSecond] = useState('');
  const live = members.filter((m) => m.removedAt === null && m.declaredAt !== null);
  const owners = live.filter((m) => m.role === 'owner').map((m) => m.userId);
  const deciders: Option[] = [...new Set(live.filter((m) => m.role === 'decider' && !owners.includes(m.userId) && m.userId !== me).map((m) => m.userId))].map((id) => ({ id, label: nameOf(id) }));
  const enough = deciders.length >= (c.secondStep ? 2 : 1);
  const action = c.outcomes.find((o) => o.code === outcome)?.action;
  return (
    <ActionDialog title={t('cas.step.decision')} submit={t('cas.decision.send')} isDisabled={outcome === '' || reasons.trim() === '' || first === '' || (c.secondStep && (second === '' || second === first))}
      done={t('cas.decision.sent')} onClose={onClose}
      send={() => casesApi.decide(c.id, { outcome, reasons: reasons.trim(), deciderUserId: first, rowVersion: c.rowVersion, ...(c.secondStep ? { secondDeciderUserId: second } : {}) })}>
      {!enough && <Banner tone="warning">{t(c.secondStep ? 'cas.decision.needTwo' : 'cas.decision.needOne')}</Banner>}
      <SelectField label={t('cas.outcome')} isRequired options={c.outcomes.map((o) => ({ id: o.code, label: f.name(o.name, o.code) }))} value={outcome} onChange={setOutcome} />
      {action && <p className="erp-help">{t('cas.decision.proposes', { action: t(`cas.action.${action}` as MessageKey) })}</p>}
      <SelectField label={t('cas.decision.first')} isRequired options={deciders} value={first} onChange={setFirst} />
      {c.secondStep && <SelectField label={t('cas.decision.second')} isRequired options={deciders.filter((d) => d.id !== first)} value={second} onChange={setSecond} />}
      <TextAreaField label={t('cas.decision.reasons')} isRequired value={reasons} onChange={setReasons} maxLength={MAX_TEXT} />
    </ActionDialog>
  );
}

function RecordAppeal({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const { c } = useCase();
  const [text, setText] = useState('');
  const [chosen, setChosen] = useState<string[]>([]);
  const files = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, 'files'], queryFn: ({ signal }) => caseFilesApi.list(CASE_FILES, c.id, signal), ...CONFIDENTIAL });
  return (
    <ActionDialog title={t('cas.step.appeal')} submit={t('cas.appeal.send')} isDisabled={text.trim() === ''} done={t('cas.appeal.done')} onClose={onClose}
      send={() => casesApi.appeal(c.id, { text: text.trim(), fileIds: chosen, rowVersion: c.rowVersion })}>
      <p>{t('cas.appeal.body')}</p>
      <TextAreaField label={t('cas.appeal.grounds')} isRequired value={text} onChange={setText} maxLength={MAX_TEXT} />
      <FileChoice files={files.data ?? []} chosen={chosen} onChange={setChosen} />
    </ActionDialog>
  );
}

function EndCase({ end, onClose }: { end: 'withdraw' | 'close'; onClose: () => void }) {
  const { t } = useText();
  const { c } = useCase();
  const [reason, setReason] = useState('');
  const must = end === 'withdraw';
  return (
    <ActionDialog title={t(`cas.step.${end}` as MessageKey)} submit={t(`cas.step.${end}` as MessageKey)} danger={must} isDisabled={must && reason.trim() === ''} done={t(`cas.${end}.done` as MessageKey)} onClose={onClose}
      send={() => (must ? casesApi.withdraw(c.id, reason.trim(), c.rowVersion) : casesApi.close(c.id, reason.trim(), c.rowVersion))}>
      <p>{t(`cas.${end}.body` as MessageKey)}</p>
      <TextAreaField label={t('cas.reason')} isRequired={must} value={reason} onChange={setReason} maxLength={MAX_REASON} />
    </ActionDialog>
  );
}

const ACTION_TONE: Record<string, Status> = { proposed: 'pending', started: 'approved', dismissed: 'inactive', superseded: 'inactive' };

export function DecisionTab() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { c, purpose, owner, writable, nameOf } = useCase();
  const [resolving, setResolving] = useState<CaseAction | null>(null);
  const actions = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, purpose, 'actions'], queryFn: ({ signal }) => casesApi.actions(c.id, purpose, signal), ...CONFIDENTIAL });
  const named = (code: string | null) => (code ? f.name(c.outcomes.find((o) => o.code === code)?.name, code) : '');
  return (
    <section className="erp-stack" aria-label={t('cas.page.decision')}>
      {c.outcome === null && c.status !== 'decision_pending' && <EmptyState title={t('cas.decision.none')} />}
      {(c.outcome !== null || c.status === 'decision_pending') && (
        <dl className="erp-case-facts">
          {c.outcome && <div><dt>{t('cas.outcome')}</dt><dd>{named(c.outcome)}{c.decidedAt && <> · {f.when(c.decidedAt)}</>}</dd></div>}
          {c.status === 'decision_pending' && <div><dt>{t('cas.decision.proposed')}</dt><dd>{named(c.proposedOutcome)}</dd></div>}
          {c.deciderUserId && <div><dt>{t('cas.decision.first')}</dt><dd><bdi>{nameOf(c.deciderUserId)}</bdi></dd></div>}
          {c.secondDeciderUserId && <div><dt>{t('cas.decision.second')}</dt><dd><bdi>{nameOf(c.secondDeciderUserId)}</bdi></dd></div>}
        </dl>)}
      <h3>{t('cas.actions')}</h3>
      <p className="erp-muted">{t('cas.actions.help')}</p>
      {actions.isPending && <Skeleton lines={2} />}
      {actions.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(actions.error)} />}
      {actions.data?.length === 0 && <p>{t('cas.actions.none')}</p>}
      {actions.data && actions.data.length > 0 && (
        <ul className="erp-case-list">{actions.data.map((a) => (
          <li key={a.id} className="erp-card erp-case-card">
            <div className="erp-case-row"><strong>{t(`cas.action.${a.action}` as MessageKey)}</strong><StatusChip status={ACTION_TONE[a.status] ?? 'info'} label={t(`cas.action.status.${a.status}` as MessageKey)} /></div>
            <p>{t('cas.actions.from', { outcome: named(a.outcome) })}</p>
            {a.resolvedAt && <p className="erp-muted">{[a.resolutionKind ? t(`cas.resolution.${a.resolutionKind}` as MessageKey) : '', nameOf(a.resolvedBy), f.when(a.resolvedAt)].filter(Boolean).join(' · ')}</p>}
            {a.resolutionNote && <p className="erp-case-text"><bdi>{a.resolutionNote}</bdi></p>}
            {owner && a.status === 'proposed' && <div><Button variant="secondary" isDisabled={!writable} onPress={() => setResolving(a)}>{t('cas.actions.answer')}</Button></div>}
          </li>))}</ul>)}
      {resolving && <ResolveAction action={resolving} onClose={() => setResolving(null)} />}
    </section>
  );
}

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/** The record the owner names as started: chosen from the respondent's own records where the owner may read them, else typed as HR gave it. The server checks it is that person's. */
function RecordField({ kind, employmentId, value, onChange }: { kind: string; employmentId: string; value: string; onChange: (v: string) => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const { c } = useCase();
  const day = (iso: string) => f.day(`${iso.slice(0, 10)}T12:00:00Z`);
  const records = useQuery({
    queryKey: [...CASES_KEY, 'records', kind, employmentId], ...CONFIDENTIAL,
    queryFn: async ({ signal }): Promise<Option[]> => {
      if (kind === 'letter') return (await lettersApi.list({ employmentId }, signal)).items.map((l) => ({ id: l.id, label: [f.name(l.typeLabel, l.letterType), l.letterNo, day(l.createdAt)].filter(Boolean).join(' · ') }));
      if (kind === 'separation') return (await separationsApi.list({ search: c.parties.find((p) => p.employmentId === employmentId)?.employeeNo ?? '' }, signal)).items.filter((s) => s.employmentId === employmentId).map((s) => ({ id: s.id, label: [t(`sep.kind.${s.kind}` as MessageKey), day(s.submittedOn)].join(' · ') }));
      const [events, catalogue] = await Promise.all([employeesApi.timeline(employmentId, undefined, signal), employeesApi.employmentCatalogue(signal)]);
      return events.items.map((e) => ({ id: e.id, label: [f.name(catalogue.kinds.find((k) => k.code === e.kind)?.name, e.kind), day(e.effectiveDate)].join(' · ') }));
    },
  });
  if (records.isPending) return <Skeleton lines={1} />;
  if (records.isError) return <TextField label={t('cas.actions.ref')} isRequired isCode help={t('cas.actions.ref.help')} value={value} onChange={onChange} maxLength={36} />;
  if (records.data.length === 0) return <Banner tone="info">{t('cas.actions.noRecords')}</Banner>;
  return <SelectField label={t('cas.actions.ref')} isRequired options={records.data} value={value} onChange={onChange} />;
}

function ResolveAction({ action, onClose }: { action: CaseAction; onClose: () => void }) {
  const { t } = useText();
  const { c } = useCase();
  const [kind, setKind] = useState('');
  const [ref, setRef] = useState('');
  const [note, setNote] = useState('');
  const dismissed = kind === 'dismissed';
  const needsRecord = kind !== '' && !dismissed && kind !== 'other';
  // Without a respondent there is no record of theirs to name: only "another way" or dismissing is left.
  const kinds = action.employmentId ? RESOLUTION_KINDS : (['other'] as const);
  const options: Option[] = [...kinds.map((k) => ({ id: k, label: t(`cas.resolution.${k}` as MessageKey) })), { id: 'dismissed', label: t('cas.resolution.dismissed') }];
  return (
    <ActionDialog title={t('cas.actions.answer')} submit={t('cas.actions.record')} isDisabled={kind === '' || (needsRecord && !UUID.test(ref.trim())) || (dismissed && note.trim() === '')} done={t('cas.actions.recorded')} onClose={onClose}
      send={() => casesApi.resolveAction(c.id, action.id, dismissed ? { status: 'dismissed', note: note.trim() } : { status: 'started', kind, ...(needsRecord ? { ref: ref.trim() } : {}), ...(note.trim() ? { note: note.trim() } : {}) })}>
      <p>{t('cas.actions.answer.body')}</p>
      <SelectField label={t('cas.actions.how')} isRequired options={options} value={kind} onChange={(k) => { setKind(k); setRef(''); }} />
      {needsRecord && action.employmentId && <RecordField key={kind} kind={kind} employmentId={action.employmentId} value={ref} onChange={setRef} />}
      <TextAreaField label={t('cas.actions.note')} isRequired={dismissed} value={note} onChange={setNote} maxLength={2000} />
    </ActionDialog>
  );
}
