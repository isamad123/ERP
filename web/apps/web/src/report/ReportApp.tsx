// The public anonymous-report page (slice S1.72e; FR-HRM-ERL-03, finding 5, BR-14): the company's notice, the report form, the code shown once, and following a report up with
// that code. Everything lives in this page's memory: nothing goes to the browser's storage, a cookie or the page's address, and leaving or clearing the page forgets it. The page
// never asks who the reporter is and never loads the application (see main.tsx).
import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { I18nProvider } from 'react-aria-components';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, RadioGroupField, Skeleton, Tabs, TextAreaField, TextField } from '@erp/ui';
import { DEFAULT_NUMBERS, I18nRoot, formatDate, loadLocale, localeTag, registerMessages, useText, type MessageKey } from '@erp/i18n';
import en from '@erp/i18n/messages/anonymousReport.en.json';
import ur from '@erp/i18n/messages/anonymousReport.ur.json';
import { ReportProblem, reportApi, type Lang, type ReportStatus, type Site } from './api';
import './report.css';

registerMessages({ en, ur });

const MAX_TEXT = 5_000;
const FORM_INVALID = 'errors.hrm.relations.form_invalid';
/** The server gives these before it looks at the request at all, so nothing was taken in. */
const NOT_OPEN = ['errors.tenant.maintenance', 'errors.tenant.unavailable'];

/** The browser's own language, read once and kept in memory only (the application's remembered choice is in the browser's storage, which this page does not touch). */
const firstLanguage = (): Lang => (window.navigator.language.toLowerCase().startsWith('ur') ? 'ur' : 'en');

export function ReportApp() {
  const [lang, setLang] = useState<Lang>(firstLanguage);
  useEffect(() => {
    document.documentElement.lang = lang;
    document.documentElement.dir = lang === 'ur' ? 'rtl' : 'ltr';
  }, [lang]);
  // Urdu's texts are fetched before the page changes, so it changes in one step and keeps what was typed.
  const change = (next: Lang) => { void loadLocale(next).then(() => setLang(next), () => setLang(next)); };
  return (
    <I18nRoot locale={lang} forgiving={import.meta.env.MODE === 'production'}>
      <I18nProvider locale={localeTag(lang, DEFAULT_NUMBERS)}><Page lang={lang} onLanguage={change} /></I18nProvider>
    </I18nRoot>
  );
}

type Work = 'report' | 'reply' | 'read';
interface Failure { of: Work; error: unknown }

/** What went wrong, in plain words. When something was sent and the answer never came, nobody can know whether it arrived, so the page says that and not "nothing was sent". */
function useProblem(): (failure: Failure) => string {
  const { t, server } = useText();
  return ({ of, error }) => {
    const known = error instanceof ReportProblem ? error : new ReportProblem(-1, '');
    if (of === 'read' && known.status === 404) return t('anr.follow.missing');
    if (known.key === FORM_INVALID) return t('anr.err.expired');
    if (NOT_OPEN.includes(known.key)) return t('anr.err.maintenance');
    const said = known.status > 0 ? server(known.key) : undefined;
    if (said) return said;
    const lost = known.status === 0 || known.status >= 500;
    if (lost && of === 'report') return t('anr.err.unsure.report');
    if (lost && of === 'reply') return t('anr.err.unsure.reply');
    return t(known.status === 0 ? 'anr.err.network' : 'anr.err.generic');
  };
}

/** The browser asks before the page is left while that would lose something nobody can bring back. */
function useAskBeforeLeaving(active: boolean) {
  useEffect(() => {
    if (!active) return undefined;
    const ask = (event: BeforeUnloadEvent) => event.preventDefault();
    window.addEventListener('beforeunload', ask);
    return () => window.removeEventListener('beforeunload', ask);
  }, [active]);
}

type Load = { state: 'loading' } | { state: 'closed' } | { state: 'failed' } | { state: 'ready'; site: Site };

function Page({ lang, onLanguage }: { lang: Lang; onLanguage: (next: Lang) => void }) {
  const { t } = useText();
  const [load, setLoad] = useState<Load>({ state: 'loading' });
  const [round, setRound] = useState(0);
  const heading = useRef<HTMLHeadingElement>(null);
  const read = useCallback(async () => {
    try { setLoad({ state: 'ready', site: await reportApi.site(lang) }); } catch (e) { setLoad((old) => (e instanceof ReportProblem && e.status === 404 ? { state: 'closed' } : old.state === 'ready' ? old : { state: 'failed' })); }
  }, [lang]);
  useEffect(() => { void read(); }, [read]);
  useEffect(() => { document.title = t('anr.title'); }, [t]);
  const other: Lang = lang === 'en' ? 'ur' : 'en';
  // Clearing makes the desk anew, so nothing typed or shown before is left anywhere on the page.
  const clear = () => { setRound(round + 1); void read(); heading.current?.focus(); };
  return (
    <div className="erp-report">
      <header className="erp-report-top"><Button variant="quiet" onPress={() => onLanguage(other)}><span lang={other}>{t(other === 'ur' ? 'language.ur' : 'language.en')}</span></Button></header>
      <main className="erp-report-main">
        <h1 ref={heading} tabIndex={-1}>{t('anr.title')}</h1>
        <Desk key={round} load={load} lang={lang} onRead={read} onRetry={() => { setLoad({ state: 'loading' }); void read(); }} onClear={clear} />
      </main>
    </div>
  );
}

interface Draft { typeId: string; text: string; website: string; failure: Failure | null }
interface Follow { typed: string; found: { code: string; report: ReportStatus } | null; text: string; website: string; failure: Failure | null; sent: boolean }
/** One piece of work at a time, whichever tab asked for it; a second press while one runs does nothing. */
interface Turn { busy: Work | null; take: (work: Work, run: () => Promise<void>) => Promise<void> }

/**
 * Everything the reporter typed or was shown is held here, above the tabs (a tab that is not chosen is taken off the page) and whatever the page's own state is, so neither a
 * look at the other tab, nor a change of the language, nor the company closing the page takes it away (review S1.72 part e M1). While the code is on show it is alone on the
 * page: it leaves only when the reporter says it is written down. While something is being sent, the page is neither cleared nor left without a question: the code would arrive
 * with nowhere to be shown (re-check RL1).
 */
function Desk({ load, lang, onRead, onRetry, onClear }: { load: Load; lang: Lang; onRead: () => Promise<void>; onRetry: () => void; onClear: () => void }) {
  const { t } = useText();
  const [tab, setTab] = useState('new');
  const [code, setCode] = useState<string | null>(null);
  const [draft, setDraft] = useState<Draft>({ typeId: '', text: '', website: '', failure: null });
  const [follow, setFollow] = useState<Follow>({ typed: '', found: null, text: '', website: '', failure: null, sent: false });
  const [busy, setBusy] = useState<Work | null>(null);
  const running = useRef(false);
  useAskBeforeLeaving(busy === 'report' || busy === 'reply');
  const turn: Turn = {
    busy,
    take: async (work, run) => {
      if (running.current) return;
      running.current = true;
      setBusy(work);
      try { await run(); } finally { running.current = false; setBusy(null); }
    },
  };
  if (code !== null) return <CodeOnce code={code} onDone={onClear} />;
  if (load.state === 'loading') return <><Skeleton lines={5} /><span className="erp-visually-hidden" role="status">{t('anr.loading')}</span></>;
  if (load.state === 'closed') return <EmptyState title={t('anr.closed')}>{t('anr.closed.body')}</EmptyState>;
  if (load.state === 'failed') return <ErrorPanel message={t('anr.err.load')} action={<Button onPress={onRetry}>{t('anr.retry')}</Button>} />;
  return (<>
    <p>{t('anr.intro')}</p>
    <Banner tone="info">{t('anr.device')}</Banner>
    <Tabs label={t('anr.tabs')} selectedKey={tab} onSelectionChange={setTab} tabs={[
      { id: 'new', title: t('anr.tab.new'), content: <NewReport site={load.site} lang={lang} turn={turn} draft={draft} onDraft={(part) => setDraft((d) => ({ ...d, ...part }))} onRenew={onRead} onCode={setCode} /> },
      { id: 'follow', title: t('anr.tab.follow'), content: <FollowUp lang={lang} turn={turn} follow={follow} onFollow={(part) => setFollow((f) => ({ ...f, ...part }))} onClear={onClear} /> },
    ]} />
  </>);
}

/** A form the browser is asked not to remember: no suggestions, nothing kept to fill it in again. */
function PrivateForm({ onSubmit, children }: { onSubmit: () => void; children: ReactNode }) {
  return <form className="erp-stack" autoComplete="off" onSubmit={(e) => { e.preventDefault(); onSubmit(); }}>{children}</form>;
}

function Trap({ id, value, onChange }: { id: string; value: string; onChange: (v: string) => void }) {
  const { t } = useText();
  return (
    <div className="erp-report-trap" aria-hidden="true">
      <label htmlFor={id}>{t('anr.trap')}</label>
      <input id={id} name="website" tabIndex={-1} autoComplete="off" value={value} onChange={(e) => onChange(e.currentTarget.value)} />
    </div>
  );
}

function NewReport({ site, lang, turn, draft, onDraft, onRenew, onCode }: { site: Site; lang: Lang; turn: Turn; draft: Draft; onDraft: (part: Partial<Draft>) => void; onRenew: () => Promise<void>; onCode: (code: string) => void }) {
  const { t } = useText();
  const problem = useProblem();
  const { typeId, text, website, failure } = draft;
  const send = () => turn.take('report', async () => {
    onDraft({ failure: null });
    try {
      const { code } = await reportApi.send(lang, { typeId, summary: text.trim(), formToken: site.formToken, website });
      onDraft({ text: '' });
      onCode(code);
    } catch (error) {
      onDraft({ failure: { of: 'report', error } });
      if (error instanceof ReportProblem && error.key === FORM_INVALID) await onRenew(); // the page was open for too long: a new form, the same words
    }
  });
  if (site.types.length === 0) return <EmptyState title={t('anr.none')} />;
  const several = new Set(site.types.map((x) => x.company?.en ?? '')).size > 1;
  const label = (n: Record<string, string> | null) => n?.[lang] ?? n?.en ?? '';
  return (
    <PrivateForm onSubmit={() => { if (typeId && text.trim()) void send(); }}>
      <section className="erp-report-notice" aria-labelledby="report-notice">
        <h2 id="report-notice">{t('anr.notice')}</h2>
        <p className="erp-report-text">{site.notice}</p>
      </section>
      <RadioGroupField label={t('anr.type')} isRequired value={typeId} onChange={(v) => onDraft({ typeId: v })} options={site.types.map((x) => ({ id: x.id, label: label(x.name), ...(several ? { detail: label(x.company) } : {}) }))} />
      <TextAreaField label={t('anr.text')} isRequired help={t('anr.text.help')} spellCheck="false" value={text} onChange={(v) => onDraft({ text: v })} maxLength={MAX_TEXT} />
      <Trap id="report-website" value={website} onChange={(v) => onDraft({ website: v })} />
      {failure && <Banner tone="danger">{problem(failure)}</Banner>}
      {/* Not every phone's browser asks before a page is left, and none asks when the browser itself is closed, so the page says it beforehand (R-1695). */}
      <p className="erp-muted">{t('anr.stay')}</p>
      <div><Button type="submit" variant="primary" isPending={turn.busy === 'report'} isDisabled={typeId === '' || text.trim() === '' || (turn.busy !== null && turn.busy !== 'report')}>{t('anr.send')}</Button></div>
    </PrivateForm>
  );
}

function CodeOnce({ code, onDone }: { code: string; onDone: () => void }) {
  const { t } = useText();
  const [kept, setKept] = useState(false);
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);
  useAskBeforeLeaving(!kept); // closing the page before the code is written down would lose the only way back
  return (
    <section className="erp-stack" aria-labelledby="report-code">
      <Banner tone="success">{t('anr.sent')}</Banner>
      <h2 id="report-code" ref={heading} tabIndex={-1}>{t('anr.code.title')}</h2>
      <p>{t('anr.code.body')}</p>
      <span className="erp-label" id="report-code-label">{t('anr.code.label')}</span>
      <output className="erp-report-code" aria-labelledby="report-code-label">{code}</output>
      <CheckboxField label={t('anr.code.kept')} isSelected={kept} onChange={setKept} />
      <p className="erp-muted">{t('anr.finished.hint')}</p>
      <div><Button variant="primary" isDisabled={!kept} onPress={onDone}>{t('anr.code.done')}</Button></div>
    </section>
  );
}

function FollowUp({ lang, turn, follow, onFollow, onClear }: { lang: Lang; turn: Turn; follow: Follow; onFollow: (part: Partial<Follow>) => void; onClear: () => void }) {
  const { t } = useText();
  const problem = useProblem();
  const { typed, found, text, website, failure, sent } = follow;
  const read = async (code: string) => onFollow({ found: { code, report: await reportApi.status(lang, code) } });
  const show = (code: string) => turn.take('read', async () => {
    onFollow({ failure: null });
    try { await read(code); } catch (error) { onFollow({ failure: { of: 'read', error } }); }
  });
  const reply = () => turn.take('reply', async () => {
    if (!found) return;
    const { code, report } = found;
    onFollow({ failure: null, sent: false });
    try {
      await reportApi.message(lang, { code, text: text.trim(), formToken: report.formToken, website });
    } catch (error) {
      onFollow({ failure: { of: 'reply', error } });
      // A new form for the same words, or the report was closed meanwhile: read it again, and keep the message that says why.
      if (error instanceof ReportProblem && (error.key === FORM_INVALID || error.status === 409)) await read(code).catch(() => undefined);
      return;
    }
    onFollow({ text: '', sent: true });
    try { await read(code); } catch (error) { onFollow({ failure: { of: 'read', error } }); }
  });
  if (!found) {
    return (
      <PrivateForm onSubmit={() => { if (typed.trim()) void show(typed.trim()); }}>
        <p>{t('anr.follow.body')}</p>
        <TextField label={t('anr.code.label')} isRequired isCode autoComplete="off" spellCheck="false" value={typed} onChange={(v) => onFollow({ typed: v })} maxLength={64} />
        {failure && <Banner tone="danger">{problem(failure)}</Banner>}
        <div><Button type="submit" variant="primary" isPending={turn.busy === 'read'} isDisabled={typed.trim() === '' || (turn.busy !== null && turn.busy !== 'read')}>{t('anr.follow.go')}</Button></div>
      </PrivateForm>
    );
  }
  const { report } = found;
  return (
    <div className="erp-stack">
      <h2>{t('anr.follow.status')}</h2>
      <p role="status"><strong>{t(`anr.status.${report.status}` as MessageKey)}</strong></p>
      <h2 id="report-messages">{t('anr.messages')}</h2>
      {report.messages.length === 0 ? <p>{t('anr.messages.none')}</p> : (
        <ol className="erp-report-messages" aria-labelledby="report-messages">
          {report.messages.map((m, i) => (
            <li key={i}>
              <p className="erp-muted">{t(m.from === 'team' ? 'anr.from.team' : 'anr.from.you')} · {formatDate(`${m.on}T12:00:00Z`, lang, 'UTC')}</p>
              <p className="erp-report-text"><bdi>{m.text}</bdi></p>
            </li>))}
        </ol>)}
      {report.canReply ? (
        <PrivateForm onSubmit={() => { if (text.trim()) void reply(); }}>
          <TextAreaField label={t('anr.reply')} isRequired help={t('anr.reply.help')} spellCheck="false" value={text} onChange={(v) => onFollow({ text: v, sent: false })} maxLength={MAX_TEXT} />
          <Trap id="reply-website" value={website} onChange={(v) => onFollow({ website: v })} />
          {failure && <Banner tone="danger">{problem(failure)}</Banner>}
          {sent && <Banner tone="success">{t('anr.reply.sent')}</Banner>}
          <div><Button type="submit" variant="primary" isPending={turn.busy === 'reply'} isDisabled={text.trim() === '' || (turn.busy !== null && turn.busy !== 'reply')}>{t('anr.reply.send')}</Button></div>
        </PrivateForm>
      ) : <Banner tone="info">{t('anr.reply.closed')}</Banner>}
      <div><Button variant="secondary" isDisabled={turn.busy === 'report' || turn.busy === 'reply'} onPress={onClear}>{t('anr.leave')}</Button></div>
    </div>
  );
}
