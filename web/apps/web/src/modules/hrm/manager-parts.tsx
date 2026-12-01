// The dialogs of the manager portal (slice S1.26b Build item 6; FR-HRM-SSP-02, GHR-09): ask for a change or a service for a person of the team. Both are always decided by a second person
// and recorded with the signed-in manager as the acting user; the dialogs say so before anything is sent.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, SelectField, Skeleton, TextAreaField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { ChangeKind } from '../../api/me';
import { teamApi, type TeamMember } from '../../api/team';
import { useShell } from '../../shell/context';
import { ChangeDialog } from './me-change';
import { labelOf, useRefusal } from './me-parts';
import './manager-messages';

export const TEAM_KEY = ['hrm', 'team'] as const;
const whoOf = (m: TeamMember) => m.name || m.employeeNo;

/** Picks what to change, then shows the same form the person would use (the manager's rules: every open kind waits for approval). */
export function AskChange({ member, onClose }: { member: TeamMember; onClose: () => void }) {
  const { t } = useText();
  const [kind, setKind] = useState<ChangeKind | ''>('');
  const [chosen, setChosen] = useState<ChangeKind | null>(null);
  const rules = useQuery({ queryKey: [...TEAM_KEY, 'rules', member.employmentId], queryFn: ({ signal }) => teamApi.rules(member.employmentId, signal) });
  if (chosen && rules.data) return <ChangeDialog target={{ kind: chosen }} rules={rules.data} employmentId={undefined} onBehalf={member.employmentId} onOpenChange={(open) => { if (!open) onClose(); }} />;
  const open = (rules.data?.kinds ?? []).filter((k) => k.mode !== 'not_allowed');
  return (
    <Dialog title={t('mgr.ask.change.for', { who: whoOf(member) })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('mgr.ask.cancel')}</Button>
        <Button variant="primary" isDisabled={!kind} onPress={() => setChosen(kind as ChangeKind)}>{t('mgr.ask.continue')}</Button>
      </>)}>
      <Banner tone="warning" title={t('mgr.ask.waits')}>{null}</Banner>
      {rules.isPending && <Skeleton />}
      {rules.isError && <Banner tone="danger" title={t('mgr.loadError')}>{null}</Banner>}
      {rules.data && open.length === 0 && <EmptyState title={t('mgr.ask.noKinds')} level={2} />}
      {open.length > 0 && <SelectField label={t('mgr.ask.kind')} isRequired options={open.map((k) => ({ id: k.kind, label: t(`me.kind.${k.kind}` as MessageKey) }))} value={kind} onChange={(v) => setKind(v as ChangeKind)} />}
    </Dialog>
  );
}

export function AskService({ member, onClose }: { member: TeamMember; onClose: () => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const toast = useToast();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const kinds = useQuery({ queryKey: [...TEAM_KEY, 'service-kinds'], queryFn: ({ signal }) => teamApi.serviceKinds(signal), staleTime: 60_000 });
  const [kind, setKind] = useState('');
  const [note, setNote] = useState('');
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const send = useMutation({
    mutationFn: () => teamApi.requestService(member.employmentId, { kind, ...(note.trim() ? { note: note.trim() } : {}), language: lang }),
    onSuccess: async () => { toast.success(t('mgr.ask.sent')); await queryClient.invalidateQueries({ queryKey: TEAM_KEY }); onClose(); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  return (
    <Dialog title={t('mgr.ask.service.for', { who: whoOf(member) })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('mgr.ask.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !kind} onPress={() => send.mutate()}>{t('mgr.ask.send')}</Button>
      </>)}>
      <Banner tone="warning" title={t('mgr.ask.waits')}>{null}</Banner>
      {problem && <Banner tone="danger" title={refusal(problem)}>{null}</Banner>}
      {kinds.isPending && <Skeleton />}
      {kinds.data && <SelectField label={t('mgr.service.kind')} isRequired options={kinds.data.map((k) => ({ id: k.code, label: labelOf(k.label, k.code, lang) }))} value={kind} onChange={setKind} />}
      <TextAreaField label={t('mgr.ask.note')} value={note} onChange={setNote} maxLength={1000} />
    </Dialog>
  );
}
