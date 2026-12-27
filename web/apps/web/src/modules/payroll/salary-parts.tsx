// What the salary pages share (slice S1.86): how they read (amounts stay in memory only while they are on show), a refusal in the server's words, days, amounts and names, and a dialog that sends one
// change and stays open with the reason when it is refused.
import { useState, type ReactNode } from 'react';
import { parseDate } from '@internationalized/date';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, DateField, Dialog, ErrorPanel, SelectField, Skeleton } from '@erp/ui';
import { currencyDecimals, formatDate, formatDecimal, formatMoney, isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { nameIn } from '@erp/engine';
import { ApiProblem, unclear } from '../../api/client';
import type { Names } from '../../api/salary';
import { companyName, useShell } from '../../shell/context';
import './salary-messages';
import './runs.css';

export const COMPONENTS_PATH = '/payroll/components';
export const STRUCTURES_PATH = '/payroll/structures';
export const INPUTS_PATH = '/payroll/inputs';
export const SALARY_KEY = ['hrm', 'salary'];
/** Salary data is forgotten as soon as it is off the screen, and never asked for again behind the person's back (each read of a salary is logged). */
export const CONFIDENTIAL = { gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false, refetchOnReconnect: false } as const;

export function useShown() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const decimal = (value: string) => formatDecimal(value.includes('.') ? value.replace(/\.?0+$/, '') : value, numbers);
  return {
    day: (iso: string | null | undefined) => (iso ? formatDate(`${iso.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : ''),
    // Every digit that is kept is shown: 1,250.5075 is not 1,250.51 (review L3).
    money: (value: string, currency: string) => ((value.includes('.') ? value.replace(/0+$/, '').split('.')[1] ?? '' : '').length > currencyDecimals(currency)
      ? isolate(lang === 'ur' ? `${decimal(value)} ${currency}` : `${currency} ${decimal(value)}`) : formatMoney(value, currency, lang, numbers)),
    decimal,
    name: (names: Names) => nameIn(names, locale),
  };
}

/** Today in the time zone the person works in. */
export function useTodayIso(): string {
  const { timeZone } = useLocaleSettings();
  return new Intl.DateTimeFormat('en-CA', { timeZone, year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
}

/** The server's words for a refusal: each reason of a refused form once, else the text of its key. */
export function useSalaryRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => {
    if (!(e instanceof ApiProblem)) return t('sal.error');
    if (e.status === 0) return t('sal.offline');
    const fields = [...new Set(Object.values(e.fieldErrors).flat())].map((key) => server(key)).filter(Boolean);
    return fields.length > 0 ? fields.join(' ') : server(e.key) ?? t('sal.error');
  };
}

export function LoadProblem({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && (error.status === 403 || error.status === 404);
  return (
    <ErrorPanel message={t(denied ? 'sal.denied' : 'sal.loadError')} reference={error instanceof ApiProblem ? error.reference : null}
      action={denied ? undefined : <Button variant="secondary" onPress={retry}>{t('common.retry')}</Button>} />
  );
}

export const Loading = () => { const { t } = useText(); return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('sal.loading')}</span></>; };

/** A day kept as ISO text. */
export function DayField({ label, help, value, onChange, error, isRequired = true }: { label: string; help?: string; value: string; onChange: (iso: string) => void; error?: string | null; isRequired?: boolean }) {
  let day = null;
  try { day = value ? parseDate(value) : null; } catch { day = null; }
  return <DateField label={label} isRequired={isRequired} value={day} onChange={(v) => onChange(v ? v.toString() : '')} {...(help ? { help } : {})} {...(error ? { error } : {})} />;
}

/** The companies a permission covers, and the one in hand among them. */
export function useCompanies(permission: string) {
  const { me, can, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const options = me.companies.filter((c) => can(permission, c.id)).map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }));
  return { options, inHand: options.find((c) => c.id === activeCompany?.id)?.id ?? options[0]?.id ?? null };
}

export function CompanySelect({ options, value, onChange }: { options: { id: string; label: string }[]; value: string | null; onChange: (id: string) => void }) {
  const { t } = useText();
  return options.length > 1 ? <SelectField label={t('sal.company')} options={options} value={value} onChange={onChange} /> : null;
}

/** The text of a code of a closed list; a code this page does not know is shown as it is. */
export function useCode() {
  const { t } = useText();
  return (group: 'method' | 'proRata' | 'kind' | 'by' | 'source' | 'status', code: string): string => {
    const key = `sal.${group}.${code}`;
    const text = t(key as MessageKey);
    return text === key ? code : text;
  };
}

/** One change in a dialog: `ready` says whether it may be sent (it shows what is missing itself), `send` sends it; a refusal stays in the dialog in the server's words. */
export function ChangeDialog<T>({ title, action, help, reload = SALARY_KEY, ready, send, onDone, onClose, children }: {
  title: string; action: string; help?: string; reload?: readonly unknown[]; ready: () => boolean; send: () => Promise<T>; onDone: (answer: T) => Promise<void> | void; onClose: () => void; children: ReactNode;
}) {
  const { t } = useText();
  const refusal = useSalaryRefusal();
  const queryClient = useQueryClient();
  const [problem, setProblem] = useState<string | null>(null);
  // Without a clear answer nobody knows whether it was done: the page behind is read again, and what was typed stays.
  const request = useMutation({ mutationFn: send, gcTime: 0, onSuccess: onDone, onError: (e) => { setProblem(unclear(e) ? t('sal.unsure') : refusal(e)); if (unclear(e)) void queryClient.invalidateQueries({ queryKey: [...reload] }); } });
  return (
    <Dialog title={title} drawer isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('common.cancel')}</Button>
          <Button variant="primary" isPending={request.isPending} onPress={() => { setProblem(null); if (ready()) request.mutate(); }}>{action}</Button>
        </>
      )}>
      <div className="erp-stack">
        {help && <p className="erp-muted">{help}</p>}
        {children}
        {problem && <Banner tone="danger">{problem}</Banner>}
      </div>
    </Dialog>
  );
}
