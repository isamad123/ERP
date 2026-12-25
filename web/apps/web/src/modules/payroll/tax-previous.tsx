// Previous-employer income of an employment (slice S1.36b Build item 9; FR-HRM-PAY-22, GHR-06): what the employee earned and the tax deducted by earlier employers in a tax year, with the
// certificate. The income tax of the year counts it. Adding, changing or removing a record may wait for a second person (202, "waiting"); amounts the person may not read are hidden by the server.
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Paperclip, Plus } from 'lucide-react';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, Skeleton, TextField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { PROOF_ACCEPT, PROOF_OWNER, proofFilesApi } from '../../api/attendance-requests';
import { taxApi, type PreviousIncome } from '../../api/tax';
import { useShell } from '../../shell/context';
import { isDecimal } from './tax-model';
import { FileList, filesKey, isDenied, useAmount, useDates, useTaxRefusal } from './tax-support';
import './tax-messages';

type Editing = { action: 'add' } | { action: 'change'; item: PreviousIncome } | { action: 'remove'; item: PreviousIncome };

export default function PreviousIncomePanel({ employmentId, companyId }: { employmentId: string; companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const dates = useDates();
  const amount = useAmount();
  const key = ['hrm', 'tax', 'previous', employmentId];
  const view = useQuery({ queryKey: key, queryFn: ({ signal }) => taxApi.previous(employmentId, signal), retry: false });
  const [editing, setEditing] = useState<Editing | null>(null);
  const [held, setHeld] = useState(false);
  const may = (action: 'create' | 'update' | 'delete') => writable && can(`hrm.previous_employer_income.${action}`, companyId);
  if (view.isPending) return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('tax.loading')}</span></>;
  if (view.isError) {
    return <ErrorPanel message={isDenied(view.error) ? t('tax.prev.denied') : t('tax.prev.error')} reference={view.error instanceof ApiProblem ? view.error.reference : null}
      action={isDenied(view.error) ? undefined : <Button variant="secondary" onPress={() => { void view.refetch(); }}>{t('tax.retry')}</Button>} />;
  }
  const v = view.data;
  return (
    <section className="erp-stack" aria-labelledby="erp-tax-prev">
      <h2 id="erp-tax-prev" className="erp-h3">{t('tax.prev.title')}</h2>
      <p className="erp-muted">{t('tax.prev.help')}</p>
      {!v.amountsShown && <Banner tone="info">{t('tax.prev.amountsHidden')}</Banner>}
      {(held || v.pending.length > 0) && (
        <Banner tone="info" title={t('tax.prev.waiting.title')}>
          {v.pending.length === 0 ? t('tax.prev.waiting.one') : (
            <ul>{v.pending.map((p) => <li key={p.requestId}>{p.mine ? t('tax.prev.waiting.mine', { date: dates.at(p.requestedAt) }) : t('tax.prev.waiting.other', { date: dates.at(p.requestedAt) })}</li>)}</ul>
          )}
        </Banner>
      )}
      {may('create') && <div><Button variant="primary" icon={<Plus size={16} aria-hidden="true" />} onPress={() => setEditing({ action: 'add' })}>{t('tax.prev.add')}</Button></div>}
      {v.items.length === 0 ? <EmptyState title={t('tax.prev.empty')} /> : (
        <ScrollRegion label={t('tax.prev.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('tax.prev.table')}</caption>
            <thead><tr>
              <th scope="col">{t('tax.col.year')}</th><th scope="col">{t('tax.prev.employer')}</th><th scope="col" className="erp-run-num">{t('tax.prev.income')}</th>
              <th scope="col" className="erp-run-num">{t('tax.prev.deducted')}</th><th scope="col">{t('tax.prev.certificate')}</th><th scope="col">{t('tax.col.actions')}</th>
            </tr></thead>
            <tbody>
              {v.items.map((i) => (
                <tr key={i.id}>
                  <th scope="row">{dates.year(i.taxYear)}</th>
                  <td><bdi>{i.employerName}</bdi></td>
                  <td className="erp-run-num">{amount(i.taxableIncome)}</td>
                  <td className="erp-run-num">{amount(i.taxDeducted)}</td>
                  <td><FileList owner={PROOF_OWNER.previousEmployer} ownerId={employmentId} ids={i.fileId ? [i.fileId] : []} /></td>
                  <td>
                    <div className="erp-row erp-wrap">
                      {may('update') && v.amountsShown && <Button variant="secondary" aria-label={t('tax.prev.change.aria', { employer: i.employerName, year: dates.year(i.taxYear) })} onPress={() => setEditing({ action: 'change', item: i })}>{t('tax.prev.change')}</Button>}
                      {may('delete') && <Button variant="secondary" aria-label={t('tax.prev.remove.aria', { employer: i.employerName, year: dates.year(i.taxYear) })} onPress={() => setEditing({ action: 'remove', item: i })}>{t('tax.prev.remove')}</Button>}
                    </div>
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {editing && <PreviousDialog employmentId={employmentId} editing={editing} queryKey={key} onHeld={() => setHeld(true)} onClose={() => setEditing(null)} />}
    </section>
  );
}

function PreviousDialog({ employmentId, editing, queryKey, onHeld, onClose }: { employmentId: string; editing: Editing; queryKey: string[]; onHeld: () => void; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useTaxRefusal();
  const dates = useDates();
  const item = editing.action === 'add' ? null : editing.item;
  const [year, setYear] = useState(item ? String(item.taxYear) : '');
  const [employer, setEmployer] = useState(item?.employerName ?? '');
  const [income, setIncome] = useState(item?.taxableIncome ?? '');
  const [deducted, setDeducted] = useState(item?.taxDeducted ?? '');
  const [fileId, setFileId] = useState<string | null>(item?.fileId ?? null);
  const [fileName, setFileName] = useState<string | null>(null);
  const [shown, setShown] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const input = useRef<HTMLInputElement>(null);
  const removing = editing.action === 'remove';
  const yearBad = !/^\d{4}$/.test(year.trim());
  const employerBad = employer.trim() === '' || employer.length > 200;
  const incomeBad = !isDecimal(income);
  const deductedBad = !isDecimal(deducted);
  const valid = removing || (!yearBad && !employerBad && !incomeBad && !deductedBad);
  const upload = useMutation({
    mutationFn: (file: File) => proofFilesApi.upload(PROOF_OWNER.previousEmployer, employmentId, file),
    onSuccess: async (f) => { setFileId(f.id); setFileName(f.fileName); setProblem(null); await queryClient.invalidateQueries({ queryKey: filesKey(PROOF_OWNER.previousEmployer, employmentId) }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const save = useMutation({
    mutationFn: () => taxApi.changePrevious(employmentId, {
      action: editing.action, ...(item ? { id: item.id, rowVersion: item.rowVersion } : {}),
      taxYear: Number(year.trim()), employerName: employer.trim(), ...(isDecimal(income) ? { taxableIncome: income.trim() } : {}), ...(isDecimal(deducted) ? { taxDeducted: deducted.trim() } : {}),
      ...(fileId ? { fileId } : {}),
    }),
    onSuccess: async (answer) => {
      if (answer.status === 'pending') { onHeld(); toast.success(t('tax.prev.waiting.title')); } else toast.success(t('tax.prev.saved'));
      await queryClient.invalidateQueries({ queryKey });
      onClose();
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const title = editing.action === 'add' ? t('tax.prev.add') : editing.action === 'change' ? t('tax.prev.change.title') : t('tax.prev.remove.title');
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('tax.cancel')}</Button>
          <Button variant="primary" isPending={save.isPending} isDisabled={upload.isPending} onPress={() => { setShown(true); if (valid) save.mutate(); }}>{removing ? t('tax.prev.remove') : t('tax.prev.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {removing ? <p>{t('tax.prev.remove.confirm', { employer: item?.employerName ?? '', year: dates.year(item?.taxYear) })}</p> : (
          <>
            <TextField label={t('tax.prev.year')} isRequired isCode inputMode="numeric" maxLength={4} value={year} onChange={setYear} help={t('tax.prev.year.help')} error={shown && yearBad ? t('tax.prev.err.year') : null} />
            <TextField label={t('tax.prev.employer')} isRequired maxLength={200} value={employer} onChange={setEmployer} error={shown && employerBad ? t('tax.prev.err.employer') : null} />
            <TextField label={t('tax.prev.income')} isRequired isCode inputMode="text" maxLength={20} value={income} onChange={setIncome} error={shown && incomeBad ? t('tax.prev.err.amount') : null} />
            <TextField label={t('tax.prev.deducted')} isRequired isCode inputMode="text" maxLength={20} value={deducted} onChange={setDeducted} error={shown && deductedBad ? t('tax.prev.err.amount') : null} />
            <div className="erp-stack">
              <span>{t('tax.prev.certificate')}</span>
              {fileId ? <bdi>{fileName ?? t('tax.files.unnamed')}</bdi> : <span className="erp-muted">{t('tax.files.none')}</span>}
              <input ref={input} type="file" accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="tax-certificate-input"
                onChange={(e) => { const file = e.target.files?.[0]; e.target.value = ''; if (file) upload.mutate(file); }} />
              <div><Button variant="secondary" icon={<Paperclip size={16} aria-hidden="true" />} isPending={upload.isPending} onPress={() => input.current?.click()}>{t('tax.prev.attach')}</Button></div>
            </div>
          </>
        )}
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
