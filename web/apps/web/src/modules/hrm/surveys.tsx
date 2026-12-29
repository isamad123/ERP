// Surveys (slice S1.72f over S1.72c; FR-HRM-ERL-07): answer the surveys that ask me, and for HR the drafts, opening, closing and grouped results. The answers are held only in this
// page's memory while they are typed: never in browser storage, never in the address, never logged, and dropped when sent. What a result shows (the overall figures, a split by the
// survey's one key, pooled or hidden small groups) is exactly what the server returns, never worked out again here. The address /surveys/<id> is the link of the notice.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams } from 'react-router';
import { Plus, X } from 'lucide-react';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, IconButton, Link, PageHeader, RadioGroupField, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { useAnswerWords, useChange } from '../../app/answer';
import { BREAKDOWNS, QUESTION_TYPES, SURVEY_KINDS, engagementApi, type MySurvey, type QuestionResult, type Survey, type SurveyCell, type SurveyRow } from '../../api/engagement';
import { positionsApi } from '../../api/positions';
import { useShell } from '../../shell/context';
import { DateInput } from '../hr/policies-common';
import { audienceOf, draftsReady, newQuestion, questionsOf, sheetBody, sheetReady, type DraftQuestion } from './engagement-model';
import { AudienceField, Confirm, ENGAGEMENT_KEY, conditionsOf, draftsOf, useCompanyField, useFormat, useRefusal } from './engagement-parts';

const KEY = [...ENGAGEMENT_KEY, 'surveys'] as const;
const TONE: Record<string, Status> = { draft: 'draft', open: 'active', closed: 'inactive' };

export default function SurveysScreen() {
  const { t } = useText();
  const { can } = useShell();
  const { id } = useParams();
  const [tab, setTab] = useState('');
  useDocumentTitle(t('eng.sur.title'));
  const respond = can('hrm.surveys.respond');
  const manage = can('hrm.surveys.manage');
  if (!respond && !manage) return <div className="erp-page"><PageHeader title={t('eng.sur.title')} /><EmptyState title={t('eng.denied')} /></div>;
  if (id) return <div className="erp-page"><PageHeader title={t('eng.sur.title')} /><div className="erp-stack"><Link href="/surveys">{t('eng.sur.all')}</Link>{respond ? <Answer key={id} surveyId={id} /> : <EmptyState title={t('eng.denied')} />}</div></div>;
  const tabs = [
    ...(respond ? [{ id: 'mine', title: t('eng.tab.mine'), content: <Mine /> }] : []),
    ...(manage ? [{ id: 'manage', title: t('eng.tab.manage'), content: <Manage /> }] : []),
  ];
  return (
    <div className="erp-page">
      <PageHeader title={t('eng.sur.title')} description={t('eng.sur.description')} />
      {tabs.length > 1 ? <Tabs label={t('eng.tabs')} selectedKey={tab || (tabs[0]?.id ?? '')} onSelectionChange={(k) => setTab(String(k))} tabs={tabs} /> : tabs[0]?.content}
    </div>
  );
}

function useMine() {
  return useQuery({ queryKey: [...KEY, 'mine'], queryFn: ({ signal }) => engagementApi.mySurveys(signal) });
}

function Mine() {
  const { t } = useText();
  const f = useFormat();
  const refusal = useRefusal();
  const navigate = useNavigate();
  const list = useMine();
  return (
    <div className="erp-stack">
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {list.data && list.data.length === 0 && <EmptyState title={t('eng.sur.empty')} />}
      {list.data?.map((s) => (
        <article key={s.survey.id} className="erp-card erp-eng-card erp-stack" aria-label={s.survey.title}>
          <h2 dir="auto">{s.survey.title}</h2>
          <p className="erp-small erp-muted">{t('eng.sur.closes', { date: f.date(s.survey.closesOn) })}</p>
          {s.completed ? <p>{t('eng.sur.completed')}</p> : <div><Button variant="primary" onPress={() => navigate(`/surveys/${s.survey.id}`)}>{t('eng.sur.answer')}</Button></div>}
        </article>))}
    </div>
  );
}

function Answer({ surveyId }: { surveyId: string }) {
  const { t } = useText();
  const refusal = useRefusal();
  const list = useMine();
  if (list.isPending) return <Skeleton lines={6} />;
  if (list.isError) return <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />;
  const item = list.data.find((s) => s.survey.id === surveyId);
  if (!item) return <EmptyState title={t('eng.sur.gone')} />;
  return <Sheet item={item} />;
}

function Sheet({ item }: { item: MySurvey }) {
  const { t } = useText();
  const { writable } = useShell();
  const f = useFormat();
  const refusal = useRefusal();
  const client = useQueryClient();
  const survey = item.survey;
  const [answers, setAnswers] = useState<Record<string, number | string>>({});
  const [sent, setSent] = useState(false);
  const send = useMutation({
    mutationFn: () => engagementApi.respond(survey.id, sheetBody(survey.questions, answers)),
    gcTime: 0,
    // What was typed is dropped the moment it has been accepted.
    onSuccess: async () => { setAnswers({}); setSent(true); await client.invalidateQueries({ queryKey: KEY }); },
  });
  const set = (code: string, value: number | string) => setAnswers((all) => ({ ...all, [code]: value }));
  if (sent || item.completed) return <Banner tone="success" title={sent ? t('eng.sur.thanks') : t('eng.sur.completed')}>{null}</Banner>;
  return (
    <form className="erp-stack" aria-label={survey.title} onSubmit={(e) => { e.preventDefault(); if (writable && sheetReady(survey.questions, answers)) send.mutate(); }}>
      <h2 dir="auto">{survey.title}</h2>
      <p className="erp-small erp-muted">{t('eng.sur.closes', { date: f.date(survey.closesOn) })}</p>
      <Banner tone="info" title={t('eng.sur.privacy.title')}>{t('eng.sur.privacy')}</Banner>
      {survey.questions.map((q) => {
        if (q.type === 'rating') {
          return <RadioGroupField key={q.code} label={q.text} isRequired options={[1, 2, 3, 4, 5].map((n) => ({ id: String(n), label: f.count(n) }))} value={answers[q.code] === undefined ? '' : String(answers[q.code])} onChange={(v) => set(q.code, Number(v))} />;
        }
        if (q.type === 'choice') {
          return <RadioGroupField key={q.code} label={q.text} isRequired options={(q.options ?? []).map((o) => ({ id: o.code, label: o.text }))} value={String(answers[q.code] ?? '')} onChange={(v) => set(q.code, v)} />;
        }
        return <TextAreaField key={q.code} label={q.text} help={t('eng.sur.text.help')} maxLength={2000} value={String(answers[q.code] ?? '')} onChange={(v) => set(q.code, v)} />;
      })}
      {send.isError && <Banner tone="danger" title={refusal(send.error)}>{null}</Banner>}
      <div><Button type="submit" variant="primary" isPending={send.isPending} isDisabled={!writable || !sheetReady(survey.questions, answers)}>{t('eng.sur.send')}</Button></div>
    </form>
  );
}

function Manage() {
  const { t } = useText();
  const { can, writable } = useShell();
  const f = useFormat();
  const refusal = useRefusal();
  const { company, field } = useCompanyField();
  const [making, setMaking] = useState<Survey | 'new' | null>(null);
  const [removing, setRemoving] = useState<Survey | null>(null);
  const [opening, setOpening] = useState<Survey | null>(null);
  const [closing, setClosing] = useState<Survey | null>(null);
  const [results, setResults] = useState<Survey | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'manage', company], queryFn: ({ signal }) => engagementApi.surveys(company, signal), enabled: !!company });
  return (
    <div className="erp-stack">
      {field}
      <div><Button variant="primary" isDisabled={!writable || !company} onPress={() => setMaking('new')}>{t('eng.sur.new')}</Button></div>
      {list.isPending && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('eng.sur.manage.empty')} /> : (
        <ScrollRegion label={t('eng.sur.title')}>
          <table className="erp-table erp-eng-table">
            <caption className="erp-visually-hidden">{t('eng.sur.title')}</caption>
            <thead><tr>
              <th scope="col">{t('eng.col.title')}</th><th scope="col">{t('eng.sur.col.kind')}</th><th scope="col">{t('eng.col.status')}</th><th scope="col">{t('eng.col.closes')}</th>
              <th scope="col">{t('eng.sur.col.answered')}</th><th scope="col">{t('eng.col.actions')}</th>
            </tr></thead>
            <tbody>{list.data.map((row: SurveyRow) => {
              const s = row.survey;
              return (
                <tr key={s.id}>
                  <th scope="row"><bdi>{s.title}</bdi></th>
                  <td>{t(`eng.sur.kind.${s.kind}` as MessageKey)}</td>
                  <td><StatusChip status={TONE[s.status] ?? 'info'} label={t(`eng.status.${s.status}` as MessageKey)} /></td>
                  <td>{f.date(s.closesOn)}</td>
                  <td>{s.status === 'draft' ? '' : t('eng.of', { done: f.count(row.completed), all: f.count(row.asked) })}</td>
                  <td><div className="erp-row erp-wrap">
                    {s.status === 'draft' && <><Button variant="quiet" isDisabled={!writable} onPress={() => setOpening(s)}>{t('eng.open')}</Button>
                      <Button variant="quiet" isDisabled={!writable} onPress={() => setMaking(s)}>{t('eng.edit')}</Button>
                      <Button variant="quiet" isDisabled={!writable} onPress={() => setRemoving(s)}>{t('eng.delete')}</Button></>}
                    {s.status === 'open' && <Button variant="quiet" isDisabled={!writable} onPress={() => setClosing(s)}>{t('eng.closeIt')}</Button>}
                    {s.status === 'closed' && can('hrm.surveys.results') && <Button variant="quiet" onPress={() => setResults(s)}>{t('eng.results')}</Button>}
                  </div></td>
                </tr>);
            })}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {making && <SurveyForm company={company} draft={making === 'new' ? null : making} onClose={() => setMaking(null)} />}
      {removing && <Confirm title={t('eng.delete')} text={t('eng.delete.text', { title: removing.title })} confirm={t('eng.delete')} send={() => engagementApi.deleteSurvey(removing.id, removing.rowVersion)} done={t('eng.deleted')} invalidate={KEY} onClose={() => setRemoving(null)} />}
      {opening && <Confirm title={t('eng.open')} text={t('eng.sur.open.text', { title: opening.title })} confirm={t('eng.open')} send={() => engagementApi.openSurvey(opening.id, opening.rowVersion)} done={t('eng.sur.opened.done')} invalidate={KEY} onClose={() => setOpening(null)} />}
      {closing && <Confirm title={t('eng.closeIt')} text={t('eng.sur.close.text', { title: closing.title })} confirm={t('eng.closeIt')} send={() => engagementApi.closeSurvey(closing.id)} done={t('eng.sur.closed.done')} invalidate={KEY} onClose={() => setClosing(null)} />}
      {results && <Results survey={results} company={company} onClose={() => setResults(null)} />}
    </div>
  );
}

function SurveyForm({ company, draft, onClose }: { company: string; draft: Survey | null; onClose: () => void }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const words = useAnswerWords(t('eng.error.generic'));
  const client = useQueryClient();
  const [title, setTitle] = useState(draft?.title ?? '');
  const [kind, setKind] = useState<string>(draft?.kind ?? 'pulse');
  const [questions, setQuestions] = useState<DraftQuestion[]>(() => (draft ? draft.questions.map((q) => ({ text: q.text, type: q.type, options: q.options?.map((o) => o.text) ?? ['', ''] })) : [newQuestion()]));
  const [opensOn, setOpensOn] = useState<string | null>(draft?.opensOn ?? null);
  const [closesOn, setClosesOn] = useState<string | null>(draft?.closesOn ?? null);
  const [breakdown, setBreakdown] = useState(draft?.breakdownBy ?? 'none');
  const [conditions, setConditions] = useState(() => draftsOf(draft?.segmentRule ?? null));
  const reread = () => client.invalidateQueries({ queryKey: KEY });
  const sending = useChange(words, reread);
  const send = () => {
    const body = {
      companyId: company, kind, title: title.trim(), questions: questionsOf(questions), segmentRule: audienceOf(conditionsOf(conditions)), anonymous: true as const,
      opensOn: opensOn ?? '', closesOn: closesOn ?? '', breakdownBy: breakdown === 'none' ? null : breakdown,
    };
    return draft ? engagementApi.updateSurvey(draft.id, { ...body, rowVersion: draft.rowVersion }) : engagementApi.createSurvey(body);
  };
  const save = () => void sending.run(send, async () => { toast.success(t('eng.saved')); await reread(); onClose(); });
  const change = (i: number, next: Partial<DraftQuestion>) => setQuestions(questions.map((q, j) => (j === i ? { ...q, ...next } : q)));
  return (
    <Dialog title={draft ? t('eng.edit') : t('eng.sur.new')} isOpen onOpenChange={(open) => { if (!open && !sending.busy) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" isDisabled={sending.busy} onPress={close}>{t('eng.cancel')}</Button>
        <Button variant="primary" isPending={sending.busy} isDisabled={!writable || title.trim() === '' || !draftsReady(questions) || !opensOn || !closesOn} onPress={save}>{t('eng.save')}</Button>
      </>)}>
      {sending.problem && <Banner tone="danger" title={sending.problem}>{null}</Banner>}
      <TextField label={t('eng.col.title')} isRequired value={title} onChange={setTitle} maxLength={200} />
      <SelectField label={t('eng.sur.col.kind')} options={SURVEY_KINDS.map((k) => ({ id: k, label: t(`eng.sur.kind.${k}` as MessageKey) }))} value={kind} onChange={setKind} />
      {questions.map((q, i) => (
        <fieldset key={i} className="erp-fieldset">
          <legend className="erp-label">{t('eng.sur.question', { number: i + 1 })}</legend>
          <TextField label={t('eng.sur.question.text', { number: i + 1 })} isRequired value={q.text} onChange={(v) => change(i, { text: v })} maxLength={500} />
          <SelectField label={t('eng.sur.question.type', { number: i + 1 })} options={QUESTION_TYPES.map((v) => ({ id: v, label: t(`eng.sur.type.${v}` as MessageKey) }))} value={q.type} onChange={(v) => change(i, { type: v as DraftQuestion['type'] })} />
          {q.type === 'choice' && (<>
            {q.options.map((value, k) => (
              <div key={k} className="erp-row">
                <TextField label={t('eng.option', { number: k + 1 })} value={value} maxLength={200} onChange={(v) => change(i, { options: q.options.map((o, j) => (j === k ? v : o)) })} />
                {q.options.length > 2 && <IconButton label={t('eng.option.remove', { number: k + 1 })} icon={<X size={16} aria-hidden="true" />} onPress={() => change(i, { options: q.options.filter((_, j) => j !== k) })} />}
              </div>))}
            {q.options.length < 20 && <Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => change(i, { options: [...q.options, ''] })}>{t('eng.option.add')}</Button>}
          </>)}
          {questions.length > 1 && <Button variant="quiet" onPress={() => setQuestions(questions.filter((_, j) => j !== i))}>{t('eng.sur.question.remove', { number: i + 1 })}</Button>}
        </fieldset>))}
      {questions.length < 50 && <Button variant="secondary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setQuestions([...questions, newQuestion()])}>{t('eng.sur.question.add')}</Button>}
      <DateInput label={t('eng.sur.field.opensOn')} help={t('eng.sur.field.opensOn.help')} isRequired value={opensOn} onChange={setOpensOn} />
      <DateInput label={t('eng.col.closes')} isRequired value={closesOn} onChange={setClosesOn} />
      <SelectField label={t('eng.sur.field.breakdown')} help={t('eng.sur.field.breakdown.help')} options={['none', ...BREAKDOWNS].map((v) => ({ id: v, label: t(`eng.by.${v}` as MessageKey) }))} value={breakdown} onChange={setBreakdown} />
      <Banner tone="info" title={t('eng.audience.compare')}>{null}</Banner>
      <AudienceField legend={t('eng.audience')} companyId={company} conditions={conditions} onChange={setConditions} />
    </Dialog>
  );
}

function Results({ survey, company, onClose }: { survey: Survey; company: string; onClose: () => void }) {
  const { t } = useText();
  const f = useFormat();
  const refusal = useRefusal();
  const [split, setSplit] = useState(false);
  const by = split ? survey.breakdownBy : null;
  const data = useQuery({ queryKey: [...KEY, 'results', survey.id, by], queryFn: ({ signal }) => engagementApi.surveyResults(survey.id, by, signal), gcTime: 0, refetchOnMount: 'always' });
  const r = data.data;
  return (
    <Dialog title={`${t('eng.results')}: ${survey.title}`} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('eng.close')}</Button>}>
      {data.isPending && <Skeleton lines={5} />}
      {data.isError && <ErrorPanel title={t('eng.loadError')} message={refusal(data.error)} />}
      {r && (r.shown ? (
        <div className="erp-stack">
          <p>{t('eng.responses', { done: f.count(r.responses ?? 0), all: f.count(r.asked) })} ({t('eng.percent', { percent: f.exact(r.responseRate ?? '0') })})</p>
          {survey.breakdownBy && <CheckboxField label={t('eng.sur.split', { by: t(`eng.by.${survey.breakdownBy}` as MessageKey) })} isSelected={split} onChange={setSplit} />}
          {!split && r.results?.map((q) => <QuestionBlock key={q.code} q={q} level={3} />)}
          {split && r.breakdownNote && <Banner tone="info" title={r.breakdownNote === 'minimum_group_not_set' ? t('eng.hidden.notSet') : t('eng.hidden.small')}>{null}</Banner>}
          {split && r.breakdown && <Cells cells={r.breakdown} by={survey.breakdownBy ?? ''} company={company} />}
        </div>
      ) : <Banner tone="info" title={t('eng.hidden.group')}>{null}</Banner>)}
    </Dialog>
  );
}

function Cells({ cells, by, company }: { cells: SurveyCell[]; by: string; company: string }) {
  const { t } = useText();
  const f = useFormat();
  const { can } = useShell();
  const grades = useQuery({ queryKey: [...KEY, 'grades', company], queryFn: () => positionsApi.grades(company), enabled: by === 'grade' && can('hrm.grades.read') });
  const label = (cell: SurveyCell): string => {
    if (cell.key === 'small_groups_combined') return t('eng.by.combined');
    if (cell.key === 'none') return t('eng.by.unassigned');
    if (cell.label) return cell.label.name[f.lang] ?? cell.label.name.en ?? cell.label.code;
    if (by === 'grade') {
      const g = grades.data?.items.find((x) => x.id === cell.key);
      return g ? g.nameI18n[f.lang] ?? g.nameI18n.en ?? g.code : t('eng.by.unnamed');
    }
    return by === 'employee_type' ? cell.key : t('eng.by.unnamed');
  };
  return (
    <>
      {cells.map((cell) => (
        <section key={cell.key} className="erp-card erp-eng-card erp-stack" aria-label={label(cell)}>
          <h3>{label(cell)}</h3>
          <p className="erp-small erp-muted">{t('eng.sur.answers', { count: f.count(cell.responses) })}</p>
          {cell.results.map((q) => <QuestionBlock key={q.code} q={q} level={4} />)}
        </section>))}
    </>
  );
}

function QuestionBlock({ q, level }: { q: QuestionResult; level: 3 | 4 }) {
  const { t } = useText();
  const f = useFormat();
  const Heading = level === 3 ? 'h3' : 'h4';
  const rows = q.distribution
    ? q.distribution.map((d) => ({ key: String(d.rating), label: f.count(d.rating), count: d.count, percent: null as string | null }))
    : (q.options ?? []).map((o) => ({ key: o.code, label: o.text, count: o.count, percent: o.percent }));
  return (
    <div className="erp-stack">
      <Heading dir="auto">{q.text}</Heading>
      <p className="erp-small erp-muted">{t('eng.sur.answers', { count: f.count(q.answered) })}{q.average ? ` · ${t('eng.sur.average', { average: f.exact(q.average) })}` : ''}</p>
      {rows.length > 0 && (
        <ScrollRegion label={q.text}>
          <table className="erp-table erp-eng-table">
            <caption className="erp-visually-hidden">{q.text}</caption>
            <thead><tr><th scope="col">{t('eng.sur.col.answer')}</th><th scope="col">{t('eng.col.count')}</th></tr></thead>
            <tbody>{rows.map((row) => <tr key={row.key}><th scope="row"><bdi>{row.label}</bdi></th><td>{f.count(row.count)}{row.percent !== null ? ` (${t('eng.percent', { percent: f.exact(row.percent) })})` : ''}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>)}
      {q.comments && q.comments.length > 0 && <ul>{q.comments.map((c, i) => <li key={i} dir="auto">{c}</li>)}</ul>}
    </div>
  );
}
