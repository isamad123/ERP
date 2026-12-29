// Shared pieces of the field task screens (slice S1.67c): the refusal text, the status chip, due dates in the company's calendar, the list of a task's assignees and the
// filters of a task list. A person is always shown by employee number (the answers carry nothing else, R-992).
import { StatusChip } from '@erp/ui';
import { formatDate, formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { TaskStatus } from '../../api/tasks';
import { STATUS_TONE } from './tasks-model';
import './tasks-messages';
import { EngineProvider, type EngineApi } from '@erp/engine';
import { sendText } from '../../api/client';

const engine: EngineApi = { send: sendText };
/** The engine's way to the server, which the company's own task fields are read through (FR-HRM-TFA-65). */
export const WithEngine = ({ children }: { children: React.ReactNode }) => <EngineProvider api={engine}>{children}</EngineProvider>;

export const TASKS_KEY = ['hrm', 'tasks'] as const;

export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('tf.error.network') : server(error.key) ?? t('tf.error.generic');
    return t('tf.error.generic');
  };
}

export const isDenied = (error: unknown): boolean => error instanceof ApiProblem && (error.status === 403 || error.status === 404);

export function TaskStatusChip({ status, overdue }: { status: TaskStatus; overdue?: boolean }) {
  const { t } = useText();
  return (
    <span className="erp-row erp-wrap">
      <StatusChip status={STATUS_TONE[status]} label={t(`tf.status.${status}` as MessageKey)} />
      {overdue && <StatusChip status="blocked" label={t('tf.overdue')} />}
    </span>
  );
}

/** Company dates and moments in the person's language, zone and numerals. */
export function useWhen() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang: 'en' | 'ur' = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    date: (d: string | null | undefined) => (d ? <bdi>{formatDate(d.length === 10 ? `${d}T12:00:00Z` : d, lang, d.length === 10 ? 'UTC' : timeZone, numbers)}</bdi> : null),
    moment: (d: string | null | undefined) => (d ? <bdi>{formatDateTime(d, lang, timeZone, numbers)}</bdi> : null),
  };
}

export function People({ items }: { items: { employeeNo: string }[] }) {
  const { t } = useText();
  if (items.length === 0) return <span className="erp-muted">{t('tf.noAssignees')}</span>;
  return <span>{items.map((p, i) => <span key={p.employeeNo}>{i > 0 && ', '}<bdi>{p.employeeNo}</bdi></span>)}</span>;
}
