// The legacy-file import of a comparison and the mapping-file import (slice S1.62a; FR-HRM-PAY-35): choose the file, name the columns, see the server's counts first (preview), then commit. A file with
// error rows is never committed: the server refuses it and says which rows.
import { useState } from 'react';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, ScrollRegion, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { parallelApi, type ImportMapping, type ImportReport, type MappingImportReport, type ParallelRun } from '../../api/parallel';
import { useKeyText, useRefusal, useShown } from './parallel-common';
import './runs.css';
import './parallel.css';

const KEY = ['hrm', 'parallel'];

/** The report the server attaches to a refused commit (409 `import_has_errors`), when it did. */
const reportOf = (e: unknown): ImportReport | null => (e instanceof ApiProblem && Array.isArray(e.extensions.errorRows) ? (e.extensions as unknown as ImportReport) : null);

function FilePicker({ id, label, accept, onFile }: { id: string; label: string; accept: string; onFile: (file: File | null) => void }) {
  return (
    <div className="erp-stack">
      <label htmlFor={id}>{label}</label>
      <input id={id} type="file" accept={accept} onChange={(e) => onFile(e.target.files?.[0] ?? null)} />
    </div>
  );
}

function Counts({ report }: { report: ImportReport }) {
  const { t } = useText();
  const shown = useShown();
  const keyText = useKeyText();
  return (
    <div className="erp-stack" role="region" aria-label={t('par.import.report')}>
      <dl className="erp-run-facts">
        <dt>{t('par.import.rows')}</dt><dd>{shown.count(report.rows)}</dd>
        <dt>{t('par.import.errors')}</dt><dd>{shown.count(report.errors)}</dd>
        <dt>{t('par.import.employees')}</dt><dd>{shown.count(report.employees)}</dd>
        <dt>{t('par.import.unmatchedEmployees')}</dt><dd>{shown.count(report.unmatchedEmployees)}</dd>
        <dt>{t('par.import.codes')}</dt><dd>{shown.count(report.codes)}</dd>
        <dt>{t('par.import.unmappedCodes')}</dt><dd>{shown.count(report.unmappedCodes)}</dd>
      </dl>
      {report.errors === 0 && <Banner tone="success">{t('par.import.clean')}</Banner>}
      {report.errorRows.length > 0 && (
        <ScrollRegion label={t('par.import.errorRows')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('par.import.errorRows')}</caption>
            <thead><tr><th scope="col">{t('par.import.col.row')}</th><th scope="col">{t('par.import.col.field')}</th><th scope="col">{t('par.import.col.problem')}</th></tr></thead>
            <tbody>{report.errorRows.map((r, i) => <tr key={`${r.rowNo}-${r.field}-${i}`}><th scope="row">{shown.count(r.rowNo)}</th><td>{r.field}</td><td>{keyText(r.key)}</td></tr>)}</tbody>
          </table>
        </ScrollRegion>
      )}
      {report.unmatchedKeys.length > 0 && <p><strong>{t('par.import.unmatchedKeys')}</strong> {report.unmatchedKeys.join(', ')}</p>}
      {report.unmappedCodeList.length > 0 && <p><strong>{t('par.import.unmappedList')}</strong> {report.unmappedCodeList.join(', ')}</p>}
      {(report.unmatchedEmployees > 0 || report.unmappedCodes > 0) && <p className="erp-muted">{t('par.import.unmatchedNote')}</p>}
    </div>
  );
}

export function ImportRun({ run }: { run: ParallelRun }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [file, setFile] = useState<File | null>(null);
  const [mapping, setMapping] = useState<ImportMapping>({ employeeKey: '', componentCode: '', amount: '', currency: '' });
  const [report, setReport] = useState<ImportReport | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const change = (patch: Partial<ImportMapping>) => { setMapping((m) => ({ ...m, ...patch })); setReport(null); setProblem(null); };
  const body = (): ImportMapping => ({ employeeKey: mapping.employeeKey.trim(), componentCode: mapping.componentCode.trim(), amount: mapping.amount.trim(), ...(mapping.currency?.trim() ? { currency: mapping.currency.trim() } : {}) });
  const ready = !!file && mapping.employeeKey.trim() !== '' && mapping.componentCode.trim() !== '' && mapping.amount.trim() !== '';
  const preview = useMutation({
    mutationFn: () => parallelApi.importFile(run.id, file as File, body(), true),
    onSuccess: (r) => { setReport(r); setProblem(null); },
    onError: (e) => { setReport(null); setProblem(refusal(e)); },
  });
  const commit = useMutation({
    mutationFn: () => parallelApi.importFile(run.id, file as File, body(), false),
    onSuccess: async () => { toast.success(t('par.import.done')); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => { const r = reportOf(e); if (r) setReport(r); setProblem(refusal(e)); },
  });
  const reset = () => { setFile(null); setReport(null); setProblem(null); };
  return (
    <Dialog title={t('par.import.title', { label: run.legacyLabel })} trigger={<Button variant="secondary">{t('par.import')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={() => { reset(); close(); }}>{t('par.cancel')}</Button>
          <Button variant="secondary" isPending={preview.isPending} isDisabled={!ready} onPress={() => preview.mutate()}>{t('par.import.preview')}</Button>
          <Button variant="primary" isPending={commit.isPending} isDisabled={!ready || !report || report.errors > 0} onPress={() => commit.mutate(undefined, { onSuccess: () => { reset(); close(); } })}>{t('par.import.commit')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p className="erp-muted">{t('par.import.intro')}</p>
        <FilePicker id={`par-file-${run.id}`} label={t('par.import.file')} accept=".csv,.xlsx" onFile={(f) => { setFile(f); setReport(null); setProblem(null); }} />
        <TextField label={t('par.import.employeeKey')} help={t('par.import.header.help')} isRequired value={mapping.employeeKey} onChange={(v) => change({ employeeKey: v })} />
        <TextField label={t('par.import.componentCode')} isRequired value={mapping.componentCode} onChange={(v) => change({ componentCode: v })} />
        <TextField label={t('par.import.amount')} isRequired value={mapping.amount} onChange={(v) => change({ amount: v })} />
        <TextField label={t('par.import.currency')} value={mapping.currency ?? ''} onChange={(v) => change({ currency: v })} />
        {problem && <Banner tone="danger">{problem}</Banner>}
        {report && <Counts report={report} />}
      </div>
    </Dialog>
  );
}

export function ImportMappings({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const shown = useShown();
  const [file, setFile] = useState<File | null>(null);
  const [report, setReport] = useState<MappingImportReport | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const preview = useMutation({ mutationFn: () => parallelApi.importMappings(companyId, file as File, true), onSuccess: (r) => { setReport(r); setProblem(null); }, onError: (e) => { setReport(null); setProblem(refusal(e)); } });
  const commit = useMutation({
    mutationFn: () => parallelApi.importMappings(companyId, file as File, false),
    onSuccess: async (r) => { toast.success(t('par.map.import.done', { created: r.created ?? 0 })); await queryClient.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('par.map.import')} trigger={<Button variant="secondary">{t('par.map.import')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={() => { setFile(null); setReport(null); setProblem(null); close(); }}>{t('par.cancel')}</Button>
          <Button variant="secondary" isPending={preview.isPending} isDisabled={!file} onPress={() => preview.mutate()}>{t('par.import.preview')}</Button>
          <Button variant="primary" isPending={commit.isPending} isDisabled={!file || !report || report.errors > 0} onPress={() => commit.mutate(undefined, { onSuccess: () => { setFile(null); setReport(null); close(); } })}>{t('par.import.commit')}</Button>
        </>
      )}>
      <div className="erp-stack">
        <p className="erp-muted">{t('par.map.import.intro')}</p>
        <FilePicker id="par-map-file" label={t('par.import.file')} accept=".csv,.xlsx" onFile={(f) => { setFile(f); setReport(null); setProblem(null); }} />
        {problem && <Banner tone="danger">{problem}</Banner>}
        {report && (
          <div className="erp-stack" role="region" aria-label={t('par.import.report')}>
            <dl className="erp-run-facts">
              <dt>{t('par.import.rows')}</dt><dd>{shown.count(report.rows)}</dd>
              <dt>{t('par.import.errors')}</dt><dd>{shown.count(report.errors)}</dd>
            </dl>
            {report.errors === 0 && <Banner tone="success">{t('par.import.clean')}</Banner>}
            {report.errorRows.length > 0 && (
              <ScrollRegion label={t('par.import.errorRows')}>
                <table className="erp-table erp-run-table">
                  <caption className="erp-visually-hidden">{t('par.import.errorRows')}</caption>
                  <thead><tr><th scope="col">{t('par.import.col.row')}</th><th scope="col">{t('par.import.col.field')}</th><th scope="col">{t('par.import.col.problem')}</th></tr></thead>
                  <tbody>{report.errorRows.map((r, i) => <tr key={`${r.rowNo}-${r.field}-${i}`}><th scope="row">{shown.count(r.rowNo)}</th><td>{r.field}</td><td>{r.error}</td></tr>)}</tbody>
                </table>
              </ScrollRegion>
            )}
          </div>
        )}
      </div>
    </Dialog>
  );
}
