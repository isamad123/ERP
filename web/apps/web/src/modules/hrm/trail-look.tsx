// Looking at another person (slice S1.81d, CR-199 Part B; R-1941, R-1949, R-2212): a supervisor sees exactly what the company's rules show their role, up to seven days;
// HR sees one person's one day after the acceptable use, with a reason. Nothing is asked until the button is pressed, because every look is logged, and nothing is kept
// when a choice changes.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, SelectField, Skeleton, TextAreaField, TextField } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { trailsApi, type PersonTrailDay, type TeamSession, type TeamTrail } from '../../api/trails';
import { useCompanyChoice } from './live-parts';
import { DaySessions } from './trail-day';
import { numbersIn, useEmployeeNumbers } from './trail-numbers';
import { CONFIDENTIAL, Gaps, LongTable, TRAILS_KEY, TrailMapView, useTrailFormat, useTrailRefusal } from './trail-parts';

const toDay = (v: unknown): CalendarDate | null => (v ? parseDate(String(v)) : null);
const MAX_PURPOSE = 500;

function usePeople(company: string, date: string | undefined, ready: boolean) {
  return useQuery({ queryKey: [...TRAILS_KEY, 'people', company, date], queryFn: ({ signal }) => trailsApi.people(company, date, signal), enabled: !!company && ready, ...CONFIDENTIAL });
}

/**
 * Who is looked at: a choice only while the list in force holds it (review M2), else the employee number typed for somebody beyond the list's first ones (review M1).
 * Never a person the page no longer names.
 */
function useChoice(company: string, people: ReturnType<typeof usePeople>) {
  const [person, setPerson] = useState('');
  const [number, setNumber] = useState('');
  const listed = people.data?.people ?? [];
  const truncated = (people.data?.total ?? 0) > listed.length;
  const lookup = useEmployeeNumbers(company, truncated ? number : '', [], []);
  const chosen = listed.some((p) => p.employmentId === person) ? person : '';
  const many = numbersIn(number).length > 1;
  // Choosing in one field empties the other, and two numbers name nobody (L9): the page never names two people.
  return {
    setPerson: (id: string) => { setPerson(id); setNumber(''); },
    setNumber: (text: string) => { setNumber(text); setPerson(''); },
    number, many, truncated, lookup, chosen,
    person: truncated && number.trim() ? (many || lookup.pending ? '' : lookup.found[0] ?? '') : chosen,
  };
}

function BeyondList({ choice, people, onChange }: { choice: ReturnType<typeof useChoice>; people: ReturnType<typeof usePeople>; onChange: () => void }) {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  if (!choice.truncated || !people.data) return null;
  return (
    <>
      <p className="erp-small">{t('trail.people.first', { shown: f.count(people.data.people.length), total: f.count(people.data.total) })}</p>
      <TextField label={t('trail.number.other')} value={choice.number} onChange={(v) => { choice.setNumber(v); onChange(); }}
        error={choice.many ? t('trail.number.one') : choice.lookup.unknown.length > 0 ? t('trail.numbers.unknown', { list: choice.lookup.unknown.join(', ') }) : choice.lookup.error ? refusal(choice.lookup.error) : null} />
    </>
  );
}

function usePersonOptions(people: ReturnType<typeof usePeople>) {
  const { t } = useText();
  return [{ id: '', label: t('trail.pick') }, ...(people.data?.people ?? []).map((p) => ({
    id: p.employmentId, label: `${p.name ? `${p.employeeNo} · ${p.name}` : p.employeeNo}${p.state ? ` (${t(`trail.answer.${p.state}` as MessageKey)})` : ''}`,
  }))];
}

export function TeamLook() {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const { company, setCompany, options } = useCompanyChoice();
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [to, setTo] = useState<CalendarDate | null>(null);
  const [purpose, setPurpose] = useState('');
  // A day typed only in part (M3, L11): then nothing is asked, neither the list nor a look. Only an empty field means today.
  const [fromTyping, setFromTyping] = useState(false);
  const [toTyping, setToTyping] = useState(false);
  const typing = fromTyping || toTyping;
  const day = (to ?? from)?.toString();
  const people = usePeople(company, day, !typing);
  const persons = usePersonOptions(people);
  const choice = useChoice(company, people);
  const person = choice.person;
  const today = people.data?.date ?? '';
  const look = useMutation({
    mutationFn: () => trailsApi.team({ employmentId: person, from: (from ?? to)?.toString() ?? today, to: day ?? today, purpose: purpose.trim() || undefined }),
    gcTime: 0,
  });
  const changed = <T,>(set: (v: T) => void) => (v: T) => { set(v); look.reset(); };
  return (
    <div className="erp-stack">
      <form className="erp-row erp-loc-controls" onSubmit={(e) => { e.preventDefault(); if (person && !typing) look.mutate(); }}>
        {options.length > 1 && <SelectField label={t('trail.company')} options={options} value={company} onChange={changed((v: string) => { setCompany(v); choice.setPerson(''); choice.setNumber(''); })} />}
        <DateField label={t('trail.from')} value={from} onChange={changed((v: unknown) => setFrom(toDay(v)))} onUnfinished={changed(setFromTyping)} />
        <DateField label={t('trail.to')} help={t('trail.team.days')} value={to} onChange={changed((v: unknown) => setTo(toDay(v)))} onUnfinished={changed(setToTyping)} />
        <SelectField label={t('trail.employee')} options={persons} value={choice.chosen} onChange={changed(choice.setPerson)} />
        <BeyondList choice={choice} people={people} onChange={() => look.reset()} />
        <TextAreaField label={t('trail.purpose.optional')} value={purpose} onChange={changed(setPurpose)} maxLength={MAX_PURPOSE} />
        <Button variant="primary" type="submit" isDisabled={!person || typing} isPending={look.isPending}>{t('trail.show')}</Button>
      </form>
      {people.isLoading && <Skeleton lines={3} />}
      {people.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(people.error)} />}
      {people.data?.total === 0 && <EmptyState title={t('trail.nobody')}>{t('trail.nobody.body')}</EmptyState>}
      {look.isError && (look.error instanceof ApiProblem && look.error.status === 404
        ? <EmptyState title={t('trail.team.notShown')} />
        : <ErrorPanel title={t('trail.error.title')} message={refusal(look.error)} />)}
      {look.data && <TeamAnswer data={look.data} />}
      {!typing && <p className="erp-small erp-muted">{t('trail.logged', { day: from && to && from.compare(to) !== 0 ? `${f.day(from.toString())} – ${f.day(to.toString())}` : day ? f.day(day) : t('trail.today') })}</p>}
    </div>
  );
}

function TeamAnswer({ data }: { data: TeamTrail }) {
  const { t } = useText();
  const f = useTrailFormat();
  const shows = new Intl.ListFormat(f.lang).format([data.shows.periods && t('trail.shows.periods'), data.shows.route && t('trail.shows.route'), data.shows.times && t('trail.shows.times')].filter((x): x is string => !!x));
  return (
    <div className="erp-stack">
      <p role="status">{t('trail.team.shows', { list: shows })}</p>
      {data.sessions.length === 0 ? <EmptyState title={t('trail.empty')} /> : data.sessions.map((s, i) => (
        <TeamSessionCard key={s.sessionId ?? `${s.date}-${i}`} s={s} no={i + 1} data={data} label={t('trail.caption', { employee: data.employeeNo, day: f.day(s.date) })} />
      ))}
    </div>
  );
}

function TeamSessionCard({ s, no, data, label }: { s: TeamSession; no: number; data: TeamTrail; label: string }) {
  const { t } = useText();
  const f = useTrailFormat();
  const id = `trail-team-${no}`;
  const stretches = (s.line ?? []).map((l) => l.map(([latitude, longitude]) => ({ latitude, longitude })));
  const places = s.places ?? [];
  const ends = [places[0], places.length > 1 ? places[places.length - 1] : undefined].flatMap((p) => (p ? [p] : []));
  return (
    <section className="erp-card erp-stack erp-trail-card" aria-labelledby={id}>
      <h3 id={id}>{`${f.day(s.date)} · ${t('trail.session', { no })}`}</h3>
      {s.openedAt && <p>{t('trail.period', { from: f.instant(s.openedAt), to: s.closedAt ? f.instant(s.closedAt) : t('trail.running') })}</p>}
      {stretches.length > 0 && (
        <TrailMapView label={label} map={data.map} stretches={stretches}
          markers={ends.map((p, i) => ({ id: `${no}-${i}`, point: { latitude: p.place[0], longitude: p.place[1] }, label: t(i === 0 ? 'trail.start' : 'trail.stop', { at: f.instant(p.at) }) }))} />
      )}
      {places.length > 0 && (
        <LongTable caption={t('trail.places', { no })} head={[t('trail.time'), t('trail.place')]} rows={places} row={(p, i) => (
          <tr key={i}><th scope="row">{f.instant(p.at)}</th><td><span dir="ltr">{`${f.coordinate(p.place[0], 4)}, ${f.coordinate(p.place[1], 4)}`}</span></td></tr>
        )} />
      )}
      {s.gaps && <Gaps gaps={s.gaps} />}
    </section>
  );
}

export function HrLook() {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const { company, setCompany, options } = useCompanyChoice();
  const [day, setDay] = useState<CalendarDate | null>(null);
  const [purpose, setPurpose] = useState('');
  const [typing, setTyping] = useState(false);
  const date = day?.toString();
  const people = usePeople(company, date, !typing);
  const persons = usePersonOptions(people);
  const choice = useChoice(company, people);
  const person = choice.person;
  const look = useMutation({ mutationFn: () => trailsApi.person({ employmentId: person, date: date ?? people.data?.date ?? '', purpose: purpose.trim() }), gcTime: 0 });
  const changed = <T,>(set: (v: T) => void) => (v: T) => { set(v); look.reset(); };
  const gate = look.error instanceof ApiProblem && look.error.status === 409 && look.error.key === 'errors.hrm.trail.use_not_acknowledged';
  return (
    <div className="erp-stack">
      <form className="erp-row erp-loc-controls" onSubmit={(e) => { e.preventDefault(); if (person && !typing && purpose.trim()) look.mutate(); }}>
        {options.length > 1 && <SelectField label={t('trail.company')} options={options} value={company} onChange={changed((v: string) => { setCompany(v); choice.setPerson(''); choice.setNumber(''); })} />}
        <DateField label={t('trail.day')} value={day} onChange={changed((v: unknown) => setDay(toDay(v)))} onUnfinished={changed(setTyping)} />
        <SelectField label={t('trail.employee')} options={persons} value={choice.chosen} onChange={changed(choice.setPerson)} />
        <BeyondList choice={choice} people={people} onChange={() => look.reset()} />
        <TextAreaField label={t('trail.purpose')} help={t('trail.purpose.help')} isRequired value={purpose} onChange={changed(setPurpose)} maxLength={MAX_PURPOSE} />
        <Button variant="primary" type="submit" isDisabled={!person || typing || !purpose.trim()} isPending={look.isPending}>{t('trail.show')}</Button>
      </form>
      {people.isLoading && <Skeleton lines={3} />}
      {people.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(people.error)} />}
      {people.data?.total === 0 && <EmptyState title={t('trail.nobody')}>{t('trail.nobody.body')}</EmptyState>}
      {gate && <UseGate onAcknowledged={() => look.mutate()} onClose={() => look.reset()} />}
      {look.isError && !gate && <ErrorPanel title={t('trail.error.title')} message={refusal(look.error)} />}
      {look.data && <HrAnswer data={look.data} />}
      {!typing && <p className="erp-small erp-muted">{t('trail.logged', { day: date ? f.day(date) : t('trail.today') })}</p>}
    </div>
  );
}

function HrAnswer({ data }: { data: PersonTrailDay }) {
  const { t } = useText();
  const f = useTrailFormat();
  const label = t('trail.caption', { employee: data.employeeNo, day: f.day(data.date) });
  return data.sessions.length === 0 ? <EmptyState title={t('trail.empty')} /> : <DaySessions sessions={data.sessions} map={data.map} label={label} />;
}

/** The acceptable use of work trails, read and accepted once before the first look (R-1942). */
function UseGate({ onAcknowledged, onClose }: { onAcknowledged: () => void; onClose: () => void }) {
  const { t, server } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const client = useQueryClient();
  const use = useQuery({ queryKey: [...TRAILS_KEY, 'use'], queryFn: ({ signal }) => trailsApi.use(signal) });
  const accept = useMutation({
    mutationFn: (version: number) => trailsApi.acknowledgeUse(version, f.lang),
    onSuccess: async () => { await client.invalidateQueries({ queryKey: [...TRAILS_KEY, 'use'] }); onAcknowledged(); },
  });
  return (
    <Dialog title={server('hrm.trail.use.title') ?? t('trail.use')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isDisabled={!use.data} isPending={accept.isPending} onPress={() => { if (use.data) accept.mutate(use.data.version); }}>{t('trail.use.accept')}</Button>
      </>)}>
      {use.isPending && <Skeleton lines={4} />}
      {use.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(use.error)} />}
      {accept.isError && <Banner tone="danger" title={refusal(accept.error)}>{null}</Banner>}
      <p className="erp-loc-use">{server('hrm.trail.use.body')}</p>
    </Dialog>
  );
}
