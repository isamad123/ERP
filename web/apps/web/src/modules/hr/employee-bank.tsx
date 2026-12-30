// The payment accounts of an employment (slice S1.21a Build items 4 and 5, slice G4; FR-HRM-EMP-06, FR-HRM-EMP-18, GHR-02, R-233, R-3626): the share of the pay each account gets, add, change and stop. Numbers and
// IBANs are always masked in the list; "Show" (with the permission) fetches the full value once into the state of its row and logs it (R-3628). Every change is held for a second person while the customer's setting
// asks for it, and the screen says so and names the changes still waiting, the employee's own request among them. An approver sees only the last four characters in the approvals inbox (ruling R-233).
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ErrorPanel, ScrollRegion, Skeleton } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, lost } from '../../api/client';
import { employeesApi, type BankAccountRow } from '../../api/employees';
import { StaleNote } from '../../app/answer';
import { useShell } from '../../shell/context';
import { AccountDialog, StopDialog, useShare } from './employee-accounts';
import { useFullNumber } from './employee-accounts-reveal';
import { useBankOptions } from './employee-pickers';
import { useDay, useRefusal } from './employees-common';

type Open = { kind: 'edit'; target: BankAccountRow | null } | { kind: 'stop'; target: BankAccountRow };

export default function BankPanel({ employmentId, canWrite, canChange }: { employmentId: string; canWrite: boolean; canChange: boolean }) {
  const { t } = useText();
  const { writable } = useShell();
  const { numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const banks = useBankOptions();
  const [open, setOpen] = useState<Open | null>(null);
  const key = ['hrm', 'section', 'bank', employmentId];
  const list = useQuery({ queryKey: key, queryFn: ({ signal }) => employeesApi.bankAccounts(employmentId, signal) });
  if (list.isError && list.error instanceof ApiProblem && list.error.status === 403) return <EmptyState title={t('emp.section.denied')} />;
  const data = lost(list) ? undefined : list.data;
  const pending = data?.pending ?? [];
  const asked = pending.filter((p) => p.byEmployee).length;
  // Nobody changes their own accounts here (R-3712); the open form works on the account as it was read last (R-3714).
  const [mayAdd, mayChange] = [canWrite && !data?.own, canChange && !data?.own];
  const target = open?.target ? data?.items.find((a) => a.id === open.target?.id) ?? open.target : null;
  const form = data && {
    accounts: data.items, firstDay: data.firstDay, banks, send: (request: Parameters<typeof employeesApi.changeBank>[1]) => employeesApi.changeBank(employmentId, request),
    reread: () => queryClient.invalidateQueries({ queryKey: key }), onClose: () => setOpen(null),
  };
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <h2 className="erp-emp-h3">{t('emp.tab.bank')}</h2>
        {mayAdd && <Button variant="secondary" isDisabled={!writable || !data} onPress={() => setOpen({ kind: 'edit', target: null })}>{t('emp.section.add')}</Button>}
      </div>
      {data?.own && (canWrite || canChange) && <Banner tone="info">{t('bnk.own.hr')}</Banner>}
      {data && <StaleNote query={list} />}
      {pending.length > 0 && (
        <Banner tone="warning" title={t('emp.bank.pending', { count: pending.length })}>
          {t('emp.bank.pending.body')}{asked > 0 && <> {t('bnk.byEmployee', { count: asked, shown: formatInteger(asked, numbers) })}</>}
        </Banner>
      )}
      {list.isPending && <Skeleton />}
      {list.isError && !data && <ErrorPanel title={t('emp.error.load')} message={refusal(list.error)} />}
      {data && (data.items.length === 0 ? <EmptyState title={t('emp.bank.empty')} /> : (
        <ScrollRegion label={t('emp.tab.bank')}>
          <table className="erp-table erp-emp-table" aria-label={t('emp.tab.bank')}>
            <thead><tr>
              <th scope="col">{t('emp.field.paymentMode')}</th><th scope="col">{t('emp.field.bank')}</th><th scope="col">{t('emp.field.accountTitle')}</th><th scope="col">{t('emp.field.iban')}</th><th scope="col">{t('emp.field.accountNumber')}</th>
              <th scope="col">{t('bnk.col.share')}</th><th scope="col">{t('bnk.col.order')}</th><th scope="col">{t('emp.field.validFrom')}</th><th scope="col"><span className="erp-visually-hidden">{t('emp.col.actions')}</span></th>
            </tr></thead>
            <tbody>{data.items.map((a) => (
              <Row key={a.id} account={a} alone={data.items.filter((x) => !x.validTo).length === 1} bank={banks.find((b) => b.id === a.bankId)?.label ?? ''} seconds={data.revealSeconds}
                onChange={mayChange && !a.validTo ? () => setOpen({ kind: 'edit', target: a }) : undefined} onStop={mayChange && !a.validTo ? () => setOpen({ kind: 'stop', target: a }) : undefined} />
            ))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {form && open?.kind === 'edit' && <AccountDialog {...form} target={target} />}
      {form && open?.kind === 'stop' && target && <StopDialog {...form} target={target} />}
    </div>
  );
}

function Row({ account: a, alone, bank, seconds, onChange, onStop }: { account: BankAccountRow; alone: boolean; bank: string; seconds: number; onChange: (() => void) | undefined; onStop: (() => void) | undefined }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { numbers } = useLocaleSettings();
  const day = useDay();
  const share = useShare();
  const { full, asking, problem, press } = useFullNumber((signal) => employeesApi.revealBank(a.id, signal), seconds, useRefusal());
  const name = a.accountTitle ?? '';
  return (
    <tr>
      <td>{t(`bnk.mode.${a.paymentMode as 'cash'}`)}</td>
      <td>{bank}</td>
      <td><bdi>{name}</bdi></td>
      <td><bdi dir="ltr">{full?.iban ?? a.iban ?? ''}</bdi></td>
      <td><bdi dir="ltr">{full?.accountNumber ?? a.accountNumber ?? ''}</bdi></td>
      <td>{share(a, alone)}</td>
      <td>{a.priority === undefined ? '' : formatInteger(a.priority, numbers)}</td>
      <td>{a.validFrom && <bdi>{day(a.validFrom)}</bdi>}{a.validTo && <> – <bdi>{day(a.validTo)}</bdi></>}</td>
      <td>
        <div className="erp-row">
          {can('hrm.employee_bank_accounts.reveal') && (a.iban || a.accountNumber) && <Button variant="quiet" isPending={asking} onPress={press}>{t(full ? 'emp.section.hide' : 'emp.section.show', { name })}</Button>}
          {onChange && <Button variant="quiet" isDisabled={!writable} onPress={onChange}>{t('bnk.change')}</Button>}
          {onStop && <Button variant="quiet" isDisabled={!writable} onPress={onStop}>{t('emp.bank.end')}</Button>}
        </div>
        {problem && <Banner tone="danger">{problem}</Banner>}
      </td>
    </tr>
  );
}
