// The public careers page (slice S1.66a; FR-HRM-REC-03, REC-04, BR-12; D-02): the customer's open postings with search and filters, a posting with its application form
// (consent to the privacy notice in force and a one-time code to the e-mail before anything is stored), and the candidate's own page to follow or withdraw an application
// and give or withdraw talent-pool consent. No sign-in to the system: the candidate's session is held in memory only, never in the browser's storage, and nothing here
// sends a customer, company or user id; the server knows the customer from the address.
import { useEffect, useId, useRef, useState, type ReactNode } from 'react';
import { useParams } from 'react-router';
import { QueryClient, QueryClientProvider, useMutation, useQuery } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, Link, OneTimeCodeField, RadioGroupField, SelectField, Skeleton, TextAreaField, TextField } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { careersApi, type PostingSummary, type ApplyForm as Form, type MyPage, type Question } from '../../api/careers';
import { useBranding } from '../../app/branding';
import { useDisplay } from '../../app/display-context';
import { RichTextView } from './rich-text';
import { decimalText } from '../payroll/salary-model';
import './recruitment-messages';
import './recruitment-offers-messages';
import './careers.css';

/**
 * The careers pages keep their own query cache: the shell forgets its cache whenever nobody is signed in (SessionWatch), which would cancel a visitor's requests,
 * and a candidate's answers never share a cache with a staff session in the same tab.
 */
export function Isolated({ children }: { children: ReactNode }) {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 30_000, refetchOnWindowFocus: false } } }));
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

export function useLang() {
  const { locale } = useLocaleSettings();
  return locale === 'ur' ? 'ur' : 'en';
}

/** A refusal in the server's words (its key is a server text), else a plain web text. */
export function useProblem() {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (e instanceof ApiProblem) {
      if (e.status === 0) return t('car.err.network');
      if (e.status === 429) return server('errors.hrm.careers.too_many') ?? t('car.err.generic');
      return server(e.key) ?? t('car.err.generic');
    }
    return t('car.err.generic');
  };
}

export function CareersFrame({ title, children }: { title: string; children: ReactNode }) {
  const { t } = useText();
  const brand = useBranding();
  const { display, setDisplay } = useDisplay();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    document.title = `${title} – ${brand.productName}`;
    heading.current?.focus();
  }, [title, brand.productName]);
  const other = display.language === 'en' ? 'ur' : 'en';
  return (
    <div className="erp-careers">
      <header className="erp-careers-top">
        <Link href="/careers"><span className="erp-careers-brand">{brand.logoUrl && <img className="erp-auth-logo" src={brand.logoUrl} alt="" />}<span>{brand.productName}</span></span></Link>
        <nav aria-label={t('car.nav')} className="erp-careers-nav">
          <Link href="/careers">{t('car.jobs')}</Link>
          <Link href="/careers/account">{t('car.myApplications')}</Link>
          <Button variant="quiet" onPress={() => setDisplay({ ...display, language: other })}><span lang={other}>{t(other === 'ur' ? 'language.ur' : 'language.en')}</span></Button>
        </nav>
      </header>
      <main className="erp-careers-main erp-stack" id="main">
        <h1 ref={heading} tabIndex={-1}>{title}</h1>
        {children}
      </main>
    </div>
  );
}

function Closed() {
  const { t } = useText();
  return <EmptyState level={1} title={t('car.closed')} />;
}

/** /careers: the open postings. */
export function CareersListPage() {
  return <Isolated><CareersListPageBody /></Isolated>;
}

function CareersListPageBody() {
  const { t } = useText();
  const lang = useLang();
  const { timeZone, numbers } = useLocaleSettings();
  const [search, setSearch] = useState('');
  const [applied, setApplied] = useState('');
  const [location, setLocation] = useState<string | null>(null);
  const [department, setDepartment] = useState<string | null>(null);
  const [type, setType] = useState<string | null>(null);
  const [page, setPage] = useState(1);
  const list = useQuery({
    queryKey: ['careers', 'postings', lang, applied, location, department, type, page],
    queryFn: ({ signal }) => careersApi.postings({ search: applied, ...(location ? { locationId: location } : {}), ...(department ? { departmentId: department } : {}), ...(type ? { employmentType: type } : {}), page }, lang, signal),
    retry: false,
  });
  if (list.isError && list.error instanceof ApiProblem && list.error.status === 404) return <CareersFrame title={t('car.title')}><Closed /></CareersFrame>;
  const filters = list.data?.filters;
  const all = { id: '', label: t('car.filter.all') };
  // Under headings (R-3536): the server's order already keeps the jobs of a department or a place together.
  const by = list.data?.groupBy ?? null;
  const groups: { name: string | null; items: PostingSummary[] }[] = [];
  for (const p of list.data?.items ?? []) {
    const name = by === null ? null : p[by];
    const last = groups[groups.length - 1];
    if (last && last.name === name) last.items.push(p); else groups.push({ name, items: [p] });
  }
  const Title = by ? 'h3' : 'h2';
  return (
    <CareersFrame title={t('car.title')}>
      {list.data?.intro && <p className="erp-careers-intro">{list.data.intro}</p>}
      <form className="erp-careers-search" role="search" onSubmit={(e) => { e.preventDefault(); setApplied(search.trim()); setPage(1); }}>
        <TextField label={t('car.search')} value={search} onChange={setSearch} maxLength={100} />
        <Button type="submit" variant="primary">{t('car.searchGo')}</Button>
      </form>
      {filters && (
        <div className="erp-careers-filters">
          <SelectField label={t('car.filter.location')} options={[all, ...filters.locations.map((l) => ({ id: l.id, label: l.name ?? '' }))]} value={location ?? ''} onChange={(v) => { setLocation(v || null); setPage(1); }} />
          <SelectField label={t('car.filter.department')} options={[all, ...filters.departments.map((d) => ({ id: d.id, label: d.name ?? '' }))]} value={department ?? ''} onChange={(v) => { setDepartment(v || null); setPage(1); }} />
          <SelectField label={t('car.filter.type')} options={[all, ...filters.employmentTypes.map((e) => ({ id: e, label: filters.employmentTypeNames?.[e] ?? e }))]} value={type ?? ''} onChange={(v) => { setType(v || null); setPage(1); }} />
        </div>
      )}
      {list.isPending && <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('car.loading')}</span></>}
      {list.isError && !(list.error instanceof ApiProblem && list.error.status === 404) && <ErrorPanel message={t('car.err.load')} action={<Button onPress={() => { void list.refetch(); }}>{t('car.retry')}</Button>} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t('car.empty')} /> : (
        groups.map((g, n) => {
          const heading = g.name ?? t('car.group.other');
          return (
            <section key={g.name ?? `other-${n}`} className="erp-stack" {...(by ? { 'aria-label': heading } : {})}>
              {by && <h2>{heading}</h2>}
              <ul className="erp-careers-list" aria-label={by ? t('car.listOf', { name: heading }) : t('car.listLabel')}>
                {g.items.map((p) => (
                  <li key={p.publicId} className="erp-card erp-careers-card">
                    <Title><Link href={`/careers/${p.publicId}`}>{p.title}</Link></Title>
                    <p className="erp-muted">{[p.department, p.location, p.employmentType].filter(Boolean).join(' · ')}</p>
                    <p>{p.summary}</p>
                    {p.closesOn && <p className="erp-small">{t('car.closes', { date: formatDate(p.closesOn, lang, timeZone, numbers) })}</p>}
                  </li>
                ))}
              </ul>
            </section>
          );
        })
      ))}
      {list.data && list.data.total > list.data.page * list.data.pageSize && <div><Button onPress={() => setPage(page + 1)}>{t('car.more')}</Button></div>}
    </CareersFrame>
  );
}

/** /careers/:publicId: one posting and its application form. */
export function CareersPostingPage() {
  return <Isolated><CareersPostingPageBody /></Isolated>;
}

function CareersPostingPageBody() {
  const { t } = useText();
  const lang = useLang();
  const { publicId = '' } = useParams();
  const posting = useQuery({ queryKey: ['careers', 'posting', publicId, lang], queryFn: ({ signal }) => careersApi.posting(publicId, lang, signal), retry: false });
  if (posting.isPending) return <CareersFrame title={t('car.loading')}><Skeleton lines={6} /></CareersFrame>;
  if (posting.isError) {
    const missing = posting.error instanceof ApiProblem && posting.error.status === 404;
    return <CareersFrame title={t('car.title')}>{missing ? <EmptyState level={1} title={t('car.notFound')} action={<Link href="/careers">{t('car.back')}</Link>} /> : <ErrorPanel message={t('car.err.load')} />}</CareersFrame>;
  }
  const p = posting.data;
  return (
    <CareersFrame title={p.title}>
      <p className="erp-muted">{[p.department, p.location, p.employmentType].filter(Boolean).join(' · ')}</p>
      <RichTextView className="erp-careers-description" html={p.description} />
      <ApplySection publicId={publicId} />
    </CareersFrame>
  );
}

function QuestionField({ q, value, onChange, error, onFile }: { q: Question; value: unknown; onChange: (v: string | number | boolean | null) => void; error: string | undefined; onFile: (f: File | null) => void }) {
  const { t } = useText();
  const lang = useLang();
  const label = (lang === 'ur' && q.text.ur ? q.text.ur : q.text.en) ?? '';
  const id = useId();
  switch (q.kind) {
    case 'yes_no':
      return <RadioGroupField label={label} isRequired={q.required} error={error} value={value === true ? 'yes' : value === false ? 'no' : ''}
        options={[{ id: 'yes', label: t('car.yes') }, { id: 'no', label: t('car.no') }]} onChange={(v) => onChange(v === 'yes')} />;
    case 'choice':
      return <SelectField label={label} isRequired={q.required} error={error} value={typeof value === 'string' ? value : ''}
        options={(q.options ?? []).map((o) => ({ id: o.code, label: (lang === 'ur' && o.label.ur ? o.label.ur : o.label.en) ?? o.code }))} onChange={(v) => onChange(v || null)} />;
    case 'number':
      return <TextField label={label} isRequired={q.required} error={error} inputMode="numeric" value={typeof value === 'string' ? value : ''} onChange={(v) => onChange(v)} />;
    case 'file':
      return (
        <div className="erp-field">
          <label htmlFor={id}>{label}{q.required ? ' *' : ''}</label>
          <input id={id} type="file" accept=".pdf,.doc,.docx" onChange={(e) => onFile(e.currentTarget.files?.[0] ?? null)} />
          {error && <p className="erp-field-error" role="alert">{error}</p>}
        </div>
      );
    default:
      return <TextAreaField label={label} isRequired={q.required} error={error} value={typeof value === 'string' ? value : ''} onChange={(v) => onChange(v)} maxLength={2000} />;
  }
}

function lines(text: string) {
  return text.split('\n').map((l) => l.trim()).filter(Boolean).slice(0, 20);
}

function ApplySection({ publicId }: { publicId: string }) {
  const { t, server } = useText();
  const lang = useLang();
  const problem = useProblem();
  const form = useQuery({ queryKey: ['careers', 'form', publicId, lang], queryFn: ({ signal }) => careersApi.form(publicId, lang, signal), retry: false, staleTime: 0 });
  const [v, setV] = useState({ firstName: '', lastName: '', email: '', phone: '', city: '', idKind: '', idValue: '', education: '', experience: '', skills: '', website: '' });
  const [answers, setAnswers] = useState<Record<string, string | number | boolean | null>>({});
  const [files, setFiles] = useState<Record<string, File | null>>({});
  const [consent, setConsent] = useState(false);
  const [pool, setPool] = useState(false);
  const [code, setCode] = useState('');
  const [stage, setStage] = useState<'fill' | 'code' | 'done'>('fill');
  const [errors, setErrors] = useState<Record<string, string>>({});
  const set = (k: keyof typeof v) => (value: string) => setV((s) => ({ ...s, [k]: value }));
  const ask = useMutation({
    mutationFn: (f: Form) => careersApi.code({ email: v.email.trim(), purpose: 'apply', for: publicId, formToken: f.formToken, website: v.website }, lang),
    onSuccess: () => setStage('code'),
  });
  const send = useMutation({
    mutationFn: (f: Form) => careersApi.apply(publicId, {
      firstName: v.firstName, lastName: v.lastName, email: v.email.trim(), ...(v.phone ? { phone: v.phone } : {}), ...(v.city ? { city: v.city } : {}),
      ...(v.idValue ? { nationalIdKind: v.idKind, nationalId: v.idValue } : {}),
      profile: { education: lines(v.education), experience: lines(v.experience), skills: lines(v.skills) },
      answers: Object.fromEntries(Object.entries(answers).filter(([, a]) => a !== null && a !== '').map(([k, a]) => [k, f.questions.some((q) => q.id === k && q.kind === 'number') ? decimalText(String(a)) ?? String(a) : a as string | number | boolean])),
      consentProcess: consent, consentPool: pool, noticeVersion: f.noticeVersion, code, formToken: f.formToken, website: v.website,
    }, Object.entries(files).filter(([, file]) => file !== null).map(([field, file]) => ({ field, file: file as File })), lang),
    onSuccess: () => setStage('done'),
    onError: (e) => {
      if (e instanceof ApiProblem && Object.keys(e.fieldErrors).length > 0) {
        setErrors(Object.fromEntries(Object.entries(e.fieldErrors).map(([k, keys]) => [k.replace(/^answers\./, ''), keys.map((key) => server(key) ?? t('car.err.field')).join(' ')])));
      }
    },
  });
  if (form.isPending) return <Skeleton lines={3} />;
  if (form.isError) return <Banner tone="info">{t('car.notTaking')}</Banner>;
  const f = form.data;
  if (stage === 'done') {
    return <Banner tone="success" title={t('car.done.title')}>{t('car.done.body')}</Banner>;
  }

  const missing = (): Record<string, string> => {
    const m: Record<string, string> = {};
    if (!v.firstName.trim()) m.firstName = t('car.err.required');
    if (!v.lastName.trim()) m.lastName = t('car.err.required');
    if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(v.email.trim())) m.email = t('car.err.email');
    if (!files.resume) m.resume = t('car.err.required');
    for (const q of f.questions) {
      // A number is read as on the salary pages: what could be read two ways ("1,5") is refused here, never sent to be guessed.
      if (q.kind === 'number' && typeof answers[q.id] === 'string' && answers[q.id] !== '' && decimalText(answers[q.id] as string) === null) m[q.id] = t('car.err.number');
      if (!q.required) continue;
      if (q.kind === 'file' ? !files[`file_${q.id}`] : answers[q.id] === undefined || answers[q.id] === null || answers[q.id] === '') m[q.kind === 'file' ? `file_${q.id}` : q.id] = t('car.err.required');
    }
    if (!consent) m.consent = t('car.err.consent');
    return m;
  };

  return (
    <section className="erp-careers-apply erp-stack" aria-labelledby="apply-title">
      <h2 id="apply-title">{t('car.apply')}</h2>
      {stage === 'fill' && (
        <>
          <div className="erp-careers-grid">
            <TextField label={t('car.firstName')} isRequired value={v.firstName} onChange={set('firstName')} autoComplete="given-name" maxLength={100} error={errors.firstName} />
            <TextField label={t('car.lastName')} isRequired value={v.lastName} onChange={set('lastName')} autoComplete="family-name" maxLength={100} error={errors.lastName} />
            <TextField label={t('car.email')} isRequired type="email" value={v.email} onChange={set('email')} autoComplete="email" maxLength={254} error={errors.email} />
            <TextField label={t('car.phone')} type="tel" value={v.phone} onChange={set('phone')} autoComplete="tel" maxLength={30} error={errors.phone} />
            <TextField label={t('car.city')} value={v.city} onChange={set('city')} autoComplete="address-level2" maxLength={100} error={errors.city} />
            {f.nationalIdKinds.length > 0 && (
              <>
                <SelectField label={t('car.idKind')} options={f.nationalIdKinds.map((k) => ({ id: k, label: server(`hrm.identifier_kinds.${k}`) ?? k }))} value={v.idKind} onChange={set('idKind')} />
                <TextField label={t('car.idValue')} value={v.idValue} onChange={set('idValue')} maxLength={60} error={errors.nationalId} help={t('car.idHelp')} />
              </>
            )}
          </div>
          <TextAreaField label={t('car.education')} help={t('car.linesHelp')} value={v.education} onChange={set('education')} maxLength={4000} />
          <TextAreaField label={t('car.experience')} help={t('car.linesHelp')} value={v.experience} onChange={set('experience')} maxLength={4000} />
          <TextAreaField label={t('car.skills')} help={t('car.linesHelp')} value={v.skills} onChange={set('skills')} maxLength={4000} />
          <div className="erp-field">
            <label htmlFor="careers-resume">{t('car.resume')} *</label>
            <input id="careers-resume" type="file" accept=".pdf,.doc,.docx" aria-describedby="careers-resume-help" onChange={(e) => { const file = e.currentTarget.files?.[0] ?? null; setFiles((s) => ({ ...s, resume: file })); }} />
            <p id="careers-resume-help" className="erp-small">{t('car.resumeHelp', { mb: f.uploadMaxMb })}</p>
            {errors.resume && <p className="erp-field-error" role="alert">{errors.resume}</p>}
          </div>
          {f.questions.map((q) => (
            <QuestionField key={q.id} q={q} value={answers[q.id]} error={errors[q.kind === 'file' ? `file_${q.id}` : q.id]}
              onChange={(a) => setAnswers((s) => ({ ...s, [q.id]: a }))} onFile={(file) => setFiles((s) => ({ ...s, [`file_${q.id}`]: file }))} />
          ))}
          {/* Left empty by people: a form that fills it is a script (the server stores nothing for it). */}
          <div className="erp-careers-trap" aria-hidden="true">
            <label htmlFor="careers-website">{t('car.trap')}</label>
            <input id="careers-website" name="website" tabIndex={-1} autoComplete="off" value={v.website} onChange={(e) => set('website')(e.currentTarget.value)} />
          </div>
          <section className="erp-careers-notice" aria-labelledby="notice-title">
            <h3 id="notice-title">{t('car.notice', { version: f.noticeVersion })}</h3>
            <p className="erp-careers-notice-text">{f.notice}</p>
          </section>
          <CheckboxField label={t('car.consent')} isSelected={consent} onChange={setConsent} />
          {errors.consent && <p className="erp-field-error" role="alert">{errors.consent}</p>}
          {f.poolMonths !== null && <CheckboxField label={t('car.pool', { months: f.poolMonths })} isSelected={pool} onChange={setPool} />}
          {ask.isError && <Banner tone="danger">{problem(ask.error)}</Banner>}
          <div><Button variant="primary" isPending={ask.isPending} onPress={() => { const m = missing(); setErrors(m); if (Object.keys(m).length === 0) ask.mutate(f); }}>{t('car.sendCode')}</Button></div>
        </>
      )}
      {stage === 'code' && (
        <>
          <p role="status">{t('car.codeSent', { email: v.email.trim() })}</p>
          <OneTimeCodeField label={t('car.code')} value={code} onChange={setCode} />
          {send.isError && <Banner tone="danger">{problem(send.error)}</Banner>}
          <div className="erp-careers-actions">
            <Button variant="primary" isPending={send.isPending} isDisabled={code.length !== 6} onPress={() => send.mutate(f)}>{t('car.submit')}</Button>
            <Button variant="quiet" onPress={() => { setStage('fill'); setCode(''); }}>{t('car.edit')}</Button>
          </div>
        </>
      )}
    </section>
  );
}

/** /careers/account: the candidate's own applications, after a code to their e-mail. The session lives in this page's memory only. */
export function CareersAccountPage() {
  return <Isolated><CareersAccountPageBody /></Isolated>;
}

function CareersAccountPageBody() {
  const { t } = useText();
  const lang = useLang();
  const problem = useProblem();
  const { timeZone, numbers } = useLocaleSettings();
  const site = useQuery({ queryKey: ['careers', 'site', lang], queryFn: ({ signal }) => careersApi.site(lang, signal), retry: false });
  const [email, setEmail] = useState('');
  const [website, setWebsite] = useState('');
  const [code, setCode] = useState('');
  const [asked, setAsked] = useState(false);
  const [session, setSession] = useState<string | null>(null);
  const [page, setPage] = useState<MyPage | null>(null);
  const [confirmErase, setConfirmErase] = useState(false);
  const [erased, setErased] = useState(false);
  const load = async (s: string) => setPage(await careersApi.me(s, lang));
  const ask = useMutation({ mutationFn: () => careersApi.code({ email: email.trim(), purpose: 'sign_in', for: 'account', formToken: site.data?.accountToken ?? '', website }, lang), onSuccess: () => setAsked(true) });
  const signIn = useMutation({
    mutationFn: () => careersApi.signIn({ email: email.trim(), code, formToken: site.data?.accountToken ?? '', website }, lang),
    onSuccess: async (r) => { setSession(r.session); await load(r.session); },
  });
  const act = useMutation({
    mutationFn: async (fn: (s: string) => Promise<unknown>) => { if (session) { await fn(session); await load(session); } },
    onError: (e) => { if (e instanceof ApiProblem && e.status === 401) { setSession(null); setPage(null); setAsked(false); } },
  });
  if (site.isError) return <CareersFrame title={t('car.account.title')}><Closed /></CareersFrame>;
  return (
    <CareersFrame title={t('car.account.title')}>
      {!session && (
        <div className="erp-stack erp-careers-signin">
          <p>{t('car.account.intro')}</p>
          <TextField label={t('car.email')} type="email" value={email} onChange={setEmail} autoComplete="email" maxLength={254} />
          <div className="erp-careers-trap" aria-hidden="true">
            <label htmlFor="careers-account-website">{t('car.trap')}</label>
            <input id="careers-account-website" tabIndex={-1} autoComplete="off" value={website} onChange={(e) => setWebsite(e.currentTarget.value)} />
          </div>
          {!asked ? (
            <div><Button variant="primary" isPending={ask.isPending} isDisabled={!site.data || email.trim().length === 0} onPress={() => ask.mutate()}>{t('car.sendCode')}</Button></div>
          ) : (
            <>
              <p role="status">{t('car.account.codeSent')}</p>
              <OneTimeCodeField label={t('car.code')} value={code} onChange={setCode} />
              <div><Button variant="primary" isPending={signIn.isPending} isDisabled={code.length !== 6} onPress={() => signIn.mutate()}>{t('car.account.signIn')}</Button></div>
            </>
          )}
          {(ask.isError || signIn.isError) && <Banner tone="danger">{problem(ask.error ?? signIn.error)}</Banner>}
        </div>
      )}
      {erased && <Banner tone="success">{t('cof.erase.done')}</Banner>}
      {session && page && (
        <div className="erp-stack">
          <p>{t('car.account.hello', { name: page.firstName })}</p>
          {act.isError && <Banner tone="danger">{problem(act.error)}</Banner>}
          {page.applications.length === 0 ? <EmptyState title={t('car.account.none')} /> : (
            <ul className="erp-careers-list" aria-label={t('car.account.listLabel')}>
              {page.applications.map((a) => (
                <li key={a.id} className="erp-card erp-careers-card">
                  <h2>{a.postingTitle}</h2>
                  <p>{t('car.account.sent', { date: formatDate(a.submittedAt, lang, timeZone, numbers) })} · <strong>{t(`car.status.${a.status}` as 'car.status.received')}</strong></p>
                  {a.canWithdraw && <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate((s) => careersApi.withdraw(s, a.id, lang))}>{t('car.account.withdraw')}</Button>}
                </li>
              ))}
            </ul>
          )}
          {page.talentPool.available && (
            <section className="erp-careers-notice erp-stack" aria-labelledby="pool-title">
              <h2 id="pool-title">{t('car.pool.title')}</h2>
              <p>{page.talentPool.given && page.talentPool.expiresAt ? t('car.pool.given', { date: formatDate(page.talentPool.expiresAt, lang, timeZone, numbers) }) : t('car.pool.none', { months: page.talentPool.months ?? 0 })}</p>
              <p className="erp-careers-notice-text">{page.notice}</p>
              <div>
                <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate((s) => careersApi.pool(s, page.talentPool.given ? 'withdraw' : 'give', page.noticeVersion, lang))}>
                  {page.talentPool.given ? t('car.pool.withdraw') : t('car.pool.give')}
                </Button>
              </div>
            </section>
          )}
          <section className="erp-careers-notice erp-stack" aria-labelledby="ref-title">
            <h2 id="ref-title">{t('cof.reference.title')}</h2>
            <p>{page.referenceCheck?.given ? t('cof.reference.given') : t('cof.reference.none')}</p>
            <div>
              <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate((s) => careersApi.referenceConsent(s, page.referenceCheck?.given ? 'withdraw' : 'give', page.noticeVersion, lang))}>
                {page.referenceCheck?.given ? t('cof.reference.withdraw') : t('cof.reference.give')}
              </Button>
            </div>
          </section>
          <section className="erp-careers-notice erp-stack" aria-labelledby="data-title">
            <h2 id="data-title">{t('cof.data.title')}</h2>
            <p>{t('cof.data.text')}</p>
            <div className="erp-careers-actions">
              <Button variant="secondary" isPending={act.isPending} onPress={() => act.mutate(async (s) => { saveJson(await careersApi.myData(s, lang), 'my-data.json'); })}>{t('cof.data.download')}</Button>
              <Button variant="danger" isPending={act.isPending} onPress={() => setConfirmErase(true)}>{t('cof.erase.button')}</Button>
            </div>
            {confirmErase && (
              <Banner tone="warning" title={t('cof.erase.title')}>
                <p>{t('cof.erase.text')}</p>
                <div className="erp-careers-actions erp-final-step">
                  <Button variant="danger" isPending={act.isPending} onPress={() => act.mutate(async (s) => { await careersApi.erase(s, lang); setConfirmErase(false); setErased(true); })}>{t('cof.erase.confirm')}</Button>
                  <Button variant="quiet" onPress={() => setConfirmErase(false)}>{t('cof.erase.cancel')}</Button>
                </div>
              </Banner>
            )}
          </section>
          <div><Button variant="quiet" onPress={() => { const s = session; setSession(null); setPage(null); setAsked(false); setCode(''); void careersApi.signOut(s, lang).catch(() => undefined); }}>{t('car.account.signOut')}</Button></div>
        </div>
      )}
    </CareersFrame>
  );
}

/** Saves the candidate's own data as a file in their browser (nothing is kept in storage). */
function saveJson(data: unknown, name: string) {
  const url = URL.createObjectURL(new Blob([JSON.stringify(data, null, 2)], { type: 'application/json' }));
  const link = document.createElement('a');
  link.href = url;
  link.download = name;
  link.rel = 'noopener';
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}
