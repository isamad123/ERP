// Asking for a seat (slice S1.50a; FR-HRM-LND-02, FR-XM-32): the dialog shows what the enrolment check says before anything is sent (missing prerequisites, cost, the unit's budget, whether the
// person would be waitlisted), then requests the seat. The request waits for approval (the server answers 202 with status "waiting"); the dialog says so in plain words and points to My learning.
// A manager nominates another person by passing that person's employment id.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, ErrorPanel, Link, Skeleton } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { learningApi, type Enrolled } from '../../api/learning';
import { knownError } from './learning-model';
import { Cost, LEARNING, useLearningRefusal, useNumber } from './learning-parts';
import './learning.css';
import './learning-messages';

export interface EnrolTarget { sessionId: string; label: string; when: string }

export function EnrolDialog({ target, employmentId, personLabel, onClose }: { target: EnrolTarget; employmentId?: string | undefined; personLabel?: string | undefined; onClose: () => void }) {
  const { t, server } = useText();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const number = useNumber();
  const [done, setDone] = useState<Enrolled | null>(null);
  const check = useQuery({ queryKey: ['hrm', 'learning', 'check', target.sessionId, employmentId ?? ''], queryFn: ({ signal }) => learningApi.check(target.sessionId, employmentId, signal), retry: false });
  const request = useMutation({
    mutationFn: () => learningApi.enrol(target.sessionId, employmentId),
    onSuccess: async (answer) => { setDone(answer); await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] }); await queryClient.invalidateQueries({ queryKey: ['wf'] }); },
  });
  const c = check.data;
  const reason = (key: string) => { const known = knownError(key); return known ? t(`lrn.err.${known}` as MessageKey) : (server(key) ?? t('lrn.error.generic')); };
  return (
    <Dialog title={employmentId ? t('lrn.enrol.nominateTitle', { person: personLabel ?? c?.employeeNo ?? '' }) : t('lrn.enrol.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (done
        ? <Button variant="primary" onPress={close}>{t('lrn.close')}</Button>
        : <>
          <Button variant="quiet" onPress={close}>{t('lrn.cancel')}</Button>
          <Button variant="primary" isDisabled={!c?.allowed} isPending={request.isPending} onPress={() => request.mutate()}>{employmentId ? t('lrn.enrol.nominate') : t('lrn.enrol.request')}</Button>
        </>)}>
      <p><strong><bdi>{target.label}</bdi></strong> <span className="erp-muted">{target.when}</span></p>
      {done && (
        <Banner tone="success" title={t('lrn.enrol.sent.title')}>
          <p>{done.onBehalf ? t('lrn.enrol.sent.onBehalf') : t('lrn.enrol.sent.body')}</p>
          <p><Link href={done.onBehalf ? `${LEARNING}/team` : `${LEARNING}/my`}>{done.onBehalf ? t('lrn.enrol.sent.team') : t('lrn.enrol.sent.link')}</Link></p>
        </Banner>)}
      {!done && check.isPending && <Skeleton lines={3} />}
      {!done && check.isError && <ErrorPanel title={t('lrn.enrol.checkError')} message={refusal(check.error)} action={<Button onPress={() => { void check.refetch(); }}>{t('lrn.retry')}</Button>} />}
      {!done && c && (
        <div className="erp-lrn-check">
          {!c.allowed && (
            <Banner tone="danger" title={t('lrn.enrol.notAllowed')}>
              <ul>{c.reasons.map((r) => <li key={r}>{reason(r)}</li>)}</ul>
            </Banner>)}
          {c.missingPrerequisites.length > 0 && (
            <div role="group" aria-label={t('lrn.enrol.missing')}>
              <p className="erp-lrn-warn">{t('lrn.enrol.missing')}</p>
              <ul className="erp-lrn-tags">{c.missingPrerequisites.map((code) => <li key={code}><bdi>{code}</bdi></li>)}</ul>
            </div>)}
          <dl className="erp-facts">
            <dt>{t('lrn.field.cost')}</dt><dd><Cost value={c.cost} currency={c.currencyCode} /></dd>
            {c.employeeNo && <><dt>{t('lrn.field.employee')}</dt><dd><bdi>{c.employeeNo}</bdi></dd></>}
            {c.budget !== null && <><dt>{t('lrn.enrol.budget')}</dt><dd><Cost value={c.budget} currency={c.currencyCode} /> ({t('lrn.enrol.committed', { amount: number(c.committed) })})</dd></>}
          </dl>
          {c.overBudget && <Banner tone="warning" title={t('lrn.enrol.overBudget')}>{t('lrn.enrol.overBudget.body')}</Banner>}
          {c.willWaitlist && <p role="status">{t('lrn.enrol.willWaitlist')}</p>}
          {c.existingStatus && <p role="status">{t('lrn.enrol.already')}</p>}
          {c.allowed && !c.willWaitlist && <p className="erp-muted">{t('lrn.enrol.approval')}</p>}
        </div>)}
      {!done && request.isError && <Banner tone="danger" title={refusal(request.error)}>{null}</Banner>}
    </Dialog>
  );
}
