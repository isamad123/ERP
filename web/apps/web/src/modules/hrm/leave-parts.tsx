// Pieces shared by the leave screens (slice S1.33a; FR-HRM-LVE-04 to -06): status chips, leave type labels with their colour token, quantities, the day-by-day list with
// the server's explanation of each day, the ledger entries behind a balance, and the refusal text of the server's answers. Colour is never the only sign: a dot is
// always next to the name, and status and sandwich marks carry text and an icon.
import './leave.css';
import type { ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Layers } from 'lucide-react';
import { leaveTypes, type LeaveType } from '@erp/generated/api/hrm';
import { StatusChip, type Status, ScrollRegion } from '@erp/ui';
import { formatDate, formatDecimal, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import type { LedgerEntry, LeaveDetails } from '../../api/leave';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import './leave-messages';
import { everyPage } from '../../api/every-page';

export type RequestStatus = LeaveDetails['status'];

/** A calendar day in the person's language and digits. */
export function useDay(): (iso: string) => string {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (iso) => formatDate(`${iso}T12:00:00Z`, locale === 'ur' ? 'ur' : 'en', timeZone, numbers);
}

const CHIP: Record<RequestStatus, Status> = { draft: 'draft', submitted: 'pending', approved: 'approved', rejected: 'rejected', cancel_requested: 'pending', cancelled: 'inactive' };

/** `sentBack`: a draft that an approver returned is not a new draft, and says so. */
export function LeaveStatus({ status, sentBack = false }: { status: RequestStatus; sentBack?: boolean }) {
  const { t } = useText();
  return <StatusChip status={sentBack ? 'pending' : CHIP[status]} label={t(`leave.status.${sentBack ? 'returned' : status}` as MessageKey)} />;
}

/** The server's words for an answer that refused (a key, or a text of its own), else a general line. */
export function useLeaveRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('leave.error.network');
      const first = Object.values(error.fieldErrors)[0]?.[0];
      return server(error.key) ?? (first ? server(first) : null) ?? t('leave.error.generic');
    }
    return t('leave.error.generic');
  };
}

const ISO = /^\d{4}-\d{2}-\d{2}$/;

/** Every reason of a refused request in plain words: the one reason with the facts the server gave (`hrm.leave.detail.<name>`), and each field's reasons. */
export function useReasons(): (error: string | null, errors: Record<string, string[]> | null, details: Record<string, unknown> | null) => string[] {
  const { t, server } = useText();
  const { numbers } = useLocaleSettings();
  const day = useDay();
  return (error, errors, details) => {
    const out: string[] = [];
    if (error) {
      // `reason` is a person's own words only beside a restriction; elsewhere it is a code.
      const facts = Object.entries(details ?? {}).filter(([k, v]) => v !== null && (k !== 'reason' || details?.restriction))
        .map(([k, v]) => server(`hrm.leave.detail.${k}`, { value: typeof v === 'number' ? formatDecimal(String(v), numbers) : ISO.test(String(v)) ? day(String(v)) : String(v) }));
      out.push([server(error) ?? t('leave.error.generic'), ...facts].filter(Boolean).join(' '));
    }
    for (const keys of Object.values(errors ?? {})) for (const key of keys) out.push(server(key) ?? t('leave.error.generic'));
    return [...new Set(out)];
  };
}

/** The leave types of a company by id (colour token, unit, rules), from the generated list. */
export function useLeaveTypes(companyId: string, activeOnly = false) {
  return useQuery({
    queryKey: ['hrm', 'leave', 'types', companyId, activeOnly],
    queryFn: () => everyPage((page) => leaveTypes.list({ companyId, ...page, ...(activeOnly ? { isActive: true } : {}) })),
    enabled: !!companyId,
    staleTime: 60_000,
  });
}

export function typeNameOf(type: Pick<LeaveType, 'nameI18n' | 'code'> | undefined, locale: string): string {
  return type ? nameOf(type.nameI18n, locale) || type.code : '';
}

/** The name of a leave type with its colour dot (the dot is decoration: the name is always there). */
export function TypeLabel({ name, token }: { name: string; token: string | null | undefined }) {
  return (
    <span className="erp-row">
      <span className="erp-leave-dot" data-token={token ?? 'neutral'} aria-hidden="true" />
      <bdi>{name}</bdi>
    </span>
  );
}

/** "2 days", "1 day", "3 hours" in the person's number style. */
export function useQuantity(): (value: number | string | null | undefined, unit: string | undefined) => string {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  return (value, unit) => {
    if (value === null || value === undefined) return '';
    const n = Number(value);
    const shown = formatDecimal(String(value), numbers);
    return t(unit === 'hour' ? 'leave.qty.hours' : 'leave.qty.days', { count: Math.abs(n), n: shown });
  };
}

export interface DayRow { date: string; quantity: number; kind: string; text: string | null }

/** The days of a request one by one, with the server's explanation of each (sandwich days and days that are not counted are marked). */
export function DayList({ days, unit }: { days: DayRow[]; unit: string | undefined }) {
  const { t } = useText();
  const day = useDay();
  const qty = useQuantity();
  return (
    <ScrollRegion className="erp-leave-scroll" label={t('leave.days.caption')}>
      <table className="erp-table erp-leave-table">
        <caption className="erp-visually-hidden">{t('leave.days.caption')}</caption>
        <thead><tr><th scope="col">{t('leave.days.date')}</th><th scope="col">{t('leave.days.counted')}</th><th scope="col">{t('leave.days.why')}</th></tr></thead>
        <tbody>
          {days.map((d) => (
            <tr key={d.date}>
              <td><bdi>{day(d.date)}</bdi></td>
              <td>{qty(d.quantity, unit)}</td>
              <td>
                {d.kind === 'sandwich' && <span className="erp-chip" data-tone="info"><Layers size={14} aria-hidden="true" />{t('leave.day.sandwich')}</span>}
                {d.kind === 'off' && <span className="erp-chip" data-tone="neutral">{t('leave.day.off')}</span>}
                {d.text ? <span> {d.text}</span> : null}
              </td>
            </tr>))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

/** The ledger entries behind a balance: date, what it was, the quantity with its sign, the reason or period, and when it expires. */
export function EntryList({ entries, unit }: { entries: LedgerEntry[]; unit: string | undefined }) {
  const { t, server } = useText();
  const { numbers } = useLocaleSettings();
  const day = useDay();
  if (entries.length === 0) return <p className="erp-muted">{t('leave.entries.empty')}</p>;
  return (
    <ScrollRegion className="erp-leave-scroll" label={t('leave.entries.caption')}>
      <table className="erp-table erp-leave-table">
        <caption className="erp-visually-hidden">{t('leave.entries.caption')}</caption>
        <thead><tr><th scope="col">{t('leave.entries.date')}</th><th scope="col">{t('leave.entries.what')}</th><th scope="col">{t('leave.entries.quantity')}</th><th scope="col">{t('leave.entries.note')}</th></tr></thead>
        <tbody>
          {entries.map((e) => (
            <tr key={e.id}>
              <td><bdi>{day(e.entryDate)}</bdi></td>
              <td>{server(e.explanation) ?? e.kind}</td>
              <td><bdi dir="ltr">{e.quantity > 0 ? '+' : ''}{formatDecimal(String(e.quantity), numbers)}</bdi> {unit === 'hour' ? t('leave.unit.hours') : t('leave.unit.days')}</td>
              <td>{[e.reason, e.period, e.expiresOn ? t('leave.entries.expires', { date: day(e.expiresOn) }) : null, e.reversedById ? t('leave.entries.reversed') : null].filter(Boolean).join(' · ')}</td>
            </tr>))}
        </tbody>
      </table>
    </ScrollRegion>
  );
}

/** The facts of one request, for its page and for the approver: who, when, how much, why, and who applied. */
export function LeaveFacts({ d, type }: { d: LeaveDetails; type?: ReactNode }) {
  const { t } = useText();
  const { me } = useShell();
  const day = useDay();
  const qty = useQuantity();
  const mine = d.appliedBy === me.userId;
  const part = (p: string) => t(`leave.part.${p}` as MessageKey);
  const oneDay = d.startDate === d.endDate;
  return (
    <>
      <dt>{t('leave.facts.employee')}</dt><dd><bdi>{d.employeeName ? `${d.employeeName} (${d.employeeNo})` : d.employeeNo}</bdi></dd>
      {type && <><dt>{t('leave.facts.type')}</dt><dd>{type}</dd></>}
      <dt>{t('leave.facts.dates')}</dt><dd><bdi>{oneDay ? day(d.startDate) : t('leave.period', { from: day(d.startDate), to: day(d.endDate) })}</bdi></dd>
      {(d.startPart !== 'full' || d.endPart !== 'full') && <><dt>{t('leave.facts.parts')}</dt><dd>{oneDay ? part(d.startPart) : `${part(d.startPart)} / ${part(d.endPart)}`}</dd></>}
      <dt>{t('leave.facts.counted')}</dt><dd>{d.unit === 'hour' && d.hours !== null ? qty(d.hours, 'hour') : qty(d.days, d.unit)}</dd>
      <dt>{t('leave.facts.reason')}</dt><dd>{d.reason ? <bdi>{d.reason}</bdi> : t('leave.facts.none')}</dd>
      <dt>{t('leave.facts.appliedBy')}</dt><dd>{t(`leave.facts.${d.onBehalf ? (mine ? 'onBehalf.you' : 'onBehalf.other') : mine ? 'self.you' : 'self'}` as MessageKey)}</dd>
    </>
  );
}

/** The balance before and after a request. */
export function LeaveSum({ of, unit }: { of: { balance: number | null; pending: number | null; returned?: number | null; after: number | null }; unit: string }) {
  const { t } = useText();
  const qty = useQuantity();
  return (
    <>
      {of.balance !== null && <><dt>{t('leave.preview.before')}</dt><dd>{qty(of.balance, unit)}</dd></>}
      {!!of.pending && <><dt>{t('leave.preview.pending')}</dt><dd>{qty(of.pending, unit)}</dd></>}
      {!!of.returned && <><dt>{t('leave.preview.returned')}</dt><dd>{qty(of.returned, unit)}</dd></>}
      {of.after !== null && <><dt>{t('leave.preview.after')}</dt><dd data-strong><strong>{qty(of.after, unit)}</strong></dd></>}
    </>
  );
}
