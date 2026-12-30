// "Approvals of changes" (slice S1.12d Build item 22, S1.12 ruling Q15; FR-KRN-IAM-14, FR-ADM-SET-04, FR-XM-32): pending
// maker-checker requests (settings, access changes, route activation, e-mail changes) in plain words, who asked and
// when, approve or reject with a reason on the S1.06 endpoints. Approve is offered only where the server says approving
// would pass now; the person's own requests are listed without decision buttons. The server decides and checks again.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, Dialog, EmptyState, ErrorPanel, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { formatDateTime, isolate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { changes, type ChangeRequest } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { VersionChangesPanel } from '../admin/configure-changes';
import { ChangeFacts, useChangeHeading } from './approvals-change-parts';
import { GIFTS, TogetherApproval, type GiftKind } from './approvals-together';

/** Held activations of a draft: the second person sees what it changes, as the first one did (FR-ADM-NAV-07). */
const PUBLISHES: Partial<Record<string, 'route' | 'policy'>> = { 'wf.version.activate': 'route', 'hrm.policy.version_activation': 'policy' };

export function ChangeApprovals() {
  const { t } = useText();
  const writable = useShell().writable;
  const [together, setTogether] = useState<ChangeRequest[] | null>(null); // as they stood when the dialog was opened: it answers for exactly these
  const pending = useQuery({ queryKey: ['wf', 'changes'], queryFn: changes.pending, refetchOnMount: 'always' });
  if (pending.isPending) return <Skeleton lines={6} />;
  if (pending.isError) {
    return <ErrorPanel message={t('approvals.changes.loadError')} reference={pending.error instanceof ApiProblem ? pending.error.reference : null}
      action={<Button variant="primary" onPress={() => { void pending.refetch(); }}>{t('common.retry')}</Button>} />;
  }

  const { toDecide, mine } = pending.data;
  const gifts = (kind: GiftKind) => toDecide.filter((c) => c.kind === kind && c.canApprove);
  const several = writable ? (Object.keys(GIFTS) as GiftKind[]).filter((kind) => gifts(kind).length > 1) : [];
  return (
    <div className="erp-stack erp-changes">
      <section aria-labelledby="erp-changes-decide" className="erp-stack">
        <h2 id="erp-changes-decide">{t('approvals.changes.toDecide')}</h2>
        {several.length > 0 && (
          <div className="erp-stack">
            <p className="erp-muted">{t('approvals.together.about')}</p>
            <div className="erp-row erp-wrap">{several.map((kind) => <Button key={kind} onPress={() => setTogether(gifts(kind))}>{t(GIFTS[kind])}</Button>)}</div>
          </div>
        )}
        {together && <TogetherApproval items={together} onClose={() => setTogether(null)} />}
        {toDecide.length === 0
          ? <EmptyState title={t('approvals.changes.none')}>{t('approvals.changes.none.body')}</EmptyState>
          : <ul className="erp-change-list">{toDecide.map((c) => <ChangeCard key={c.id} change={c} decidable />)}</ul>}
      </section>
      {mine.length > 0 && (
        <section aria-labelledby="erp-changes-mine" className="erp-stack">
          <h2 id="erp-changes-mine">{t('approvals.changes.mine')}</h2>
          <p className="erp-muted">{t('approvals.changes.mine.body')}</p>
          <ul className="erp-change-list">{mine.map((c) => <ChangeCard key={c.id} change={c} decidable={false} />)}</ul>
        </section>
      )}
    </div>
  );
}

function ChangeCard({ change, decidable }: { change: ChangeRequest; decidable: boolean }) {
  const { t, server } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const writable = useShell().writable;
  const [decision, setDecision] = useState<'approve' | 'reject' | null>(null);
  const publishes = PUBLISHES[change.kind];
  const heading = useChangeHeading()(change);
  return (
    <li className="erp-change-card erp-stack" aria-label={heading}>
      <h3>{heading}</h3>
      <p className="erp-muted">
        {t('approvals.changes.asked', {
          who: change.requestedByName ? isolate(change.requestedByName) : t('approvals.unknownPerson'),
          when: formatDateTime(change.requestedAt, lang, timeZone, numbers),
        })}
        {change.expiresAt && <>{' · '}{t('approvals.changes.expires', { when: formatDateTime(change.expiresAt, lang, timeZone, numbers) })}</>}
      </p>
      {change.reason && <p>{t('approvals.changes.reason', { reason: change.reason })}</p>}
      <ChangeFacts change={change} />
      {publishes && change.versionId && <VersionChangesPanel kind={publishes} versionId={change.versionId} />}
      {!decidable && <StatusChip status="pending" label={t('approvals.changes.waiting')} />}
      {decidable && writable && (
        <div className="erp-row erp-decisions" role="group" aria-label={t('approvals.detail.decide')}>
          {change.canApprove && <Button variant="primary" onPress={() => setDecision('approve')}>{t('approvals.action.approve')}</Button>}
          <Button variant="danger" onPress={() => setDecision('reject')}>{t('approvals.action.reject')}</Button>
        </div>
      )}
      {decidable && !change.canApprove && change.approveProblem && (
        <p className="erp-muted">{t('approvals.changes.cannotApprove', { why: server(change.approveProblem) ?? t('approvals.actionError') })}</p>
      )}
      {decision && <ChangeDecision change={change} decision={decision} heading={heading} onClose={() => setDecision(null)} />}
    </li>
  );
}

function ChangeDecision({ change, decision, heading, onClose }: { change: ChangeRequest; decision: 'approve' | 'reject'; heading: string; onClose: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const [reason, setReason] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const required = decision === 'reject';
  const submit = async () => {
    const text = reason.trim();
    if (required && !text) {
      setError(t('approvals.dialog.reasonNeeded'));
      return;
    }
    setPending(true);
    setError(null);
    try {
      await (decision === 'approve' ? changes.approve(change.id, text || null) : changes.reject(change.id, text));
      toast.success(t(decision === 'approve' ? 'approvals.changes.approved' : 'approvals.changes.rejected', { change: heading }));
      await client.invalidateQueries({ queryKey: ['wf'] });
      onClose();
    } catch (e) {
      setError(e instanceof ApiProblem ? server(e.key) ?? t('approvals.actionError') : t('approvals.actionError'));
      setPending(false);
      await client.invalidateQueries({ queryKey: ['wf', 'changes'] });
    }
  };
  return (
    <Dialog title={t(decision === 'approve' ? 'approvals.changes.dialog.approve' : 'approvals.changes.dialog.reject', { change: heading })} isOpen
      onOpenChange={(open) => { if (!open && !pending) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={pending} onPress={onClose}>{t('common.cancel')}</Button>
          <Button variant={decision === 'reject' ? 'danger' : 'primary'} isPending={pending} onPress={() => { void submit(); }}>
            {t(decision === 'approve' ? 'approvals.action.approve' : 'approvals.action.reject')}
          </Button>
        </>
      )}>
      <TextAreaField label={required ? t('approvals.dialog.reason') : t('approvals.dialog.comment')} value={reason} onChange={setReason} isRequired={required} error={error} maxLength={2000} />
    </Dialog>
  );
}
