// One job of the catalogue (slice S1.96, FR-HRM-POS-07): its versions, a new version from a date and the positions that hold it. A version in force is never edited; only
// what was changed is sent, so the rest carries over (R-2926).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, Skeleton, Tabs, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatDate, formatDecimal, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, requestJson } from '../../api/client';
import { useShell } from '../../shell/context';
import { IsoDateField } from './employee-pickers';
import './positions-tools-messages';

interface Competency { code: string; level: string | null }
interface Version { id: string; versionNo: number; title: string; description: string | null; responsibilities: string | null; qualifications: string | null; competencies: Competency[]; changeReason: string | null; validFrom: string; validTo: string | null }
interface Description { job: { id: string; companyId: string; jobCode: string; status: string }; inForce: Version | null; versions: Version[] }
interface Held { id: string; positionCode: string; title: string; status: string; budgetedFte: number }

export default function JobDialog({ id, onClose }: { id: string; onClose: () => void }) {
  const { t } = useText();
  const { can } = useShell();
  const q = useQuery({ queryKey: ['ptl', 'job', id], queryFn: ({ signal }) => requestJson<Description>('GET', `/api/hrm/jobs/${id}/description`, { signal }) });
  const tabs = [
    { id: 'versions', title: t('ptl.job.tab.versions'), content: q.data ? <Versions data={q.data} /> : null },
    ...(can('hrm.positions.read') ? [{ id: 'positions', title: t('ptl.job.tab.positions'), content: <Positions id={id} /> }] : []),
  ];
  return (
    <Dialog title={q.data ? t('ptl.job.title', { code: q.data.job.jobCode }) : t('ptl.job.open')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={(close) => <Button variant="quiet" onPress={close}>{t('ptl.job.close')}</Button>}>
      {q.isPending && <Skeleton lines={4} />}
      {q.isError && <ErrorPanel message={t('ptl.loadError')} />}
      {q.data && <Tabs label={t('ptl.job.tabs')} tabs={tabs} />}
    </Dialog>
  );
}

function Versions({ data }: { data: Description }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const [adding, setAdding] = useState(false);
  const day = (v: string) => formatDate(v, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
  return (
    <div className="erp-stack">
      {can('hrm.jobs.update') && data.job.status !== 'retired' && !adding && <div><Button variant="primary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('ptl.job.newVersion')}</Button></div>}
      {adding && data.versions[0] && <NewVersion jobId={data.job.id} latest={data.versions[0]} onDone={() => setAdding(false)} />}
      {data.versions.map((v) => (
        <article key={v.id} className="erp-card">
          <h3><bdi>{v.title}</bdi> · {t('ptl.job.version', { n: v.versionNo })}</h3>
          <p className="erp-muted">{t('ptl.job.from', { date: day(v.validFrom) })}{v.validTo ? ` · ${t('ptl.job.until', { date: day(v.validTo) })}` : ''}{data.inForce?.id === v.id ? ` · ${t('ptl.job.inForce')}` : ''}</p>
          {([['description', v.description], ['responsibilities', v.responsibilities], ['qualifications', v.qualifications]] as const).filter(([, x]) => x).map(([k, x]) => (
            <div key={k}><h4>{t(`ptl.job.field.${k}` as 'ptl.job.field.description')}</h4><p dir="auto" style={{ whiteSpace: 'pre-wrap' }}>{x}</p></div>))}
          {v.competencies.length > 0 && <div><h4>{t('ptl.job.competencies')}</h4><ul>{v.competencies.map((c) => <li key={c.code}><bdi>{c.code}{c.level ? ` · ${c.level}` : ''}</bdi></li>)}</ul></div>}
          {v.changeReason && <p><bdi>{v.changeReason}</bdi></p>}
        </article>))}
    </div>
  );
}

function NewVersion({ jobId, latest, onDone }: { jobId: string; latest: Version; onDone: () => void }) {
  const { t, server } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const [date, setDate] = useState('');
  const [title, setTitle] = useState(latest.title);
  const [description, setDescription] = useState(latest.description ?? '');
  const [responsibilities, setResponsibilities] = useState(latest.responsibilities ?? '');
  const [qualifications, setQualifications] = useState(latest.qualifications ?? '');
  const [rows, setRows] = useState(latest.competencies.map((c) => ({ code: c.code, level: c.level ?? '' })));
  const [reason, setReason] = useState('');
  const save = useMutation({
    mutationFn: () => {
      const competencies = rows.filter((r) => r.code.trim()).map((r) => ({ code: r.code.trim(), level: r.level.trim() || null }));
      const changed = JSON.stringify(competencies) !== JSON.stringify(latest.competencies);
      return requestJson<unknown>('POST', `/api/hrm/jobs/${jobId}/versions`, { body: {
        effectiveDate: date, expectedVersionNo: latest.versionNo,
        ...(title !== latest.title ? { title } : {}),
        ...(description !== (latest.description ?? '') ? { description } : {}),
        ...(responsibilities !== (latest.responsibilities ?? '') ? { responsibilities } : {}),
        ...(qualifications !== (latest.qualifications ?? '') ? { qualifications } : {}),
        ...(changed ? { competencies } : {}),
        ...(reason.trim() ? { reason: reason.trim() } : {}),
      } });
    },
    onSuccess: async () => { toast.success(t('ptl.done')); await client.invalidateQueries({ queryKey: ['ptl', 'job', jobId] }); onDone(); },
  });
  const refusal = save.error instanceof ApiProblem ? server(Object.values(save.error.fieldErrors)[0]?.[0] ?? save.error.key) ?? '' : '';
  const patch = (i: number, p: { code?: string; level?: string }) => setRows(rows.map((r, n) => (n === i ? { ...r, ...p } : r)));
  return (
    <form className="erp-card erp-stack" aria-label={t('ptl.job.newVersion')} onSubmit={(e) => { e.preventDefault(); save.mutate(); }}>
      {save.isError && <Banner tone="danger">{t('ptl.refused', { reason: refusal })}</Banner>}
      <IsoDateField label={t('ptl.job.startsOn')} value={date} onChange={setDate} isRequired />
      <TextField label={t('ptl.jobs.title')} isRequired value={title} onChange={setTitle} maxLength={200} />
      <TextAreaField label={t('ptl.job.field.description')} value={description} onChange={setDescription} maxLength={4000} />
      <TextAreaField label={t('ptl.job.field.responsibilities')} value={responsibilities} onChange={setResponsibilities} maxLength={4000} />
      <TextAreaField label={t('ptl.job.field.qualifications')} value={qualifications} onChange={setQualifications} maxLength={4000} />
      <fieldset className="erp-stack">
        <legend>{t('ptl.job.competencies')}</legend>
        {rows.map((r, i) => (
          <div key={i} className="erp-row">
            <TextField label={t('ptl.job.competency', { n: i + 1 })} value={r.code} onChange={(v) => patch(i, { code: v })} maxLength={40} />
            <TextField label={t('ptl.job.level', { n: i + 1 })} value={r.level} onChange={(v) => patch(i, { level: v })} maxLength={40} />
            <Button variant="quiet" onPress={() => setRows(rows.filter((_, n) => n !== i))}>{t('ptl.job.remove', { n: i + 1 })}</Button>
          </div>))}
        <div><Button variant="quiet" onPress={() => setRows([...rows, { code: '', level: '' }])}>{t('ptl.job.addCompetency')}</Button></div>
      </fieldset>
      <TextField label={t('ptl.reason')} value={reason} onChange={setReason} maxLength={500} />
      <div className="erp-row">
        <Button type="submit" variant="primary" isPending={save.isPending} isDisabled={!date || !title.trim()}>{t('ptl.job.save')}</Button>
        <Button variant="quiet" onPress={onDone}>{t('ptl.job.cancel')}</Button>
      </div>
    </form>
  );
}

function Positions({ id }: { id: string }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const q = useQuery({ queryKey: ['ptl', 'job-positions', id], queryFn: ({ signal }) => requestJson<{ positions: Held[] }>('GET', `/api/hrm/jobs/${id}/positions`, { signal }) });
  if (q.isPending) return <Skeleton lines={3} />;
  if (q.isError) return <ErrorPanel message={t('ptl.loadError')} />;
  if (q.data.positions.length === 0) return <EmptyState title={t('ptl.job.noPositions')} />;
  const caption = t('ptl.job.tab.positions');
  return (
    <ScrollRegion label={caption}>
      <table className="erp-table">
        <caption className="erp-visually-hidden">{caption}</caption>
        <thead><tr><th scope="col">{t('ptl.code')}</th><th scope="col">{t('ptl.name')}</th><th scope="col">{t('ptl.job.fte')}</th></tr></thead>
        <tbody>{q.data.positions.map((p) => <tr key={p.id}><th scope="row"><bdi>{p.positionCode}</bdi></th><td><bdi>{p.title}</bdi></td><td className="erp-num">{formatDecimal(String(p.budgetedFte), numbers)}</td></tr>)}</tbody>
      </table>
    </ScrollRegion>
  );
}
