// One employee-relations case (slice S1.72e; FR-HRM-ERL-01 to -03, BR-14, FR-XM-05, -32). The server decides who reads it; anybody else, a party included, gets the page of an
// address that does not exist, word for word, so the page never tells that there is a case. A designated auditor first says why they are looking. The page's title in the browser
// (and so in its history) never names the case. What is shown is read once, kept in memory only while it is on show, and every read is in the access log.
import { useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useParams } from 'react-router';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, ErrorPanel, Link, PageHeader, Skeleton, Tabs, TextAreaField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { casesApi, type CaseDetail } from '../../api/cases';
import { NotFoundPage } from '../../pages/errors';
import { useShell } from '../../shell/context';
import { CaseFactsProvider, WORKING, factsOf, useCase } from './case-context';
import { CaseSteps, DecisionTab } from './case-decision';
import { NotesTab } from './case-notes';
import { FilesTab, SafekeepingTab } from './case-records';
import { TeamTab } from './case-team';
import { CASES_KEY, CONFIDENTIAL, CaseStatusChip, LevelChip, MAX_REASON, isMissing, useCaseFormat, useCaseRefusal } from './cases-parts';

const PURPOSE_REQUIRED = 'errors.hrm.case.purpose_required';

export default function CasePage() {
  const { id = '' } = useParams();
  return <CaseReader key={id} id={id} />;
}

function CaseReader({ id }: { id: string }) {
  const { t } = useText();
  const refusal = useCaseRefusal();
  const { me, writable } = useShell();
  const [purpose, setPurpose] = useState<string | undefined>(undefined);
  const known = /^[0-9a-f-]{36}$/i.test(id);
  const detail = useQuery({ queryKey: [...CASES_KEY, 'case', id, purpose], queryFn: ({ signal }) => casesApi.get(id, purpose, signal), enabled: known, ...CONFIDENTIAL });
  const members = useQuery({ queryKey: [...CASES_KEY, 'case', id, purpose, 'members'], queryFn: ({ signal }) => casesApi.members(id, purpose, signal), enabled: detail.isSuccess, ...CONFIDENTIAL });
  const facts = useMemo(() => (detail.data && members.data ? factsOf(detail.data, members.data, purpose, me.userId, writable, t('cas.someone')) : null), [detail.data, members.data, purpose, me.userId, writable, t]);
  if (!known || isMissing(detail.error) || isMissing(members.error)) return <NotFoundPage />;
  if (detail.error instanceof ApiProblem && detail.error.key === PURPOSE_REQUIRED) return <PurposeForm onGiven={setPurpose} />;
  const error = detail.error ?? members.error;
  if (error) {
    return (
      <div className="erp-page">
        <PageTitle /><PageHeader title={t('cas.page')} />
        <ErrorPanel title={t('cas.loadError')} message={refusal(error)} action={<Button onPress={() => { void detail.refetch(); void members.refetch(); }}>{t('common.retry')}</Button>} />
      </div>);
  }
  if (!facts) return <div className="erp-page"><PageTitle /><PageHeader title={t('cas.page')} /><Skeleton lines={6} /></div>;
  return <CaseFactsProvider value={facts}><PageTitle /><CaseView /></CaseFactsProvider>;
}

/** The title the browser shows and remembers: never the case's number or kind. */
function PageTitle() {
  const { t } = useText();
  useDocumentTitle(t('cas.page'));
  return null;
}

function PurposeForm({ onGiven }: { onGiven: (purpose: string) => void }) {
  const { t } = useText();
  const [text, setText] = useState('');
  return (
    <div className="erp-page">
      <PageTitle /><PageHeader title={t('cas.page')} />
      <form className="erp-stack" onSubmit={(e) => { e.preventDefault(); if (text.trim()) onGiven(text.trim()); }}>
        <h2>{t('cas.purpose.title')}</h2>
        <p>{t('cas.purpose.body')}</p>
        <TextAreaField label={t('cas.purpose')} isRequired value={text} onChange={setText} maxLength={MAX_REASON} />
        <div><Button type="submit" variant="primary" isDisabled={text.trim() === ''}>{t('cas.purpose.go')}</Button></div>
      </form>
    </div>
  );
}

const outcomeName = (c: CaseDetail, code: string | null, name: (n: Record<string, string> | undefined, fallback: string) => string) => (code ? name(c.outcomes.find((o) => o.code === code)?.name, code) : '');

function CaseView() {
  const { t } = useText();
  const f = useCaseFormat();
  const { c, owner, guardian, me, nameOf } = useCase();
  const [tab, setTab] = useState('notes');
  const working = WORKING.includes(c.status);
  const deciding = c.status === 'decision_pending' && (c.deciderUserId === me || c.secondDeciderUserId === me);
  return (
    <div className="erp-page">
      <PageHeader title={c.caseNo} breadcrumbs={[{ label: t('cas.title'), href: '/cases' }, { label: c.caseNo }]} description={f.name(c.type.name, c.type.code)} />
      <div className="erp-case-row"><CaseStatusChip status={c.status} /><LevelChip level={c.confidentiality} />
        {c.source === 'anonymous' && <span className="erp-muted">{t('cas.source.anonymous')}</span>}</div>
      {c.purgedAt && <Banner tone="info" title={t('cas.purged.title')}>{t('cas.purged.body', { date: f.day(c.purgedAt) })}</Banner>}
      {c.viewAs === 'line_manager' && <Banner tone="info">{t('cas.view.manager')}</Banner>}
      {c.viewAs === 'auditor' && <Banner tone="info">{t('cas.view.auditor')}</Banner>}
      {deciding && <Banner tone="warning" title={t('cas.deciding.title')} action={<Link href="/approvals">{t('cas.deciding.link')}</Link>}>{t('cas.deciding.body')}</Banner>}
      {c.legalHold?.release && <Banner tone="warning" title={t('cas.hold.waiting.title')}>{t('cas.hold.waiting', { name: nameOf(c.legalHold.release.by) })}</Banner>}
      <section className="erp-stack" aria-labelledby="case-about">
        <h2 id="case-about">{t('cas.about')}</h2>
        {c.summary !== null && <p className="erp-case-text"><bdi>{c.summary}</bdi></p>}
        <dl className="erp-case-facts">
          {c.parties.map((p) => <div key={p.role}><dt>{t(`cas.party.${p.role}` as MessageKey)}</dt><dd><bdi>{f.party(p)}</bdi></dd></div>)}
          {c.parties.length === 0 && <div><dt>{t('cas.parties')}</dt><dd>{t('cas.party.none')}</dd></div>}
          <div><dt>{t('cas.role.owner')}</dt><dd><bdi>{nameOf(c.ownerUserId)}</bdi></dd></div>
          <div><dt>{t('cas.col.opened')}</dt><dd>{f.entered(c.openedAt)}</dd></div>
          {c.outcome && <div><dt>{t('cas.outcome')}</dt><dd>{outcomeName(c, c.outcome, f.name)}{c.decidedAt && <> · {f.day(c.decidedAt)}</>}</dd></div>}
          {c.appealedAt && <div><dt>{t('cas.appealed')}</dt><dd>{f.day(c.appealedAt)}</dd></div>}
          {c.closedAt && <div><dt>{t(`cas.status.${c.status}` as MessageKey)}</dt><dd>{f.day(c.closedAt)}{c.closeReason && <> · <bdi>{c.closeReason}</bdi></>}</dd></div>}
          {c.legalHold && <div><dt>{t('cas.hold')}</dt><dd>{t('cas.hold.since', { date: f.day(c.legalHold.at) })}{c.legalHold.reason && <> · <bdi>{c.legalHold.reason}</bdi></>}</dd></div>}
        </dl>
      </section>
      <section className="erp-stack" aria-labelledby="case-stage">
        <h2 id="case-stage">{t('cas.stage')}</h2>
        <ol className="erp-case-stages">{c.stages.map((s) => <li key={s.code} className="erp-case-stage" {...(s.code === c.stage.code ? { 'aria-current': 'step' as const } : {})}>{f.name(s.name, s.code)}</li>)}</ol>
        {working && c.stage.dueAt && <p className={c.stage.overdue ? 'erp-case-late' : undefined}>{t(c.stage.overdue ? 'cas.stage.late' : 'cas.stage.due', { date: f.lastDay(c.stage.dueAt) })}</p>}
        {owner && <CaseSteps />}
      </section>
      <Tabs label={t('cas.page.tabs')} selectedKey={tab} onSelectionChange={setTab} tabs={[
        { id: 'notes', title: t('cas.page.notes'), content: <NotesTab /> },
        { id: 'team', title: t('cas.page.team'), content: <TeamTab /> },
        { id: 'decision', title: t('cas.page.decision'), content: <DecisionTab /> },
        { id: 'files', title: t('cas.page.files'), content: <FilesTab /> },
        ...(guardian ? [{ id: 'safe', title: t('cas.page.safe'), content: <SafekeepingTab /> }] : []),
      ]} />
    </div>
  );
}
