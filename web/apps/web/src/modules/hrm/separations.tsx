// "Separations" (slice S1.25b Build items 5 to 7; FR-HRM-ONB-03, -06, -13, -14, FR-XM-29): `/people/separations` lists the resignations and other exits in the caller's scope (status, kind, employee number,
// pages) and lets HR record an exit; `/people/separations/:id` is the detail (separation-detail.tsx). The server decides scope and hides the rehire fields from everybody but HR.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, Route, Routes } from 'react-router';
import { parseDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { policiesApi } from '../../api/policies';
import { SEPARATION_STATUSES, separationsApi } from '../../api/separations';
import { useShell } from '../../shell/context';
import { textIn } from './checklists-model';
import { NOTE_MAX, STATUS_TONE, checkRecord, pagesOf, type RecordDraft } from './separations-model';
import { Pager, useCatalogue, useDay, useGeneral, useLang, useRefusal } from './separations-parts';
import SeparationDetailScreen from './separation-detail';
import './separations-messages';

export const LIST_KEY = ['hrm', 'separations'] as const;
const PAGE_SIZE = 25;

export default function SeparationsScreen() {
  return (
    <Routes>
      <Route index element={<SeparationList />} />
      <Route path=":id" element={<SeparationDetailScreen />} />
    </Routes>
  );
}

function SeparationList() {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const navigate = useNavigate();
  const day = useDay();
  useDocumentTitle(t('sep.list.title'));
  const [status, setStatus] = useState('all');
  const [kind, setKind] = useState('all');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(1);
  const [recording, setRecording] = useState(false);
  const allowed = can('hrm.separations.read');
  const list = useQuery({
    queryKey: [...LIST_KEY, 'list', status, kind, search.trim(), page],
    queryFn: ({ signal }) => separationsApi.list({ ...(status !== 'all' ? { status } : {}), ...(kind !== 'all' ? { kind } : {}), ...(search.trim() ? { search: search.trim() } : {}), page, pageSize: PAGE_SIZE }, signal),
    enabled: allowed,
  });
  if (!allowed) return <div className="erp-page"><PageHeader title={t('sep.list.title')} /><EmptyState title={t('sep.denied')} /></div>;
  const items = list.data?.items ?? [];
  const reset = <T,>(set: (v: T) => void) => (v: T) => { set(v); setPage(1); };
  const kinds = ['resignation', 'termination', 'end_of_contract', 'retirement', 'death', 'absconding', 'other'];
  return (
    <div className="erp-page">
      <PageHeader title={t('sep.list.title')} description={t('sep.list.description')}
        actions={can('hrm.separations.record') ? <Button variant="primary" isDisabled={!writable} onPress={() => setRecording(true)}>{t('sep.list.record')}</Button> : undefined} />
      <div className="erp-stack">
        <div className="erp-row erp-wrap">
          <SelectField label={t('sep.list.filter.status')} options={[{ id: 'all', label: t('sep.list.filter.status.all') }, ...SEPARATION_STATUSES.map((s) => ({ id: s, label: t(`sep.status.${s}` as MessageKey) }))]} value={status} onChange={reset(setStatus)} />
          <SelectField label={t('sep.list.filter.kind')} options={[{ id: 'all', label: t('sep.list.filter.kind.all') }, ...kinds.map((k) => ({ id: k, label: t(`sep.kind.${k}` as MessageKey) }))]} value={kind} onChange={reset(setKind)} />
          <TextField label={t('sep.list.filter.search')} value={search} onChange={reset(setSearch)} />
        </div>
        {list.isPending && <Skeleton />}
        {list.isError && <ErrorPanel title={t('sep.loadError')} message={refusal(list.error)} />}
        {list.data && (items.length === 0 ? <EmptyState title={t('sep.list.empty')}>{t('sep.list.empty.body')}</EmptyState> : (
          <>
            <ScrollRegion label={t('sep.list.region')}>
              <table className="erp-table erp-pos-table">
                <thead><tr>
                  <th scope="col">{t('sep.list.col.employee')}</th><th scope="col">{t('sep.list.col.name')}</th><th scope="col">{t('sep.list.col.kind')}</th><th scope="col">{t('sep.list.col.status')}</th>
                  <th scope="col">{t('sep.list.col.submitted')}</th><th scope="col">{t('sep.list.col.lastDay')}</th><th scope="col">{t('sep.list.col.actions')}</th>
                </tr></thead>
                <tbody>{items.map((s) => (
                  <tr key={s.id}>
                    <td><bdi>{s.employeeNo}</bdi></td>
                    <td><bdi>{s.employeeName ?? ''}</bdi></td>
                    <td>{t(`sep.kind.${s.kind}` as MessageKey)}</td>
                    <td><StatusChip status={STATUS_TONE[s.status]} label={t(`sep.status.${s.status}` as MessageKey)} /></td>
                    <td>{day(s.submittedOn)}</td>
                    <td>{day(s.lastWorkingDay)}</td>
                    <td><Button variant="quiet" aria-label={`${t('sep.list.open')} ${s.employeeNo}`} onPress={() => { void navigate(`/people/separations/${s.id}`); }}>{t('sep.list.open')}</Button></td>
                  </tr>))}</tbody>
              </table>
            </ScrollRegion>
            <Pager page={page} pages={pagesOf(list.data.total, PAGE_SIZE)} onChange={setPage} />
          </>))}
      </div>
      {recording && <RecordDialog onOpenChange={setRecording} />}
    </div>
  );
}

/** HR records an exit for an employee found by number in the chosen company: the kind, the last working day (for every kind but a resignation), the reason and a note. */
function RecordDialog({ onOpenChange }: { onOpenChange: (open: boolean) => void }) {
  const { t, server } = useText();
  const { writable, me, activeCompany } = useShell();
  const lang = useLang();
  const toast = useToast();
  const queryClient = useQueryClient();
  const catalogue = useCatalogue();
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [draft, setDraft] = useState<RecordDraft>({ employeeNo: '', kind: 'termination', lastDay: '', reason: '', note: '' });
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const patch = (change: Partial<RecordDraft>) => setDraft((d) => ({ ...d, ...change }));
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: !!company });
  const wanted = draft.employeeNo.trim();
  const employment = wanted === '' ? undefined : (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === wanted.toLowerCase());
  const unknown = wanted !== '' && people.data && !employment;
  const errors = tried ? checkRecord(draft, !!employment) : {};
  const send = useMutation({
    mutationFn: () => separationsApi.record({
      employmentId: employment?.id ?? '', kind: draft.kind, ...(draft.lastDay ? { lastWorkingDay: draft.lastDay } : {}), ...(draft.reason ? { exitReasonCode: draft.reason } : {}), ...(draft.note.trim() ? { note: draft.note.trim() } : {}),
    }),
    onSuccess: async () => { toast.success(t('sep.rec.ok')); await queryClient.invalidateQueries({ queryKey: ['hrm'] }); onOpenChange(false); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const submit = () => { setTried(true); if (Object.keys(checkRecord(draft, !!employment)).length === 0) { setProblem(null); send.mutate(); } };
  const field = (name: string) => { const e = problem?.fieldErrors[name]?.[0]; return e ? server(e) ?? e : null; };
  const general = useGeneral()(problem, ['employmentId', 'kind', 'lastWorkingDay', 'exitReasonCode', 'note']);
  const companies = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  const say = (key: string | undefined) => (key ? t(key as MessageKey) : null);
  return (
    <Dialog title={t('sep.rec.title')} isOpen onOpenChange={onOpenChange}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('sep.cancel')}</Button>
        <Button variant="primary" isPending={send.isPending} isDisabled={!writable || !employment} onPress={submit}>{t('sep.rec.send')}</Button>
      </>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      {companies.length > 1 && <SelectField label={t('sep.rec.company')} options={companies} value={company} onChange={setCompany} />}
      <TextField label={t('sep.rec.number')} help={t('sep.rec.number.help')} isRequired value={draft.employeeNo} onChange={(v) => patch({ employeeNo: v })} error={unknown ? t('sep.rec.unknown', { number: wanted }) : field('employmentId')} />
      <SelectField label={t('sep.rec.kind')} isRequired value={draft.kind} onChange={(v) => patch({ kind: v })} error={say(errors.kind) ?? field('kind')}
        options={(catalogue.data?.kinds ?? ['termination']).map((k) => ({ id: k, label: t(`sep.kind.${k}` as MessageKey) }))} />
      <DateField label={t('sep.rec.lastDay')} help={t('sep.rec.lastDay.help')} isRequired={draft.kind !== 'resignation'} value={draft.lastDay ? parseDate(draft.lastDay) : null} onChange={(v) => patch({ lastDay: v ? v.toString() : '' })} error={say(errors.lastDay) ?? field('lastWorkingDay')} />
      <SelectField label={t('sep.rec.reason')} value={draft.reason} onChange={(v) => patch({ reason: v })} error={field('exitReasonCode')}
        options={[{ id: '', label: t('sep.reason.none') }, ...(catalogue.data?.exitReasons ?? []).map((r) => ({ id: r.code, label: textIn(r.label, lang) || r.code }))]} />
      <TextAreaField label={t('sep.rec.note')} maxLength={NOTE_MAX} value={draft.note} onChange={(v) => patch({ note: v })} error={say(errors.note) ?? field('note')} />
    </Dialog>
  );
}
