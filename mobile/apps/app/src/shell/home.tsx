// The phone's home (S1.79e, R-2203; FR-HRM-MOB-30, -31, -33, MUX-03, -05, -09): greeting, check-in, quick actions, what waits for the person, leave balance, then the rest.
// It only shows what the server's existing reads answered and opens the existing screens; it holds no business rule, takes no punch itself and shows no amount of pay.
import { View, StyleSheet } from 'react-native';
import { dayChip, minutesSince } from '@erp/mobile-api-client';
import { formatDay, formatNumber, formatTime, hasMessage } from '@erp/mobile-i18n';
import type { Language, MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import type { RuntimeState, ShellRuntime } from './runtime';
import { freshnessMinutes, quickActions } from './widgets';
import type { MobileWidget, WidgetState } from './widgets';
import { Body, Button, Card, Chip, Page, useLook } from './ui';
import type { Translate } from './ui';

type Data = Record<string, never>;
interface Names { [language: string]: string }

const named = (name: Names, language: Language) => name[language] ?? name.en ?? Object.values(name)[0] ?? '';
const word = (t: Translate, key: string, fallback: MessageKey) => t((hasMessage(key) ? key : fallback) as MessageKey);

/** Is the copy from today, in the company's time zone? A status of yesterday is never shown as today's. */
function sameDay(a: Date, b: Date, timeZone: string): boolean {
  const day = new Intl.DateTimeFormat('en-GB', { timeZone, year: 'numeric', month: 'numeric', day: 'numeric' });
  return day.format(a) === day.format(b);
}

function CheckIn({ data, fetchedAt, runtime, state, now }: { data: Data | null; fetchedAt: string | null; runtime: ShellRuntime; state: RuntimeState; now: Date }) {
  const { t, language } = useLook();
  const current = data !== null && fetchedAt !== null && sameDay(new Date(fetchedAt), now, state.timeZone);
  const day = current ? (data as unknown as { day: { result: string | null; firstIn: string | null; lastOut: string | null; shift: { name: Names; start: string | null; end: string | null } | null } | null }).day : null;
  const chip = dayChip({ result: day?.result ?? null });
  const at = (v: string) => formatTime(language, new Date(v), state.timeZone);
  return (
    <View style={styles.list}>
      {current ? <Chip label={word(t, `att.chip.${chip.code}`, 'att.chip.not_processed')} tone={chip.tone} /> : <Body muted>{t('home.never')}</Body>}
      {day?.shift ? <Body>{t('att.day.shift', { name: `${named(day.shift.name, language)}${day.shift.start && day.shift.end ? ` ${day.shift.start.slice(0, 5)}–${day.shift.end.slice(0, 5)}` : ''}` })}</Body> : null}
      {day?.firstIn ? <Body muted>{t('att.day.in_out', { first: at(day.firstIn), last: day.lastOut ? at(day.lastOut) : '–' })}</Body> : null}
      {/* The punch itself is on the attendance screen, with its notice and location steps: two taps from home (MUX-03). */}
      <Button label={t(day?.firstIn && !day.lastOut ? 'att.punch.out' : 'home.punch')} onPress={() => runtime.open('erpmobile://attendance')} />
    </View>
  );
}

function Waiting({ data, open, runtime, state }: { data: Data; open: number; runtime: ShellRuntime; state: RuntimeState }) {
  const { t, language } = useLook();
  const d = data as unknown as { approvals: number; returned: number; asked?: number; requests: { title: Names; link: string }[]; tasks: number; overdue: number; next: { id: string; title: string; dueDate: string | null }[] };
  const workspace = (['manager', 'hr'] as const).find((w) => runtime.may(w === 'hr' ? 'hrm.workspace.hr' : 'hrm.team.read', 'hrm.core', `workspace.${w}`));
  const tasks = runtime.may('hrm.tasks.update', 'hrm.tasks', 'tasks');
  return (
    <View style={styles.list}>
      {d.approvals + d.returned + (d.asked ?? 0) + open + (tasks ? d.tasks : 0) === 0 ? <Body muted>{t('home.waiting.none')}</Body> : null}
      {d.approvals > 0 ? <Body>{t('home.approvals', { count: d.approvals })}</Body> : null}
      {d.approvals > 0 ? (workspace ? <Button label={t('home.approvals.open')} secondary onPress={() => runtime.open(`erpmobile://workspace.${workspace}`)} /> : <Body muted>{t('home.approvals.web')}</Body>) : null}
      {d.asked && runtime.screens.has('requests.sent') ? <Button label={`${t('req.q.title')} (${formatNumber(language, d.asked)})`} onPress={() => runtime.open('/sent-requests')} /> : null}
      {d.returned > 0 ? <Body>{t('home.returned', { count: d.returned })}</Body> : null}
      {d.requests.map((r, i) => <Button key={i} label={named(r.title, language) || t('nav.requests')} secondary onPress={() => runtime.open(r.link)} />)}
      {open > 0 ? <Button label={t('home.exceptions', { count: open })} secondary onPress={() => runtime.open('erpmobile://attendance')} /> : null}
      {tasks && d.tasks > 0 ? <Body>{t('home.tasks', { count: d.tasks, overdue: d.overdue })}</Body> : null}
      {tasks ? d.next.map((x) => <Button key={x.id} label={x.dueDate ? t('home.task.due', { title: x.title, date: formatDay(language, x.dueDate) }) : x.title} secondary onPress={() => runtime.open(`erpmobile://tasks/${x.id}`)} />) : null}
      {state.sync?.rejected ? <Body>{t('status.rejected', { count: state.sync.rejected })}</Body> : null}
    </View>
  );
}

function Leave({ data, runtime }: { data: Data; runtime: ShellRuntime }) {
  const { t, language } = useLook();
  const d = data as unknown as { balances: { name: Names; unit: string; balance: number }[]; pending: number; holidays: { date: string; name: Names }[] };
  return (
    <View style={styles.list}>
      {d.balances.length === 0 ? <Body muted>{t('lv.balance.empty')}</Body> : null}
      {d.balances.map((b, i) => <Body key={i}>{`${named(b.name, language)}: ${t((hasMessage(`lv.unit.${b.unit}`) ? `lv.unit.${b.unit}` : 'lv.unit.day') as MessageKey, { value: formatNumber(language, b.balance) })}`}</Body>)}
      {d.pending > 0 ? <Body>{t('home.pending_leave', { count: d.pending })}</Body> : null}
      {d.holidays.map((h) => <Body key={h.date} muted>{t('home.holiday', { name: named(h.name, language), date: formatDay(language, h.date) })}</Body>)}
      <Button label={t('nav.leave')} secondary onPress={() => runtime.open('erpmobile://leave')} />
    </View>
  );
}

function Basic({ code, data, now, open }: { code: string; data: Data; now: Date; open: (link: string) => void }) {
  const { t } = useLook();
  const d = data as unknown as { items?: { id: string; title: string }[]; unread?: number; available?: boolean; latest?: string | null; waiting?: number; at?: string | null };
  switch (code) {
    case 'notifications': {
      const items = d.items ?? [];
      return items.length === 0 ? <Body muted>{t('widget.notifications.empty')}</Body> : (
        <View style={styles.list}>
          <Body muted>{t('widget.notifications.unread', { count: Number(d.unread ?? 0) })}</Body>
          {items.map((i) => <Button key={i.id} label={i.title} secondary onPress={() => open(`erpmobile://home.notices/${i.id}`)} />)}
          <Button label={t('widget.notifications.title')} onPress={() => open('erpmobile://home.notices')} />
        </View>
      );
    }
    case 'payslip_notice':
      return (
        <View style={styles.list}>
          <Body>{d.available ? t('widget.payslip.available') : t('widget.payslip.none')}</Body>
          {typeof d.latest === 'string' ? <Body muted>{t('widget.payslip.latest', { period: d.latest })}</Body> : null}
        </View>
      );
    case 'pending_sync':
      return <Body>{t('widget.pending.body', { waiting: Number(d.waiting ?? 0) })}</Body>;
    case 'last_synced':
      return <Body>{typeof d.at === 'string' ? t('sync.last', { minutes: minutesSince(d.at, now) ?? 0 }) : t('widget.synced.never')}</Body>;
    default:
      return null;
  }
}

export function Home({ runtime, state, now }: { runtime: ShellRuntime; state: RuntimeState; now: Date }) {
  const { t } = useLook();
  const open = Number((state.widgets.find((x) => x.widget.code === 'check_in')?.state.data as { open?: number } | null)?.open ?? 0);
  
  const body = (widget: MobileWidget, w: WidgetState) => {
    const data = w.data as Data | null;
    if (widget.code === 'quick_actions') return quickActions(runtime.may).map(([label, to]) => <Button key={to} label={t(label)} secondary onPress={() => runtime.open(`erpmobile://${to}`)} />);
    if (widget.code === 'check_in') return <CheckIn data={data} fetchedAt={w.fetchedAt} runtime={runtime} state={state} now={now} />;
    // A card that is never kept says it needs the connection rather than showing what it last heard.
    if (data === null || (widget.offline === 'online_only' && w.error !== null)) {
      return <Body muted>{w.error === 'errors.client.offline' ? t('widget.offline') : w.error ? t('widget.error') : t('home.never')}</Body>;
    }
    if (widget.code === 'waiting') return <Waiting data={data} open={open} runtime={runtime} state={state} />;
    if (widget.code === 'leave_balance') return <Leave data={data} runtime={runtime} />;
    return <Basic code={widget.code} data={data} now={now} open={(link) => runtime.open(link)} />;
  };
  return (
    <Page title={state.name ? t('home.greeting', { name: state.name }) : t('home.title')}>
      <Button label={state.syncing ? t('sync.syncing') : t('home.refresh')} secondary busy={state.syncing} onPress={() => void runtime.syncNow(true)} />
      {state.widgets.length === 0 ? <Body muted>{t('home.empty')}</Body> : null}
      {state.widgets.map(({ widget, state: w }) => {
        const age = freshnessMinutes(w, now);
        return (
          <Card key={widget.code} title={t(widget.title)}>
            {body(widget, w)}
            {widget.offline !== 'local' ? <Body muted>{age === null ? t('home.never') : t('home.freshness', { minutes: age })}</Body> : null}
          </Card>
        );
      })}
    </Page>
  );
}

const styles = StyleSheet.create({ list: { gap: theme.scale.space2 } });
