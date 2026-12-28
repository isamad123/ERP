// The ID card and main-employment panel of the employee profile (slice S1.73a instalment 2; FR-HRM-EMP-14, EMP-13). Registered as a profile tab when the profile loads.
// The server checks permissions, scope and approvals again; a refusal is shown in the server's words.
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, CANCELLED } from '../../api/client';
import { saveFile } from '../../api/exports';
import { posTools } from '../../api/postools';
import { registerProfileTab, type ProfileContext } from './profile-tabs';
import './positions-tools-messages';

function CardPanel({ employmentId }: ProfileContext) {
  const { t, server } = useText();
  const toast = useToast();
  const [language, setLanguage] = useState('en');
  const client = useQueryClient();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const day = (d: unknown) => (typeof d === 'string' ? formatDate(`${d}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : null);
  // The card in force is read whenever the tab opens: a card issued yesterday can be printed, replaced or ended today (review S1.98 M4, R-3023).
  const key = ['hrm', 'id-card', employmentId];
  const card = useQuery({ queryKey: key, queryFn: ({ signal }) => posTools.card(employmentId, signal), refetchOnMount: 'always' });
  const cardId = card.data?.id ?? null;
  const [reason, setReason] = useState('');
  const [status, setStatus] = useState('lost');
  const [problem, setProblem] = useState<string | null>(null);
  // A refusal without words of its own is still told as one, never as an empty reason.
  const refused = (e: ApiProblem) => { const reason = [...e.errors, e.key].map((k) => server(k)).find(Boolean); return reason ? t('ptl.refused', { reason }) : t('users.error.generic'); };
  const running = useRef(false);
  const act = useMutation({
    mutationFn: (fn: () => Promise<unknown>) => fn(),
    onSuccess: () => { setProblem(null); setReason(''); toast.success(t('ptl.done')); },
    // No clear answer never means that nothing was done (R-2810): the card is read again either way.
    onError: (e) => setProblem(e instanceof ApiProblem && e.key === CANCELLED ? t(CANCELLED) : !(e instanceof ApiProblem) || e.status === 0 || e.status >= 500 ? t('ptl.unsure') : refused(e)),
    onSettled: async () => { await client.invalidateQueries({ queryKey: key }); running.current = false; },
  });
  // A second press before the button is drawn as busy sends nothing: two requests would use up a card number and tell a refusal about a card that was made (R-3034).
  const once = (fn: () => Promise<unknown>) => { if (!running.current) { running.current = true; act.mutate(fn); } };
  // S1.98 (R-2967): fetched with the person's session; a plain link carries none, so the server refused it.
  const file = useMutation({ mutationFn: (id: string) => saveFile(`/api/hrm/id-cards/${id}/file`), onError: (e) => setProblem(e instanceof ApiProblem && e.status !== 0 && e.status < 500 ? refused(e) : t('ptl.loadError')) });
  const languages = [{ id: 'en', label: 'English' }, { id: 'ur', label: 'اردو' }];
  const statuses = ['lost', 'revoked'].map((s) => ({ id: s, label: t(`ptl.card.status.${s}` as 'ptl.card.status.lost') }));
  return (
    <section>
      <h3>{t('ptl.card.title')}</h3>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {card.isPending ? <Skeleton lines={3} /> : card.isError ? (
        <Banner tone="danger">{t('ptl.loadError')} <Button variant="quiet" onPress={() => { void card.refetch(); }}>{t('common.retry')}</Button></Banner>
      ) : (
        <>
          <p>{card.data === null ? t('ptl.card.none') : t(day(card.data.validTo) ? 'ptl.card.inForce.until' : 'ptl.card.inForce', { number: String(card.data.cardNo ?? ''), issued: day(card.data.issuedOn) ?? '', until: day(card.data.validTo) ?? '' })}</p>
          {cardId && <Button variant="secondary" isPending={file.isPending} onPress={() => file.mutate(cardId)}>{t('ptl.card.file')}</Button>}
          <SelectField label={t('ptl.card.language')} options={languages} value={language} onChange={setLanguage} />
          {cardId === null ? <Button variant="primary" isPending={act.isPending} onPress={() => once(() => posTools.issueCard(employmentId, language))}>{t('ptl.card.issue')}</Button> : (
            <>
              <TextField label={t('ptl.reason')} value={reason} onChange={setReason} />
              <Button variant="secondary" isDisabled={!reason.trim() || act.isPending} onPress={() => once(() => posTools.replaceCard(cardId, language, reason))}>{t('ptl.card.replace')}</Button>
              <SelectField label={t('ptl.card.endStatus')} options={statuses} value={status} onChange={setStatus} />
              <Button variant="quiet" isDisabled={!reason.trim() || act.isPending} onPress={() => once(() => posTools.endCard(cardId, status, reason))}>{t('ptl.card.end')}</Button>
            </>
          )}
        </>
      )}
      <h3>{t('ptl.main.title')}</h3>
      <p>{t('ptl.main.help')}</p>
      <Button variant="secondary" isPending={act.isPending} onPress={() => once(() => posTools.makeMain(employmentId, reason || 'profile'))}>{t('ptl.main.make')}</Button>
    </section>
  );
}

registerProfileTab({ id: 'id-card', title: () => 'ID', permission: 'hrm.id_cards.read', render: (c) => <CardPanel {...c} /> });
