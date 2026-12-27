// The ID card and main-employment panel of the employee profile (slice S1.73a instalment 2; FR-HRM-EMP-14, EMP-13). Registered as a profile tab when the profile loads.
// The server checks permissions, scope and approvals again; a refusal is shown in the server's words.
import { useState } from 'react';
import { useMutation } from '@tanstack/react-query';
import { Banner, Button, SelectField, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { saveFile } from '../../api/exports';
import { posTools } from '../../api/postools';
import { registerProfileTab, type ProfileContext } from './profile-tabs';
import './positions-tools-messages';

function CardPanel({ employmentId }: ProfileContext) {
  const { t, server } = useText();
  const toast = useToast();
  const [language, setLanguage] = useState('en');
  const [cardId, setCardId] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const [status, setStatus] = useState('lost');
  const [problem, setProblem] = useState<string | null>(null);
  const act = useMutation({
    mutationFn: (fn: () => Promise<unknown>) => fn(),
    onSuccess: (data) => { setProblem(null); toast.success(t('ptl.done')); const id = (data as { id?: string } | null)?.id; if (id) setCardId(id); },
    onError: (e) => setProblem(e instanceof ApiProblem ? t('ptl.refused', { reason: server(e.errors[0] ?? e.key) ?? '' }) : t('ptl.loadError')),
  });
  // S1.98 (R-2967): fetched with the person's session; a plain link carries none, so the server refused it.
  const file = useMutation({ mutationFn: (id: string) => saveFile(`/api/hrm/id-cards/${id}/file`), onError: (e) => setProblem(e instanceof ApiProblem ? t('ptl.refused', { reason: server(e.key) ?? '' }) : t('ptl.loadError')) });
  const languages = [{ id: 'en', label: 'English' }, { id: 'ur', label: 'اردو' }];
  const statuses = ['lost', 'revoked', 'expired'].map((s) => ({ id: s, label: t(`ptl.card.status.${s}` as 'ptl.card.status.lost') }));
  return (
    <section>
      <h3>{t('ptl.card.title')}</h3>
      {problem && <Banner tone="danger">{problem}</Banner>}
      <SelectField label={t('ptl.card.language')} options={languages} value={language} onChange={setLanguage} />
      <Button variant="primary" isPending={act.isPending} onPress={() => act.mutate(() => posTools.issueCard(employmentId, language))}>{t('ptl.card.issue')}</Button>
      {cardId ? (
        <>
          <TextField label={t('ptl.reason')} value={reason} onChange={setReason} />
          <Button variant="secondary" isDisabled={!reason} onPress={() => act.mutate(() => posTools.replaceCard(cardId, language, reason))}>{t('ptl.card.replace')}</Button>
          <SelectField label={t('ptl.card.endStatus')} options={statuses} value={status} onChange={setStatus} />
          <Button variant="quiet" isDisabled={!reason} onPress={() => act.mutate(() => posTools.endCard(cardId, status, reason))}>{t('ptl.card.end')}</Button>
          <Button variant="quiet" isPending={file.isPending} onPress={() => file.mutate(cardId)}>{t('ptl.card.file')}</Button>
        </>
      ) : <p>{t('ptl.card.none')}</p>}
      <h3>{t('ptl.main.title')}</h3>
      <p>{t('ptl.main.help')}</p>
      <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate(() => posTools.makeMain(employmentId, reason || 'profile'))}>{t('ptl.main.make')}</Button>
    </section>
  );
}

registerProfileTab({ id: 'id-card', title: () => 'ID', permission: 'hrm.id_cards.read', render: (c) => <CardPanel {...c} /> });
