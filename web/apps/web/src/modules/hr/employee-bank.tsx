// The payment accounts of an employment (slice S1.21a Build items 4 and 5; FR-HRM-EMP-06, GHR-02, R-233): numbers and IBANs are always masked in the list; "Show" (with the permission) fetches the full value once and
// logs it; every change is held for a second person while the customer's setting asks for it, and the screen says so ("sent for approval") and marks the changes still waiting. An approver sees only the last
// four characters in the approvals inbox (ruling R-233).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type BankAccountRow } from '../../api/employees';
import { useShell } from '../../shell/context';
import { IsoDateField, useBankOptions } from './employee-pickers';
import { useRefusal } from './employees-common';
import './employees-messages';

const MODES = ['bank_transfer', 'cheque', 'cash', 'mobile_wallet'] as const;

export default function BankPanel({ employmentId, canWrite }: { employmentId: string; canWrite: boolean }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const banks = useBankOptions();
  const [adding, setAdding] = useState(false);
  const [ending, setEnding] = useState<BankAccountRow | null>(null);
  const [endDate, setEndDate] = useState('');
  const [shown, setShown] = useState<Record<string, { accountNumber: string | null; iban: string | null }>>({});
  const key = ['hrm', 'section', 'bank', employmentId];
  const list = useQuery({ queryKey: key, queryFn: ({ signal }) => employeesApi.bankAccounts(employmentId, signal) });
  const reveal = useMutation({
    mutationFn: async (a: BankAccountRow) => ({ id: a.id, value: await employeesApi.revealBank(a.id) }),
    onSuccess: ({ id, value }) => setShown((s) => ({ ...s, [id]: value })),
    onError: (e) => toast.error(refusal(e)),
  });
  const end = useMutation({
    mutationFn: (a: BankAccountRow) => employeesApi.changeBank(employmentId, { reason: 'ended', changes: [{ action: 'end', id: a.id, rowVersion: a.rowVersion, validTo: endDate }] }),
    onSuccess: async (r) => { toast.success(t(r.status === 'pending' ? 'emp.bank.sent' : 'emp.bank.done')); setEnding(null); await queryClient.invalidateQueries({ queryKey: key }); },
    onError: (e) => { toast.error(e instanceof ApiProblem ? server(e.key) ?? refusal(e) : refusal(e)); setEnding(null); },
  });
  if (list.isError && list.error instanceof ApiProblem && list.error.status === 403) return <EmptyState title={t('emp.section.denied')} />;
  const date = (d: string | null | undefined) => (d ? <bdi>{formatDate(`${d}T12:00:00Z`, lang, timeZone, numbers)}</bdi> : '');
  const bankName = (id?: string | null) => banks.find((b) => b.id === id)?.label ?? '';
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <h2 className="erp-emp-h3">{t('emp.tab.bank')}</h2>
        {canWrite && <Button variant="secondary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('emp.section.add')}</Button>}
      </div>
      {(list.data?.pending.length ?? 0) > 0 && <Banner tone="warning" title={t('emp.bank.pending', { count: list.data?.pending.length ?? 0 })}>{t('emp.bank.pending.body')}</Banner>}
      {list.isPending && <Skeleton />}
      {list.isError && !(list.error instanceof ApiProblem && list.error.status === 403) && <ErrorPanel title={t('emp.error.load')} message={refusal(list.error)} />}
      {list.isSuccess && (list.data.items.length === 0 ? <EmptyState title={t('emp.bank.empty')} /> : (
        <ScrollRegion label={t('emp.tab.bank')}>
          <table className="erp-table erp-emp-table" aria-label={t('emp.tab.bank')}>
            <thead><tr><th scope="col">{t('emp.field.paymentMode')}</th><th scope="col">{t('emp.field.bank')}</th><th scope="col">{t('emp.field.accountTitle')}</th><th scope="col">{t('emp.field.iban')}</th><th scope="col">{t('emp.field.accountNumber')}</th><th scope="col">{t('emp.field.validFrom')}</th><th scope="col"><span className="erp-visually-hidden">{t('emp.col.actions')}</span></th></tr></thead>
            <tbody>
              {list.data.items.map((a) => {
                const full = shown[a.id];
                return (
                  <tr key={a.id}>
                    <td>{t(`emp.payment.${a.paymentMode}` as MessageKey)}</td>
                    <td>{bankName(a.bankId)}</td>
                    <td><bdi>{a.accountTitle ?? ''}</bdi></td>
                    <td><bdi>{full ? (full.iban ?? '') : (a.iban ?? '')}</bdi></td>
                    <td><bdi>{full ? (full.accountNumber ?? '') : (a.accountNumber ?? '')}</bdi></td>
                    <td>{date(a.validFrom)}{a.validTo ? <> – {date(a.validTo)}</> : null}</td>
                    <td className="erp-row">
                      {can('hrm.employee_bank_accounts.reveal') && (full ? <Button variant="quiet" onPress={() => setShown((s) => Object.fromEntries(Object.entries(s).filter(([k]) => k !== a.id)))}>{t('emp.section.hide', { name: a.accountTitle ?? '' })}</Button>
                        : <Button variant="quiet" isPending={reveal.isPending && reveal.variables?.id === a.id} onPress={() => reveal.mutate(a)}>{t('emp.section.show', { name: a.accountTitle ?? '' })}</Button>)}
                      {canWrite && !a.validTo && <Button variant="quiet" isDisabled={!writable} onPress={() => { setEndDate(''); setEnding(a); }}>{t('emp.bank.end')}</Button>}
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {adding && <AddDialog employmentId={employmentId} banks={banks} onClose={() => setAdding(false)} onDone={async () => { setAdding(false); await queryClient.invalidateQueries({ queryKey: key }); }} />}
      {ending && (
        <Dialog title={t('emp.bank.end.title')} isOpen onOpenChange={(open) => { if (!open) setEnding(null); }}
          actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="danger" isPending={end.isPending} isDisabled={endDate === ''} onPress={() => end.mutate(ending)}>{t('emp.bank.end')}</Button></>)}>
          <p>{t('emp.bank.end.body')}</p>
          <IsoDateField label={t('emp.bank.end.date')} isRequired value={endDate} onChange={setEndDate} />
        </Dialog>
      )}
    </div>
  );
}

function AddDialog({ employmentId, banks, onClose, onDone }: { employmentId: string; banks: { id: string; label: string; detail?: string }[]; onClose: () => void; onDone: () => Promise<void> }) {
  const { t, server } = useText();
  const toast = useToast();
  const [f, setF] = useState({ paymentMode: 'bank_transfer', bankId: '', accountTitle: '', iban: '', accountNumber: '', validFrom: '' });
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [missing, setMissing] = useState<Record<string, boolean>>({});
  const save = useMutation({
    mutationFn: () => employeesApi.changeBank(employmentId, {
      reason: 'added',
      changes: [{ action: 'add', paymentMode: f.paymentMode, ...(f.bankId ? { bankId: f.bankId } : {}), accountTitle: f.accountTitle.trim(), ...(f.iban.trim() ? { iban: f.iban.trim() } : {}),
        ...(f.accountNumber.trim() ? { accountNumber: f.accountNumber.trim() } : {}), splitKind: 'remainder', priority: 1, ...(f.validFrom ? { validFrom: f.validFrom } : {}) }],
    }),
    onSuccess: async (r) => { toast.success(t(r.status === 'pending' ? 'emp.bank.sent' : 'emp.bank.done')); await onDone(); },
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const submit = () => {
    const bad = { accountTitle: f.accountTitle.trim() === '', bankId: f.paymentMode === 'bank_transfer' && f.bankId === '', iban: f.paymentMode === 'bank_transfer' && f.iban.trim() === '' && f.accountNumber.trim() === '' };
    setMissing(bad);
    if (!Object.values(bad).some(Boolean)) { setProblem(null); save.mutate(); }
  };
  const err = (name: string): string | null => {
    if (missing[name]) return t('emp.error.required');
    const k = problem ? Object.keys(problem.fieldErrors).find((x) => x.replace(/\[\d+\]/g, '').split('.').pop() === name) : undefined;
    const first = k ? problem?.fieldErrors[k]?.[0] : undefined;
    return first ? server(first) ?? first : null;
  };
  const general = problem && Object.keys(problem.fieldErrors).length === 0 ? (server(problem.key) ?? t('emp.error.generic')) : null;
  return (
    <Dialog title={t('emp.bank.add.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="primary" isPending={save.isPending} onPress={submit}>{t('emp.section.save')}</Button></>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <div className="erp-stack">
        <SelectField label={t('emp.field.paymentMode')} options={MODES.map((m) => ({ id: m, label: t(`emp.payment.${m}` as MessageKey) }))} value={f.paymentMode} onChange={(v) => setF((s) => ({ ...s, paymentMode: v }))} error={err('paymentMode')} />
        {f.paymentMode === 'bank_transfer' && <SelectField label={t('emp.field.bank')} isRequired options={banks} value={f.bankId} onChange={(v) => setF((s) => ({ ...s, bankId: v }))} error={err('bankId')} />}
        <TextField label={t('emp.field.accountTitle')} isRequired value={f.accountTitle} onChange={(v) => setF((s) => ({ ...s, accountTitle: v }))} error={err('accountTitle')} />
        <TextField label={t('emp.field.iban')} value={f.iban} onChange={(v) => setF((s) => ({ ...s, iban: v }))} error={err('iban')} isCode autoComplete="off" />
        <TextField label={t('emp.field.accountNumber')} value={f.accountNumber} onChange={(v) => setF((s) => ({ ...s, accountNumber: v }))} error={err('accountNumber')} isCode autoComplete="off" />
        <IsoDateField label={t('emp.field.validFrom')} value={f.validFrom} onChange={(v) => setF((s) => ({ ...s, validFrom: v }))} error={err('validFrom')} />
      </div>
    </Dialog>
  );
}
