// What the employee screens share (slice S1.21a): the addresses, the status chip and the readable error of a refusal.
import { StatusChip, type Status } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import './employees-messages';

export const DRAFTS_KEY = ['hrm', 'hire-drafts'] as const;
export const EMPLOYEES_PATH = '/people/employees';
/** Many employees into one pay group (S1.87b); also the link of a bulk update's approval. */
export const BULK_PATH = `${EMPLOYEES_PATH}/bulk`;
export const UNFINISHED_PATH = '/people/unfinished-hires';
export const EMPLOYMENT_STATUSES = ['pre_joining', 'active', 'on_notice', 'separated', 'cancelled'] as const;
const TONE: Record<string, Status> = { pre_joining: 'pending', active: 'active', on_notice: 'on_hold', separated: 'inactive', cancelled: 'rejected' };

export function EmploymentStatus({ status }: { status: string }) {
  const { t } = useText();
  return <StatusChip status={TONE[status] ?? 'info'} label={t(`emp.status.${status}` as MessageKey)} />;
}

/** A day (`yyyy-MM-dd`) as the person reads it. */
export function useDay(): (day: string) => string {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (day) => formatDate(`${day}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

/** The words for a refused request: the server's text for its key, or a plain sentence when there is none or the network failed. */
export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('emp.error.network') : server(error.key) ?? t('emp.error.generic');
    return t('emp.error.generic');
  };
}
