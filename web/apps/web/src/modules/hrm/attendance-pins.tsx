// HR's list of who has a PIN for the shared check-in screen, and giving out start codes (slice G21, R-3403, R-3408; FR-HRM-ATT-01): a tab of the attendance devices. HR sees that somebody has a PIN, never the PIN.
// The start codes stand in the state of this page only, from the answer until the window is closed; they are never a query or a mutation, and no address or title names them.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, SelectField, Skeleton, TextField } from '@erp/ui';
import { formatDate, formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { pinsApi, type PinRow, type StartCodes } from '../../api/attendance-pins';
import { StaleNote, useAnswerWords, useChange } from '../../app/answer';
import { useShell } from '../../shell/context';
import './devices-messages';
import './attendance-pin.css';

const SIZE = 50;
const STATES = ['none', 'waiting', 'set'] as const;

export default function KioskPinsTab({ company }: { company: string }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { writable } = useShell();
  const words = useAnswerWords(t('dev.pin.failed'));
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [state, setState] = useState('all');
  const [search, setSearch] = useState('');
  const [offset, setOffset] = useState(0);
  const [picked, setPicked] = useState<ReadonlyMap<string, PinRow>>(new Map());
  const [asking, setAsking] = useState(false);
  const [codes, setCodes] = useState<StartCodes | null>(null);
  const filter = { companyId: company, state: state === 'all' ? '' : state, search: search.trim(), limit: SIZE, offset };
  const list = useQuery({ queryKey: ['hrm', 'kiosk-pins', filter], queryFn: ({ signal }) => pinsApi.list(filter, signal), placeholderData: (before) => before });
  const change = useChange(words, () => list.refetch());
  const when = (time: string | null) => (time ? formatDateTime(time, lang, timeZone, numbers) : '');
  const restart = (set: (v: string) => void) => (v: string) => { set(v); setOffset(0); setPicked(new Map()); };
  if (list.isPending) return <Skeleton />;
  const data = list.data;
  if (!data) return <ErrorPanel title={t('dev.loadError')} message={words(list.error)} />;
  const off = data.pin === 'off';
  const may = writable && !off;
  const free = data.items.filter((p) => !p.isOwn);
  const all = free.length > 0 && free.every((p) => picked.has(p.employmentId));
  const pick = (rows: PinRow[], on: boolean) => setPicked((before) => {
    const next = new Map(before);
    for (const row of rows) { if (on) next.set(row.employmentId, row); else next.delete(row.employmentId); }
    return next;
  });
  const everybody = data.counts.set + data.counts.waiting + data.counts.none;
  const give = () => change.run(() => pinsApi.startCodes([...picked.keys()]), async (answer) => { setCodes(answer); setAsking(false); await list.refetch(); });
  const numberOf = (id: string) => picked.get(id)?.employeeNo ?? '';
  return (
    <div className="erp-stack">
      <Banner tone={off ? 'info' : data.pin === 'changeover' ? 'warning' : 'info'}
        title={t(`dev.pin.${data.pin}` as MessageKey, { date: data.pinNeededFrom ? formatDate(data.pinNeededFrom, lang, 'UTC', numbers) : '' })}>{off ? null : t('dev.pin.body')}</Banner>
      <StaleNote query={list} />
      <div className="erp-row erp-wrap">
        <SelectField label={t('dev.pin.show')} value={state} onChange={restart(setState)}
          options={[{ id: 'all', label: t('dev.pin.show.all', { count: everybody }) }, ...STATES.map((s) => ({ id: s, label: t(`dev.pin.show.${s}` as MessageKey, { count: data.counts[s] }) }))]} />
        <TextField label={t('dev.pin.search')} value={search} onChange={restart(setSearch)} isCode maxLength={40} />
      </div>
      {data.items.length === 0 ? <EmptyState title={t('dev.pin.empty')}>{t('dev.pin.empty.body')}</EmptyState> : (
        <>
          {may && (
            <div className="erp-row erp-wrap">
              <CheckboxField label={t('dev.pin.pickAll')} isSelected={all} onChange={(on) => pick(free, on)} isDisabled={free.length === 0} />
              <Button variant="primary" isDisabled={picked.size === 0} onPress={() => { change.clear(); setAsking(true); }}>{t('dev.pin.give', { count: picked.size })}</Button>
            </div>
          )}
          <table className="erp-table erp-table-stack" aria-label={t('dev.pin.list')}>
            <thead><tr>
              <th scope="col">{t('dev.pin.col.employee')}</th><th scope="col">{t('dev.pin.col.number')}</th><th scope="col">{t('dev.pin.col.state')}</th>{may && <th scope="col">{t('dev.pin.col.pick')}</th>}
            </tr></thead>
            <tbody>
              {data.items.map((p) => (
                <tr key={p.employmentId}>
                  <td className="erp-code">{p.employeeNo}</td><td className="erp-code">{p.numbers.join(', ')}</td>
                  <td>{t(`dev.pin.state.${p.state}` as MessageKey, { time: when(p.state === 'set' ? p.chosenAt : p.codeUntil) })}</td>
                  {may && <td>{p.isOwn ? t('dev.pin.own') : <CheckboxField label={t('dev.pin.pick', { employee: p.employeeNo })} isSelected={picked.has(p.employmentId)} onChange={(on) => pick([p], on)} />}</td>}
                </tr>
              ))}
            </tbody>
          </table>
          {data.total > SIZE && (
            <div className="erp-row erp-wrap">
              <span className="erp-muted">{t('dev.pin.page', { from: offset + 1, to: Math.min(offset + SIZE, data.total), total: data.total })}</span>
              <Button variant="quiet" isDisabled={offset === 0} onPress={() => setOffset(Math.max(0, offset - SIZE))}>{t('dev.pin.previous')}</Button>
              <Button variant="quiet" isDisabled={offset + SIZE >= data.total} onPress={() => setOffset(offset + SIZE)}>{t('dev.pin.next')}</Button>
            </div>
          )}
        </>
      )}
      <Dialog title={t('dev.pin.give.title')} isOpen={asking} onOpenChange={(open) => { if (!change.busy) setAsking(open); }}
        actions={(close) => (<>
          <Button variant="quiet" isDisabled={change.busy} onPress={close}>{t('dev.cancel')}</Button>
          <Button variant="primary" isPending={change.busy} onPress={() => { void give(); }}>{t('dev.pin.give.do')}</Button>
        </>)}>
        {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
        <p>{t('dev.pin.give.body', { count: picked.size })}</p>
        <p>{t('dev.pin.give.once')}</p>
      </Dialog>
      <Codes answer={codes} when={when} numberOf={numberOf} forget={() => { setCodes(null); setPicked(new Map()); }} />
    </div>
  );
}

/** The codes, shown once. Only the button closes this: a press beside the window must not lose them. */
function Codes({ answer, when, numberOf, forget }: { answer: StartCodes | null; when: (time: string) => string; numberOf: (id: string) => string; forget: () => void }) {
  const { t, server } = useText();
  if (!answer) return null;
  return (
    <Dialog title={t('dev.pin.codes.title')} isOpen onOpenChange={() => undefined}
      actions={() => (<>
        {answer.codes.length > 0 && <Button variant="secondary" onPress={() => window.print()}>{t('dev.pin.print')}</Button>}
        <Button variant="primary" onPress={forget}>{t('dev.pin.codes.close')}</Button>
      </>)}>
      {answer.refused.length > 0 && (
        <Banner tone="warning" title={t('dev.pin.codes.refused')}>
          <ul>{answer.refused.map((r) => <li key={r.employmentId}><bdi>{numberOf(r.employmentId)}</bdi>: {server(r.error) ?? t('dev.pin.failed')}</li>)}</ul>
        </Banner>
      )}
      {answer.codes.length > 0 && (
        <>
          <p className="erp-pin-codes">{t('dev.pin.codes.body')}</p>
          <table className="erp-table erp-table-stack" aria-label={t('dev.pin.codes.title')}>
            <thead><tr><th scope="col">{t('dev.pin.col.employee')}</th><th scope="col">{t('dev.pin.col.number')}</th><th scope="col">{t('dev.pin.codes.code')}</th><th scope="col">{t('dev.pin.codes.until')}</th></tr></thead>
            <tbody>
              {answer.codes.map((c) => (
                <tr key={c.employmentId}><td className="erp-code">{c.employeeNo}</td><td className="erp-code">{c.number}</td><td className="erp-code">{c.code}</td><td>{when(c.until)}</td></tr>
              ))}
            </tbody>
          </table>
        </>
      )}
    </Dialog>
  );
}
