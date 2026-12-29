// The recruitment screens of staff (slice S1.66a; FR-HRM-REC-01 to -04, FR-XM-32): hiring requests with their vacancy or budget check and approval, job postings with their
// screening questions and publication, applications with the recruiter's review queue, and candidates. The server decides every rule (the check, the route, who may
// approve, the knockout, field security); these screens send and show, and show a refusal in the server's words.
import { lazy, Suspense, useMemo, useState, type ReactElement } from 'react';
import { parseDate } from '@internationalized/date';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast } from '@erp/ui';
import { customBody, customProblems, EngineProvider, useCustomFields, useDocumentTitle } from '@erp/engine';
import { formatDate, isolate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { applicationFile, recruitmentApi, type ApplicationRow, type Audience, type Candidate, type Posting, type Requisition } from '../../api/recruitment';
import { companyName, useShell } from '../../shell/context';
import { linked } from '../../shell/linked';
import { nameOf as nameIn } from '../hr/employee-pickers';
import { RichTextView } from './rich-text';
import './recruitment-messages';
import { ChangeRequisition, NewRequisition, useRefusal } from './recruitment-request';
import { AdvertText, engine, isWhole, NewPosting, OwnFields, Questions, toDraft, toQuestion, type QuestionDraft } from './recruitment-posting';
import { htmlToText, textToHtml } from './recruitment-text';
import { ProfileLines } from './recruitment-profile';
import './recruitment-flow-messages';
import './recruitment-offers-messages';
import './recruitment-reports-messages';
import './careers.css';

// The pipeline screens of part b load with their tabs (slice S1.66b).
const BoardTab = lazy(() => import('./recruitment-flow').then((m) => ({ default: m.BoardTab })));
const InterviewsTab = lazy(() => import('./recruitment-flow').then((m) => ({ default: m.InterviewsTab })));
const SetupTab = lazy(() => import('./recruitment-flow').then((m) => ({ default: m.SetupTab })));
// Offers, hires and talent pools of part c load with their tabs (slice S1.66c).
const OffersTab = lazy(() => import('./recruitment-offers').then((m) => ({ default: m.OffersTab })));
const PoolsTab = lazy(() => import('./recruitment-offers').then((m) => ({ default: m.PoolsTab })));
// The reports and the typed costs of hiring of part d load with their tab (slice S1.66d).
const ReportsTab = lazy(() => import('./recruitment-reports').then((m) => ({ default: m.ReportsTab })));

// One candidate with their consents loads when it is opened (slice S1.100).
const CandidateDialog = lazy(() => import('./recruitment-candidate'));
// Erasing a candidate loads when it is asked for (S1.98).
const EraseCandidate = lazy(() => import('./candidate-erase'));

const KEY = ['hrm', 'recruitment'];

function useDay() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (value: string | null | undefined) => (value ? formatDate(value, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
}

export default function RecruitmentScreen() {
  const { t } = useText();
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  useDocumentTitle(t('rec.title'));
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.requisitions.read', c.id) || can('hrm.applications.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const [tab, setTab] = useState(() => (linked('offer') ? 'offers' : linked('application') ? 'applications' : 'requisitions'));
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable[0]?.id ?? null;
  if (!companyId) return <div className="erp-page"><PageHeader title={t('rec.title')} /><ErrorPanel level={1} message={t('rec.denied')} /></div>;
  const tabs = [
    can('hrm.requisitions.read', companyId) && { id: 'requisitions', title: t('rec.tab.requisitions'), content: <Requisitions companyId={companyId} /> },
    can('hrm.job_postings.read', companyId) && { id: 'postings', title: t('rec.tab.postings'), content: <Postings companyId={companyId} /> },
    can('hrm.applications.read', companyId) && { id: 'applications', title: t('rec.tab.applications'), content: <Applications companyId={companyId} /> },
    can('hrm.candidates.read', companyId) && { id: 'candidates', title: t('rec.tab.candidates'), content: <Candidates companyId={companyId} /> },
    can('hrm.applications.read', companyId) && { id: 'board', title: t('flow.tab.board'), content: <Suspense fallback={<Loading />}><BoardTab companyId={companyId} /></Suspense> },
    can('hrm.interviews.read', companyId) && { id: 'interviews', title: t('flow.tab.calendar'), content: <Suspense fallback={<Loading />}><InterviewsTab companyId={companyId} /></Suspense> },
    can('hrm.offers.read', companyId) && { id: 'offers', title: t('off.tab.offers'), content: <Suspense fallback={<Loading />}><OffersTab companyId={companyId} /></Suspense> },
    can('hrm.talent_pools.read', companyId) && { id: 'pools', title: t('off.tab.pools'), content: <Suspense fallback={<Loading />}><PoolsTab companyId={companyId} /></Suspense> },
    can('hrm.recruitment_reports.read', companyId) && { id: 'reports', title: t('rrp.tab'), content: <Suspense fallback={<Loading />}><ReportsTab companyId={companyId} /></Suspense> },
    (can('hrm.pipelines.read', companyId) || can('hrm.scorecard_templates.read', companyId)) && { id: 'setup', title: t('flow.tab.setup'), content: <Suspense fallback={<Loading />}><SetupTab companyId={companyId} /></Suspense> },
  ].filter((x): x is { id: string; title: string; content: ReactElement } => !!x);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('rec.title')} description={t('rec.description')} />
      {readable.length > 1 && <SelectField label={t('rec.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />}
      <Tabs label={t('rec.tabs')} selectedKey={tabs.some((x) => x.id === tab) ? tab : tabs[0]?.id ?? ''} onSelectionChange={setTab} tabs={tabs} />
    </div>
  );
}

function Loading() {
  const { t } = useText();
  return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('rec.loading')}</span></>;
}

function Failed({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return <ErrorPanel message={denied ? t('rec.denied') : t('rec.error')} reference={error instanceof ApiProblem ? error.reference : null} action={denied ? undefined : <Button onPress={retry}>{t('rec.retry')}</Button>} />;
}

// ------------------------------------------------------------------ requisitions

function Requisitions({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const list = useQuery({ queryKey: [...KEY, 'requisitions', companyId], queryFn: ({ signal }) => recruitmentApi.requisitions(companyId, null, signal) });
  const [open, setOpen] = useState(() => linked('requisition'));
  const [made, setMade] = useState<string | null>(null);
  const mayWrite = writable && can('hrm.requisitions.manage', companyId);
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failed error={list.error} retry={() => { void list.refetch(); }} />;
  return (
    <div className="erp-stack">
      {mayWrite && <div><NewRequisition companyId={companyId} onCreated={setOpen} /></div>}
      {list.data.items.length === 0 ? <EmptyState title={t('rec.req.empty')} /> : (
        <ScrollRegion label={t('rec.req.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rec.req.table')}</caption>
            <thead><tr><th scope="col">{t('rec.req.no')}</th><th scope="col">{t('rec.req.jobTitle')}</th><th scope="col">{t('rec.req.headcount')}</th><th scope="col">{t('rec.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('rec.actions')}</span></th></tr></thead>
            <tbody>
              {list.data.items.map((r) => (
                <tr key={r.id}>
                  <td>{r.requisitionNo || t('rec.req.noNumber')}</td><td>{r.jobTitle}</td><td>{r.headcount}</td>
                  <td><StatusChip status={r.status === 'approved' || r.status === 'open' ? 'approved' : r.status === 'rejected' || r.status === 'cancelled' ? 'rejected' : r.status === 'pending' ? 'pending' : r.status === 'draft' ? 'draft' : 'inactive'} label={t(`rec.req.status.${r.status}` as 'rec.req.status.draft')} /></td>
                  <td><Button variant="quiet" onPress={() => setOpen(r.id)}>{t('rec.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {open && <RequisitionDialog id={open} companyId={companyId} onClose={() => setOpen(null)} onPosting={(id) => { setOpen(null); setMade(id); }} />}
      {made && <PostingDialog id={made} companyId={companyId} onClose={() => setMade(null)} />}
    </div>
  );
}

function RequisitionDialog({ id, companyId, onClose, onPosting }: { id: string; companyId: string; onClose: () => void; onPosting: (id: string) => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const toast = useToast();
  const day = useDay();
  const queryClient = useQueryClient();
  const row = useQuery({ queryKey: [...KEY, 'requisition', id], queryFn: ({ signal }) => recruitmentApi.requisition(id, signal) });
  const check = useQuery({ queryKey: [...KEY, 'check', id], queryFn: () => recruitmentApi.check(id), enabled: row.data?.status === 'draft' });
  const [reason, setReason] = useState('');
  const [endReason, setEndReason] = useState('');
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: KEY }); };
  const act = useMutation({ mutationFn: (fn: (r: Requisition) => Promise<unknown>) => fn(row.data as Requisition), onSuccess: async () => { toast.success(t('rec.saved')); await refresh(); } });
  const [posting, setPosting] = useState(false);
  const mayWrite = writable && can('hrm.requisitions.manage', companyId);
  return (
    <Dialog title={t('rec.req.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer>
      {row.isPending && <Loading />}
      {row.isError && <Failed error={row.error} retry={() => { void row.refetch(); }} />}
      {row.data && (() => {
        const r = row.data;
        const exceptionNeeded = check.data?.exceptionNeeded ?? false;
        return (
          <div className="erp-stack">
            <dl className="erp-careers-grid">
              <div><dt>{t('rec.req.no')}</dt><dd>{r.requisitionNo || t('rec.req.noNumber')}</dd></div>
              <div><dt>{t('rec.req.jobTitle')}</dt><dd>{r.jobTitle}</dd></div>
              <div><dt>{t('rec.req.headcount')}</dt><dd>{r.headcount}</dd></div>
              <div><dt>{t('rec.status')}</dt><dd>{t(`rec.req.status.${r.status}` as 'rec.req.status.draft')}</dd></div>
              {r.names?.position && <div><dt>{t('rec.req.position')}</dt><dd>{r.names.position.title} ({r.names.position.code})</dd></div>}
              {r.names?.unit && <div><dt>{t('rec.req.unit')}</dt><dd>{nameIn(r.names.unit, locale, '')}</dd></div>}
              {r.names?.grade && <div><dt>{t('rec.req.grade')}</dt><dd>{nameIn(r.names.grade, locale, '')}</dd></div>}
              {r.names?.location && <div><dt>{t('rec.req.location')}</dt><dd>{nameIn(r.names.location, locale, '')}</dd></div>}
              {r.employmentType && <div><dt>{t('rec.req.type')}</dt><dd>{nameIn(r.names?.employmentType, locale, r.employmentType)}</dd></div>}
              {r.neededBy && <div><dt>{t('rec.req.neededBy')}</dt><dd>{day(r.neededBy)}</dd></div>}
              {r.justification && <div><dt>{t('rec.req.justification')}</dt><dd>{r.justification}</dd></div>}
              {r.submittedAt && <div><dt>{t('rec.req.submitted')}</dt><dd>{day(r.submittedAt)}</dd></div>}
              {r.exceptionReason && <div><dt>{t('rec.req.exception')}</dt><dd>{r.exceptionReason}</dd></div>}
            </dl>
            {check.data && (
              <Banner tone={check.data.result === 'ok' ? 'success' : 'warning'} title={t(`rec.check.${check.data.result}` as 'rec.check.ok')}>
                {t('rec.check.figures', { budget: check.data.budget ?? '—', filled: check.data.filled, reserved: check.data.reserved, asked: check.data.asked })}
              </Banner>
            )}
            {act.isError && <Banner tone="danger">{refusal(act.error)}</Banner>}
            {mayWrite && r.status === 'draft' && (
              <>
                <div><ChangeRequisition key={r.rowVersion} row={r} /></div>
                {exceptionNeeded && <TextAreaField label={t('rec.req.exception')} help={t('rec.req.exceptionHelp')} value={reason} onChange={setReason} maxLength={2000} />}
                <div className="erp-careers-actions">
                  <Button variant="primary" isPending={act.isPending} isDisabled={exceptionNeeded && !reason.trim()} onPress={() => act.mutate((x) => recruitmentApi.submit(x.id, x.rowVersion, exceptionNeeded ? reason : null))}>{t('rec.req.submit')}</Button>
                </div>
              </>
            )}
            {mayWrite && (r.status === 'approved' || r.status === 'open') && can('hrm.job_postings.manage', companyId) && <div><Button onPress={() => setPosting(true)}>{t('rec.post.new')}</Button></div>}
            {posting && <NewPosting requisition={r} onClose={() => setPosting(false)} onCreated={(p) => { setPosting(false); onPosting(p.id); }} />}
            {mayWrite && ['draft', 'approved', 'open', 'filled'].includes(r.status) && (
              <div className="erp-stack">
                <TextField label={t('rec.req.endReason')} value={endReason} onChange={setEndReason} maxLength={2000} />
                <div className="erp-careers-actions">
                  {(r.status === 'draft' || r.status === 'approved') && <Button isDisabled={!endReason.trim()} onPress={() => act.mutate((x) => recruitmentApi.cancelRequisition(x.id, x.rowVersion, endReason))}>{t('rec.req.cancel')}</Button>}
                  {r.status !== 'draft' && <Button isDisabled={!endReason.trim()} onPress={() => act.mutate((x) => recruitmentApi.closeRequisition(x.id, x.rowVersion, endReason))}>{t('rec.req.close')}</Button>}
                </div>
              </div>
            )}
          </div>
        );
      })()}
    </Dialog>
  );
}

// ------------------------------------------------------------------ postings

function Postings({ companyId }: { companyId: string }) {
  const { t } = useText();
  const day = useDay();
  const list = useQuery({ queryKey: [...KEY, 'postings', companyId], queryFn: ({ signal }) => recruitmentApi.postings(companyId, signal) });
  const [open, setOpen] = useState<string | null>(null);
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failed error={list.error} retry={() => { void list.refetch(); }} />;
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('rec.post.hint')}</p>
      {list.data.items.length === 0 ? <EmptyState title={t('rec.post.empty')} /> : (
        <ScrollRegion label={t('rec.post.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rec.post.table')}</caption>
            <thead><tr><th scope="col">{t('rec.post.title')}</th><th scope="col">{t('rec.status')}</th><th scope="col">{t('rec.post.applications')}</th><th scope="col">{t('rec.post.toReview')}</th><th scope="col">{t('rec.post.closes')}</th><th scope="col"><span className="erp-visually-hidden">{t('rec.actions')}</span></th></tr></thead>
            <tbody>
              {list.data.items.map((p) => (
                <tr key={p.id}>
                  <td>{p.title}{p.audience !== 'public' ? ` · ${t(`rec.post.audience.${p.audience}`)}` : ''}</td><td>{t(`rec.post.status.${p.status}` as 'rec.post.status.draft')}</td><td>{p.applications}</td><td>{p.toReview}</td><td>{day(p.closesOn)}</td>
                  <td><Button variant="quiet" onPress={() => setOpen(p.id)}>{t('rec.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {open && <PostingDialog id={open} companyId={companyId} onClose={() => setOpen(null)} />}
    </div>
  );
}

interface PostingProps { id: string; companyId: string; onClose: () => void }

function PostingDialog(props: PostingProps) {
  return <EngineProvider api={engine}><PostingForm {...props} /></EngineProvider>;
}

function PostingForm({ id, companyId, onClose }: PostingProps) {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const row = useQuery({ queryKey: [...KEY, 'posting', id], queryFn: ({ signal }) => recruitmentApi.posting(id, signal) });
  const [edit, setEdit] = useState<{ title: string; description: string; language: string; closesOn: string; audience: Audience; publicOn: string } | null>(null);
  const [own, setOwn] = useState<Record<string, unknown> | null>(null);
  const [problems, setProblems] = useState<Record<string, string>>({});
  const fields = useCustomFields('hrm.job_postings', companyId, true);
  const [questions, setQuestions] = useState<QuestionDraft[] | null>(null);
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: KEY }); };
  const act = useMutation({
    mutationFn: (fn: (p: Posting) => Promise<unknown>) => fn(row.data as Posting),
    onSuccess: async () => { toast.success(t('rec.saved')); setEdit(null); setOwn(null); setQuestions(null); await refresh(); },
  });
  const mayWrite = writable && can('hrm.job_postings.manage', companyId);
  return (
    <Dialog title={t('rec.post.dialog')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer>
      {row.isPending && <Loading />}
      {row.isError && <Failed error={row.error} retry={() => { void row.refetch(); }} />}
      {row.data && (() => {
        const p = row.data;
        const draft = p.status === 'draft';
        const written = htmlToText(p.description);
        const custom = own ?? p.custom ?? {};
        const e = edit ?? { title: p.title, description: written, language: p.language, closesOn: p.closesOn ?? '', audience: p.audience, publicOn: p.publicOn ?? '' };
        // Once a job is on the careers page nobody changes who sees it; before that the day may still move (R-3530).
        const mayAudience = mayWrite && (draft || (p.status === 'published' && !p.isPublic));
        const who = { ...(e.audience !== p.audience ? { audience: e.audience } : {}), ...(e.audience === 'internal_first' && e.publicOn && e.publicOn !== p.publicOn ? { publicOn: e.publicOn } : {}) };
        const ends = e.closesOn && e.closesOn !== p.closesOn ? { closesOn: e.closesOn } : {};
        const qs = questions ?? toDraft(p);
        return (
          <div className="erp-stack">
            <p>{t('rec.post.statusLine', { status: t(`rec.post.status.${p.status}` as 'rec.post.status.draft'), count: p.applications })}</p>
            {p.status === 'published' && p.isPublic && <p><Link href={`/careers/${p.publicId}`} target="_blank">{t('rec.post.view')}</Link></p>}
            {act.isError && <Banner tone="danger">{refusal(act.error)}</Banner>}
            <TextField label={t('rec.post.title')} value={e.title} isDisabled={!mayWrite || !draft} onChange={(v) => setEdit({ ...e, title: v })} maxLength={200} />
            <SelectField label={t('rec.post.language')} options={[{ id: 'en', label: t('language.en') }, { id: 'ur', label: t('language.ur') }]} value={e.language} isDisabled={!mayWrite || !draft} onChange={(v) => setEdit({ ...e, language: v })} />
            {mayWrite && draft ? <AdvertText label={t('rec.post.description')} value={e.description} onChange={(v) => setEdit({ ...e, description: v })} />
              : <section aria-label={t('rec.post.description')}><h3>{t('rec.post.description')}</h3><RichTextView className="erp-careers-description" html={p.description} /></section>}
            <OwnFields fields={fields.data ?? []} stored={p.custom ?? {}} values={custom} problems={problems} editable={mayWrite && draft} onChange={setOwn} />
            <DateField label={t('rec.post.closesAt')} value={e.closesOn ? parseDate(e.closesOn) : null} isDisabled={!mayWrite || p.status === 'closed'} onChange={(v) => setEdit({ ...e, closesOn: v ? v.toString() : '' })} />
            <SelectField label={t('rec.post.audience')} options={(['public', 'internal', 'internal_first'] as const).filter((x) => draft || x !== 'public' || p.audience === 'public').map((x) => ({ id: x, label: t(`rec.post.audience.${x}`) }))} value={e.audience} isDisabled={!mayAudience} onChange={(v) => setEdit({ ...e, audience: v as Audience })} />
            {e.audience === 'internal_first' && <DateField label={t('rec.post.publicOn')} isRequired value={e.publicOn ? parseDate(e.publicOn) : null} isDisabled={!mayAudience} onChange={(v) => setEdit({ ...e, publicOn: v ? v.toString() : '' })} />}
            {mayWrite && (edit || own) && (
              <div><Button variant="primary" isPending={act.isPending} isDisabled={e.audience === 'internal_first' && !e.publicOn} onPress={() => { const found = own ? customProblems(fields.data ?? [], own) : {}; setProblems(found); if (Object.keys(found).length > 0) return; act.mutate((x) => recruitmentApi.updatePosting(x.id, draft
                ? { title: e.title, ...(e.description === written ? {} : { description: textToHtml(e.description) }), language: e.language, ...ends, ...who, ...(own ? { custom: customBody(fields.data ?? [], own) } : {}), rowVersion: x.rowVersion }
                : { ...ends, ...who, rowVersion: x.rowVersion })); }}>{t('rec.save')}</Button></div>
            )}
            <section className="erp-stack" aria-labelledby="questions-title">
              <h3 id="questions-title">{t('rec.q.title')}</h3>
              <p className="erp-small">{t('rec.q.knockoutHelp')}</p>
              {qs.length === 0 && <p className="erp-muted">{t('rec.q.none')}</p>}
              <Questions questions={qs} isDisabled={!mayWrite || !draft} onChange={setQuestions} />
              {mayWrite && draft && (
                <div className="erp-careers-actions">
                  <Button onPress={() => setQuestions([...qs, { kind: 'yes_no', required: true, en: '', ur: '', options: [], flag: '' }])}>{t('rec.q.add')}</Button>
                  {questions && <Button variant="primary" isPending={act.isPending} isDisabled={!questions.every(isWhole)} onPress={() => act.mutate((x) => recruitmentApi.setQuestions(x.id, x.rowVersion, qs.map(toQuestion)))}>{t('rec.q.save')}</Button>}
                </div>
              )}
            </section>
            {mayWrite && (
              <div className="erp-careers-actions">
                {draft && <Button variant="primary" isPending={act.isPending} isDisabled={!!edit || !!own || !!questions} onPress={() => act.mutate((x) => recruitmentApi.publish(x.id, x.rowVersion))}>{t('rec.post.publish')}</Button>}
                {p.status === 'published' && p.applications === 0 && <Button onPress={() => act.mutate((x) => recruitmentApi.unpublish(x.id, x.rowVersion))}>{t('rec.post.unpublish')}</Button>}
                {p.status !== 'closed' && <Button onPress={() => act.mutate((x) => recruitmentApi.closePosting(x.id, x.rowVersion))}>{t('rec.post.close')}</Button>}
              </div>
            )}
          </div>
        );
      })()}
    </Dialog>
  );
}

// ------------------------------------------------------------------ applications and candidates

const nameOf = (c: { firstName?: string; lastName?: string } | undefined): string => [c?.firstName, c?.lastName].filter(Boolean).join(' ');

function Applications({ companyId }: { companyId: string }) {
  const { t } = useText();
  const day = useDay();
  const [review, setReview] = useState(true);
  const list = useQuery({ queryKey: [...KEY, 'applications', companyId, review], queryFn: ({ signal }) => recruitmentApi.applications(companyId, review, signal) });
  const [open, setOpen] = useState(() => linked('application'));
  return (
    <div className="erp-stack">
      <CheckboxField label={t('rec.app.reviewOnly')} isSelected={review} onChange={setReview} />
      {list.isPending && <Loading />}
      {list.isError && <Failed error={list.error} retry={() => { void list.refetch(); }} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t(review ? 'rec.app.noneToReview' : 'rec.app.empty')} /> : (
        <ScrollRegion label={t('rec.app.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rec.app.table')}</caption>
            <thead><tr><th scope="col">{t('rec.app.candidate')}</th><th scope="col">{t('rec.post.title')}</th><th scope="col">{t('rec.app.submitted')}</th><th scope="col">{t('rec.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('rec.actions')}</span></th></tr></thead>
            <tbody>
              {list.data.items.map((a: ApplicationRow) => (
                <tr key={a.id}>
                  <td>{nameOf(a.candidate) || t('rec.app.hidden')}</td><td>{a.postingTitle}</td><td>{day(a.submittedAt)}</td>
                  <td>{t(`rec.app.status.${a.status}` as 'rec.app.status.active')}{a.reviewNeeded ? ` · ${t('rec.app.needsReview')}` : ''}</td>
                  <td><Button variant="quiet" onPress={() => setOpen(a.id)}>{t('rec.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {open && <ApplicationDialog id={open} companyId={companyId} onClose={() => setOpen(null)} />}
    </div>
  );
}

function RevealId({ candidateId }: { candidateId: string }) {
  const { t } = useText();
  const refusal = useRefusal();
  const reveal = useMutation({ mutationFn: () => recruitmentApi.revealId(candidateId) });
  return (
    <div className="erp-careers-actions">
      {reveal.data ? <span>{reveal.data.value ?? t('rec.cand.noId')}</span> : <Button variant="quiet" isPending={reveal.isPending} onPress={() => reveal.mutate()}>{t('rec.cand.reveal')}</Button>}
      {reveal.isError && <Banner tone="danger">{refusal(reveal.error)}</Banner>}
    </div>
  );
}

function ApplicationDialog({ id, companyId, onClose }: { id: string; companyId: string; onClose: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const day = useDay();
  const queryClient = useQueryClient();
  const row = useQuery({ queryKey: [...KEY, 'application', id], queryFn: ({ signal }) => recruitmentApi.application(id, signal) });
  const [reason, setReason] = useState('');
  const decide = useMutation({
    mutationFn: (decision: 'keep' | 'reject') => recruitmentApi.review(id, decision, reason, row.data?.rowVersion ?? 0),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: KEY }); onClose(); },
  });
  // Review S1.66 L6: a file sent by an anonymous person is saved, never opened in the application's own origin.
  const open = async (fileId: string, fileName: string) => {
    const url = URL.createObjectURL(await applicationFile(fileId));
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    link.rel = 'noopener';
    link.click();
    setTimeout(() => URL.revokeObjectURL(url), 0);
  };
  return (
    <Dialog title={t('rec.app.dialog')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer>
      {row.isPending && <Loading />}
      {row.isError && <Failed error={row.error} retry={() => { void row.refetch(); }} />}
      {row.data && (() => {
        const a = row.data;
        const c = a.candidate;
        return (
          <div className="erp-stack">
            <h3>{nameOf(c) || t('rec.app.hidden')}</h3>
            <p className="erp-muted">{a.postingTitle} · {day(a.submittedAt)}</p>
            {c && (
              <dl className="erp-careers-grid">
                {c.email && <div><dt>{t('car.email')}</dt><dd>{c.email}</dd></div>}
                {c.phone && <div><dt>{t('car.phone')}</dt><dd>{c.phone}</dd></div>}
                {c.city && <div><dt>{t('car.city')}</dt><dd>{c.city}</dd></div>}
                {c.nationalIdKind && <div><dt>{t('rec.cand.id')}</dt><dd>{`${c.nationalIdKind} ···${c.nationalIdLast4 ?? ''}`}{can('hrm.candidates.reveal_id', companyId) && <RevealId candidateId={c.id} />}</dd></div>}
              </dl>
            )}
            {c && <ProfileLines profile={c.profile} />}
            {a.reviewNeeded && <Banner tone="warning" title={t('rec.app.needsReview')}>{t('rec.app.knockoutText')}</Banner>}
            {(a.answers ?? []).length > 0 && (
              <section aria-labelledby="answers-title">
                <h4 id="answers-title">{t('rec.app.answers')}</h4>
                <dl>
                  {(a.answers ?? []).map((x) => (
                    <div key={x.id}>
                      <dt>{(locale === 'ur' && x.question.ur ? x.question.ur : x.question.en) ?? ''}{a.knockout?.some((k) => k.questionId === x.questionId) ? ` (${t('rec.app.flagged')})` : ''}</dt>
                      <dd>{x.fileId ? t('rec.app.fileAnswer') : typeof x.value === 'boolean' ? t(x.value ? 'car.yes' : 'car.no') : x.value === null || x.value === undefined ? '—' : String(x.value)}</dd>
                    </div>
                  ))}
                </dl>
              </section>
            )}
            {(a.files ?? []).length > 0 && (
              <section aria-labelledby="files-title">
                <h4 id="files-title">{t('rec.app.files')}</h4>
                <ul>{(a.files ?? []).map((f) => <li key={f.id}>{f.status === 'clean' ? <Button variant="quiet" onPress={() => { void open(f.id, f.fileName); }}>{f.fileName}</Button> : <span>{f.fileName} · {t('rec.app.fileWaiting')}</span>}</li>)}</ul>
              </section>
            )}
            {writable && can('hrm.applications.manage', companyId) && a.reviewNeeded && a.status === 'active' && (
              <div className="erp-stack">
                <TextField label={t('rec.app.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
                {decide.isError && <Banner tone="danger">{refusal(decide.error)}</Banner>}
                <div className="erp-careers-actions">
                  <Button variant="primary" isDisabled={!reason.trim()} isPending={decide.isPending} onPress={() => decide.mutate('keep')}>{t('rec.app.keep')}</Button>
                  <Button isDisabled={!reason.trim()} isPending={decide.isPending} onPress={() => decide.mutate('reject')}>{t('rec.app.reject')}</Button>
                </div>
              </div>
            )}
          </div>
        );
      })()}
    </Dialog>
  );
}

function Candidates({ companyId }: { companyId: string }) {
  const { t } = useText();
  const day = useDay();
  const [search, setSearch] = useState('');
  const [applied, setApplied] = useState('');
  const [open, setOpen] = useState<string | null>(null);
  const { can, writable } = useShell();
  const client = useQueryClient();
  const mayErase = writable && can('hrm.candidates.erase', companyId);
  const [erasing, setErasing] = useState<Candidate | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'candidates', companyId, applied], queryFn: ({ signal }) => recruitmentApi.candidates(companyId, applied, signal) });
  return (
    <div className="erp-stack">
      <form className="erp-careers-search" role="search" onSubmit={(e) => { e.preventDefault(); setApplied(search.trim()); }}>
        <TextField label={t('rec.cand.search')} value={search} onChange={setSearch} maxLength={100} />
        <Button type="submit">{t('car.searchGo')}</Button>
      </form>
      {list.isPending && <Loading />}
      {list.isError && <Failed error={list.error} retry={() => { void list.refetch(); }} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t('rec.cand.empty')} /> : (
        <ScrollRegion label={t('rec.cand.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('rec.cand.table')}</caption>
            <thead><tr><th scope="col">{t('rec.app.candidate')}</th><th scope="col">{t('car.email')}</th><th scope="col">{t('rec.cand.applications')}</th><th scope="col">{t('rec.cand.last')}</th><th scope="col"><span className="erp-visually-hidden">{t('rec.actions')}</span></th></tr></thead>
            <tbody>
              {list.data.items.map((c) => (
                <tr key={c.id}><td>{nameOf(c) || t('rec.app.hidden')}</td><td>{c.email ?? ''}</td><td>{c.applications ?? 0}</td><td>{day(c.lastAppliedAt)}</td>
                  <td><Button variant="quiet" aria-label={t('rec.cand.openOne', { name: isolate(nameOf(c) || t('rec.app.hidden')) })} onPress={() => setOpen(c.id)}>{t('rec.open')}</Button>
                    {mayErase && !c.anonymisedAt && <Button variant="quiet" aria-label={t('rec.cand.erase.for', { name: nameOf(c) || t('rec.app.hidden') })} onPress={() => setErasing(c)}>{t('rec.cand.erase')}</Button>}</td></tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {open && <Suspense fallback={null}><CandidateDialog id={open} onClose={() => setOpen(null)} /></Suspense>}
      {erasing && <Suspense fallback={<Loading />}><EraseCandidate candidate={erasing} name={nameOf(erasing) || t('rec.app.hidden')} onClose={() => setErasing(null)} onDone={() => { void client.invalidateQueries({ queryKey: KEY }); }} /></Suspense>}
    </div>
  );
}
