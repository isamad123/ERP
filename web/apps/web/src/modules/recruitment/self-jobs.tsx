// Internal jobs for employees (slice S1.95 item 5; FR-HRM-REC-15; R-2910): the open jobs of the person's own company, one job with its questions, the application, and their own applications. The server takes the name
// and the contacts from the person's record, decides who sees which job and judges every answer; what is typed here lives in the page until it is sent and is not taken away by a refusal or a failed reading (R-3000).
// The person agrees to a text they can read: the notice stands above the tick, and the tick belongs to that notice only (R-3002).
import { useState, type FormEvent } from 'react';
import { Route, Routes, useNavigate, useParams, useSearchParams } from 'react-router';
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, Link, PageHeader, RadioGroupField, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { formatDate, formatInteger, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { internalJobs, type JobAnswer, type JobDetail, type JobQuestion, type JobRow, type OwnApplication } from '../../api/self';
import { nameOf } from '../../api/workflow';
import { usePageTitle } from '../../pages/errors';
import { useShell } from '../../shell/context';
import { Loaded, Stale, useSelfAnswer, useWhen } from '../kernel/self-parts';
import { RichTextView } from './rich-text';
import './self-jobs-messages';

const PATH = '/me/internal-jobs';
const KEY = ['hrm', 'internal-jobs'] as const;
const TONE: Record<string, Status> = { active: 'pending', hired: 'approved', rejected: 'rejected', withdrawn: 'inactive' };
/** The server reads a number written with a point; anything else ("1,5") it could read another way, so it is not sent. */
const NUMBER = /^-?\d+(\.\d+)?$/;

export default function InternalJobsScreen() {
  const { t } = useText();
  const { can } = useShell();
  if (!can('hrm.internal_jobs.read')) return <div className="erp-page"><PageHeader title={t('ij.title')} /><EmptyState title={t('ij.denied')} /></div>;
  return (
    <Routes>
      <Route index element={<Overview />} />
      <Route path=":id" element={<Job />} />
    </Routes>
  );
}

function Overview() {
  const { t } = useText();
  const [params, setParams] = useSearchParams();
  usePageTitle(t('ij.title'));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('ij.title')} description={t('ij.description')} />
      <Tabs label={t('ij.title')} selectedKey={params.get('tab') === 'mine' ? 'mine' : 'open'} onSelectionChange={(id) => setParams(id === 'mine' ? { tab: 'mine' } : {}, { replace: true })}
        tabs={[{ id: 'open', title: t('ij.tab.open'), content: <OpenJobs /> }, { id: 'mine', title: t('ij.tab.mine'), content: <Mine /> }]} />
    </div>
  );
}

function Facts({ job }: { job: JobRow }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const parts = [nameOf(job.department, locale), nameOf(job.location, locale), nameOf(job.employmentTypeName ?? null, locale) || (job.employmentType ?? '')].filter(Boolean).map((p) => isolate(p));
  return (
    <>
      {parts.length > 0 && <span className="erp-muted">{parts.join(' · ')}</span>}
      <span className="erp-muted">{job.closesOn ? t('ij.closes', { date: formatDate(job.closesOn, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) }) : job.publishedAt ? t('ij.published', { date: formatDate(job.publishedAt, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) }) : ''}</span>
    </>
  );
}

function OpenJobs() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const [page, setPage] = useState(1);
  const list = useQuery({ queryKey: [...KEY, 'list', page], queryFn: ({ signal }) => internalJobs.list(page, signal), placeholderData: keepPreviousData, refetchOnMount: 'always' });
  if (!list.data) return <Loaded query={list}>{() => null}</Loaded>;
  const { items, total, pageSize } = list.data;
  if (total === 0) return <EmptyState title={t('ij.empty')}>{t('ij.empty.body')}</EmptyState>;
  const from = (page - 1) * pageSize + 1;
  return (
    <div className="erp-stack">
      <ul className="erp-self-list" aria-label={t('ij.tab.open')}>
        {items.map((job) => (
          <li key={job.id}>
            <div className="erp-self-main"><Link href={`${PATH}/${job.id}`}><bdi>{job.title}</bdi></Link><Facts job={job} /></div>
            {job.applied && <StatusChip status="approved" label={t('ij.applied')} />}
          </li>
        ))}
      </ul>
      {total > pageSize && (
        <nav className="erp-row erp-pager" aria-label={t('ntf.paging')}>
          <span className="erp-muted" aria-live="polite">{t('ij.showing', { from: formatInteger(from, numbers), to: formatInteger(from + items.length - 1, numbers), total: formatInteger(total, numbers) })}</span>
          <Button isDisabled={page === 1} onPress={() => setPage(page - 1)}>{t('ntf.previous')}</Button>
          <Button isDisabled={page * pageSize >= total} onPress={() => setPage(page + 1)}>{t('ntf.next')}</Button>
        </nav>
      )}
    </div>
  );
}

function Job() {
  const { id = '' } = useParams();
  return <OneJob key={id} id={id} />;
}

function OneJob({ id }: { id: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  usePageTitle(t('ij.title'));
  const [draft, setDraft] = useState(UNTOUCHED);
  const job = useQuery({ queryKey: [...KEY, 'one', id], queryFn: ({ signal }) => internalJobs.get(id, signal), retry: false, refetchOnMount: 'always' });
  const crumbs = (last: string) => [{ label: t('ij.title'), href: PATH }, { label: last }];
  if (job.isPending) return <div className="erp-page" role="status" aria-label={t('common.loading')}><Skeleton lines={6} /></div>;
  const gone = job.error instanceof ApiProblem && [400, 404].includes(job.error.status);
  if (!job.data) {
    return (
      <div className="erp-page">
        <PageHeader title={t('ij.title')} breadcrumbs={crumbs(t(gone ? 'ij.gone' : 'ij.about'))} />
        {gone ? <EmptyState title={t('ij.gone')} action={<Link href={PATH}>{t('ij.back')}</Link>}>{t('ij.gone.body')}</EmptyState> : <Loaded query={job}>{() => null}</Loaded>}
      </div>
    );
  }
  const data = job.data;
  // What was typed stays on the page whatever the job has become meanwhile (closed, applied for elsewhere, no notice any more). Only an application whose answer never came and that turns out to have arrived takes the form away.
  const open = !gone && !data.applied && data.noticeVersion !== null;
  const form = can('hrm.internal_jobs.apply') && writable && (open || (draft.typed && !(draft.doubt && data.applied)));
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={data.title} breadcrumbs={crumbs(data.title)} />
      <div className="erp-self-main"><Facts job={data} /></div>
      <section className="erp-stack" aria-labelledby="ij-about">
        <h2 id="ij-about">{t('ij.about')}</h2>
        <div dir="auto" lang={data.language ?? undefined}><RichTextView html={data.description} /></div>
      </section>
      {!gone && <Stale query={job} />}
      {gone && <Banner tone="info" title={t('ij.gone')}>{t('ij.gone.body')}</Banner>}
      {data.applied && <Banner tone="success" title={t('ij.already')}><Link href={`${PATH}?tab=mine`}>{t('ij.already.link')}</Link></Banner>}
      {!data.applied && data.noticeVersion === null && can('hrm.internal_jobs.apply') && writable && <Banner tone="info">{server('errors.hrm.internal.notice_not_set')}</Banner>}
      {form && <Apply job={data} open={open} draft={draft} onDraft={setDraft} />}
    </div>
  );
}

/** Whether something was typed, and whether an application was sent whose answer never came. */
interface Draft { typed: boolean; doubt: boolean }
const UNTOUCHED: Draft = { typed: false, doubt: false };

function Apply({ job, open, draft, onDraft }: { job: JobDetail; open: boolean; draft: Draft; onDraft: (draft: Draft) => void }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { refusal, unclear } = useSelfAnswer();
  const toast = useToast();
  const navigate = useNavigate();
  const client = useQueryClient();
  const [answers, setAnswers] = useState<Record<string, JobAnswer>>({});
  const notice = job.noticeVersion ?? '';
  const text = nameOf(job.notice, locale);
  const [agreed, setAgreed] = useState<string | null>(null); // to this version and this text; another notice takes the tick away
  const consent = agreed === `${notice}\n${text}`;
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [failed, setFailed] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const settle = (id: string) => setErrors((all) => Object.fromEntries(Object.entries(all).filter(([k]) => k !== id))); // answered now: the message goes
  const given = (q: JobQuestion) => { const v = answers[q.id]; return typeof v === 'string' ? v.trim() : v; };
  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!open || pending) return;
    const found: Record<string, string> = {};
    for (const q of job.questions) {
      const v = given(q);
      if (v === undefined || v === '') { if (q.required) found[q.id] = t('ij.required'); }
      else if (q.kind === 'number' && !NUMBER.test(String(v))) found[q.id] = t('ij.number');
    }
    if (!consent) found.consent = t('ij.consent.needed');
    setErrors(found);
    setFailed(null);
    if (Object.keys(found).length > 0) return;
    setPending(true);
    try {
      await internalJobs.apply(job.id, { noticeVersion: notice, consent, answers: job.questions.flatMap((q) => { const v = given(q); return v === undefined || v === '' ? [] : [{ questionId: q.id, value: v }]; }) });
      toast.success(t('ij.sent'));
      await client.invalidateQueries({ queryKey: KEY });
      await navigate(`${PATH}?tab=mine`);
    } catch (e) {
      onDraft({ typed: true, doubt: draft.doubt || unclear(e) });
      const fields = e instanceof ApiProblem ? Object.entries(e.fieldErrors).map(([k, keys]) => [k.replace(/^answers\./, ''), keys.map((x) => server(x) ?? x).join(' ')] as const) : [];
      const shown = new Set(['consent', ...job.questions.map((q) => q.id)]);
      setErrors(Object.fromEntries(fields.filter(([k]) => shown.has(k))));
      // A refusal about something that is not on the page (a file this form cannot send) is said above the button.
      const rest = fields.filter(([k]) => !shown.has(k)).map(([, text]) => text);
      setFailed(rest.length > 0 ? rest.join(' ') : fields.length > 0 ? null : refusal(e, t('self.unsure')));
      setPending(false);
      if (rest.length > 0 || fields.length === 0) await client.invalidateQueries({ queryKey: [...KEY, 'one', job.id] });
    }
  };
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="ij-apply">
      <h2 id="ij-apply">{t('ij.apply')}</h2>
      <p className="erp-muted">{t('ij.apply.help')}</p>
      <form className="erp-stack" onSubmit={(e) => { void submit(e); }} noValidate>
        {job.questions.map((q) => <Question key={q.id} q={q} value={answers[q.id]} error={errors[q.id] ?? null} onChange={(v) => { setAnswers((s) => ({ ...s, [q.id]: v })); settle(q.id); if (!draft.typed) onDraft({ ...draft, typed: true }); }} />)}
        {open && (
          <>
            <h3>{t('ij.notice', { version: isolate(notice) })}</h3>
            <blockquote className="erp-self-question" dir="auto">{text}</blockquote>
            <CheckboxField label={t('ij.consent', { version: isolate(notice) })} isSelected={consent} onChange={(v) => { setAgreed(v ? `${notice}\n${text}` : null); settle('consent'); }} />
          </>
        )}
        {errors.consent && <p className="erp-field-error" role="alert">{errors.consent}</p>}
        {failed && <Banner tone="danger">{failed}</Banner>}
        {open ? <div><Button type="submit" variant="primary" isPending={pending}>{t('ij.send')}</Button></div>
          : <><p>{t('ij.kept')}</p><div><Button onPress={() => onDraft(UNTOUCHED)}>{t('common.close')}</Button></div></>}
      </form>
    </section>
  );
}

function Question({ q, value, error, onChange }: { q: JobQuestion; value: JobAnswer | undefined; error: string | null; onChange: (value: JobAnswer) => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const common = { label: nameOf(q.text, locale), isRequired: q.required, error };
  const text = typeof value === 'string' ? value : '';
  if (q.kind === 'yes_no') return <RadioGroupField {...common} value={value === true ? 'yes' : value === false ? 'no' : ''} options={[{ id: 'yes', label: t('engine.value.yes') }, { id: 'no', label: t('engine.value.no') }]} onChange={(v) => onChange(v === 'yes')} />;
  if (q.kind === 'choice') return <SelectField {...common} value={text} placeholder={t('ij.choose')} options={(q.options ?? []).map((o) => ({ id: o.code, label: nameOf(o.label, locale) || o.code }))} onChange={onChange} />;
  if (q.kind === 'number') return <TextField {...common} inputMode="decimal" value={text} onChange={onChange} maxLength={30} />;
  return <TextAreaField {...common} value={text} onChange={onChange} maxLength={2000} />;
}

function Mine() {
  const { t } = useText();
  const { can, writable } = useShell();
  const when = useWhen();
  const { refusal } = useSelfAnswer();
  const toast = useToast();
  const client = useQueryClient();
  const [leaving, setLeaving] = useState<OwnApplication | null>(null);
  const [pending, setPending] = useState(false);
  const [failed, setFailed] = useState<string | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'mine'], queryFn: ({ signal }) => internalJobs.mine(signal), refetchOnMount: 'always' });
  const withdraw = async (a: OwnApplication) => {
    setPending(true);
    setFailed(null);
    try { await internalJobs.withdraw(a.id); toast.success(t('ij.withdrawn')); } catch (e) { setFailed(refusal(e, t('self.unsure'))); } finally {
      setPending(false);
      setLeaving(null);
      await client.invalidateQueries({ queryKey: KEY });
    }
  };
  if (!list.data) return <Loaded query={list}>{() => null}</Loaded>;
  return (
    <div className="erp-stack">
      {failed && <Banner tone="danger">{failed}</Banner>}
      <Stale query={list} />
      {list.data.items.length === 0 ? <EmptyState title={t('ij.mine.empty')} /> : (
        <ul className="erp-self-list" aria-label={t('ij.tab.mine')}>
          {list.data.items.map((a) => (
            <li key={a.id}>
              <div className="erp-self-main">
                <strong><bdi>{a.postingTitle}</bdi></strong>
                <span className="erp-muted">{t('ij.mine.sentOn', { date: when(a.submittedAt) })}{a.withdrawnAt && ` · ${t('ij.mine.withdrawnOn', { date: when(a.withdrawnAt) })}`}</span>
              </div>
              <span className="erp-row erp-wrap">
                <StatusChip status={TONE[a.status] ?? 'info'} label={t(TONE[a.status] ? (`ij.status.${a.status}` as MessageKey) : 'ij.status.other')} />
                {a.status === 'active' && can('hrm.internal_jobs.apply') && <Button aria-label={t('ij.mine.withdrawOne', { title: a.postingTitle })} isDisabled={!writable} onPress={() => setLeaving(a)}>{t('ij.mine.withdraw')}</Button>}
              </span>
            </li>
          ))}
        </ul>
      )}
      {leaving && (
        <Dialog title={t('ij.withdraw.title')} isOpen onOpenChange={(open) => { if (!open && !pending) setLeaving(null); }}
          actions={(close) => (<>
            <Button isDisabled={pending} onPress={close}>{t('common.cancel')}</Button>
            <Button variant="danger" isPending={pending} onPress={() => { void withdraw(leaving); }}>{t('ij.mine.withdraw')}</Button>
          </>)}>
          <p>{t('ij.withdraw.body', { title: isolate(leaving.postingTitle) })}</p>
        </Dialog>
      )}
    </div>
  );
}
