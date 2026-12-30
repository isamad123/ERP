// Forms (slice S1.48b Build item 5; FR-HRM-PRF-03, FR-HRM-ONB-12): a person sees their responses (those they write and, once signed off, those about them), and HR also sees every form of the
// company with its versions, makes a new form and opens the builder. Responses are started by the probation review and the appraisals through the response contract, not here. The list of
// forms is the generated read, which only HR holds; a person without the design permission does not get that part of the screen.
import { lazy, Suspense, useState } from 'react';
import { Route, Routes, useNavigate } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { formsApi, type ResponseRow } from '../../api/forms';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import { labelIn, responseStatusKey } from './forms-model';
import './forms-messages';
import './forms.css';

export const FORMS_PATH = '/people/forms';
const PURPOSES = ['appraisal', 'probation_review', 'goal_review', 'custom'] as const;
const CHIP = { draft: 'pending', submitted: 'info', locked: 'approved' } as const;

export default function FormsScreen() {
  return (
    <Routes>
      <Route index element={<FormsHome />} />
      <Route path="builder/:id" element={<LazyBuilder />} />
      <Route path="responses/:id" element={<LazyResponse />} />
    </Routes>
  );
}

const Builder = lazy(() => import('./forms-builder'));
const Response = lazy(() => import('./forms-response'));
const LazyBuilder = () => <Suspense fallback={<Skeleton />}><Builder /></Suspense>;
const LazyResponse = () => <Suspense fallback={<Skeleton />}><Response /></Suspense>;

function FormsHome() {
  const { t } = useText();
  const { can } = useShell();
  useDocumentTitle(t('form.title'));
  if (!can('hrm.form_responses.respond') && !can('hrm.form_definitions.design')) return <div className="erp-page"><PageHeader title={t('form.title')} /><EmptyState title={t('form.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('form.title')} description={t('form.list.description')} />
      {can('hrm.form_responses.respond') && <MyResponses />}
      {can('hrm.form_definitions.design') && <AllForms />}
    </div>
  );
}

function MyResponses() {
  const { t } = useText();
  const { numbers, locale, timeZone } = useLocaleSettings();
  const navigate = useNavigate();
  const mine = useQuery({ queryKey: ['hrm', 'form-responses', 'mine'], queryFn: ({ signal }) => formsApi.mine(signal) });
  return (
    <section className="erp-stack">
      <h2>{t('form.mine')}</h2>
      {mine.isPending && <Skeleton />}
      {mine.isError && <ErrorPanel message={t('form.error.load')} />}
      {mine.isSuccess && mine.data.length === 0 && <EmptyState title={t('form.mine.empty')} />}
      {mine.isSuccess && mine.data.length > 0 && (
        <ScrollRegion label={t('form.mine')}>
          <table className="erp-table">
            <thead><tr><th scope="col">{t('form.col.context')}</th><th scope="col">{t('form.col.employee')}</th><th scope="col">{t('form.col.status')}</th><th scope="col">{t('form.col.submitted')}</th><th scope="col"><span className="erp-visually-hidden">{t('form.col.open')}</span></th></tr></thead>
            <tbody>
              {mine.data.map((r: ResponseRow) => (
                <tr key={r.id}>
                  <td>{t(`form.context.${r.contextType}` as MessageKey)}</td>
                  <td><bdi>{r.employeeNo ?? ''}</bdi></td>
                  <td><StatusChip status={CHIP[r.status]} label={t(responseStatusKey(r.contextType, r.status))} /></td>
                  <td>{r.submittedAt ? formatDate(r.submittedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : ''}</td>
                  <td><Button variant="secondary" onPress={() => { void navigate(`${FORMS_PATH}/responses/${r.id}`); }}>{t('form.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
    </section>
  );
}

function AllForms() {
  const { t, server } = useText();
  const { me, activeCompany, writable } = useShell();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const navigate = useNavigate();
  const toast = useToast();
  const queryClient = useQueryClient();
  const company = activeCompany?.id ?? me.defaultCompanyId ?? me.companies[0]?.id ?? '';
  const forms = useQuery({ queryKey: ['hrm', 'forms', 'list', company], queryFn: ({ signal }) => formsApi.list(company, signal), enabled: company !== '' });
  const [code, setCode] = useState('');
  const [en, setEn] = useState('');
  const [ur, setUr] = useState('');
  const [purpose, setPurpose] = useState<string | null>(null);
  const create = useMutation({
    mutationFn: () => formsApi.create({ companyId: company, code: code.trim(), nameI18n: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, purpose: purpose ?? 'custom' }),
    onSuccess: (made) => { toast.success(t('form.created')); void queryClient.invalidateQueries({ queryKey: ['hrm', 'forms'] }); void navigate(`${FORMS_PATH}/builder/${made.id}`); },
  });
  const fieldError = (name: string) => (create.error instanceof ApiProblem ? create.error.fieldErrors[name]?.map((k) => server(k) ?? k).join(' ') : undefined) ?? null;
  return (
    <section className="erp-stack">
      <h2>{t('form.all')}</h2>
      {forms.isPending && <Skeleton />}
      {forms.isError && <ErrorPanel message={t('form.error.load')} />}
      {forms.isSuccess && forms.data.length === 0 && <EmptyState title={t('form.all.empty')} />}
      {forms.isSuccess && forms.data.length > 0 && (
        <ScrollRegion label={t('form.all')}>
          <table className="erp-table">
            <thead><tr><th scope="col">{t('form.col.code')}</th><th scope="col">{t('form.col.name')}</th><th scope="col">{t('form.col.purpose')}</th><th scope="col">{t('form.col.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('form.col.open')}</span></th></tr></thead>
            <tbody>
              {forms.data.map((f) => (
                <tr key={f.id}>
                  <td><bdi>{f.code}</bdi></td>
                  <td>{labelIn(f.nameI18n, lang)}</td>
                  <td>{t(`form.purpose.${f.purpose}` as MessageKey)}</td>
                  <td><StatusChip status={f.isActive ? 'active' : 'inactive'} label={t(f.isActive ? 'form.status.open' : 'form.status.retiredForm')} /></td>
                  <td><Button variant="secondary" onPress={() => { void navigate(`${FORMS_PATH}/builder/${f.id}`); }}>{t('form.builder.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {writable && (
        <form className="erp-form-edit erp-stack" aria-label={t('form.create')} onSubmit={(e) => { e.preventDefault(); if (purpose && code.trim() && en.trim()) create.mutate(); }}>
          <h3>{t('form.create')}</h3>
          {create.isError && !fieldErrorPresent(create.error) && <Banner tone="danger">{t('form.error.generic')}</Banner>}
          <TextField label={t('form.field.code')} isRequired isCode value={code} onChange={setCode} error={fieldError('code')} />
          <TextField label={t('form.field.name.en')} isRequired value={en} onChange={setEn} error={fieldError('nameI18n')} />
          <TextField label={t('form.field.name.ur')} value={ur} onChange={setUr} />
          <SelectField label={t('form.field.purpose')} isRequired options={PURPOSES.map((p) => ({ id: p, label: t(`form.purpose.${p}` as MessageKey) }))} value={purpose} onChange={setPurpose} error={fieldError('purpose')} />
          <Button type="submit" variant="primary" isPending={create.isPending} isDisabled={!purpose || !code.trim() || !en.trim()}>{t('form.create.submit')}</Button>
        </form>
      )}
    </section>
  );
}

const fieldErrorPresent = (error: unknown) => error instanceof ApiProblem && Object.keys(error.fieldErrors).length > 0;
