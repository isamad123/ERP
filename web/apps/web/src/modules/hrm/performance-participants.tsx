// The participants of a review cycle (slice S1.49a; FR-HRM-PRF-01): "Preview" and "Generate" apply the cycle's saved eligibility rule (counts and the first people), the table lists everyone with the
// way they came in, a person is added by reason, and anyone is left out or put back with a reason. A closed cycle is read only.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, Skeleton, TextAreaField, useToast, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { performanceApi, type Cycle, type GenerateAnswer, type Participant } from '../../api/performance';
import { useShell } from '../../shell/context';
import { EmploymentPicker } from './performance-pickers';
import { ParticipantChip, isForbidden, useFigure, usePerfMessage, usePerfRefusal } from './performance-parts';
import './performance.css';
import './performance-messages';

const SHOWN = 10;

export function Participants({ cycle }: { cycle: Cycle }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const figure = useFigure();
  const message = usePerfMessage();
  const toast = useToast();
  const refusal = usePerfRefusal();
  const queryClient = useQueryClient();
  const [result, setResult] = useState<GenerateAnswer | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [changing, setChanging] = useState<{ row: Participant; action: 'exclude' | 'include' } | null>(null);
  const allowed = can('hrm.review_participants.read');
  const manage = writable && can('hrm.review_participants.manage') && cycle.status !== 'closed';
  const list = useQuery({ queryKey: ['hrm', 'performance', 'participants', cycle.id], queryFn: ({ signal }) => performanceApi.participants(cycle.id, signal), enabled: allowed });
  const refresh = async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); };
  const generate = useMutation({
    mutationFn: (preview: boolean) => performanceApi.generate(cycle.id, preview),
    onSuccess: async (answer) => {
      setProblem(null);
      setResult(answer);
      if (!answer.preview) { toast.success(t('perf.participants.generated', { count: answer.added })); await refresh(); }
    },
    onError: (e) => setProblem(refusal(e).message),
  });
  if (!allowed) return null;
  return (
    <section className="erp-card erp-perf-panel" aria-labelledby="erp-perf-participants">
      <div className="erp-row erp-wrap">
        <h2 id="erp-perf-participants">{t('perf.participants.title')}</h2>
        <span className="erp-muted">{t('perf.participants.count', { count: figure(list.data?.length ?? cycle.participants) })}</span>
      </div>
      <p className="erp-small erp-muted">{t('perf.participants.help')}</p>
      {manage && (
        <div className="erp-row erp-wrap">
          <Button variant="secondary" isPending={generate.isPending && generate.variables === true} onPress={() => generate.mutate(true)}>{t('perf.participants.preview')}</Button>
          <Button variant="primary" isPending={generate.isPending && generate.variables === false} onPress={() => generate.mutate(false)}>{t('perf.participants.generate')}</Button>
          <Button variant="secondary" onPress={() => setAdding(true)}>{t('perf.participants.add')}</Button>
        </div>)}
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
      {result && (
        <Banner tone={result.preview ? 'info' : 'success'} title={result.preview ? t('perf.participants.previewTitle') : t('perf.participants.generatedTitle')}>
          <ul>
            <li>{t('perf.participants.eligible', { count: figure(result.eligible) })}</li>
            <li>{t('perf.participants.added', { count: figure(result.added) })}</li>
            <li>{t('perf.participants.alreadyIn', { count: figure(result.alreadyIn) })}</li>
            <li>{t('perf.participants.leftOut', { count: figure(result.leftOut) })}</li>
          </ul>
          {result.people.length > 0 && (
            <>
              <p>{t('perf.participants.first', { count: Math.min(SHOWN, result.people.length) })}</p>
              <ul aria-label={t('perf.participants.firstList')}>
                {result.people.slice(0, SHOWN).map((p) => <li key={p.employmentId}><bdi>{`${p.employeeNo ?? ''} ${p.name ?? ''}`.trim()}</bdi></li>)}
              </ul>
            </>)}
        </Banner>)}
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && (isForbidden(list.error) ? <EmptyState title={t('perf.denied')}>{t('perf.denied.body')}</EmptyState>
        : <ErrorPanel title={t('perf.participants.error')} message={message(list.error)} action={<Button onPress={() => { void list.refetch(); }}>{t('perf.retry')}</Button>} />)}
      {list.data && list.data.length === 0 && <EmptyState title={t('perf.participants.empty')}>{t('perf.participants.empty.body')}</EmptyState>}
      {list.data && list.data.length > 0 && (
        <ScrollRegion label={t('perf.participants.table')}>
          <table className="erp-table erp-perf-table">
            <caption className="erp-visually-hidden">{t('perf.participants.table')}</caption>
            <thead><tr>
              <th scope="col">{t('perf.field.employeeNo')}</th><th scope="col">{t('perf.field.employee')}</th><th scope="col">{t('perf.field.manager')}</th><th scope="col">{t('perf.field.status')}</th>
              <th scope="col">{t('perf.field.source')}</th><th scope="col">{t('perf.field.reason')}</th><th scope="col"><span className="erp-visually-hidden">{t('perf.field.actions')}</span></th>
            </tr></thead>
            <tbody>
              {list.data.map((p) => {
                const who = `${p.employeeNo ?? ''} ${p.name ?? ''}`.trim();
                return (
                  <tr key={p.id} className={p.status === 'excluded' ? 'erp-perf-left-out' : undefined}>
                    <th scope="row"><bdi>{p.employeeNo}</bdi></th>
                    <td><bdi>{p.name}</bdi></td>
                    <td>{p.managerName ? <bdi>{p.managerName}</bdi> : <span className="erp-muted">{t('perf.none')}</span>}</td>
                    <td><ParticipantChip status={p.status} /></td>
                    <td>{p.source === 'rule' || p.source === 'manual' ? t(`perf.source.${p.source}` as MessageKey) : <bdi>{p.source}</bdi>}</td>
                    <td>{p.reason ? <bdi>{p.reason}</bdi> : ''}</td>
                    <td>
                      {manage && p.status !== 'excluded' && <Button variant="quiet" aria-label={t('perf.participants.leaveOutFor', { person: who })} onPress={() => setChanging({ row: p, action: 'exclude' })}>{t('perf.participants.leaveOut')}</Button>}
                      {manage && p.status === 'excluded' && <Button variant="quiet" aria-label={t('perf.participants.putBackFor', { person: who })} onPress={() => setChanging({ row: p, action: 'include' })}>{t('perf.participants.putBack')}</Button>}
                    </td>
                  </tr>);
              })}
            </tbody>
          </table>
        </ScrollRegion>)}
      {adding && <AddDialog cycle={cycle} onClose={() => setAdding(false)} />}
      {changing && <ChangeDialog row={changing.row} action={changing.action} onClose={() => setChanging(null)} />}
    </section>
  );
}

function AddDialog({ cycle, onClose }: { cycle: Cycle; onClose: () => void }) {
  const { t } = useText();
  const refusal = usePerfRefusal();
  const queryClient = useQueryClient();
  const [person, setPerson] = useState<Option | null>(null);
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<{ message: string; fields: Record<string, string> } | null>(null);
  const add = useMutation({
    mutationFn: () => performanceApi.addParticipant(cycle.id, (person as Option).id, reason.trim()),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); onClose(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const submit = () => {
    setTried(true);
    if (!person || reason.trim() === '') return;
    setProblem(null);
    add.mutate();
  };
  return (
    <Dialog title={t('perf.participants.addTitle')} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant="primary" isPending={add.isPending} onPress={submit}>{t('perf.participants.addConfirm')}</Button>
      </>}>
      {problem && <Banner tone="danger" title={problem.message}>{null}</Banner>}
      <EmploymentPicker companyId={cycle.companyId} label={t('perf.field.employee')} isRequired value={person} onChange={setPerson}
        error={tried && !person ? t('perf.err.owner') : (problem?.fields.employmentId ?? null)} />
      <TextAreaField label={t('perf.field.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={tried && reason.trim() === '' ? t('perf.err.reason') : (problem?.fields.reason ?? null)} />
    </Dialog>
  );
}

function ChangeDialog({ row, action, onClose }: { row: Participant; action: 'exclude' | 'include'; onClose: () => void }) {
  const { t } = useText();
  const refusal = usePerfRefusal();
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  const [problem, setProblem] = useState<{ message: string; fields: Record<string, string> } | null>(null);
  const who = `${row.employeeNo ?? ''} ${row.name ?? ''}`.trim();
  const change = useMutation({
    mutationFn: () => performanceApi.setParticipant(row.id, action, reason.trim(), row.rowVersion),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: ['hrm', 'performance'] }); onClose(); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={action === 'exclude' ? t('perf.participants.leaveOutTitle', { person: who }) : t('perf.participants.putBackTitle', { person: who })} isOpen onOpenChange={(o) => { if (!o) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('perf.cancel')}</Button>
        <Button variant={action === 'exclude' ? 'danger' : 'primary'} isPending={change.isPending}
          onPress={() => { setTried(true); if (reason.trim() === '') return; setProblem(null); change.mutate(); }}>{action === 'exclude' ? t('perf.participants.leaveOut') : t('perf.participants.putBack')}</Button>
      </>}>
      {problem && <Banner tone="danger" title={problem.message}>{null}</Banner>}
      <TextAreaField label={t('perf.field.reason')} isRequired maxLength={500} value={reason} onChange={setReason} error={tried && reason.trim() === '' ? t('perf.err.reason') : (problem?.fields.reason ?? null)} />
    </Dialog>
  );
}
