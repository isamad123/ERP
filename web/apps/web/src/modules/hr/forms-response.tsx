// A form response (slice S1.48b Build item 5; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02, GHR-06, FR-XM-32): the form as the reader's role sees it, the answers, saving a draft, submitting for
// sign-off by the line manager and, once signed off, the locked response. The server decides what the reader may see: a section of another role is not in the answer, the score is left out
// for a role that may not see ratings, and a response that is not a draft has no edit buttons. Mandatory and range refusals come back as message keys by block and are shown beside it.
// G30: the form of a probation review goes with the proposal, so it has no sending of its own, and HR answers HR's questions while the proposal waits. Answers live in memory while on show only.
import { useEffect, useRef, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDecimal, useLocaleSettings, useText } from '@erp/i18n';
import { formsApi, type Answers, type AnswerValue } from '../../api/forms';
import { ApiProblem, unclear } from '../../api/client';
import '../../app/answer-messages';
import { useShell } from '../../shell/context';
import { FormFill } from './forms-fill';
import { compact, labelIn, missing, responseStatusKey } from './forms-model';
import './forms-messages';
import './forms.css';

const CHIP: Record<string, Status> = { draft: 'pending', submitted: 'info', locked: 'approved' };
const REQUIRED = ['errors.hrm.form.answer_mandatory'];

export default function FormResponse() {
  const { id = '' } = useParams();
  const { t, server } = useText();
  const { can, writable } = useShell();
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const allowed = can('hrm.form_responses.respond');
  // Not kept once the page is left, and never read again behind somebody who is typing.
  const detail = useQuery({ queryKey: ['hrm', 'form-response', id], queryFn: ({ signal }) => formsApi.response(id, signal), enabled: allowed && id !== '', gcTime: 0, staleTime: Infinity, refetchOnWindowFocus: false, refetchOnReconnect: false });
  const [answers, setAnswers] = useState<Answers>({});
  const [open, setOpen] = useState<string[]>([]);
  const version = useRef(0);
  useEffect(() => { if (detail.data) { setAnswers(detail.data.answers); version.current = detail.data.rowVersion; } }, [detail.data]);
  const refresh = () => Promise.all([['hrm', 'form-response'], ['hrm', 'form-responses'], ['hrm', 'checklist-tasks'], ['hrm', 'preboarding'], ['hrm', 'probations']].map((queryKey) => queryClient.invalidateQueries({ queryKey })));
  // Each save gives the version the next one names, also when the sending after it is refused for an open question.
  const store = async (only?: readonly string[]) => {
    const all = compact(answers);
    version.current = (await formsApi.saveAnswers(id, only ? Object.fromEntries(Object.entries(all).filter(([k]) => only.includes(k))) : all, version.current)).rowVersion;
  };
  // Without a clear answer the save may have gone through: what was typed stays, and the next try names the version that stands.
  const onError = async (error: unknown) => {
    if (!unclear(error)) return;
    const now = await formsApi.response(id).catch(() => null);
    if (!now) return;
    if (now.status !== detail.data?.status) queryClient.setQueryData(['hrm', 'form-response', id], now); else version.current = now.rowVersion;
  };
  const save = useMutation({ mutationFn: (only?: readonly string[]) => store(only), onError, onSuccess: () => { toast.success(t('form.response.saved')); void refresh(); } });
  const submit = useMutation({
    mutationFn: async () => { await store(); return formsApi.submit(id); }, onError,
    onSuccess: () => { toast.success(t(detail.data?.contextType === 'exit' ? 'form.response.exitSent' : 'form.response.submitted')); void refresh(); },
  });
  const propose = useMutation({ mutationFn: () => store(), onError, onSuccess: async () => { await refresh(); await navigate('/people/probations'); } });
  useDocumentTitle(detail.data ? labelIn(detail.data.form.nameI18n, lang) || detail.data.form.code : t('form.response.title'));
  if (!allowed) return <div className="erp-page"><PageHeader title={t('form.response.title')} /><EmptyState title={t('form.denied')} /></div>;
  if (detail.isPending) return <div className="erp-page"><Skeleton /></div>;
  if (!detail.data) {
    const gone = detail.error instanceof ApiProblem && detail.error.status === 404;
    return <div className="erp-page"><ErrorPanel message={t(gone ? 'form.response.notFound' : 'form.error.load')} /></div>;
  }
  const r = detail.data;
  const problem = save.error ?? submit.error ?? propose.error;
  const fields = { ...Object.fromEntries(open.map((b) => [b, REQUIRED])), ...(problem instanceof ApiProblem ? problem.fieldErrors : {}) };
  const message = problem
    ? unclear(problem) ? t('ans.unsure') : problem instanceof ApiProblem ? (problem.status === 400 ? t('form.response.fix') : server(problem.key) ?? t('form.error.generic')) : t('form.error.generic')
    : open.length > 0 ? t('form.response.fix') : null;
  const editable = r.canEdit && writable;
  const exit = r.contextType === 'exit'; // S1.71c: a leaver's exit form has no sign-off and is never shown back to them
  const review = Boolean(r.probationId);
  const hrPart = writable ? r.hrQuestions ?? [] : [];
  const busy = save.isPending || submit.isPending || propose.isPending;
  const task = exit || r.contextType === 'onboarding';
  const back = task && r.mine !== false ? '/me/tasks' : review ? '/people/probations' : '/people/forms';
  const onChange = (block: string, value: AnswerValue) => { setAnswers((a) => ({ ...a, [block]: value })); setOpen((o) => o.filter((b) => b !== block)); };
  const goPropose = () => {
    save.reset(); propose.reset();
    const left = missing(r.form.blocks, answers, 'manager');
    setOpen(left);
    if (left.length === 0) propose.mutate();
  };
  return (
    <div className="erp-page">
      <PageHeader title={labelIn(r.form.nameI18n, lang) || r.form.code} description={editable ? t('form.response.intro') : undefined}
        actions={<Button variant="secondary" onPress={() => { void navigate(back); }}>{t(back === '/me/tasks' ? 'form.back.tasks' : back === '/people/probations' ? 'form.back.probations' : 'form.back')}</Button>} />
      <p className="erp-row"><StatusChip status={CHIP[r.status] ?? 'inactive'} label={t(responseStatusKey(r.contextType, r.status))} />
        {r.employeeNo && r.mine === false && <span>{t('form.response.about')} <bdi>{r.employeeNo}</bdi></span>}
        {r.score !== undefined && r.score !== null && <span>{t('form.response.score', { score: formatDecimal(String(r.score), numbers, 2) })}</span>}</p>
      {message && <Banner tone="danger">{message}</Banner>}
      {r.status === 'submitted' && <Banner tone="info">{t(exit ? 'form.response.exitSent' : hrPart.length > 0 ? 'form.response.hrPart' : review ? 'form.response.withProposal' : 'form.response.waiting')}</Banner>}
      {exit && r.status === 'submitted' && r.mine !== false && <Banner tone="success">{t('form.response.exitNext')}</Banner>}
      {r.status === 'locked' && <Banner tone="success">{t('form.response.locked')}</Banner>}
      {r.form.blocks.length === 0
        ? (exit ? null : <EmptyState title={t('form.response.noSections')} />)
        : <FormFill view={r.form} answers={answers} onChange={onChange} readOnly={!editable} open={hrPart} errors={fields} />}
      {hrPart.length > 0 && <div className="erp-row"><Button variant="primary" isPending={save.isPending} onPress={() => save.mutate(hrPart)}>{t('form.response.hrPart.save')}</Button></div>}
      {editable && (
        <div className="erp-row">
          <Button variant="secondary" isPending={save.isPending} isDisabled={busy} onPress={() => { submit.reset(); propose.reset(); save.mutate(undefined); }}>{t('form.response.save')}</Button>
          {review
            ? <Button variant="primary" isPending={propose.isPending} isDisabled={busy} onPress={goPropose}>{t('form.response.propose')}</Button>
            : <Button variant="primary" isPending={submit.isPending} isDisabled={busy} onPress={() => { save.reset(); submit.mutate(); }}>{t(exit ? 'form.response.exitSend' : 'form.response.submit')}</Button>}
        </div>
      )}
    </div>
  );
}
