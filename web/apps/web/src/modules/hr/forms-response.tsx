// A form response (slice S1.48b Build item 5; FR-HRM-PRF-03, FR-HRM-ONB-12, GHR-02, GHR-06, FR-XM-32): the form as the reader's role sees it, the answers, saving a draft, submitting for
// sign-off by the line manager and, once signed off, the locked response. The server decides what the reader may see: a section of another role is not in the answer, the score is left out
// for a role that may not see ratings, and a response that is not a draft has no edit buttons. Mandatory and range refusals come back as message keys by block and are shown beside it.
import { useEffect, useState } from 'react';
import { useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { formsApi, type Answers, type AnswerValue } from '../../api/forms';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import { FormFill } from './forms-fill';
import { compact, labelIn } from './forms-model';
import './forms-messages';
import './forms.css';

const CHIP: Record<string, Status> = { draft: 'pending', submitted: 'info', locked: 'approved' };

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
  const detail = useQuery({ queryKey: ['hrm', 'form-response', id], queryFn: ({ signal }) => formsApi.response(id, signal), enabled: allowed && id !== '' });
  const [answers, setAnswers] = useState<Answers>({});
  useEffect(() => { if (detail.data) setAnswers(detail.data.answers); }, [detail.data]);
  const refresh = () => queryClient.invalidateQueries({ queryKey: ['hrm', 'form-response'] });
  const save = useMutation({
    mutationFn: () => { if (!detail.data) throw new Error('no response'); return formsApi.saveAnswers(id, compact(answers), detail.data.rowVersion); },
    onSuccess: () => { toast.success(t('form.response.saved')); void refresh(); },
  });
  const submit = useMutation({
    mutationFn: async () => { if (!detail.data) throw new Error('no response'); await formsApi.saveAnswers(id, compact(answers), detail.data.rowVersion); return formsApi.submit(id); },
    onSuccess: () => { toast.success(t(detail.data?.contextType === 'exit' ? 'form.response.exitSent' : 'form.response.submitted')); void refresh(); },
  });
  useDocumentTitle(detail.data ? labelIn(detail.data.form.nameI18n, lang) || detail.data.form.code : t('form.response.title'));
  if (!allowed) return <div className="erp-page"><PageHeader title={t('form.response.title')} /><EmptyState title={t('form.denied')} /></div>;
  if (detail.isPending) return <div className="erp-page"><Skeleton /></div>;
  if (detail.isError) {
    const gone = detail.error instanceof ApiProblem && detail.error.status === 404;
    return <div className="erp-page"><ErrorPanel message={t(gone ? 'form.response.notFound' : 'form.error.load')} /></div>;
  }
  const r = detail.data;
  const problem = save.error ?? submit.error;
  const fields = problem instanceof ApiProblem ? problem.fieldErrors : {};
  const message = problem instanceof ApiProblem ? (problem.status === 400 ? t('form.response.fix') : server(problem.key) ?? t('form.error.generic')) : problem ? t('form.error.generic') : null;
  const editable = r.canEdit && writable;
  const exit = r.contextType === 'exit'; // S1.71c: a leaver's exit form has no sign-off and is never shown back to them
  const onChange = (block: string, value: AnswerValue) => setAnswers((a) => ({ ...a, [block]: value }));
  return (
    <div className="erp-page">
      <PageHeader title={labelIn(r.form.nameI18n, lang) || r.form.code} description={t('form.response.intro')}
        actions={<Button variant="secondary" onPress={() => { void navigate('/people/forms'); }}>{t('form.back')}</Button>} />
      <p className="erp-row"><StatusChip status={CHIP[r.status] ?? 'inactive'} label={t(`form.response.status.${r.status}` as MessageKey)} />
        {r.score !== undefined && r.score !== null && <span>{t('form.response.score', { score: formatDecimal(String(r.score), numbers, 2) })}</span>}</p>
      {message && <Banner tone="danger">{message}</Banner>}
      {r.status === 'submitted' && <Banner tone="info">{t(exit ? 'form.response.exitSent' : 'form.response.waiting')}</Banner>}
      {r.status === 'locked' && <Banner tone="success">{t('form.response.locked')}</Banner>}
      {r.form.blocks.length === 0
        ? (exit ? null : <EmptyState title={t('form.response.noSections')} />)
        : <FormFill view={r.form} answers={answers} onChange={onChange} readOnly={!editable} errors={fields} />}
      {editable && (
        <div className="erp-row">
          <Button variant="secondary" isPending={save.isPending} onPress={() => save.mutate()}>{t('form.response.save')}</Button>
          <Button variant="primary" isPending={submit.isPending} onPress={() => submit.mutate()}>{t(exit ? 'form.response.exitSend' : 'form.response.submit')}</Button>
        </div>
      )}
    </div>
  );
}
