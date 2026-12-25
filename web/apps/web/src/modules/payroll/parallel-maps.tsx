// The mappings of the legacy payroll's codes (slice S1.62a; FR-HRM-PAY-35): a legacy component code to a pay component (or net pay) and a legacy employee key to an employee number, each from a date.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { parallelApi } from '../../api/parallel';
import { useShell } from '../../shell/context';
import { ImportMappings } from './parallel-import';
import { useRefusal, useShown } from './parallel-common';
import './runs.css';

const KEY = ['hrm', 'parallel'];

export function Mappings({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const shown = useShown();
  const [kind, setKind] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const list = useQuery({ queryKey: [...KEY, 'mappings', companyId, kind], queryFn: ({ signal }) => parallelApi.mappings(companyId, kind, signal) });
  const end = useMutation({
    mutationFn: (id: string) => parallelApi.endMapping(id, null),
    onSuccess: async () => { setProblem(null); toast.success(t('par.map.ended')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const mayWrite = writable && can('hrm.parallel_runs.manage', companyId);
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <SelectField label={t('par.map.filter')} options={[{ id: '', label: t('par.diff.filter.all') }, { id: 'component', label: t('par.map.kind.component') }, { id: 'employee', label: t('par.map.kind.employee') }]} value={kind ?? ''} onChange={(id) => setKind(id || null)} />
        {mayWrite && <AddMapping companyId={companyId} />}
        {mayWrite && <ImportMappings companyId={companyId} />}
      </div>
      {problem && <Banner tone="danger">{problem}</Banner>}
      {list.isPending ? <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('par.loading')}</span></>
        : list.isError ? (
          <ErrorPanel message={list.error instanceof ApiProblem && list.error.status === 403 ? t('par.denied') : t('par.error')} reference={list.error instanceof ApiProblem ? list.error.reference : null}
            action={<Button variant="secondary" onPress={() => { void list.refetch(); }}>{t('par.retry')}</Button>} />
        )
        : list.data.mappings.length === 0 ? <EmptyState title={t('par.map.empty')} />
        : (
          <ScrollRegion label={t('par.map.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('par.map.table')}</caption>
              <thead><tr><th scope="col">{t('par.map.col.kind')}</th><th scope="col">{t('par.map.col.legacy')}</th><th scope="col">{t('par.map.col.target')}</th><th scope="col">{t('par.map.col.from')}</th><th scope="col">{t('par.map.col.to')}</th>
                <th scope="col"><span className="erp-visually-hidden">{t('par.col.actions')}</span></th></tr></thead>
              <tbody>
                {list.data.mappings.map((m) => {
                  const target = m.isNet ? t('par.net') : m.kind === 'component' ? m.componentCode ?? '' : m.employeeNo ?? '';
                  return (
                    <tr key={m.id}>
                      <td>{t(`par.map.kind.${m.kind}` as MessageKey)}</td>
                      <th scope="row">{m.legacyCode}</th>
                      <td>{target}</td>
                      <td>{shown.day(m.validFrom)}</td>
                      <td>{m.validTo ? shown.day(m.validTo) : t('par.map.open')}</td>
                      <td>{mayWrite && !m.validTo && <Button variant="secondary" isPending={end.isPending} aria-label={`${t('par.map.end')} ${m.legacyCode}`} onPress={() => end.mutate(m.id)}>{t('par.map.end')}</Button>}</td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </ScrollRegion>
        )}
    </div>
  );
}

function AddMapping({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [kind, setKind] = useState<string>('component');
  const [legacy, setLegacy] = useState('');
  const [target, setTarget] = useState('');
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const save = useMutation({
    mutationFn: () => parallelApi.addMapping({ companyId, kind, legacyCode: legacy.trim(), target: target.trim(), validFrom: from?.toString() ?? '' }),
    onSuccess: async () => { toast.success(t('par.map.added')); setLegacy(''); setTarget(''); setFrom(null); setProblem(null); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('par.map.add')} trigger={<Button variant="primary">{t('par.map.add')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('par.cancel')}</Button>
          <Button variant="primary" isPending={save.isPending} isDisabled={!legacy.trim() || !target.trim() || !from} onPress={() => save.mutate(undefined, { onSuccess: close })}>{t('par.map.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <SelectField label={t('par.map.col.kind')} options={[{ id: 'component', label: t('par.map.kind.component') }, { id: 'employee', label: t('par.map.kind.employee') }]} value={kind} onChange={setKind} />
        <TextField label={t('par.map.col.legacy')} isRequired value={legacy} onChange={setLegacy} />
        <TextField label={t('par.map.target')} help={t(kind === 'component' ? 'par.map.target.component' : 'par.map.target.employee')} isRequired value={target} onChange={setTarget} />
        <DateField label={t('par.map.col.from')} isRequired value={from} onChange={(v) => setFrom(v ? parseDate(v.toString()) : null)} />
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
