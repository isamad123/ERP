// "My interviews" (slice S1.66b; FR-HRM-REC-06, REC-07, BR-13): the interviews a person sits on a panel for, their answer to each, the calendar file, and their own scorecards to fill in
// and submit once. With blind scoring the server holds back everybody else's cards until theirs is submitted; this screen never asks for them.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { flowApi, interviewCalendar, type MyCard, type Names } from '../../api/recruitment-flow';
import './recruitment-flow-messages';

const KEY = ['hrm', 'recruitment', 'mine'];
const RECOMMENDATIONS = ['strong_yes', 'yes', 'no', 'strong_no'] as const;

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(e.key) ?? t('flow.err.other') : t('flow.err.other'));
}

function useWhen() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (value: string | null | undefined) => (value ? formatDateTime(value, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
}

const nameOf = (names: Names | undefined, locale: string): string => (locale === 'ur' ? names?.ur : undefined) ?? names?.en ?? '';

export default function MyInterviewsScreen() {
  const { t } = useText();
  useDocumentTitle(t('flow.my.title'));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('flow.my.title')} description={t('flow.my.description')} />
      <Tabs label={t('flow.my.tabs')} tabs={[
        { id: 'interviews', title: t('flow.my.interviews'), content: <MyInterviews /> },
        { id: 'cards', title: t('flow.my.cards'), content: <MyCards /> },
      ]} />
    </div>
  );
}

function MyInterviews() {
  const { t } = useText();
  const when = useWhen();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const list = useQuery({ queryKey: [...KEY, 'interviews'], queryFn: ({ signal }) => flowApi.interviews({ mine: true }, signal) });
  const answer = useMutation({
    mutationFn: (v: { id: string; response: 'accepted' | 'declined' }) => flowApi.respond(v.id, v.response),
    onSuccess: async () => { toast.success(t('flow.my.answered')); await queryClient.invalidateQueries({ queryKey: [...KEY, 'interviews'] }); },
  });
  if (list.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('flow.loading')}</span></>;
  if (list.isError) return <ErrorPanel message={t('flow.error')} reference={list.error instanceof ApiProblem ? list.error.reference : null} action={<Button onPress={() => { void list.refetch(); }}>{t('flow.retry')}</Button>} />;
  if (list.data.items.length === 0) return <EmptyState title={t('flow.my.noInterviews')} />;
  return (
    <div className="erp-stack">
      {answer.isError && <Banner tone="danger">{refusal(answer.error)}</Banner>}
      <ul className="erp-board-cards">
        {list.data.items.map((i) => {
          const mine = i.panel.find((p) => p.mine);
          return (
            <li key={i.id} className="erp-board-card">
              <strong>{i.postingTitle}</strong> · {t('flow.iv.round', { round: i.round })} · {when(i.startsAt)} <StatusChip status={i.status === 'scheduled' ? 'info' : 'inactive'} label={t(`flow.iv.status.${i.status}` as 'flow.iv.status.scheduled')} />
              <div>{t(`flow.iv.mode.${i.mode}` as 'flow.iv.mode.virtual')}{i.link ? ` · ${i.link}` : ''}{i.location ? ` · ${i.location}` : ''}</div>
              {i.candidate && (
                <div>
                  <strong>{i.candidate.firstName} {i.candidate.lastName}</strong>
                  {i.candidate.profile && <ProfileLines profile={i.candidate.profile} />}
                </div>
              )}
              <div className="erp-careers-actions">
                <CalendarLink id={i.id} />
                {i.status === 'scheduled' && mine && (
                  <>
                    <Button variant="quiet" isDisabled={mine.response === 'accepted'} onPress={() => answer.mutate({ id: i.id, response: 'accepted' })}>{t('flow.my.accept')}</Button>
                    <Button variant="quiet" isDisabled={mine.response === 'declined'} onPress={() => answer.mutate({ id: i.id, response: 'declined' })}>{t('flow.my.decline')}</Button>
                    <span>{t(`flow.iv.response.${mine.response}` as 'flow.iv.response.pending')}</span>
                  </>
                )}
              </div>
            </li>
          );
        })}
      </ul>
    </div>
  );
}

function ProfileLines({ profile }: { profile: { education?: string[]; experience?: string[]; skills?: string[] } }) {
  const { t } = useText();
  return (
    <dl className="erp-careers-grid">
      {(['education', 'experience', 'skills'] as const).filter((k) => (profile[k]?.length ?? 0) > 0).map((k) => <div key={k}><dt>{t(`flow.pr.field.${k}` as 'flow.pr.field.skills')}</dt><dd>{(profile[k] ?? []).join(' · ')}</dd></div>)}
    </dl>
  );
}

function CalendarLink({ id }: { id: string }) {
  const { t } = useText();
  const [failed, setFailed] = useState(false);
  const save = async () => {
    try {
      const url = URL.createObjectURL(await interviewCalendar(id));
      const link = document.createElement('a');
      link.href = url;
      link.download = 'interview.ics';
      link.click();
      URL.revokeObjectURL(url);
    } catch { setFailed(true); }
  };
  return <><Button variant="quiet" onPress={() => { void save(); }}>{t('flow.iv.calendar')}</Button>{failed && <Banner tone="danger">{t('flow.err.other')}</Banner>}</>;
}

function MyCards() {
  const { t } = useText();
  const when = useWhen();
  const cards = useQuery({ queryKey: [...KEY, 'cards'], queryFn: ({ signal }) => flowApi.myCards(signal) });
  const [open, setOpen] = useState<string | null>(null);
  if (cards.isPending) return <><Skeleton lines={3} /><span className="erp-visually-hidden" role="status">{t('flow.loading')}</span></>;
  if (cards.isError) return <ErrorPanel message={t('flow.error')} reference={cards.error instanceof ApiProblem ? cards.error.reference : null} action={<Button onPress={() => { void cards.refetch(); }}>{t('flow.retry')}</Button>} />;
  if (cards.data.items.length === 0) return <EmptyState title={t('flow.my.noCards')} />;
  return (
    <>
      <ScrollRegion label={t('flow.my.cardsTable')}>
        <table className="erp-table erp-run-table">
          <caption className="erp-visually-hidden">{t('flow.my.cardsTable')}</caption>
          <thead><tr><th scope="col">{t('flow.cal.posting')}</th><th scope="col">{t('flow.cal.when')}</th><th scope="col">{t('flow.app.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('flow.actions')}</span></th></tr></thead>
          <tbody>
            {cards.data.items.map((c: MyCard) => (
              <tr key={c.id}>
                <td>{c.postingTitle}</td><td>{when(c.startsAt)}</td><td>{t(`flow.my.card.${c.status}` as 'flow.my.card.draft')}{c.blind ? ` · ${t('flow.my.blind')}` : ''}</td>
                <td><Button variant="quiet" onPress={() => setOpen(c.id)}>{t(c.status === 'draft' ? 'flow.my.fill' : 'flow.my.view')}</Button></td>
              </tr>
            ))}
          </tbody>
        </table>
      </ScrollRegion>
      {open && <CardDialog id={open} onClose={() => setOpen(null)} />}
    </>
  );
}

function CardDialog({ id, onClose }: { id: string; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const card = useQuery({ queryKey: [...KEY, 'card', id], queryFn: ({ signal }) => flowApi.card(id, signal) });
  const [ratings, setRatings] = useState<Record<string, string>>({});
  const [comments, setComments] = useState<Record<string, string>>({});
  const [recommendation, setRecommendation] = useState('');
  const [comment, setComment] = useState('');
  const c = card.data;
  const value = (code: string) => ratings[code] ?? String(c?.ratings.find((r) => r.competency === code)?.rating ?? '');
  const body = () => ({
    ratings: (c?.template.competencies ?? []).filter((k) => value(k.code) !== '').map((k) => ({ competency: k.code, rating: Number(value(k.code)), ...(comments[k.code] ? { comment: comments[k.code] } : {}) })),
    comment: comment || c?.comment || undefined, rowVersion: c?.rowVersion ?? 0,
  });
  const done = async () => { await queryClient.invalidateQueries({ queryKey: KEY }); onClose(); };
  const save = useMutation({ mutationFn: () => flowApi.saveCard(id, { ...body(), recommendation: recommendation || c?.recommendation || null }), onSuccess: async () => { toast.success(t('flow.my.saved')); await done(); } });
  const submit = useMutation({
    mutationFn: () => flowApi.submitCard(id, { ...body(), recommendation: recommendation || c?.recommendation || '' }),
    onSuccess: async (r) => { toast.success(t('flow.my.submitted', { overall: r.overall })); await done(); },
  });
  const editable = c?.status === 'draft';
  return (
    <Dialog title={t('flow.my.cardTitle')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={() => editable ? <><Button isPending={save.isPending} onPress={() => save.mutate()}>{t('flow.my.saveDraft')}</Button><Button variant="primary" isPending={submit.isPending} onPress={() => submit.mutate()}>{t('flow.my.submit')}</Button></> : <></>}>
      {card.isPending && <Skeleton lines={4} />}
      {card.isError && <ErrorPanel message={refusal(card.error)} />}
      {c && (
        <div className="erp-stack">
          {c.blind && <Banner tone="info">{t('flow.my.blindNote')}</Banner>}
          {editable && <Banner tone="warning">{t('flow.my.once')}</Banner>}
          {c.template.competencies.map((k) => (
            <div key={k.code} className="erp-board-card">
              <TextField label={`${nameOf(k.label, locale)} (${c.template.scaleMin}–${c.template.scaleMax}, ×${k.weight})`} inputMode="numeric" isReadOnly={!editable} value={value(k.code)} onChange={(v) => setRatings({ ...ratings, [k.code]: v })} />
              {editable && <TextField label={t('flow.my.ratingComment')} value={comments[k.code] ?? ''} onChange={(v) => setComments({ ...comments, [k.code]: v })} maxLength={2000} />}
            </div>
          ))}
          <SelectField label={t('flow.my.recommendation')} isDisabled={!editable} options={RECOMMENDATIONS.map((r): Option => ({ id: r, label: t(`flow.rec.${r}` as 'flow.rec.yes') }))} value={recommendation || c.recommendation || ''} onChange={setRecommendation} placeholder={t('flow.board.pick')} />
          <TextAreaField label={t('flow.my.comment')} isReadOnly={!editable} value={comment || c.comment || ''} onChange={setComment} maxLength={2000} />
          <Banner tone="info">{t('flow.my.advice')}</Banner>
          {c.overall !== null && <p>{t('flow.my.overall', { overall: c.overall })}</p>}
          {(save.isError || submit.isError) && <Banner tone="danger">{refusal(save.error ?? submit.error)}</Banner>}
        </div>
      )}
    </Dialog>
  );
}
