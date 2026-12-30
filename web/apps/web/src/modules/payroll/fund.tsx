// The provident fund for HR and payroll (slice S1.44b Build item 5; FR-HRM-CMP-04, FR-XM-05, FR-XM-32, GHR-06): the accounts of a company with their balances (only for a person with the salary class),
// each account's statement, a request for a withdrawal, a payout or an adjustment, and a profit allocation by the customer's own rate and date (shown first, then asked for). A request waits for a
// second person; the screen says so and never shows it as done. Contributions arrive by themselves when a pay run locks: nothing here can add them.
import { useMemo, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, TextField, useToast } from '@erp/ui';
import { useDocumentTitle } from '@erp/engine';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { ENTRY_KINDS, fundApi, type AllocationPreview, type EntryKind, type FundAccount } from '../../api/fund';
import { companyName, useShell } from '../../shell/context';
import { EmployeePicker } from '../hr/employee-pickers';
import { useRefusal, useShown } from './fund-common';
import { StatementDialog } from './fund-statement';
import './runs.css';

export default function FundScreen() {
  const { t } = useText();
  const { me, can, writable, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const shown = useShown();
  const queryClient = useQueryClient();
  const toast = useToast();
  const refusal = useRefusal();
  useDocumentTitle(t('fnd.title'));
  const readable = useMemo(() => me.companies.filter((c) => can('hrm.provident_fund_accounts.read', c.id)), [me.companies, can]);
  const [picked, setPicked] = useState<string | null>(null);
  const companyId = picked ?? readable.find((c) => c.id === activeCompany?.id)?.id ?? readable.find((c) => c.id === me.defaultCompanyId)?.id ?? readable[0]?.id ?? null;
  const accounts = useQuery({ queryKey: ['hrm', 'fund', companyId], enabled: companyId !== null, queryFn: ({ signal }) => fundApi.accounts(companyId ?? '', signal) });
  const close = useMutation({
    mutationFn: (id: string) => fundApi.close(id),
    onSuccess: async () => { toast.success(t('fnd.closed')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'fund'] }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!companyId) return <div className="erp-page"><PageHeader title={t('fnd.title')} /><ErrorPanel level={1} message={t('fnd.denied')} /></div>;
  const canWrite = writable && can('hrm.provident_fund_accounts.create', companyId);
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('fnd.title')} description={t('fnd.description')} />
      <div className="erp-row">
        {readable.length > 1 && <SelectField label={t('fnd.company')} options={readable.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={setPicked} />}
        {canWrite && <OpenAccount companyId={companyId} />}
        {writable && can('hrm.provident_fund_ledger.allocate', companyId) && <Allocate companyId={companyId} />}
      </div>
      {accounts.isPending ? <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('fnd.loading')}</span></>
        : accounts.isError ? <ErrorPanel message={accounts.error instanceof ApiProblem && accounts.error.status === 403 ? t('fnd.denied') : t('fnd.error')} reference={accounts.error instanceof ApiProblem ? accounts.error.reference : null}
          action={<Button variant="secondary" onPress={() => { void accounts.refetch(); }}>{t('fnd.retry')}</Button>} />
        : accounts.data.accounts.length === 0 ? <EmptyState title={t('fnd.empty')} />
        : (
          <ScrollRegion label={t('fnd.table')}>
            <table className="erp-table erp-run-table">
              <caption className="erp-visually-hidden">{t('fnd.table')}</caption>
              <thead><tr><th scope="col">{t('fnd.col.employee')}</th><th scope="col">{t('fnd.col.scheme')}</th><th scope="col">{t('fnd.col.opened')}</th><th scope="col">{t('fnd.col.status')}</th><th scope="col">{t('fnd.col.balance')}</th><th scope="col">{t('fnd.col.actions')}</th></tr></thead>
              <tbody>
                {accounts.data.accounts.map((a) => (
                  <tr key={a.id}>
                    <th scope="row">{a.employeeNo}<span className="erp-muted"> · {a.name}</span></th>
                    <td>{a.schemeCode}</td><td>{shown.day(a.openedOn)}</td><td>{t(`fnd.status.${a.status}` as MessageKey)}{a.transfer && <p className="erp-muted">{t(`fnd.transfer.${a.transfer}` as MessageKey)}</p>}</td>
                    <td>{a.balance === undefined ? t('fnd.hiddenShort') : shown.money(a.balance, a.currencyCode)}</td>
                    <td>
                      <div className="erp-row">
                        {can('hrm.provident_fund_ledger.read', companyId) && <StatementDialog account={a} />}
                        {writable && can('hrm.provident_fund_ledger.create', companyId) && <RequestEntry account={a} />}
                        {writable && can('hrm.provident_fund_accounts.update', companyId) && a.status === 'active' && a.balance === 0 && (
                          <Button variant="secondary" isPending={close.isPending} onPress={() => close.mutate(a.id)}>{t('fnd.closeAccount')}</Button>
                        )}
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </ScrollRegion>
        )}
    </div>
  );
}

function OpenAccount({ companyId }: { companyId: string }) {
  const { t } = useText();
  const toast = useToast();
  const queryClient = useQueryClient();
  const refusal = useRefusal();
  const [employee, setEmployee] = useState<{ id: string; label: string } | null>(null);
  const [scheme, setScheme] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const open = useMutation({
    mutationFn: () => fundApi.open(employee?.id ?? '', scheme.trim()),
    onSuccess: async () => { toast.success(t('fnd.opened')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'fund', companyId] }); },
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('fnd.open.title')} trigger={<Button variant="primary">{t('fnd.open.title')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('fnd.cancel')}</Button>
          <Button variant="primary" isPending={open.isPending} isDisabled={!employee || scheme.trim() === ''} onPress={() => open.mutate(undefined, { onSuccess: close })}>{t('fnd.open.save')}</Button>
        </>
      )}>
      <EmployeePicker label={t('fnd.col.employee')} mode="employment" value={employee} onChange={setEmployee} isRequired />
      <TextField label={t('fnd.col.scheme')} value={scheme} onChange={setScheme} isRequired help={t('fnd.open.schemeHelp')} />
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function RequestEntry({ account }: { account: FundAccount }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const [kind, setKind] = useState<EntryKind>('withdrawal');
  const [amount, setAmount] = useState('');
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const send = useMutation({
    mutationFn: () => fundApi.request(account.id, { kind, amount: Number(amount), date: date?.toString() ?? '', reason: reason.trim() === '' ? null : reason.trim() }),
    onSuccess: () => toast.success(t('fnd.pending')),
    onError: (e) => setProblem(refusal(e)),
  });
  return (
    <Dialog title={t('fnd.entry.title')} trigger={<Button variant="secondary">{t('fnd.entry.open')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('fnd.cancel')}</Button>
          <Button variant="primary" isPending={send.isPending} isDisabled={!date || amount.trim() === '' || Number.isNaN(Number(amount))} onPress={() => send.mutate(undefined, { onSuccess: close })}>{t('fnd.entry.save')}</Button>
        </>
      )}>
      <p className="erp-muted">{account.employeeNo} · {account.name} · {account.schemeCode}</p>
      <SelectField label={t('fnd.col.entry')} options={ENTRY_KINDS.map((k) => ({ id: k, label: t(`fnd.kind.${k}` as MessageKey) }))} value={kind} onChange={(id) => setKind(id as EntryKind)} />
      <TextField label={t('fnd.col.amount')} inputMode="numeric" value={amount} onChange={setAmount} isRequired help={kind === 'adjustment' ? t('fnd.entry.signed') : undefined} />
      <DateField label={t('fnd.col.date')} isRequired value={date} onChange={(v) => setDate(v ? parseDate(v.toString()) : null)} />
      <TextField label={t('fnd.col.reason')} value={reason} onChange={setReason} isRequired={kind === 'adjustment'} />
      <Banner tone="info">{t('fnd.entry.second')}</Banner>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}

function Allocate({ companyId }: { companyId: string }) {
  const { t } = useText();
  const shown = useShown();
  const toast = useToast();
  const refusal = useRefusal();
  const [scheme, setScheme] = useState('');
  const [rate, setRate] = useState('');
  const [date, setDate] = useState<CalendarDate | null>(null);
  const [reason, setReason] = useState('');
  const [preview, setPreview] = useState<AllocationPreview | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const input = () => ({ companyId, schemeCode: scheme.trim(), ratePercent: Number(rate), date: date?.toString() ?? '', reason: reason.trim() === '' ? null : reason.trim() });
  const show = useMutation({ mutationFn: () => fundApi.preview(input()), onSuccess: (p) => { setProblem(null); setPreview(p); }, onError: (e) => { setPreview(null); setProblem(refusal(e)); } });
  const ask = useMutation({ mutationFn: () => fundApi.allocate(input()), onSuccess: () => toast.success(t('fnd.pending')), onError: (e) => setProblem(refusal(e)) });
  const again = (preview?.earlier ?? []).length > 0;
  const ready = scheme.trim() !== '' && rate.trim() !== '' && !Number.isNaN(Number(rate)) && date !== null;
  return (
    <Dialog title={t('fnd.alloc.title')} trigger={<Button variant="secondary">{t('fnd.alloc.title')}</Button>}
      actions={(close) => (
        <>
          <Button variant="secondary" onPress={close}>{t('fnd.cancel')}</Button>
          <Button variant="secondary" isPending={show.isPending} isDisabled={!ready} onPress={() => show.mutate()}>{t('fnd.alloc.preview')}</Button>
          <Button variant="primary" isPending={ask.isPending} isDisabled={!ready || !preview || preview.shares.length === 0 || (again && reason.trim() === '')} onPress={() => ask.mutate(undefined, { onSuccess: close })}>{t('fnd.alloc.ask')}</Button>
        </>
      )}>
      <p className="erp-muted">{t('fnd.alloc.help')}</p>
      <TextField label={t('fnd.col.scheme')} value={scheme} onChange={(v) => { setScheme(v); setPreview(null); }} isRequired />
      <TextField label={t('fnd.alloc.rate')} inputMode="numeric" value={rate} onChange={(v) => { setRate(v); setPreview(null); }} isRequired />
      <DateField label={t('fnd.col.date')} isRequired value={date} onChange={(v) => { setDate(v ? parseDate(v.toString()) : null); setPreview(null); }} />
      <TextField label={t('fnd.col.reason')} value={reason} onChange={setReason} isRequired={again} maxLength={500} />
      {preview && (
        <div className="erp-stack">
          {again && (
            <Banner tone="warning">
              <p>{t('fnd.alloc.again')}</p>
              <ul>{preview.earlier?.map((x, i) => <li key={i}>{t('fnd.alloc.again.one', { day: shown.day(x.on), rate: x.rate, count: x.accounts })}</li>)}</ul>
            </Banner>
          )}
          <p>{t('fnd.alloc.total')}: <strong>{preview.total === null ? t('fnd.hiddenShort') : String(preview.total)}</strong> · {t('fnd.alloc.accounts')}: {preview.shares.length}</p>
          {preview.shares.length === 0 && <Banner tone="info">{t('fnd.alloc.none')}</Banner>}
          {(preview.leftOut ?? []).length > 0 && (
            <Banner tone="warning">
              <p>{t('fnd.alloc.leftOut')}</p>
              <ul>{preview.leftOut?.map((x) => <li key={x.accountId}><bdi>{x.employeeNo} · {x.name}</bdi>: {x.balance === null ? t('fnd.hiddenShort') : shown.money(x.balance, x.currencyCode)}</li>)}</ul>
            </Banner>
          )}
        </div>
      )}
      <Banner tone="info">{t('fnd.entry.second')}</Banner>
      {problem && <Banner tone="danger">{problem}</Banner>}
    </Dialog>
  );
}
