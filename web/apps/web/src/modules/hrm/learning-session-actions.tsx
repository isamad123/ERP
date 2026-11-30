// The actions on a session (slice S1.50a; FR-HRM-LND-02): open for enrolment, change, cancel. Cancelling asks for a reason and says that everyone enrolled or waiting is told.
import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, TextAreaField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { learningApi, type LearningSession } from '../../api/learning';
import { useShell } from '../../shell/context';
import { LEARNING, useLearningRefusal } from './learning-parts';
import './learning-messages';

export function SessionActions({ session, label }: { session: LearningSession; label: string }) {
  const { t } = useText();
  const { writable, can } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const refusal = useLearningRefusal();
  const queryClient = useQueryClient();
  const [cancelling, setCancelling] = useState(false);
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  const [message, setMessage] = useState<string | null>(null);
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'learning'] }); };
  const open = useMutation({
    mutationFn: () => learningApi.openSession(session.id, session.rowVersion),
    onSuccess: async () => { toast.success(t('lrn.sessions.opened')); await refresh(); },
    onError: (e) => toast.error(refusal(e)),
  });
  const cancel = useMutation({
    mutationFn: () => learningApi.cancelSession(session.id, reason.trim(), session.rowVersion),
    onSuccess: async (answer) => { setCancelling(false); setReason(''); toast.success(t('lrn.sessions.cancelled', { count: answer.notified })); await refresh(); },
    onError: (e) => setMessage(refusal(e)),
  });
  if (!can('hrm.course_sessions.manage')) return null;
  const live = session.status === 'planned' || session.status === 'open';
  return (
    <div className="erp-row erp-wrap">
      {session.status === 'planned' && <Button variant="primary" isDisabled={!writable} isPending={open.isPending} aria-label={t('lrn.sessions.openFor', { session: label })} onPress={() => open.mutate()}>{t('lrn.sessions.open')}</Button>}
      {live && <Button variant="secondary" isDisabled={!writable} aria-label={t('lrn.sessions.editFor', { session: label })} onPress={() => { void navigate(`${LEARNING}/sessions/${session.id}/edit`); }}>{t('lrn.sessions.edit')}</Button>}
      {live && <Button variant="danger" isDisabled={!writable} aria-label={t('lrn.sessions.cancelFor', { session: label })} onPress={() => { setMessage(null); setTried(false); setCancelling(true); }}>{t('lrn.sessions.cancel')}</Button>}
      {cancelling && (
        <Dialog title={t('lrn.sessions.cancelTitle')} isOpen onOpenChange={setCancelling}
          actions={(close) => <>
            <Button variant="quiet" onPress={close}>{t('lrn.sessions.keep')}</Button>
            <Button variant="danger" isPending={cancel.isPending} onPress={() => { setTried(true); if (reason.trim() === '') return; setMessage(null); cancel.mutate(); }}>{t('lrn.sessions.cancelConfirm')}</Button>
          </>}>
          <p>{t('lrn.sessions.cancelWarn', { session: label })}</p>
          {message && <Banner tone="danger" title={message}>{null}</Banner>}
          <TextAreaField label={t('lrn.sessions.cancelReason')} isRequired maxLength={500} value={reason} onChange={setReason} error={tried && reason.trim() === '' ? t('lrn.err.reason') : null} />
        </Dialog>)}
    </div>
  );
}
