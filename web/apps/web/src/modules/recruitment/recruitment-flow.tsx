// The recruitment pipeline screens of staff (slice S1.66b; FR-HRM-REC-04 to -09, BR-13): the board of a posting with a keyboard way to move each card (and dragging as an extra), the
// application panel (stage actions, history, interviews, scorecards, assessments, checks, resume suggestions, duplicates), the pipeline and scorecard template set-up, and the
// interview calendar. The server decides every rule (required actions, blind scoring, consent first, the held merge); these screens send and show its refusals in its own words.
import { useMemo, useState, type DragEvent, type ReactElement } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextAreaField, TextField, useToast, type Option } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { interviewCalendar, flowApi, STAGE_ACTIONS, type BoardCard, type BoardColumn, type Interview, type Names, type Pipeline, type RejectReason, type StageIn, type Template } from '../../api/recruitment-flow';
import { recruitmentApi } from '../../api/recruitment';
import { useShell } from '../../shell/context';
import { EmployeePicker } from '../hr/employee-pickers';
import { zonedToIso } from '../zoned-time';
import './recruitment-flow-messages';

const KEY = ['hrm', 'recruitment', 'flow'];

import { decimalText, wholeNumber } from '../payroll/salary-model';
import { Availability } from './recruitment-changes';

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (!(e instanceof ApiProblem)) return t('flow.err.other');
    const missing = e.extensions?.missing;
    const base = server(e.key) ?? t('flow.err.other');
    return Array.isArray(missing) ? `${base} ${missing.map((m) => t(`flow.action.${String(m)}` as 'flow.action.review_resolved')).join(', ')}` : base;
  };
}

function useWhen() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (value: string | null | undefined) => (value ? formatDateTime(value, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
}

const nameOf = (names: Names | null | undefined, locale: string): string => (locale === 'ur' ? names?.ur : undefined) ?? names?.en ?? '';

function Loading() {
  const { t } = useText();
  return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('flow.loading')}</span></>;
}

function Failed({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return <ErrorPanel message={denied ? t('flow.denied') : t('flow.error')} reference={error instanceof ApiProblem ? error.reference : null} action={denied ? undefined : <Button onPress={retry}>{t('flow.retry')}</Button>} />;
}

// ------------------------------------------------------------------ the board

export function BoardTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const postings = useQuery({ queryKey: [...KEY, 'postings', companyId], queryFn: ({ signal }) => recruitmentApi.postings(companyId, signal) });
  const [picked, setPicked] = useState('');
  const usable = (postings.data?.items ?? []).filter((p) => p.status !== 'draft');
  const postingId = picked || usable[0]?.id || '';
  if (postings.isPending) return <Loading />;
  if (postings.isError) return <Failed error={postings.error} retry={() => { void postings.refetch(); }} />;
  if (usable.length === 0) return <EmptyState title={t('flow.board.noPostings')} />;
  return (
    <div className="erp-stack">
      <SelectField label={t('flow.board.posting')} options={usable.map((p): Option => ({ id: p.id, label: p.title, detail: `${p.applications}` }))} value={postingId} onChange={setPicked} />
      <Board postingId={postingId} companyId={companyId} />
    </div>
  );
}

function Board({ postingId, companyId }: { postingId: string; companyId: string }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can } = useShell();
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const board = useQuery({ queryKey: [...KEY, 'board', postingId], queryFn: ({ signal }) => flowApi.board(postingId, 25, signal) });
  const [open, setOpen] = useState<string | null>(null);
  const [compare, setCompare] = useState(false);
  const [dragged, setDragged] = useState<{ id: string; version: number } | null>(null);
  const move = useMutation({
    mutationFn: ({ card, stage }: { card: BoardCard; stage: string }) => flowApi.move(card.id, stage, card.rowVersion),
    onSuccess: async (r) => { toast.success(t(r.autoRejected ? 'flow.board.autoRejected' : 'flow.board.moved')); await queryClient.invalidateQueries({ queryKey: [...KEY, 'board', postingId] }); },
  });
  if (board.isPending) return <Loading />;
  if (board.isError) {
    const none = board.error instanceof ApiProblem && board.error.key === 'errors.hrm.pipeline.none_for_posting';
    return none ? <Banner tone="warning">{t('flow.board.noPipeline')}</Banner> : <Failed error={board.error} retry={() => { void board.refetch(); }} />;
  }
  const columns = board.data.columns;
  const drop = (e: DragEvent, stage: string) => {
    e.preventDefault();
    if (dragged) move.mutate({ card: { id: dragged.id, rowVersion: dragged.version } as BoardCard, stage });
    setDragged(null);
  };
  return (
    <div className="erp-stack">
      {board.data.blind && <Banner tone="info">{t('flow.board.blind')}</Banner>}
      {move.isError && <Banner tone="danger">{refusal(move.error)}</Banner>}
      {can('hrm.scorecards.read_all', companyId) && <div><Button variant="quiet" onPress={() => setCompare(true)}>{t('flow.compare.open')}</Button></div>}
      <div className="erp-board" role="list" aria-label={t('flow.board.label')}>
        {columns.map((column: BoardColumn) => (
          // Dragging a card is an extra; the Move-to list beside every card is the way that works with a keyboard and a screen reader.
          // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
          <section key={column.id} className="erp-card erp-board-column" role="listitem" aria-label={`${nameOf(column.name, locale)} (${column.count})`}
            onDragOver={(e) => e.preventDefault()} onDrop={(e) => drop(e, column.id)}>
            <h3>{nameOf(column.name, locale)} <StatusChip status="info" label={String(column.count)} /></h3>
            {column.cards.length === 0 && <p className="erp-board-empty">{t('flow.board.emptyColumn')}</p>}
            <ul className="erp-board-cards">
              {column.cards.map((card) => (
                // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
                <li key={card.id} className="erp-board-card" draggable onDragStart={() => setDragged({ id: card.id, version: card.rowVersion })}>
                  <Button variant="quiet" onPress={() => setOpen(card.id)}>{card.candidate ? `${card.candidate.firstName ?? ''} ${card.candidate.lastName ?? ''}`.trim() || t('flow.board.hidden') : t('flow.board.hidden')}</Button>
                  {card.reviewNeeded && <StatusChip status="pending" label={t('flow.board.needsReview')} />}
                  {card.score && <span>{t('flow.board.score', { average: card.score.average, count: card.score.count })}</span>}
                  <SelectField label={t('flow.board.moveTo')} options={columns.filter((c) => c.id !== column.id).map((c): Option => ({ id: c.id, label: nameOf(c.name, locale) }))}
                    value={null} placeholder={t('flow.board.pick')} onChange={(stage) => move.mutate({ card, stage })} />
                </li>
              ))}
            </ul>
          </section>
        ))}
      </div>
      {open && <ApplicationFlowDialog id={open} companyId={companyId} postingId={postingId} reasons={board.data.rejectReasons} onClose={() => setOpen(null)} />}
      {compare && <CompareDialog postingId={postingId} onClose={() => setCompare(false)} />}
    </div>
  );
}

function CompareDialog({ postingId, onClose }: { postingId: string; onClose: () => void }) {
  const { t } = useText();
  const compare = useQuery({ queryKey: [...KEY, 'compare', postingId], queryFn: ({ signal }) => flowApi.compare(postingId, signal) });
  return (
    <Dialog title={t('flow.compare.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer>
      {compare.isPending && <Loading />}
      {compare.isError && <Failed error={compare.error} retry={() => { void compare.refetch(); }} />}
      {compare.data && (compare.data.items.length === 0 ? <EmptyState title={t('flow.compare.empty')} /> : (
        <ScrollRegion label={t('flow.compare.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('flow.compare.table')}</caption>
            <thead><tr><th scope="col">{t('flow.compare.candidate')}</th><th scope="col">{t('flow.compare.count')}</th><th scope="col">{t('flow.compare.average')}</th><th scope="col">{t('flow.compare.spread')}</th><th scope="col">{t('flow.compare.recommendations')}</th></tr></thead>
            <tbody>
              {compare.data.items.map((i) => (
                <tr key={i.applicationId}>
                  <td>{i.candidate ? `${i.candidate.firstName ?? ''} ${i.candidate.lastName ?? ''}`.trim() : t('flow.board.hidden')}</td>
                  <td>{i.aggregate.count}</td><td>{i.aggregate.average ?? '–'}</td><td>{i.aggregate.spread ?? '–'}</td>
                  <td>{Object.entries(i.aggregate.recommendations).map(([k, n]) => `${t(`flow.rec.${k}` as 'flow.rec.yes')} ${n}`).join(' · ') || '–'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
    </Dialog>
  );
}

// ------------------------------------------------------------------ the application panel

function ApplicationFlowDialog({ id, companyId, postingId, reasons, onClose }: { id: string; companyId: string; postingId: string; reasons: RejectReason[]; onClose: () => void }) {
  const { t } = useText();
  const queryClient = useQueryClient();
  const detail = useQuery({ queryKey: [...KEY, 'application', id], queryFn: ({ signal }) => recruitmentApi.application(id, signal) });
  const refresh = async () => {
    await queryClient.invalidateQueries({ queryKey: [...KEY, 'board', postingId] });
    await queryClient.invalidateQueries({ queryKey: [...KEY, 'application', id] });
  };
  const row = detail.data;
  const tabs = row ? [
    { id: 'stage', title: t('flow.tab.stage'), content: <StagePanel row={row} companyId={companyId} reasons={reasons} onChanged={refresh} /> },
    { id: 'interviews', title: t('flow.tab.interviews'), content: <InterviewsPanel applicationId={id} companyId={companyId} active={row.status === 'active'} /> },
    { id: 'scores', title: t('flow.tab.scores'), content: <ScoresPanel applicationId={id} /> },
    { id: 'assessments', title: t('flow.tab.assessments'), content: <AssessmentsPanel applicationId={id} onChanged={refresh} /> },
    { id: 'checks', title: t('flow.tab.checks'), content: <ChecksPanel applicationId={id} /> },
    { id: 'profile', title: t('flow.tab.profile'), content: <ProfilePanel applicationId={id} candidateId={row.candidateId} rowVersion={row.rowVersion} onChanged={refresh} /> },
  ] : [];
  return (
    <Dialog title={t('flow.app.title')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer>
      {detail.isPending && <Loading />}
      {detail.isError && <Failed error={detail.error} retry={() => { void detail.refetch(); }} />}
      {row && <Tabs label={t('flow.app.tabs')} tabs={tabs} />}
    </Dialog>
  );
}

type AppRow = Awaited<ReturnType<typeof recruitmentApi.application>>;

function StagePanel({ row, companyId, reasons, onChanged }: { row: AppRow; companyId: string; reasons: RejectReason[]; onChanged: () => Promise<void> }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const when = useWhen();
  const history = useQuery({ queryKey: [...KEY, 'history', row.id], queryFn: ({ signal }) => flowApi.history(row.id, signal) });
  const [reason, setReason] = useState('');
  const [code, setCode] = useState('');
  const act = useMutation({ mutationFn: (fn: () => Promise<unknown>) => fn(), onSuccess: async () => { setReason(''); await onChanged(); await history.refetch(); } });
  const may = writable && can('hrm.applications.manage', companyId);
  const options = reasons.map((i): Option => ({ id: i.code, label: nameOf(i.label, locale) || i.code }));
  return (
    <div className="erp-stack">
      <dl className="erp-careers-grid">
        <div><dt>{t('flow.app.status')}</dt><dd>{t(`rec.app.status.${row.status}` as 'rec.app.status.active')}</dd></div>
        {row.dispositionReason && <div><dt>{t('flow.app.reason')}</dt><dd>{row.dispositionReason}</dd></div>}
      </dl>
      {may && (
        <div className="erp-stack">
          <TextAreaField label={t('flow.app.why')} value={reason} onChange={setReason} maxLength={500} />
          {row.status === 'active' && (
            <div className="erp-careers-actions">
              <SelectField label={t('flow.app.rejectReason')} options={options} value={code} onChange={setCode} placeholder={t('flow.board.pick')} />
              <Button isDisabled={!code} isPending={act.isPending} onPress={() => act.mutate(() => flowApi.reject(row.id, code, reason, row.rowVersion))}>{t('flow.app.reject')}</Button>
              <Button isPending={act.isPending} onPress={() => act.mutate(() => flowApi.withdraw(row.id, reason, row.rowVersion))}>{t('flow.app.withdraw')}</Button>
            </div>
          )}
          {row.status === 'rejected' && <div><Button isDisabled={!reason.trim()} isPending={act.isPending} onPress={() => act.mutate(() => flowApi.reopen(row.id, reason, row.rowVersion))}>{t('flow.app.reopen')}</Button></div>}
          {act.isError && <Banner tone="danger">{refusal(act.error)}</Banner>}
        </div>
      )}
      <h3>{t('flow.history.title')}</h3>
      {history.isPending && <Loading />}
      {history.data && (history.data.items.length === 0 ? <EmptyState title={t('flow.history.empty')} /> : (
        <ol className="erp-timeline">
          {history.data.items.map((h) => (
            <li key={h.id}>
              <strong>{t(`flow.history.${h.kind}` as 'flow.history.move')}</strong> {nameOf(h.from, locale)}{h.from && h.to ? ' → ' : ''}{nameOf(h.to, locale)} · {when(h.at)}
              {h.reason ? ` · ${h.reason}` : ''}{h.rule ? ` · ${t('flow.history.rule', { metric: t(`flow.metric.${h.rule.metric}` as 'flow.metric.assessment_score'), value: h.rule.value, seen: h.rule.seen })}` : ''}
            </li>
          ))}
        </ol>
      ))}
    </div>
  );
}

function InterviewsPanel({ applicationId, companyId, active }: { applicationId: string; companyId: string; active: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const when = useWhen();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const list = useQuery({ queryKey: [...KEY, 'interviews', applicationId], queryFn: ({ signal }) => flowApi.interviews({ applicationId }, signal) });
  const [scheduling, setScheduling] = useState(false);
  const mutate = useMutation({ mutationFn: (fn: () => Promise<unknown>) => fn(), onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: [...KEY, 'interviews', applicationId] }); } });
  const may = writable && can('hrm.interviews.manage', companyId);
  return (
    <div className="erp-stack">
      {may && active && <div><Button variant="primary" onPress={() => setScheduling(true)}>{t('flow.iv.schedule')}</Button></div>}
      {list.isPending && <Loading />}
      {list.isError && <Failed error={list.error} retry={() => { void list.refetch(); }} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t('flow.iv.empty')} /> : (
        <ul className="erp-board-cards">
          {list.data.items.map((i) => (
            <li key={i.id} className="erp-board-card">
              <strong>{t('flow.iv.round', { round: i.round })}</strong> · {when(i.startsAt)} · {t(`flow.iv.status.${i.status}` as 'flow.iv.status.scheduled')} · {t(`flow.iv.mode.${i.mode}` as 'flow.iv.mode.virtual')}
              {i.rescheduleCount > 0 && ` · ${t('flow.iv.moved', { count: i.rescheduleCount })}`}
              <div>{i.panel.map((p) => `${p.employeeNo ?? ''} (${t(`flow.iv.response.${p.response}` as 'flow.iv.response.pending')})`).join(', ')}</div>
              <div className="erp-careers-actions">
                <CalendarButton id={i.id} />
                {may && i.status === 'scheduled' && <Button variant="quiet" onPress={() => mutate.mutate(() => flowApi.completeInterview(i.id, i.rowVersion))}>{t('flow.iv.complete')}</Button>}
                {may && i.status === 'scheduled' && <RescheduleButton interview={i} onDone={() => queryClient.invalidateQueries({ queryKey: [...KEY, 'interviews', applicationId] })} />}
                {may && i.status === 'scheduled' && <Button variant="quiet" onPress={() => mutate.mutate(() => flowApi.cancelInterview(i.id, t('flow.iv.cancelReason'), i.rowVersion))}>{t('flow.iv.cancel')}</Button>}
              </div>
            </li>
          ))}
        </ul>
      ))}
      {mutate.isError && <Banner tone="danger">{refusal(mutate.error)}</Banner>}
      {scheduling && <ScheduleDialog applicationId={applicationId} companyId={companyId} onClose={() => setScheduling(false)} />}
    </div>
  );
}

function CalendarButton({ id }: { id: string }) {
  const { t } = useText();
  const [error, setError] = useState(false);
  const save = async () => {
    try {
      const blob = await interviewCalendar(id);
      const url = URL.createObjectURL(blob);
      const link = document.createElement('a');
      link.href = url;
      link.download = 'interview.ics';
      link.click();
      URL.revokeObjectURL(url);
    } catch { setError(true); }
  };
  return <><Button variant="quiet" onPress={() => { void save(); }}>{t('flow.iv.calendar')}</Button>{error && <Banner tone="danger">{t('flow.err.other')}</Banner>}</>;
}

function WhenFields({ date, time, endTime, setDate, setTime, setEndTime }: { date: string; time: string; endTime: string; setDate: (v: string) => void; setTime: (v: string) => void; setEndTime: (v: string) => void }) {
  const { t } = useText();
  return (
    <>
      <TextField label={t('flow.iv.date')} help="YYYY-MM-DD" value={date} onChange={setDate} isRequired inputMode="numeric" />
      <TextField label={t('flow.iv.from')} help="HH:MM" value={time} onChange={setTime} isRequired inputMode="numeric" />
      <TextField label={t('flow.iv.to')} help="HH:MM" value={endTime} onChange={setEndTime} isRequired inputMode="numeric" />
    </>
  );
}

function ScheduleDialog({ applicationId, companyId, onClose }: { applicationId: string; companyId: string; onClose: () => void }) {
  const { t } = useText();
  const { timeZone, locale } = useLocaleSettings();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const templates = useQuery({ queryKey: [...KEY, 'templates', companyId], queryFn: ({ signal }) => flowApi.templates(companyId, signal) });
  const [date, setDate] = useState('');
  const [time, setTime] = useState('10:00');
  const [endTime, setEndTime] = useState('11:00');
  const [mode, setMode] = useState('virtual');
  const [link, setLink] = useState('');
  const [place, setPlace] = useState('');
  const [template, setTemplate] = useState('');
  const [panel, setPanel] = useState<Option[]>([]);
  const [picking, setPicking] = useState<Option | null>(null);
  const startsAt = zonedToIso(date, time, timeZone);
  const endsAt = zonedToIso(date, endTime, timeZone);
  const create = useMutation({
    mutationFn: () => flowApi.schedule(applicationId, { startsAt: startsAt ?? '', endsAt: endsAt ?? '', mode, link: link || null, location: place || null, panel: panel.map((p) => p.id), templateId: template || null }),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: [...KEY, 'interviews', applicationId] }); onClose(); },
  });
  return (
    <Dialog title={t('flow.iv.schedule')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={() => <Button variant="primary" isPending={create.isPending} isDisabled={!startsAt || !endsAt || panel.length === 0} onPress={() => create.mutate()}>{t('flow.save')}</Button>}>
      <div className="erp-stack">
        <WhenFields date={date} time={time} endTime={endTime} setDate={setDate} setTime={setTime} setEndTime={setEndTime} />
        <SelectField label={t('flow.iv.mode')} options={['virtual', 'in_person'].map((m): Option => ({ id: m, label: t(`flow.iv.mode.${m}` as 'flow.iv.mode.virtual') }))} value={mode} onChange={setMode} />
        {mode === 'virtual' ? <TextField label={t('flow.iv.link')} value={link} onChange={setLink} maxLength={500} /> : <TextField label={t('flow.iv.place')} value={place} onChange={setPlace} maxLength={200} />}
        <SelectField label={t('flow.iv.template')} options={(templates.data?.items ?? []).map((x): Option => ({ id: x.id, label: nameOf(x.name, locale) || x.code }))} value={template} onChange={setTemplate} placeholder={t('flow.iv.noTemplate')} />
        <EmployeePicker label={t('flow.iv.addPanel')} mode="employment" value={picking} onChange={(o) => { if (o && !panel.some((p) => p.id === o.id)) setPanel([...panel, o]); setPicking(null); }} />
        <ul>{panel.map((p) => <li key={p.id}>{p.label}<Button variant="quiet" onPress={() => setPanel(panel.filter((x) => x.id !== p.id))}>{t('flow.remove')}</Button></li>)}</ul>
        <Availability applicationId={applicationId} panel={panel} from={startsAt} to={endsAt} />
        {create.isError && <Banner tone="danger">{refusal(create.error)}</Banner>}
      </div>
    </Dialog>
  );
}

function RescheduleButton({ interview, onDone }: { interview: Interview; onDone: () => Promise<unknown> }) {
  const { t } = useText();
  const { timeZone } = useLocaleSettings();
  const refusal = useRefusal();
  const [isOpen, setOpen] = useState(false);
  const [date, setDate] = useState('');
  const [time, setTime] = useState('10:00');
  const [endTime, setEndTime] = useState('11:00');
  const [reason, setReason] = useState('');
  const startsAt = zonedToIso(date, time, timeZone);
  const endsAt = zonedToIso(date, endTime, timeZone);
  const go = useMutation({
    mutationFn: () => flowApi.reschedule(interview.id, { startsAt: startsAt ?? '', endsAt: endsAt ?? '', mode: interview.mode, link: interview.link, location: interview.location, reason, rowVersion: interview.rowVersion }),
    onSuccess: async () => { setOpen(false); await onDone(); },
  });
  return (
    <>
      <Button variant="quiet" onPress={() => setOpen(true)}>{t('flow.iv.reschedule')}</Button>
      <Dialog title={t('flow.iv.reschedule')} isOpen={isOpen} onOpenChange={setOpen}
        actions={() => <Button variant="primary" isPending={go.isPending} isDisabled={!startsAt || !endsAt || !reason.trim()} onPress={() => go.mutate()}>{t('flow.save')}</Button>}>
        <div className="erp-stack">
          <WhenFields date={date} time={time} endTime={endTime} setDate={setDate} setTime={setTime} setEndTime={setEndTime} />
          <TextAreaField label={t('flow.iv.moveReason')} isRequired value={reason} onChange={setReason} maxLength={500} />
          {go.isError && <Banner tone="danger">{refusal(go.error)}</Banner>}
        </div>
      </Dialog>
    </>
  );
}

function ScoresPanel({ applicationId }: { applicationId: string }) {
  const { t } = useText();
  const summary = useQuery({ queryKey: [...KEY, 'summary', applicationId], queryFn: ({ signal }) => flowApi.summary(applicationId, signal), retry: false });
  if (summary.isPending) return <Loading />;
  if (summary.isError) {
    const blind = summary.error instanceof ApiProblem && summary.error.key === 'errors.hrm.scorecard.blind_hidden';
    return blind ? <Banner tone="info">{t('flow.score.blind')}</Banner> : <Failed error={summary.error} retry={() => { void summary.refetch(); }} />;
  }
  const s = summary.data;
  return (
    <div className="erp-stack">
      <dl className="erp-careers-grid">
        <div><dt>{t('flow.compare.count')}</dt><dd>{s.aggregate.count}</dd></div>
        <div><dt>{t('flow.compare.average')}</dt><dd>{s.aggregate.average ?? '–'}</dd></div>
        <div><dt>{t('flow.compare.spread')}</dt><dd>{s.aggregate.spread ?? '–'}</dd></div>
        <div><dt>{t('flow.score.outstanding')}</dt><dd>{s.outstanding}</dd></div>
      </dl>
      <Banner tone="info">{t('flow.score.advice')}</Banner>
      {s.items.length === 0 ? <EmptyState title={t('flow.score.empty')} /> : (
        <ul className="erp-board-cards">
          {s.items.map((i) => (
            <li key={i.id} className="erp-board-card">
              <strong>{i.employeeNo}</strong> · {t(`flow.rec.${i.recommendation}` as 'flow.rec.yes')} · {i.overall}
              <div>{i.ratings.map((r) => `${r.competency}: ${r.rating}`).join(' · ')}</div>
              {i.comment && <p>{i.comment}</p>}
            </li>
          ))}
        </ul>
      )}
    </div>
  );
}

function AssessmentsPanel({ applicationId, onChanged }: { applicationId: string; onChanged: () => Promise<void> }) {
  const { t } = useText();
  const { writable } = useShell();
  const when = useWhen();
  const refusal = useRefusal();
  const list = useQuery({ queryKey: [...KEY, 'assessments', applicationId], queryFn: ({ signal }) => flowApi.assessments(applicationId, signal) });
  const [kind, setKind] = useState('');
  const [provider, setProvider] = useState('');
  const [score, setScore] = useState('');
  const [max, setMax] = useState('');
  const [summary, setSummary] = useState('');
  const add = useMutation({
    mutationFn: () => flowApi.addAssessment(applicationId, { kind, provider: provider || undefined, score: score ? Number(score) : null, maxScore: max ? Number(max) : null, summary: summary || undefined }),
    onSuccess: async () => { setKind(''); setScore(''); setMax(''); setSummary(''); await list.refetch(); await onChanged(); },
  });
  return (
    <div className="erp-stack">
      {list.isPending && <Loading />}
      {list.isError && <Failed error={list.error} retry={() => { void list.refetch(); }} />}
      {list.data && (list.data.items.length === 0 ? <EmptyState title={t('flow.as.empty')} /> : (
        <ul className="erp-board-cards">
          {list.data.items.map((a) => (
            <li key={a.id} className="erp-board-card"><strong>{a.kind}</strong> · {a.provider ?? ''} · {a.score !== null ? `${a.score} / ${a.maxScore ?? ''}` : '–'} · {t(`flow.as.source.${a.source}` as 'flow.as.source.typed')} · {when(a.receivedAt)}{a.summary ? ` · ${a.summary}` : ''}</li>
          ))}
        </ul>
      ))}
      {writable && (
        <div className="erp-stack">
          <TextField label={t('flow.as.kind')} isRequired value={kind} onChange={setKind} maxLength={40} />
          <TextField label={t('flow.as.provider')} value={provider} onChange={setProvider} maxLength={100} />
          <TextField label={t('flow.as.score')} inputMode="numeric" value={score} onChange={setScore} />
          <TextField label={t('flow.as.max')} inputMode="numeric" value={max} onChange={setMax} error={wholeNumber(max) === null ? t('flow.err.scale') : null} />
          <TextAreaField label={t('flow.as.summary')} value={summary} onChange={setSummary} maxLength={2000} />
          <div><Button variant="primary" isPending={add.isPending} isDisabled={!kind.trim()} onPress={() => add.mutate()}>{t('flow.as.add')}</Button></div>
          {add.isError && <Banner tone="danger">{refusal(add.error)}</Banner>}
        </div>
      )}
    </div>
  );
}

function ChecksPanel({ applicationId }: { applicationId: string }) {
  const { t } = useText();
  const { writable } = useShell();
  const refusal = useRefusal();
  const when = useWhen();
  const checks = useQuery({ queryKey: [...KEY, 'checks', applicationId], queryFn: ({ signal }) => flowApi.checks(applicationId, signal), retry: false });
  const [note, setNote] = useState('');
  const [name, setName] = useState('');
  const [relation, setRelation] = useState('');
  const [email, setEmail] = useState('');
  const [kind, setKind] = useState('reference');
  const [shown, setShown] = useState<Record<string, string>>({});
  const consent = useMutation({ mutationFn: (action: 'given' | 'withdrawn') => flowApi.recordConsent(applicationId, action, note), onSuccess: async () => { setNote(''); await checks.refetch(); } });
  const create = useMutation({ mutationFn: () => flowApi.createCheck(applicationId, { kind, contact: { name, relationship: relation || undefined, email: email || undefined } }), onSuccess: async () => { setName(''); await checks.refetch(); } });
  const update = useMutation({ mutationFn: (v: { id: string; status: string; result?: string; rowVersion: number }) => flowApi.updateCheck(v.id, { status: v.status, ...(v.result ? { result: v.result } : {}), rowVersion: v.rowVersion }), onSuccess: async () => { await checks.refetch(); } });
  const reveal = useMutation({ mutationFn: (id: string) => flowApi.revealContact(id), onSuccess: (r, id) => { const c = r.contact; setShown((s) => ({ ...s, [id]: c ? [c.name, c.relationship, c.email, c.phone].filter(Boolean).join(' · ') : '' })); } });
  if (checks.isPending) return <Loading />;
  if (checks.isError) return <Failed error={checks.error} retry={() => { void checks.refetch(); }} />;
  const c = checks.data;
  const consented = c.consent?.action === 'given';
  return (
    <div className="erp-stack">
      <Banner tone={consented ? 'success' : 'warning'}>{consented ? t('flow.ck.consented', { when: when(c.consent?.givenAt) }) : t('flow.ck.needConsent')}</Banner>
      {writable && (
        <div className="erp-stack">
          <TextAreaField label={t('flow.ck.note')} value={note} onChange={setNote} maxLength={500} />
          <div className="erp-careers-actions">
            <Button isDisabled={!note.trim()} isPending={consent.isPending} onPress={() => consent.mutate('given')}>{t('flow.ck.record')}</Button>
            <Button variant="quiet" isDisabled={!note.trim()} isPending={consent.isPending} onPress={() => consent.mutate('withdrawn')}>{t('flow.ck.withdraw')}</Button>
          </div>
          {consent.isError && <Banner tone="danger">{refusal(consent.error)}</Banner>}
          <SelectField label={t('flow.ck.kind')} options={['reference', 'background'].map((k): Option => ({ id: k, label: t(`flow.ck.kind.${k}` as 'flow.ck.kind.reference') }))} value={kind} onChange={setKind} />
          <TextField label={t('flow.ck.name')} isRequired value={name} onChange={setName} maxLength={100} />
          <TextField label={t('flow.ck.relationship')} value={relation} onChange={setRelation} maxLength={100} />
          <TextField label={t('flow.ck.email')} value={email} onChange={setEmail} maxLength={320} />
          <div><Button variant="primary" isDisabled={!name.trim()} isPending={create.isPending} onPress={() => create.mutate()}>{t('flow.ck.request')}</Button></div>
          {create.isError && <Banner tone="danger">{refusal(create.error)}</Banner>}
        </div>
      )}
      {c.items.length === 0 ? <EmptyState title={t('flow.ck.empty')} /> : (
        <ul className="erp-board-cards">
          {c.items.map((x) => (
            <li key={x.id} className="erp-board-card">
              <strong>{t(`flow.ck.kind.${x.kind}` as 'flow.ck.kind.reference')}</strong> · {t(`flow.ck.status.${x.status}` as 'flow.ck.status.requested')} · {when(x.requestedAt)}
              {x.resultSummary && <p>{x.resultSummary}</p>}
              {shown[x.id] && <p>{shown[x.id]}</p>}
              <div className="erp-careers-actions">
                <Button variant="quiet" onPress={() => reveal.mutate(x.id)}>{t('flow.ck.reveal')}</Button>
                {writable && x.status === 'requested' && <Button variant="quiet" onPress={() => update.mutate({ id: x.id, status: 'in_progress', rowVersion: x.rowVersion })}>{t('flow.ck.start')}</Button>}
                {writable && (x.status === 'requested' || x.status === 'in_progress') && <CompleteCheck check={x} onSave={(result) => update.mutate({ id: x.id, status: 'completed', result, rowVersion: x.rowVersion })} />}
              </div>
            </li>
          ))}
        </ul>
      )}
      {(update.isError || reveal.isError) && <Banner tone="danger">{refusal(update.error ?? reveal.error)}</Banner>}
    </div>
  );
}

function CompleteCheck({ check, onSave }: { check: { id: string }; onSave: (result: string) => void }) {
  const { t } = useText();
  const [isOpen, setOpen] = useState(false);
  const [result, setResult] = useState('');
  return (
    <>
      <Button variant="quiet" onPress={() => setOpen(true)}>{t('flow.ck.complete')}</Button>
      <Dialog title={t('flow.ck.complete')} isOpen={isOpen} onOpenChange={setOpen} actions={() => <Button variant="primary" isDisabled={!result.trim()} onPress={() => { onSave(result); setOpen(false); }}>{t('flow.save')}</Button>}>
        <TextAreaField key={check.id} label={t('flow.ck.result')} isRequired value={result} onChange={setResult} maxLength={4000} />
      </Dialog>
    </>
  );
}

function ProfilePanel({ applicationId, candidateId, rowVersion, onChanged }: { applicationId: string; candidateId: string; rowVersion: number; onChanged: () => Promise<void> }) {
  const { t } = useText();
  const { writable, can } = useShell();
  const refusal = useRefusal();
  const [taken, setTaken] = useState<string[]>([]);
  const [target, setTarget] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const parse = useMutation({ mutationFn: () => flowApi.parse(applicationId) });
  const confirm = useMutation({ mutationFn: () => flowApi.confirmParsed(applicationId, taken, rowVersion), onSuccess: async () => { setTaken([]); await onChanged(); } });
  const dupes = useQuery({ queryKey: [...KEY, 'duplicates', candidateId], queryFn: ({ signal }) => flowApi.duplicates(candidateId, signal), retry: false });
  const preview = useQuery({ queryKey: [...KEY, 'merge-preview', candidateId, target], queryFn: () => flowApi.mergePreview(candidateId, target ?? ''), enabled: !!target, retry: false });
  const merge = useMutation({ mutationFn: () => flowApi.requestMerge(candidateId, target ?? '', reason), onSuccess: () => { setTarget(null); setReason(''); } });
  const fields = parse.data?.fields ?? [];
  return (
    <div className="erp-stack">
      <h3>{t('flow.pr.suggestions')}</h3>
      {writable && <div><Button isPending={parse.isPending} onPress={() => parse.mutate()}>{t('flow.pr.read')}</Button></div>}
      {parse.isError && <Banner tone="danger">{refusal(parse.error)}</Banner>}
      {parse.data && (!parse.data.textFound ? <Banner tone="info">{t('flow.pr.noText')}</Banner> : (
        <ul>
          {fields.map((f) => (
            <li key={f.field}>
              <CheckboxField label={`${t(`flow.pr.field.${f.field}` as 'flow.pr.field.skills')}: ${f.field === 'nationalId' ? `${f.kind ?? ''} …${f.last4 ?? ''}` : (f.values ?? []).join(', ')}`}
                isDisabled={f.status !== 'suggested' || !['phone', 'nationalId', 'education', 'experience', 'skills'].includes(f.field)} isSelected={taken.includes(f.field)}
                onChange={(on) => setTaken(on ? [...taken, f.field] : taken.filter((x) => x !== f.field))} />
            </li>
          ))}
        </ul>
      ))}
      {taken.length > 0 && <div><Button variant="primary" isPending={confirm.isPending} onPress={() => confirm.mutate()}>{t('flow.pr.confirm')}</Button></div>}
      {confirm.isError && <Banner tone="danger">{refusal(confirm.error)}</Banner>}
      <h3>{t('flow.pr.duplicates')}</h3>
      {dupes.isPending && <Loading />}
      {dupes.data && (dupes.data.items.length === 0 ? <EmptyState title={t('flow.pr.noDuplicates')} /> : (
        <ul className="erp-board-cards">
          {dupes.data.items.map((d) => (
            <li key={d.candidateId} className="erp-board-card">
              {d.candidate ? `${d.candidate.firstName ?? ''} ${d.candidate.lastName ?? ''}`.trim() || t('flow.board.hidden') : t('flow.board.hidden')} · {d.reasons.map((r) => t(`flow.pr.reason.${r}` as 'flow.pr.reason.phone')).join(', ')}
              {can('hrm.candidates.merge') && <Button variant="quiet" onPress={() => setTarget(d.candidateId)}>{t('flow.pr.mergeInto')}</Button>}
            </li>
          ))}
        </ul>
      ))}
      {target && (
        <div className="erp-stack">
          {preview.isError && <Banner tone="danger">{refusal(preview.error)}</Banner>}
          {preview.data && <Banner tone="info">{t('flow.pr.preview', { moves: preview.data.applicationsToMove, consents: preview.data.consentsKept })}</Banner>}
          <TextAreaField label={t('flow.pr.mergeReason')} isRequired value={reason} onChange={setReason} maxLength={500} />
          <div><Button variant="primary" isDisabled={!reason.trim() || !preview.data} isPending={merge.isPending} onPress={() => merge.mutate()}>{t('flow.pr.mergeAsk')}</Button></div>
          {merge.isError && <Banner tone="danger">{refusal(merge.error)}</Banner>}
          {merge.isSuccess && <Banner tone="success">{t('flow.pr.mergeHeld')}</Banner>}
        </div>
      )}
    </div>
  );
}

// ------------------------------------------------------------------ interviews of the company

export function InterviewsTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const when = useWhen();
  const from = useMemo(() => new Date().toISOString(), []);
  const list = useQuery({ queryKey: [...KEY, 'calendar', companyId], queryFn: ({ signal }) => flowApi.interviews({ from }, signal) });
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failed error={list.error} retry={() => { void list.refetch(); }} />;
  if (list.data.items.length === 0) return <EmptyState title={t('flow.cal.empty')} />;
  return (
    <ScrollRegion label={t('flow.cal.table')}>
      <table className="erp-table erp-run-table">
        <caption className="erp-visually-hidden">{t('flow.cal.table')}</caption>
        <thead><tr><th scope="col">{t('flow.cal.when')}</th><th scope="col">{t('flow.cal.posting')}</th><th scope="col">{t('flow.iv.mode')}</th><th scope="col">{t('flow.app.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('flow.actions')}</span></th></tr></thead>
        <tbody>
          {list.data.items.map((i) => (
            <tr key={i.id}>
              <td>{when(i.startsAt)}</td><td>{i.postingTitle}</td><td>{t(`flow.iv.mode.${i.mode}` as 'flow.iv.mode.virtual')}</td><td>{t(`flow.iv.status.${i.status}` as 'flow.iv.status.scheduled')}</td>
              <td><CalendarButton id={i.id} /></td>
            </tr>
          ))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

// ------------------------------------------------------------------ set-up: pipelines and scorecard templates

export function SetupTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can } = useShell();
  const tabs = [
    can('hrm.pipelines.read', companyId) && { id: 'pipelines', title: t('flow.setup.pipelines'), content: <Pipelines companyId={companyId} /> },
    can('hrm.scorecard_templates.read', companyId) && { id: 'templates', title: t('flow.setup.templates'), content: <Templates companyId={companyId} /> },
  ].filter((x): x is { id: string; title: string; content: ReactElement } => !!x);
  return <Tabs label={t('flow.setup.tabs')} tabs={tabs} />;
}

/** The list with the stage at <paramref name="i"/> moved one place up. */
function swapUp<T>(list: T[], i: number): T[] {
  const copy = [...list];
  const [item] = copy.splice(i, 1);
  if (item !== undefined) copy.splice(i - 1, 0, item);
  return copy;
}

const blankStage = (n: number): StageIn => ({ code: `stage${n}`, name: { en: '' }, requiredActions: [], notifyCandidate: false });

function Pipelines({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const list = useQuery({ queryKey: [...KEY, 'pipelines', companyId], queryFn: ({ signal }) => flowApi.pipelines(companyId, signal) });
  const [editing, setEditing] = useState<Pipeline | 'new' | null>(null);
  const [archiving, setArchiving] = useState<Pipeline | null>(null);
  const client = useQueryClient();
  const refusal = useRefusal();
  const archive = useMutation({
    mutationFn: (p: Pipeline) => flowApi.archivePipeline(p.id, p.rowVersion),
    onSuccess: async () => { setArchiving(null); await client.invalidateQueries({ queryKey: [...KEY, 'pipelines', companyId] }); },
  });
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failed error={list.error} retry={() => { void list.refetch(); }} />;
  const may = writable && can('hrm.pipelines.manage', companyId);
  return (
    <div className="erp-stack">
      {may && <div><Button variant="primary" onPress={() => setEditing('new')}>{t('flow.pl.new')}</Button></div>}
      {list.data.items.length === 0 ? <EmptyState title={t('flow.pl.empty')} /> : (
        <ul className="erp-board-cards">
          {list.data.items.map((p) => (
            <li key={p.id} className="erp-board-card">
              <strong>{nameOf(p.name, locale)}</strong> ({p.code}){p.isDefault ? ` · ${t('flow.pl.default')}` : ''}{p.autoRejectEnabled ? ` · ${t('flow.pl.autoOn')}` : ''}{p.blindScoring ? ` · ${t('flow.pl.blind')}` : ''}
              <div>{p.stages.filter((s) => s.active).map((s) => nameOf(s.name, locale)).join(' → ')}</div>
              {may && <><Button variant="quiet" aria-label={t('flow.pl.editNamed', { name: nameOf(p.name, locale) })} onPress={() => setEditing(p)}>{t('flow.edit')}</Button>
                <Button variant="quiet" aria-label={t('flow.pl.archiveNamed', { name: nameOf(p.name, locale) })} onPress={() => { archive.reset(); setArchiving(p); }}>{t('flow.pl.archive')}</Button></>}
            </li>
          ))}
        </ul>
      )}
      {archiving && (
        <Dialog title={t('flow.pl.archiveNamed', { name: nameOf(archiving.name, locale) })} isOpen onOpenChange={(o) => { if (!o) setArchiving(null); }}
          actions={() => <Button variant="danger" isPending={archive.isPending} onPress={() => archive.mutate(archiving)}>{t('flow.pl.archive')}</Button>}>
          <p>{t('flow.pl.archiveHelp')}</p>
          {archive.isError && <Banner tone="danger">{refusal(archive.error)}</Banner>}
        </Dialog>
      )}
      {editing && <PipelineDialog companyId={companyId} pipeline={editing === 'new' ? null : editing} onClose={() => setEditing(null)} />}
    </div>
  );
}

function PipelineDialog({ companyId, pipeline, onClose }: { companyId: string; pipeline: Pipeline | null; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [code, setCode] = useState(pipeline?.code ?? '');
  const [name, setName] = useState(pipeline?.name.en ?? '');
  const [nameUr, setNameUr] = useState(pipeline?.name.ur ?? '');
  const [isDefault, setDefault] = useState(pipeline?.isDefault ?? false);
  const [auto, setAuto] = useState(pipeline?.autoRejectEnabled ?? false);
  const [blind, setBlind] = useState(pipeline?.blindScoring ?? false);
  const [stages, setStages] = useState<StageIn[]>(pipeline ? pipeline.stages.filter((s) => s.active).map((s) => ({ id: s.id, code: s.code, name: s.name, ownerRole: s.ownerRole, requiredActions: s.requiredActions, autoReject: s.autoReject, notifyCandidate: s.notifyCandidate, message: s.message })) : [blankStage(1)]);
  const patch = (i: number, p: Partial<StageIn>) => setStages(stages.map((s, n) => (n === i ? { ...s, ...p } : s)));
  const save = useMutation({
    mutationFn: () => {
      const body = { name: { en: name, ...(nameUr ? { ur: nameUr } : {}) }, isDefault, autoRejectEnabled: auto, blindScoring: blind, stages };
      return pipeline ? flowApi.updatePipeline(pipeline.id, { ...body, rowVersion: pipeline.rowVersion }) : flowApi.createPipeline({ ...body, companyId, code });
    },
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: [...KEY, 'pipelines', companyId] }); onClose(); },
  });
  return (
    <Dialog title={t('flow.pl.edit')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer actions={() => <Button variant="primary" isPending={save.isPending} isDisabled={!name.trim() || (!pipeline && !code.trim())} onPress={() => save.mutate()}>{t('flow.save')}</Button>}>
      <div className="erp-stack">
        {!pipeline && <TextField label={t('flow.pl.code')} isRequired value={code} onChange={setCode} maxLength={40} />}
        <TextField label={t('flow.pl.name')} isRequired value={name} onChange={setName} maxLength={100} />
        <TextField label={t('flow.pl.nameUr')} value={nameUr} onChange={setNameUr} maxLength={100} />
        <CheckboxField label={t('flow.pl.default')} isSelected={isDefault} onChange={setDefault} />
        <CheckboxField label={t('flow.pl.autoLabel')} isSelected={auto} onChange={setAuto} />
        <CheckboxField label={t('flow.pl.blindLabel')} isSelected={blind} onChange={setBlind} />
        <h3>{t('flow.pl.stages')}</h3>
        {stages.map((s, i) => (
          <fieldset key={s.id ?? i} className="erp-board-card">
            <legend>{t('flow.pl.stage', { n: i + 1 })}</legend>
            <TextField label={t('flow.pl.code')} isRequired value={s.code} onChange={(v) => patch(i, { code: v })} maxLength={40} />
            <TextField label={t('flow.pl.name')} isRequired value={s.name.en ?? ''} onChange={(v) => patch(i, { name: { ...s.name, en: v } })} maxLength={100} />
            <TextField label={t('flow.pl.nameUr')} value={s.name.ur ?? ''} onChange={(v) => patch(i, { name: { ...s.name, ur: v } })} maxLength={100} />
            <TextField label={t('flow.pl.owner')} value={s.ownerRole ?? ''} onChange={(v) => patch(i, { ownerRole: v || null })} maxLength={60} />
            {STAGE_ACTIONS.map((a) => (
              <CheckboxField key={a} label={t(`flow.action.${a}` as 'flow.action.review_resolved')} isSelected={s.requiredActions?.includes(a) ?? false}
                onChange={(on) => patch(i, { requiredActions: on ? [...(s.requiredActions ?? []), a] : (s.requiredActions ?? []).filter((x) => x !== a) })} />
            ))}
            <CheckboxField label={t('flow.pl.notify')} isSelected={s.notifyCandidate ?? false} onChange={(on) => patch(i, { notifyCandidate: on })} />
            {s.notifyCandidate && <TextField label={t('flow.pl.message')} value={s.message?.en ?? ''} onChange={(v) => patch(i, { message: v ? { ...(s.message ?? {}), en: v } : null })} maxLength={100} />}
            <AutoRejectFields stage={s} onChange={(autoReject) => patch(i, { autoReject })} />
            <div className="erp-careers-actions">
              {i > 0 && <Button variant="quiet" onPress={() => setStages(swapUp(stages, i))}>{t('flow.pl.up')}</Button>}
              {stages.length > 1 && <Button variant="quiet" onPress={() => setStages(stages.filter((_, n) => n !== i))}>{t('flow.remove')}</Button>}
            </div>
          </fieldset>
        ))}
        <div><Button variant="quiet" onPress={() => setStages([...stages, blankStage(stages.length + 1)])}>{t('flow.pl.addStage')}</Button></div>
        {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
      </div>
    </Dialog>
  );
}

function AutoRejectFields({ stage, onChange }: { stage: StageIn; onChange: (rule: StageIn['autoReject']) => void }) {
  const { t } = useText();
  const rule = stage.autoReject;
  return (
    <div className="erp-stack">
      <CheckboxField label={t('flow.pl.rule')} isSelected={!!rule} onChange={(on) => onChange(on ? { metric: 'assessment_score', op: 'lt', value: 0.5 } : null)} />
      {rule && (
        <>
          <SelectField label={t('flow.pl.metric')} options={['assessment_score', 'scorecard_average'].map((m): Option => ({ id: m, label: t(`flow.metric.${m}` as 'flow.metric.assessment_score') }))} value={rule.metric} onChange={(m) => onChange({ ...rule, metric: m as typeof rule.metric })} />
          <TextField label={t('flow.pl.limit')} inputMode="numeric" value={String(rule.value)} onChange={(v) => onChange({ ...rule, value: Number(v) || 0 })} />
          <TextField label={t('flow.pl.ruleReason')} value={rule.reasonCode ?? ''} onChange={(v) => onChange({ ...rule, ...(v ? { reasonCode: v } : {}) })} maxLength={40} />
        </>
      )}
    </div>
  );
}

function Templates({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const list = useQuery({ queryKey: [...KEY, 'templates', companyId], queryFn: ({ signal }) => flowApi.templates(companyId, signal) });
  const [creating, setCreating] = useState(false);
  const [changing, setChanging] = useState<Template | null>(null);
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failed error={list.error} retry={() => { void list.refetch(); }} />;
  const mayChange = writable && can('hrm.scorecard_templates.manage', companyId);
  return (
    <div className="erp-stack">
      {mayChange && <div><Button variant="primary" onPress={() => setCreating(true)}>{t('flow.tp.new')}</Button></div>}
      {list.data.items.length === 0 ? <EmptyState title={t('flow.tp.empty')} /> : (
        <ul className="erp-board-cards">
          {list.data.items.map((x: Template) => (
            <li key={x.id} className="erp-board-card"><strong>{nameOf(x.name, locale)}</strong> ({x.code}) · {x.scaleMin}–{x.scaleMax}<div>{x.competencies.map((c) => `${nameOf(c.label, locale)} ×${c.weight}`).join(' · ')}</div>
              {mayChange && <Button variant="quiet" aria-label={t('flow.tp.changeNamed', { name: nameOf(x.name, locale) })} onPress={() => setChanging(x)}>{t('flow.edit')}</Button>}</li>
          ))}
        </ul>
      )}
      {creating && <TemplateDialog companyId={companyId} onClose={() => setCreating(false)} />}
      {changing && <TemplateDialog companyId={companyId} template={changing} onClose={() => setChanging(null)} />}
    </div>
  );
}

/** A weight is a positive plain number; "1,5" has two readings and is not one. */
const isWeight = (typed: string) => Number(decimalText(typed) ?? 0) > 0;

function TemplateDialog({ companyId, template, onClose }: { companyId: string; template?: Template; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const [code, setCode] = useState(template?.code ?? '');
  const [name, setName] = useState(template?.name.en ?? '');
  const [min, setMin] = useState(String(template?.scaleMin ?? 1));
  const [max, setMax] = useState(String(template?.scaleMax ?? 5));
  const [rows, setRows] = useState<{ code: string; label: string; weight: string }[]>(template ? template.competencies.map((c) => ({ code: c.code, label: c.label.en ?? '', weight: String(c.weight) })) : [{ code: '', label: '', weight: '1' }]);
  const save = useMutation({
    mutationFn: () => {
      // What the dialog does not show (another language of a name or a label) is sent back as it was.
      const competencies = rows.map((r) => ({ code: r.code, weight: Number(decimalText(r.weight)), label: { ...template?.competencies.find((c) => c.code === r.code)?.label, en: r.label } }));
      const scale = { scaleMin: wholeNumber(min, 0) ?? 0, scaleMax: wholeNumber(max) ?? 0 };
      return template ? flowApi.updateTemplate(template.id, { name: { ...template.name, en: name }, ...scale, competencies, rowVersion: template.rowVersion }) : flowApi.createTemplate({ companyId, code, name: { en: name }, ...scale, competencies });
    },
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: [...KEY, 'templates', companyId] }); onClose(); },
  });
  const patch = (i: number, p: Partial<(typeof rows)[number]>) => setRows(rows.map((r, n) => (n === i ? { ...r, ...p } : r)));
  return (
    <Dialog title={template ? t('flow.tp.change') : t('flow.tp.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer actions={() => <Button variant="primary" isPending={save.isPending} isDisabled={!code.trim() || !name.trim() || wholeNumber(min, 0) === null || wholeNumber(max) === null || rows.some((r) => !r.code.trim() || !r.label.trim() || !isWeight(r.weight))} onPress={() => save.mutate()}>{t('flow.save')}</Button>}>
      <div className="erp-stack">
        {!template && <TextField label={t('flow.pl.code')} isRequired value={code} onChange={setCode} maxLength={40} />}
        <TextField label={t('flow.pl.name')} isRequired value={name} onChange={setName} maxLength={100} />
        <TextField label={t('flow.tp.min')} inputMode="numeric" value={min} onChange={setMin} error={wholeNumber(min, 0) === null ? t('flow.err.scale') : null} />
        <TextField label={t('flow.tp.max')} inputMode="numeric" value={max} onChange={setMax} />
        {rows.map((r, i) => (
          <fieldset key={i} className="erp-board-card">
            <legend>{t('flow.tp.competency', { n: i + 1 })}</legend>
            <TextField label={t('flow.pl.code')} isRequired value={r.code} onChange={(v) => patch(i, { code: v })} maxLength={40} />
            <TextField label={t('flow.tp.label')} isRequired value={r.label} onChange={(v) => patch(i, { label: v })} maxLength={100} />
            <TextField label={t('flow.tp.weight')} inputMode="numeric" value={r.weight} onChange={(v) => patch(i, { weight: v })} error={isWeight(r.weight) ? null : t('flow.err.weight')} />
            {rows.length > 1 && <Button variant="quiet" onPress={() => setRows(rows.filter((_, n) => n !== i))}>{t('flow.remove')}</Button>}
          </fieldset>
        ))}
        <div><Button variant="quiet" onPress={() => setRows([...rows, { code: '', label: '', weight: '1' }])}>{t('flow.tp.add')}</Button></div>
        {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
      </div>
    </Dialog>
  );
}
