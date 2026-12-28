// Financial years (slice S1.97 item 3; FR-KRN-ORG-05, R-1705): a company's fiscal calendars, a year with its periods, and the status of each period. A closed period is closed for good: the dialog says so
// before it is done, and the server never opens it again. Nothing in payroll or attendance follows these periods in Release 1 (R-2946). Every rule is the server's.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, EmptyState, PageHeader, SelectField, StatusChip, SwitchField, TextAreaField, TextField, type Status } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { companyApi, type FiscalCalendar, type FiscalPeriod, type PeriodStatus } from '../../api/company';
import type { Names } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { cleanNames, NamePair } from '../admin/config-parts';
import '../admin/config-messages';
import { Meanwhile } from '../../app/answer';
import { useFormats } from '../admin/ops-parts';
import { Day, isDay, Loaded, SaveDialog, Table } from './company-parts';

const KEY = ['org', 'fiscal'];
const PATTERNS = ['monthly', 'four_four_five', 'four_five_four', 'five_four_four', 'thirteen_periods'] as const;
const CHIP: Record<PeriodStatus, Status> = { future: 'draft', open: 'active', soft_closed: 'on_hold', closed: 'inactive' };
/** The moves of a period (the server refuses any other). */
type Move = 'open' | 'reopen' | 'soft_closed' | 'closed';
const MOVES: Record<PeriodStatus, Move[]> = { future: ['open'], open: ['soft_closed'], soft_closed: ['reopen', 'closed'], closed: [] };

export default function FinancialYearsScreen() {
  const { t } = useText();
  const { me, can, writable, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  const f = useFormats();
  useDocumentTitle(t('co.fy.title'));
  const companies = me.companies.filter((c) => can('org.fiscal_calendars.read', c.id));
  const [picked, setPicked] = useState<string | null>(null);
  const [chosen, setChosen] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const companyId = picked ?? companies.find((c) => c.id === activeCompany?.id)?.id ?? companies[0]?.id ?? '';
  const manage = writable && companyId !== '' && can('org.fiscal_calendars.manage', companyId);
  const list = useQuery({ queryKey: [...KEY, 'calendars', companyId], queryFn: ({ signal }) => companyApi.calendars(companyId, signal), enabled: companyId !== '' });
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('co.fy.title')} description={t('co.fy.description')} actions={manage ? <Button variant="primary" onPress={() => setAdding(true)}>{t('co.fy.new')}</Button> : undefined} />
      {companies.length > 1 && <SelectField label={t('co.company')} options={companies.map((c) => ({ id: c.id, label: companyName(c, locale), detail: c.code }))} value={companyId} onChange={(id) => { setPicked(id); setChosen(null); }} />}
      {companyId === '' ? <EmptyState title={t('co.denied')} /> : (
        <Loaded query={list}>{(calendars) => {
          const calendar = calendars.find((c) => c.id === chosen) ?? calendars[0];
          if (!calendar) return <EmptyState title={t('co.fy.none')}>{t('co.fy.none.body')}</EmptyState>;
          return (
            <>
              {calendars.length > 1 && <SelectField label={t('co.fy.calendar')} options={calendars.map((c) => ({ id: c.id, label: f.name(c.nameI18n, c.code), detail: c.code }))} value={calendar.id} onChange={setChosen} />}
              <Calendar key={calendar.id} calendar={calendar} manage={manage} />
            </>
          );
        }}</Loaded>
      )}
      {adding && <CalendarDialog companyId={companyId} onClose={() => setAdding(false)} />}
    </div>
  );
}

function useMonth() {
  const { locale } = useLocaleSettings();
  return (month: number) => new Intl.DateTimeFormat(locale === 'ur' ? 'ur' : 'en', { month: 'long', timeZone: 'UTC' }).format(new Date(Date.UTC(2001, month - 1, 1)));
}

function Calendar({ calendar, manage }: { calendar: FiscalCalendar; manage: boolean }) {
  const { t } = useText();
  const f = useFormats();
  const month = useMonth();
  const [year, setYear] = useState<string | null>(null);
  const [adding, setAdding] = useState(false);
  const [move, setMove] = useState<{ period: FiscalPeriod; action: Move } | null>(null);
  const query = useQuery({ queryKey: [...KEY, 'periods', calendar.id], queryFn: ({ signal }) => companyApi.periods(calendar.id, signal) });
  const nameOf = (p: FiscalPeriod) => t(p.isAdjustment ? 'co.fy.adjustment' : 'co.fy.period', { number: p.number });
  return (
    <section className="erp-stack" aria-labelledby="fy-calendar">
      <h2 id="fy-calendar" className="erp-h2"><bdi>{f.name(calendar.nameI18n, calendar.code)}</bdi></h2>
      <p className="erp-muted">{t('co.fy.facts', { pattern: t(`co.fy.pattern.${calendar.pattern}`), month: month(calendar.startMonth), adjustments: calendar.adjustmentPeriods })}</p>
      <Loaded query={query}>{(periods) => {
        const years = [...new Set(periods.map((p) => p.fiscalYear))].sort((a, b) => b - a);
        const shown = years.find((y) => String(y) === year) ?? years.find((y) => periods.some((p) => p.fiscalYear === y && p.status === 'open')) ?? years[0];
        const rows = periods.filter((p) => p.fiscalYear === shown).sort((a, b) => a.number - b.number);
        const last = periods.reduce<FiscalPeriod | null>((x, p) => (x === null || p.endsOn > x.endsOn ? p : x), null);
        return (
          <>
            <div className="erp-row erp-wrap">
              {years.length > 0 && <SelectField label={t('co.fy.year')} options={years.map((y) => ({ id: String(y), label: String(y) }))} value={String(shown)} onChange={setYear} />}
              {manage && <Button variant="secondary" onPress={() => setAdding(true)}>{t('co.fy.year.new')}</Button>}
            </div>
            {rows.length === 0 ? <EmptyState title={t('co.fy.year.none')} /> : (
              <Table label={t('co.fy.table', { year: String(shown) })} heads={[t('co.fy.col.period'), t('co.from'), t('co.fy.lastDay'), t('co.state'), t('co.actions')]}>
                {rows.map((p) => (
                  <tr key={p.id}>
                    <th scope="row">{nameOf(p)}</th><td>{f.day(p.startsOn)}</td><td>{f.day(p.endsOn)}</td>
                    <td><StatusChip status={CHIP[p.status]} label={t(`co.fy.status.${p.status}`)} />{p.closedAt && <span className="erp-small erp-muted"> {t('co.fy.closedOn', { when: f.when(p.closedAt), reason: p.closeReason ?? '' })}</span>}</td>
                    <td>{manage && <div className="erp-row erp-wrap">{MOVES[p.status].map((action) => <Button key={action} variant="secondary" aria-label={t('co.fy.move.aria', { action: t(`co.fy.move.${action}`), period: nameOf(p) })} onPress={() => setMove({ period: p, action })}>{t(`co.fy.move.${action}`)}</Button>)}</div>}</td>
                  </tr>
                ))}
              </Table>
            )}
            {adding && <YearDialog calendar={calendar} after={last} onClose={() => setAdding(false)} />}
          </>
        );
      }}</Loaded>
      {move && <MoveDialog {...move} now={query.data?.find((p) => p.id === move.period.id) ?? move.period} name={`${nameOf(move.period)}, ${move.period.fiscalYear}`} onClose={() => setMove(null)} />}
    </section>
  );
}

function CalendarDialog({ companyId, onClose }: { companyId: string; onClose: () => void }) {
  const { t } = useText();
  const month = useMonth();
  const [code, setCode] = useState('');
  const [name, setName] = useState<Names>({});
  const [pattern, setPattern] = useState<string | null>(null);
  const [start, setStart] = useState<string | null>(null);
  const [adjustments, setAdjustments] = useState('0');
  const [tried, setTried] = useState(false);
  const need = (missing: boolean) => (tried && missing ? t('co.need') : null);
  return (
    <SaveDialog title={t('co.fy.new')} action={t('co.save')} done={t('co.saved')} reload={[KEY]} onClose={onClose}
      ready={() => { setTried(true); return code.trim() !== '' && (name.en ?? '').trim() !== '' && pattern !== null && start !== null; }}
      send={() => companyApi.addCalendar({ companyId, code: code.trim(), name: cleanNames(name), pattern: pattern ?? '', startMonth: Number(start), adjustmentPeriods: Number(adjustments) })}>
      <p className="erp-muted">{t('co.fy.new.help')}</p>
      <TextField label={t('co.code')} isCode isRequired maxLength={40} value={code} onChange={setCode} error={need(code.trim() === '')} />
      <NamePair label={t('co.name')} value={name} onChange={setName} errors={{ en: need(!(name.en ?? '').trim()) ?? undefined }} />
      <SelectField label={t('co.fy.pattern')} isRequired options={PATTERNS.map((p) => ({ id: p, label: t(`co.fy.pattern.${p}`) }))} value={pattern} onChange={setPattern} error={need(pattern === null)} />
      <SelectField label={t('co.fy.startMonth')} isRequired options={Array.from({ length: 12 }, (_, i) => ({ id: String(i + 1), label: month(i + 1) }))} value={start} onChange={setStart} error={need(start === null)} />
      <SelectField label={t('co.fy.adjustments')} help={t('co.fy.adjustments.help')} options={['0', '1', '2', '3', '4'].map((n) => ({ id: n, label: n }))} value={adjustments} onChange={setAdjustments} />
    </SaveDialog>
  );
}

const pad = (n: number) => String(n).padStart(2, '0');

/** A year to set up. After the first one the fields start from where the last year ended; the server checks the first day and that no two years overlap. */
function YearDialog({ calendar, after, onClose }: { calendar: FiscalCalendar; after: FiscalPeriod | null; onClose: () => void }) {
  const { t } = useText();
  const next = after ? new Date(`${after.endsOn}T00:00:00Z`) : null;
  next?.setUTCDate(next.getUTCDate() + 1);
  const [year, setYear] = useState(after ? String(after.fiscalYear + 1) : '');
  const [from, setFrom] = useState(next ? `${next.getUTCFullYear()}-${pad(next.getUTCMonth() + 1)}-${pad(next.getUTCDate())}` : '');
  const [long, setLong] = useState(false);
  const [tried, setTried] = useState(false);
  const good = /^\d{4}$/.test(year);
  return (
    <SaveDialog title={t('co.fy.year.new')} action={t('co.save')} done={t('co.fy.year.done', { year })} reload={[KEY]} onClose={onClose}
      ready={() => { setTried(true); return good && isDay(from); }} send={() => companyApi.addYear(calendar.id, { fiscalYear: Number(year), startsOn: from, fiftyThreeWeeks: long })}>
      <p className="erp-muted">{t('co.fy.year.help')}</p>
      <TextField label={t('co.fy.year')} help={t('co.fy.year.label')} isRequired inputMode="numeric" maxLength={4} value={year} onChange={setYear} error={tried && !good ? t('co.need') : null} />
      <Day label={t('co.fy.firstDay')} value={from} onChange={setFrom} error={tried && !isDay(from) ? t('co.need') : null} />
      {calendar.pattern !== 'monthly' && <SwitchField label={t('co.fy.long')} isSelected={long} onChange={setLong} />}
    </SaveDialog>
  );
}

/** `period` as it stood when the button was pressed, `now` as it was read last: its version is the one that is sent. */
function MoveDialog({ period, now, action, name, onClose }: { period: FiscalPeriod; now: FiscalPeriod; action: Move; name: string; onClose: () => void }) {
  const { t } = useText();
  const [reason, setReason] = useState('');
  const [tried, setTried] = useState(false);
  const closing = action === 'closed';
  return (
    <SaveDialog title={t('co.fy.move.aria', { action: t(`co.fy.move.${action}`), period: name })} action={t(`co.fy.move.${action}`)} danger={closing} done={t('co.saved')} reload={[KEY]} onClose={onClose}
      ready={() => { setTried(true); return !closing || reason.trim() !== ''; }} send={() => companyApi.movePeriod(period.id, { status: action === 'reopen' ? 'open' : action, reason: closing ? reason.trim() : null, rowVersion: now.rowVersion })}>
      <Meanwhile values={[[t('co.state'), t(`co.fy.status.${period.status}`), t(`co.fy.status.${action === 'reopen' ? 'open' : action}`), t(`co.fy.status.${now.status}`)]]} />
      {closing && <Banner tone="warning" title={t('co.fy.close.final')}>{t('co.fy.close.body')}</Banner>}
      {action !== 'closed' && <p>{t(`co.fy.explain.${action}`)}</p>}
      {closing && <TextAreaField label={t('co.fy.close.reason')} isRequired value={reason} onChange={setReason} maxLength={1000} error={tried && reason.trim() === '' ? t('co.need') : null} />}
    </SaveDialog>
  );
}
