// Who has a field journey (slice S1.81a, CR-199 Part A; R-1915 to R-1918): the assignments of a company and the form that makes, changes or ends one. The server counts the people, refuses an
// assignment of oneself, and says whether a second person has to approve; this screen shows its answers in words.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText } from '@erp/i18n';
import type { AssignmentRow, PolicyType } from '../../api/policies';
import { policiesApi } from '../../api/policies';
import { journeysApi, type JourneyAssignment, type JourneyPreview, type JourneyTarget, type JourneyWrite } from '../../api/location-journeys';
import type { RuleCondition } from '../../api/sites';
import { useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { draftOf, toInputs, type DraftCondition } from '../hr/policies-model';
import { useCompanyChoice, useOrgNames } from './live-parts';
import { LOCATION_KEY, useLocationFormat, useLocationRefusal } from './location-parts';

const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];
const STATE: Record<JourneyAssignment['state'], Status> = { planned: 'pending', active: 'active', ended: 'inactive', withdrawn: 'inactive' };
const KEY = [...LOCATION_KEY, 'journey-assignments'] as const;
const toDay = (v: unknown): CalendarDate | null => (v ? parseDate(String(v)) : null);
/** The server's end is the day after the last day. */
const endOf = (last: CalendarDate | null) => last?.add({ days: 1 }).toString() ?? null;

export function JourneyAssignmentsPanel() {
  const { t, server } = useText();
  const f = useLocationFormat();
  const { writable } = useShell();
  const refusal = useLocationRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const { company, setCompany, options } = useCompanyChoice();
  const [ended, setEnded] = useState(false);
  const [editing, setEditing] = useState<JourneyAssignment | 'new' | null>(null);
  const list = useQuery({ queryKey: [...KEY, company, ended], queryFn: ({ signal }) => journeysApi.assignments(company, ended, signal), enabled: !!company });
  const data = list.data;
  const end = useMutation({
    mutationFn: (a: JourneyAssignment) => journeysApi.end(a.id, endOf(toDay(data?.today)) ?? '', a.rowVersion),
    onSuccess: async () => { toast.success(t('loc.saved')); await client.invalidateQueries({ queryKey: LOCATION_KEY }); },
  });
  const numbers = new Map((data?.people ?? []).map((p) => [p.employmentId, p.name ? `${p.employeeNo} · ${p.name}` : p.employeeNo]));
  /** The first people named (those the viewer may see), the unit, or the rule in the server's words. */
  const who = (a: JourneyAssignment) => {
    if (a.targetKind === 'rule') return a.ruleWords.map((w) => `${server(w.label) ?? t('loc.jny.target.rule')} ${w.names[f.lang] ?? ''}`).join(' · ');
    if (a.targetKind === 'unit') return a.unitName ? `${a.unitName[f.lang] ?? a.unitName.en ?? ''}${a.includeSubUnits ? ` · ${t('loc.jny.below')}` : ''}` : t('loc.jny.target.unit');
    const named = a.employmentIds.flatMap((e) => numbers.get(e) ?? []).slice(0, 5);
    return named.join(' | ') + (named.length < a.employmentIds.length ? ' …' : '');
  };
  const caption = t('loc.jny.tab.who');
  return (
    <div className="erp-stack">
      <div className="erp-row erp-loc-controls">
        {options.length > 1 && <SelectField label={t('loc.company')} options={options} value={company} onChange={setCompany} />}
        <CheckboxField label={t('loc.jny.showEnded')} isSelected={ended} onChange={setEnded} />
        <Button variant="primary" isDisabled={!writable || !data} onPress={() => setEditing('new')}>{t('loc.jny.new')}</Button>
      </div>
      {end.isError && <Banner tone="danger" title={refusal(end.error)}>{null}</Banner>}
      {list.isLoading && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('loc.error.generic')} message={refusal(list.error)} />}
      {data && <p className="erp-small erp-muted">{data.approvalAbove === null ? t('loc.jny.alwaysSecond') : t('loc.jny.secondAbove', { count: data.approvalAbove })}</p>}
      {data && (data.items.length === 0 ? <EmptyState title={t('loc.jny.none')}>{t('loc.jny.none.body')}</EmptyState> : (
        <ScrollRegion className="erp-loc-scroll" label={caption}>
          <table className="erp-table erp-loc-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{caption}</th><th scope="col">{t('loc.count.people')}</th><th scope="col">{t('loc.jny.from')}</th><th scope="col">{t('loc.jny.last')}</th><th scope="col">{t('loc.jny.state')}</th>
              <th scope="col">{t('loc.jny.note')}</th><th scope="col">{t('loc.col.actions')}</th>
            </tr></thead>
            <tbody>{data.items.map((a) => (
              <tr key={a.id}>
                <th scope="row" data-customer-data><bdi>{who(a)}</bdi></th><td className="erp-num">{f.count(a.peopleCount)}</td><td>{f.day(a.validFrom)}</td>
                <td>{a.validTo ? f.day(parseDate(a.validTo).subtract({ days: 1 }).toString()) : t('loc.jny.open')}</td>
                <td><StatusChip status={STATE[a.state]} label={t(`loc.jny.state.${a.state}`)} />{a.changeWaiting && <div className="erp-small">{t('loc.jny.waiting')}</div>}{!!a.waitingPeople && <div className="erp-small">{t('loc.jny.joined', { count: a.waitingPeople })}</div>}</td>
                <td data-customer-data><bdi>{a.note ?? ''}</bdi></td>
                <td>{a.current && <div className="erp-row erp-wrap">
                  <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(a)}>{t('loc.jny.change')}</Button>
                  <Button variant="quiet" isDisabled={!writable} isPending={end.isPending} onPress={() => end.mutate(a)}>{t('loc.jny.end')}</Button>
                </div>}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {editing && data && <AssignmentDialog company={company} today={data.today} row={editing === 'new' ? null : editing} known={data.people} onClose={() => setEditing(null)} />}
    </div>
  );
}

function AssignmentDialog({ company, today, row, known, onClose }: { company: string; today: string; row: JourneyAssignment | null; known: { employmentId: string; employeeNo: string }[]; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  const names = useOrgNames(company);
  const types = useTypes();
  const [kind, setKind] = useState<JourneyTarget>(row?.targetKind ?? 'employees');
  const [numbers, setNumbers] = useState(() => (row?.employmentIds ?? []).map((id) => known.find((p) => p.employmentId === id)?.employeeNo).filter(Boolean).join(', '));
  const [unit, setUnit] = useState(row?.orgUnitId ?? '');
  const [below, setBelow] = useState(row?.includeSubUnits ?? false);
  /** People the list did not name (beyond its limit): they stay in the assignment, never dropped without a word (review S1.81 L1). */
  const kept = (row?.employmentIds ?? []).filter((id) => !known.some((p) => p.employmentId === id));
  const [conditions, setConditions] = useState<DraftCondition[]>(() => (row?.rule ? draftOf([{ policyId: '', precedence: 1, rule: row.rule } as AssignmentRow])[0]?.conditions ?? [] : []));
  const [from, setFrom] = useState<CalendarDate | null>(parseDate(today).add({ days: 1 }));
  const [last, setLast] = useState<CalendarDate | null>(row?.validTo ? parseDate(row.validTo).subtract({ days: 1 }) : null);
  const [note, setNote] = useState(row?.note ?? '');
  const [preview, setPreview] = useState<JourneyPreview | null>(null);
  const employments = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: kind === 'employees', staleTime: 60_000 });
  const typed = numbers.split(/[,،\s]+/).filter(Boolean);
  const byNo = new Map([...(employments.data ?? []).map((e) => [e.employeeNo.toLowerCase(), e.id] as const), ...known.map((p) => [p.employeeNo.toLowerCase(), p.employmentId] as const)]);
  const unknown = employments.isPending ? [] : typed.filter((n) => !byNo.has(n.toLowerCase()));
  const body = (): JourneyWrite => ({
    companyId: company, targetKind: kind, validFrom: from?.toString() ?? null, validTo: endOf(last), note: note.trim() || null, ...(row ? { rowVersion: row.rowVersion } : {}),
    ...(kind === 'employees' ? { employmentIds: [...typed.map((n) => byNo.get(n.toLowerCase())).filter((id): id is string => !!id), ...kept] }
      : kind === 'unit' ? { ...(unit ? { orgUnitId: unit } : {}), includeSubUnits: below }
        : { rule: { conditions: (toInputs([{ key: 'rule', policyId: '', precedence: 1, conditions }])[0]?.rule.conditions ?? []) as RuleCondition[] } }),
  });
  const look = useMutation({ mutationFn: () => journeysApi.preview(body()), onSuccess: setPreview });
  const save = useMutation({
    mutationFn: () => journeysApi.save(row?.id ?? null, body()),
    onSuccess: async (answer) => { toast.success(t(answer.status === 'pending' ? 'loc.jny.sent' : 'loc.saved')); await client.invalidateQueries({ queryKey: LOCATION_KEY }); onClose(); },
  });
  const changed = <T,>(set: (v: T) => void) => (v: T) => { set(v); setPreview(null); };
  const failed = save.error ?? look.error;
  const incomplete = !from || (kind === 'employees' ? typed.length + kept.length === 0 || unknown.length > 0 : kind === 'unit' ? unit === '' : conditions.length === 0);
  return (
    <Dialog title={t(row ? 'loc.jny.change' : 'loc.jny.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('loc.cancel')}</Button>
        <Button variant="secondary" isDisabled={incomplete} isPending={look.isPending} onPress={() => look.mutate()}>{t('loc.jny.preview')}</Button>
        <Button variant="primary" isDisabled={incomplete || preview === null || preview.includesYou || preview.total === 0} isPending={save.isPending} onPress={() => save.mutate()}>{t(preview?.needsSecondPerson ? 'loc.jny.send' : 'loc.save')}</Button>
      </>)}>
      <div className="erp-stack">
        {failed && <Banner tone="danger" title={refusal(failed)}>{null}</Banner>}
        <SelectField label={t('loc.jny.target')} value={kind} onChange={changed((v: string) => setKind(v as JourneyTarget))}
          options={(['employees', 'rule', 'unit'] as const).map((k) => ({ id: k, label: t(`loc.jny.target.${k}`) }))} />
        {kind === 'employees' && <TextField label={t('loc.jny.numbers')} help={t('loc.jny.numbers.help')} value={numbers} onChange={changed(setNumbers)} isRequired={kept.length === 0}
          error={unknown.length > 0 ? `${t('loc.map.person.unknown')} (${unknown.join(', ')})` : null} />}
        {kind === 'employees' && kept.length > 0 && <p className="erp-small">{t('loc.jny.kept', { count: kept.length })}</p>}
        {kind === 'unit' && <SelectField label={t('loc.map.unit')} options={[{ id: '', label: t('loc.jny.pick') }, ...names.units]} value={unit} onChange={changed(setUnit)} />}
        {kind === 'unit' && <CheckboxField label={t('loc.jny.below')} isSelected={below} onChange={changed(setBelow)} />}
        {kind === 'rule' && <RuleEditor type={{ attributes: ATTRIBUTES } as PolicyType} companyId={company} names={{ records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] }}
          conditions={conditions} error={conditions.length === 0 ? t('loc.jny.rule.need') : null} onChange={changed(setConditions)} />}
        <DateField label={t('loc.jny.from')} help={t('loc.jny.from.help')} value={from} onChange={changed((v: unknown) => setFrom(toDay(v)))} />
        <DateField label={t('loc.jny.last')} help={t('loc.jny.open')} value={last} onChange={changed((v: unknown) => setLast(toDay(v)))} />
        <TextAreaField label={t('loc.jny.note')} value={note} onChange={setNote} maxLength={2000} />
        {preview && (
          <Banner tone={preview.includesYou || preview.total === 0 ? 'warning' : 'info'} title={t('loc.jny.reaches', { count: preview.total })}>
            {preview.includesYou && <p>{t('loc.jny.includesYou')}</p>}
            {(preview.inAll ?? 0) > preview.total && <p>{t('loc.jny.inAll', { count: preview.inAll ?? 0 })}</p>}
            {preview.needsSecondPerson && <p>{t('loc.jny.needsSecond')}</p>}
            <ul>{preview.people.slice(0, 20).map((p) => <li key={p.employmentId} data-customer-data><bdi>{p.employeeNo}{p.name ? ` · ${p.name}` : ''}</bdi></li>)}</ul>
          </Banner>
        )}
      </div>
    </Dialog>
  );
}
