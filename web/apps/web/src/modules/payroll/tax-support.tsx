// Shared pieces of the income tax screens (slice S1.36b): the plain-words text of a refusal (the server's words for its keys, line by line for a refused form), amounts and dates through the
// exact-decimal and date formatters, the status chips, a date field that keeps ISO text, and the proof files of a declaration or a certificate with their downloads. No figure is worked out here.
import { useQuery } from '@tanstack/react-query';
import { Download } from 'lucide-react';
import { parseDate } from '@internationalized/date';
import { DateField, IconButton, Skeleton, StatusChip, useToast, type Status } from '@erp/ui';
import { formatDate, formatDateTime, formatDecimal, formatInteger, formatMoney, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { proofFilesApi, type PROOF_OWNER, type ProofFile } from '../../api/attendance-requests';
import { fieldProblems } from './tax-model';
import './tax-messages';
import './runs.css';

export const TAX_PATH = '/payroll/tax';
export const declarationPath = (id: string) => `${TAX_PATH}/declarations/${encodeURIComponent(id)}`;

export const STATUS_CHIP: Record<string, Status> = { draft: 'draft', submitted: 'pending', verified: 'approved', rejected: 'rejected', pending: 'pending' };
const KNOWN_STATUSES = new Set(['draft', 'submitted', 'verified', 'rejected', 'pending']);

export const isDenied = (e: unknown) => e instanceof ApiProblem && e.status === 403;

/** S1.54c G3: the count of a per-unit credit line beside its kind (declared, and verified once decided); nothing for another kind. */
export function UnitsOf({ line }: { line: { declaredUnits?: number | null; verifiedUnits?: number | null; status: string } }) {
  const { t } = useText();
  const dates = useDates();
  if (line.declaredUnits == null) return null;
  return (
    <span className="erp-muted">{' '}{line.status === 'verified' && line.verifiedUnits != null
      ? t('tax.units.verified', { declared: dates.count(line.declaredUnits), verified: dates.count(line.verifiedUnits) })
      : t('tax.units.declared', { declared: dates.count(line.declaredUnits) })}</span>
  );
}

export function StatusOf({ status }: { status: string }) {
  const { t } = useText();
  return <StatusChip status={STATUS_CHIP[status] ?? 'info'} label={KNOWN_STATUSES.has(status) ? t(`tax.status.${status}` as MessageKey) : status} />;
}

/** The plain-words text of a refused request: the server's text for its key, and for a refused form each field's text with its line. */
export function useTaxRefusal() {
  const { t, server } = useText();
  const { numbers } = useLocaleSettings();
  return (error: unknown, prefix = 'lines'): string => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('tax.error.network');
      if (error.status === 403 && !error.key.startsWith('errors.hrm.tax.')) return t('tax.error.denied');
      if (error.key === 'errors.data.concurrency_conflict') return t('tax.error.stale');
      const fields = fieldProblems(error.fieldErrors, prefix);
      if (fields.length > 0) {
        return fields.map((f) => {
          const text = server(f.key) ?? t('tax.error.field');
          return f.line === null ? text : t('tax.error.line', { line: formatInteger(f.line, numbers), text });
        }).join(' ');
      }
      return server(error.errors[0] ?? error.key) ?? t('tax.error.generic');
    }
    return t('tax.error.generic');
  };
}

/** Amounts without a currency (a declaration or previous-employer income): the exact decimal with two places; null is shown as hidden. */
export function useAmount() {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  return (value: string | null | undefined): string => (value === null || value === undefined ? t('tax.hidden') : formatDecimal(value, numbers, 2));
}

export function useMoneyIn(currency: string) {
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (value: string | null | undefined): string => (value === null || value === undefined ? '—' : formatMoney(value, currency, lang, numbers));
}

export function useDates() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return {
    day: (d: string | null | undefined) => (d ? formatDate(`${d.slice(0, 10)}T12:00:00Z`, lang, timeZone, numbers) : '—'),
    at: (d: string | null | undefined) => (d ? formatDateTime(d, lang, timeZone, numbers) : '—'),
    /** A year as plain digits (no grouping separator). */
    year: (y: number | null | undefined) => (y === null || y === undefined ? '—' : formatInteger(y, numbers).replace(/[,٬]/g, '')),
    count: (n: number) => formatInteger(n, numbers),
  };
}

/** A date field that holds ISO text (yyyy-mm-dd). */
export function IsoDateField({ label, value, onChange, error, isRequired }: { label: string; value: string; onChange: (iso: string) => void; error?: string | null; isRequired?: boolean }) {
  let parsed = null;
  try { parsed = value ? parseDate(value) : null; } catch { parsed = null; }
  return <DateField label={label} value={parsed} {...(error ? { error } : {})} {...(isRequired ? { isRequired } : {})} onChange={(v) => onChange(v ? v.toString() : '')} />;
}

type FileOwner = typeof PROOF_OWNER.tax | typeof PROOF_OWNER.previousEmployer;

export const filesKey = (owner: FileOwner, ownerId: string) => ['hrm', 'tax', 'files', owner, ownerId];

export function useOwnerFiles(owner: FileOwner, ownerId: string | null) {
  return useQuery({ queryKey: filesKey(owner, ownerId ?? ''), queryFn: ({ signal }) => proofFilesApi.list(owner, ownerId as string, signal), enabled: !!ownerId, retry: false });
}

export function useDownload() {
  const { t } = useText();
  const toast = useToast();
  return async (file: Pick<ProofFile, 'id' | 'fileName'>) => {
    try {
      const url = URL.createObjectURL(await proofFilesApi.content(file.id));
      const link = document.createElement('a');
      link.href = url;
      link.download = file.fileName;
      document.body.append(link);
      link.click();
      link.remove();
      URL.revokeObjectURL(url);
    } catch {
      toast.error(t('tax.files.downloadError'));
    }
  };
}

/** The named files (by id) of an owner, each with its download; an id the list does not hold is said as "a file". */
export function FileList({ owner, ownerId, ids }: { owner: FileOwner; ownerId: string; ids: readonly string[] }) {
  const { t } = useText();
  const files = useOwnerFiles(owner, ownerId);
  const download = useDownload();
  if (ids.length === 0) return <span className="erp-muted">{t('tax.files.none')}</span>;
  if (files.isPending) return <Skeleton lines={1} />;
  return (
    <ul className="erp-stack" aria-label={t('tax.files.list')}>
      {ids.map((id) => {
        const file = files.data?.find((f) => f.id === id);
        return (
          <li key={id} className="erp-row erp-wrap">
            {file ? <><bdi>{file.fileName}</bdi><IconButton label={t('tax.files.download', { name: file.fileName })} icon={<Download size={16} aria-hidden="true" />} onPress={() => { void download(file); }} /></>
              : <span className="erp-muted">{t('tax.files.unnamed')}</span>}
          </li>
        );
      })}
    </ul>
  );
}
