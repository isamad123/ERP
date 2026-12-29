// "Probation reviews" (slice S1.25b Build item 8; FR-HRM-ONB-12, FR-XM-29, FR-XM-32): the probations in the caller's scope. The line manager (or HR) proposes confirm, extend (to a later date) or not confirm
// (with comments); the proposal waits for HR's sign-off, which happens in the approvals inbox. Nobody proposes the outcome of their own probation (the server refuses it). The server checks everything again.
// G30: where the probation policy names a review form, it is filled in first and goes with the proposal; a proposal HR sent back is corrected and made again.
import { useState } from 'react';
import { useNavigate } from 'react-router';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, Link, PageHeader, RadioGroupField, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { PROBATION_OUTCOMES, separationsApi, type Probation, type ProbationOutcome, type ReviewForm } from '../../api/separations';
import { useShell } from '../../shell/context';
import { NOTE_MAX, PROBATION_FILTERS, checkProposal, pagesOf, probationQuery, type ProbationFilter } from './separations-model';
import { Pager, useDay, useLang, useRefusal } from './separations-parts';
import { textIn } from './checklists-model';
import './separations-messages';

const PAGE_SIZE = 25;

export default function ProbationsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const day = useDay();
  useDocumentTitle(t('sep.prob.title'));
  const [filter, setFilter] = useState<ProbationFilter>('open');
  const [page, setPage] = useState(1);
  const [proposing, setProposing] = useState<Probation | null>(null);
  const allowed = can('hrm.probation_records.read');
  const list = useQuery({
    queryKey: ['hrm', 'probations', filter, page],
    queryFn: ({ signal }) => separationsApi.probations({ ...probationQuery(filter), page, pageSize: PAGE_SIZE }, signal),
    enabled: allowed,
  });
  const navigate = useNavigate();
  const starting = useChange(useAnswerWords(t('sep.error.generic')), () => list.refetch());
  if (!allowed) return <div className="erp-page"><PageHeader title={t('sep.prob.title')} /><EmptyState title={t('sep.denied')} /></div>;
  const items = list.data?.items ?? [];
  const open = (p: Probation) => p.status === 'in_progress' || p.status === 'extended';
  return (
    <div className="erp-page">
      <PageHeader title={t('sep.prob.title')} description={t('sep.prob.description')} />
      <div className="erp-stack">
        <SelectField label={t('sep.prob.filter')} options={PROBATION_FILTERS.map((f) => ({ id: f, label: t(`sep.prob.filter.${f}` as MessageKey) }))} value={filter} onChange={(v) => { setFilter(v as ProbationFilter); setPage(1); }} />
        {starting.problem && <Banner tone="danger">{starting.problem}</Banner>}
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('sep.loadError')} message={refusal(list.error)} />}
        {list.data && (items.length === 0 ? <EmptyState title={t('sep.prob.empty')}>{t('sep.prob.empty.body')}</EmptyState> : (
          <>
            <ScrollRegion label={t('sep.prob.region')}>
              <table className="erp-table erp-pos-table">
                <thead><tr>
                  <th scope="col">{t('sep.prob.col.employee')}</th><th scope="col">{t('sep.prob.col.name')}</th><th scope="col">{t('sep.prob.col.start')}</th><th scope="col">{t('sep.prob.col.due')}</th>
                  <th scope="col">{t('sep.prob.col.status')}</th><th scope="col">{t('sep.prob.col.proposal')}</th><th scope="col">{t('sep.prob.col.actions')}</th>
                </tr></thead>
                <tbody>{items.map((p) => (
                  <tr key={p.id}>
                    <td><bdi>{p.employeeNo}</bdi></td>
                    <td><bdi>{p.employeeName ?? ''}</bdi></td>
                    <td>{day(p.startDate)}</td>
                    <td>{day(p.due)}</td>
                    <td>{t(`sep.prob.status.${p.status}` as MessageKey)}</td>
                    <td>
                      {p.waiting && <StatusChip status="on_hold" label={t('sep.prob.waiting')} />}
                      {p.sentBack && <StatusChip status="pending" label={t('sep.prob.sentBack')} />}
                      {p.proposedOutcome && <div>{t('sep.prob.proposed', { outcome: t(`sep.prob.outcome.${p.proposedOutcome}` as MessageKey) })}</div>}
                      {p.reviewForm && <FormState form={p.reviewForm} />}
                    </td>
                    <td>
                      {p.waiting
                        ? <Link href="/approvals">{t('sep.prob.inbox')}</Link>
                        : open(p) && can('hrm.probation_records.propose') && (
                          <div className="erp-row erp-wrap">
                            {p.reviewForm?.required && <Button variant="secondary" isDisabled={!writable || starting.busy} aria-label={`${t('sep.form.fill')} ${p.employeeNo}`}
                              onPress={() => { void starting.run(() => separationsApi.startReviewForm(p.id), (responseId) => navigate(`/people/forms/responses/${responseId}`)); }}>{t('sep.form.fill')}</Button>}
                            {(!p.reviewForm?.required || (p.reviewForm.complete && p.reviewForm.mine)) && <Button variant="quiet" isDisabled={!writable} aria-label={`${t('sep.prob.propose')} ${p.employeeNo}`} onPress={() => setProposing(p)}>{t('sep.prob.propose')}</Button>}
                          </div>)}
                    </td>
                  </tr>))}</tbody>
              </table>
            </ScrollRegion>
            <Pager page={page} pages={pagesOf(list.data.total, PAGE_SIZE)} onChange={setPage} />
          </>))}
      </div>
      {proposing && <ProposeDialog probation={proposing} now={items.find((x) => x.id === proposing.id)} reread={() => list.refetch()} onOpenChange={(o) => { if (!o) setProposing(null); }} />}
    </div>
  );
}

/** How far the review form is, and the way to read one that was sent (G30). The answers and marks are on the form's own page only. */
export function FormState({ form: f }: { form: ReviewForm }) {
  const { t } = useText();
  const { can } = useShell();
  const lang = useLang();
  const sent = f.status === 'sent' || f.status === 'signed';
  return (
    <div>
      <bdi>{textIn(f.name, lang) || t('sep.form.name')}</bdi>: {t(f.status === 'draft' && f.complete ? 'sep.form.complete' : `sep.form.state.${f.status}` as MessageKey)}{f.status === 'sent' && f.hrOpen ? ` ${t('sep.form.hrOpen')}` : ''}
      {sent && f.responseId && can('hrm.form_responses.respond') && <> <Link href={`/people/forms/responses/${f.responseId}`}>{t('sep.form.read')}</Link></>}
    </div>
  );
}

/**
 * The outcome of one probation: confirm, extend to a date after the current due date, or not confirm with comments. It is a signature where the review has a form: it names the version of the form that was read
 * when the dialog opened (R-3703), and without a clear answer the list is read again and says whether a proposal waits (R-3705). `now` is the probation as the list holds it at this moment.
 */
function ProposeDialog({ probation: p, now = p, reread, onOpenChange }: { probation: Probation; now?: Probation; reread: () => Promise<unknown>; onOpenChange: (open: boolean) => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const day = useDay();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [outcome, setOutcome] = useState<ProbationOutcome>(p.proposedOutcome ?? 'confirm');
  const [extendTo, setExtendTo] = useState(p.proposedExtensionTo ?? '');
  const [comments, setComments] = useState(p.proposalComments ?? '');
  const [tried, setTried] = useState(false);
  const errors = tried ? checkProposal({ outcome, extendTo, comments }, now.due) : {};
  const change = useChange(useAnswerWords(t('sep.error.generic')), reread);
  const waits = change.problem !== null && now.waiting; // sent after all, or by somebody else: there is nothing left to send
  const submit = () => {
    setTried(true);
    if (Object.keys(checkProposal({ outcome, extendTo, comments }, now.due)).length > 0) return;
    void change.run(
      () => separationsApi.propose(p.id, { outcome, extendTo: outcome === 'extend' ? extendTo : null, comments: comments.trim() || null, rowVersion: now.rowVersion, formRowVersion: p.reviewForm?.rowVersion ?? null }),
      async () => { toast.success(t('sep.prob.sent')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'probations'] }); onOpenChange(false); });
  };
  const say = (key: string | undefined) => (key ? t(key as MessageKey) : null);
  return (
    <Dialog title={t('sep.prob.dialog')} isOpen onOpenChange={(o) => { if (o || !change.busy) onOpenChange(o); }}
      actions={(close) => (<>
        <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t(waits ? 'sep.prob.dialog.close' : 'sep.cancel')}</Button>
        {!waits && <Button variant="primary" isPending={change.busy} isDisabled={!writable} onPress={submit}>{t('sep.prob.dialog.send')}</Button>}
      </>)}>
      <p>{t('sep.prob.dialog.for', { no: p.employeeNo })} {t('sep.prob.col.due')}: {day(now.due)}</p>
      {change.problem && <Banner tone={waits ? 'warning' : 'danger'} title={change.problem}>{waits ? t('sep.prob.dialog.waits') : null}</Banner>}
      {p.reviewForm?.required && <p>{t('sep.form.goesWith')}</p>}
      <RadioGroupField label={t('sep.prob.dialog.outcome')} isRequired value={outcome} onChange={(v) => setOutcome(v as ProbationOutcome)}
        options={PROBATION_OUTCOMES.map((o) => ({ id: o, label: t(`sep.prob.outcome.${o}` as MessageKey) }))} />
      {outcome === 'extend' && <DateField label={t('sep.prob.dialog.extendTo')} help={t('sep.prob.dialog.extendTo.help')} isRequired value={extendTo ? parseDate(extendTo) : null} onChange={(v) => setExtendTo(v ? v.toString() : '')} error={say(errors.extendTo)} />}
      <TextAreaField label={t('sep.prob.dialog.comments')} isRequired={outcome === 'not_confirm'} maxLength={NOTE_MAX} value={comments} onChange={setComments} error={say(errors.comments)} />
    </Dialog>
  );
}
