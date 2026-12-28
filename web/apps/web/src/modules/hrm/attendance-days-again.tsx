// Working a person's days out again (slice S1.99; FR-HRM-ATT-10, R-3047): after a rule, a roster or a punch changed. The page asks for a range and then says what became of each day in numbers, and why days were left as they are; a
// locked day never changes. Doing it twice does no harm, so after a lost answer the person may simply press again.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, CANCELLED, unclear } from '../../api/client';
import { attendanceDaysApi, type WorkedDay } from '../../api/attendance-days';
import { useShell } from '../../shell/context';
import { KEY, useDay, useRefusal, useToday } from './attendance-own';

const MOST = 62; // the server's own limit of one request

export function WorkOutAgain({ employmentId, companyId, from, to }: { employmentId: string; companyId?: string | undefined; from: string; to: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const [open, setOpen] = useState(false);
  if (!can('hrm.attendance_days.process', companyId ?? null)) return null;
  return (
    <>
      <div><Button isDisabled={!writable} onPress={() => setOpen(true)}>{t('atd.again.open')}</Button></div>
      {open && <AgainDialog employmentId={employmentId} from={from} to={to} onClose={() => setOpen(false)} />}
    </>
  );
}

function AgainDialog({ employmentId, from, to, onClose }: { employmentId: string; from: string; to: string; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const client = useQueryClient();
  const today = useToday();
  const [first, setFirst] = useState<CalendarDate | null>(parseDate(from));
  const [last, setLast] = useState<CalendarDate | null>(parseDate(to));
  const [unfinished, setUnfinished] = useState({ first: false, last: false });
  const [busy, setBusy] = useState(false);
  const [problem, setProblem] = useState<string | null>(null);
  const [days, setDays] = useState<WorkedDay[] | null>(null);
  const a = first?.toString() ?? '';
  const b = last?.toString() ?? '';
  const whole = !unfinished.first && !unfinished.last && a !== '' && b !== '';
  const wrong = !whole ? null : b < a ? t('atd.again.order') : b > today ? t('atd.again.future') : first && last && last.compare(first) + 1 > MOST ? t('atd.again.long', { count: MOST }) : null;
  const run = async () => {
    setBusy(true);
    setProblem(null);
    setDays(null);
    try { setDays((await attendanceDaysApi.again(employmentId, a, b)).days); } catch (e) {
      setProblem(e instanceof ApiProblem && e.key === CANCELLED ? t(CANCELLED) : unclear(e) ? t('atd.again.unsure') : refusal(e));
    } finally { setBusy(false); void client.invalidateQueries({ queryKey: KEY }); }
  };
  const change = (set: (v: CalendarDate | null) => void) => (v: unknown) => { set(v as CalendarDate | null); setDays(null); };
  return (
    <Dialog title={t('atd.again.open')} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<><Button variant="secondary" isDisabled={busy} onPress={onClose}>{t(days ? 'common.close' : 'atd.cancel')}</Button><Button variant="primary" isPending={busy} isDisabled={!whole || wrong !== null} onPress={() => { void run(); }}>{t('atd.again.run')}</Button></>)}>
      <div className="erp-stack">
        <p>{t('atd.again.help')}</p>
        <DateField label={t('atd.again.from')} isRequired value={first} onChange={change(setFirst)} onUnfinished={(u) => setUnfinished((x) => ({ ...x, first: u }))} />
        <DateField label={t('atd.again.to')} isRequired value={last} onChange={change(setLast)} onUnfinished={(u) => setUnfinished((x) => ({ ...x, last: u }))} error={wrong} />
        {problem && <Banner tone="danger">{problem}</Banner>}
        {days && <Outcome days={days} />}
      </div>
    </Dialog>
  );
}

function Outcome({ days }: { days: WorkedDay[] }) {
  const { t, server } = useText();
  const { numbers, locale } = useLocaleSettings();
  const day = useDay();
  const of = (status: WorkedDay['status']) => days.filter((d) => d.status === status);
  const left = new Map<string, WorkedDay[]>();
  for (const d of of('skipped')) left.set(d.reason ?? '', [...(left.get(d.reason ?? '') ?? []), d]);
  const count = (n: number) => ({ count: n, shown: formatInteger(n, numbers) });
  return (
    <div className="erp-stack">
      <Banner tone={of('written').length > 0 ? 'success' : 'info'}>{t('atd.again.written', count(of('written').length))} {t('atd.again.unchanged', count(of('unchanged').length))}</Banner>
      {left.size > 0 && (<>
        <p>{t('atd.again.skipped', count(of('skipped').length))}</p>
        <ul>{[...left].map(([reason, rows]) => <li key={reason}>{server(reason) ?? t('atd.why.unknown')} <span className="erp-muted">({rows.length > 3 ? t('atd.again.days', count(rows.length)) : rows.map((r) => day(r.date)).join(locale === 'ur' ? '، ' : ', ')})</span></li>)}</ul>
      </>)}
    </div>
  );
}
