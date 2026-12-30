// Who may be recorded (slice S1.81d, CR-199 Part B; R-1930 to R-1933): the assignments of a company and the form that makes, changes or ends one. The server counts the
// people, refuses an assignment of oneself, and says whether a second person has to approve (in the approvals screen).
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseDate, type CalendarDate } from '@internationalized/date';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText } from '@erp/i18n';
import type { AssignmentRow, PolicyType } from '../../api/policies';
import type { RuleCondition } from '../../api/sites';
import { trailsApi, type TrailAssignment, type TrailPreview, type TrailNumber, type TrailTarget, type TrailAssignmentWrite } from '../../api/trails';
import { ApiProblem } from '../../api/client';
import { useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { draftOf, toInputs, type DraftCondition } from '../hr/policies-model';
import { useCompanyChoice, useOrgNames } from './live-parts';
import { numbersIn, useEmployeeNumbers } from './trail-numbers';
import { TRAILS_KEY, useTrailFormat, useTrailRefusal } from './trail-parts';

const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];
const STATE: Record<TrailAssignment['state'], Status> = { planned: 'pending', active: 'active', ended: 'inactive', withdrawn: 'inactive' };
const toDay = (v: unknown): CalendarDate | null => (v ? parseDate(String(v)) : null);

export function TrailAssignments() {
  const { t } = useText();
  const f = useTrailFormat();
  const { writable } = useShell();
  const refusal = useTrailRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const { company, setCompany, options } = useCompanyChoice();
  const [ended, setEnded] = useState(false);
  const [editing, setEditing] = useState<TrailAssignment | 'new' | null>(null);
  const [ending, setEnding] = useState<TrailAssignment | null>(null);
  const list = useQuery({ queryKey: [...TRAILS_KEY, 'assignments', company, ended], queryFn: ({ signal }) => trailsApi.assignments(company, ended, signal), enabled: !!company });
  const data = list.data;
  const end = useMutation({
    mutationFn: (a: TrailAssignment) => trailsApi.end(a.id, a.rowVersion),
    onSuccess: async () => { toast.success(t('trail.saved')); setEnding(null); await client.invalidateQueries({ queryKey: TRAILS_KEY }); },
  });
  const numbers = new Map((data?.people ?? []).map((p) => [p.employmentId, p.name ? `${p.employeeNo} · ${p.name}` : p.employeeNo]));
  const who = (a: TrailAssignment) => {
    if (a.targetKind === 'rule') return t('trail.who.rule', { count: a.rule?.conditions.length ?? 0 });
    if (a.targetKind === 'unit') return a.unitName ? `${a.unitName[f.lang] ?? a.unitName.en ?? ''}${a.includeSubUnits ? ` · ${t('trail.who.below')}` : ''}` : t('trail.target.unit');
    const named = a.employmentIds.flatMap((e) => numbers.get(e) ?? []).slice(0, 5);
    return named.join(' | ') + (named.length < a.employmentIds.length ? ' …' : '');
  };
  const caption = t('trail.tab.who');
  return (
    <div className="erp-stack">
      <div className="erp-row erp-loc-controls">
        {options.length > 1 && <SelectField label={t('trail.company')} options={options} value={company} onChange={setCompany} />}
        <CheckboxField label={t('trail.who.showEnded')} isSelected={ended} onChange={setEnded} />
        <Button variant="primary" isDisabled={!writable || !data} onPress={() => setEditing('new')}>{t('trail.who.new')}</Button>
      </div>
      {list.isLoading && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(list.error)} />}
      {data && <p className="erp-small erp-muted">{data.approvalAbove === null ? t('trail.who.alwaysSecond') : t('trail.who.secondAbove', { count: data.approvalAbove })}</p>}
      {data?.truncated && <Banner tone="warning" title={t('trail.who.truncated')}>{null}</Banner>}
      {data && (data.items.length === 0 ? <EmptyState title={t('trail.who.none')}>{t('trail.who.none.body')}</EmptyState> : (
        <ScrollRegion className="erp-loc-scroll" label={caption}>
          <table className="erp-table erp-loc-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr>
              <th scope="col">{caption}</th><th scope="col">{t('trail.who.people')}</th><th scope="col">{t('trail.who.first')}</th><th scope="col">{t('trail.who.last')}</th><th scope="col">{t('trail.who.state')}</th>
              <th scope="col">{t('trail.who.reason')}</th><th scope="col">{t('trail.who.actions')}</th>
            </tr></thead>
            <tbody>{data.items.map((a) => (
              <tr key={a.id}>
                <th scope="row" data-customer-data><bdi>{who(a)}</bdi></th><td className="erp-num">{f.count(a.peopleCount)}</td><td>{f.day(a.validFrom)}</td>
                <td>{f.day(parseDate(a.validTo).subtract({ days: 1 }).toString())}</td>
                <td><StatusChip status={STATE[a.state]} label={t(`trail.state.${a.state}`)} />{a.changeWaiting && <div className="erp-small">{t('trail.who.waiting')}</div>}{!!a.waitingPeople && <div className="erp-small">{t('trail.who.joined', { count: a.waitingPeople })}</div>}</td>
                <td data-customer-data><bdi>{a.reason}</bdi></td>
                <td>{a.current && <div className="erp-row erp-wrap">
                  <Button variant="quiet" isDisabled={!writable} onPress={() => setEditing(a)}>{t('trail.who.change')}</Button>
                  <Button variant="quiet" isDisabled={!writable} onPress={() => { end.reset(); setEnding(a); }}>{t('trail.who.end')}</Button>
                </div>}</td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>
      ))}
      {ending && (
        <Dialog title={t('trail.who.end')} role="alertdialog" isOpen onOpenChange={(open) => { if (!open) setEnding(null); }}
          actions={(close) => (<>
            <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
            <Button variant="primary" isPending={end.isPending} onPress={() => end.mutate(ending)}>{t('trail.who.end')}</Button>
          </>)}>
          {end.isError && <Banner tone="danger" title={refusal(end.error)}>{null}</Banner>}
          <p>{t('trail.who.end.body')}</p>
        </Dialog>
      )}
      {editing && data && <AssignmentDialog company={company} earliest={data.earliest} row={editing === 'new' ? null : editing} named={data.numbers} onClose={() => setEditing(null)} />}
    </div>
  );
}

function AssignmentDialog({ company, earliest, row, named, onClose }: { company: string; earliest: string; row: TrailAssignment | null; named: TrailNumber[]; onClose: () => void }) {
  const { t } = useText();
  const f = useTrailFormat();
  const toast = useToast();
  const refusal = useTrailRefusal();
  const client = useQueryClient();
  const names = useOrgNames(company);
  const types = useTypes();
  const [kind, setKind] = useState<TrailTarget>(row?.targetKind ?? 'employees');
  const [unit, setUnit] = useState(row?.orgUnitId ?? '');
  const [below, setBelow] = useState(row?.includeSubUnits ?? false);
  const [conditions, setConditions] = useState<DraftCondition[]>(() => (row?.rule ? draftOf([{ policyId: '', precedence: 1, rule: row.rule } as AssignmentRow])[0]?.conditions ?? [] : []));
  const [from, setFrom] = useState<CalendarDate | null>(parseDate(earliest));
  const [last, setLast] = useState<CalendarDate | null>(row ? parseDate(row.validTo).subtract({ days: 1 }) : null);
  const [fromTyping, setFromTyping] = useState(false);
  const [lastTyping, setLastTyping] = useState(false);
  const [reason, setReason] = useState(row?.reason ?? '');
  const [preview, setPreview] = useState<TrailPreview | null>(null);
  const held = row?.employmentIds ?? [];
  const [numbers, setNumbers] = useState(() => named.filter((p) => held.includes(p.employmentId)).map((p) => p.employeeNo).join(', '));
  const lookup = useEmployeeNumbers(company, numbers, held, named);
  const typed = numbersIn(numbers);
  const unknown = lookup.unknown;
  /** People the list may not name to this viewer: they stay, never dropped without a word. */
  const kept = lookup.hidden;
  const body = (): TrailAssignmentWrite => ({
    companyId: company, targetKind: kind, validFrom: from?.toString() ?? null, validTo: last?.add({ days: 1 }).toString() ?? null, reason: reason.trim(), ...(row ? { rowVersion: row.rowVersion } : {}),
    ...(kind === 'employees' ? { employmentIds: [...lookup.found, ...kept] }
      : kind === 'unit' ? { ...(unit ? { orgUnitId: unit } : {}), includeSubUnits: below }
        : { rule: { conditions: (toInputs([{ key: 'rule', policyId: '', precedence: 1, conditions }])[0]?.rule.conditions ?? []) as RuleCondition[] } }),
  });
  const look = useMutation({ mutationFn: () => trailsApi.preview(body()), onSuccess: setPreview });
  const save = useMutation({
    mutationFn: () => trailsApi.save(row?.id ?? null, body()),
    onSuccess: async (answer) => { toast.success(t(answer.status === 'pending' ? 'trail.sent' : 'trail.saved')); await client.invalidateQueries({ queryKey: TRAILS_KEY }); onClose(); },
  });
  const changed = <T,>(set: (v: T) => void) => (v: T) => { set(v); setPreview(null); };
  const failed = save.error ?? look.error;
  // Whose number is in the way, as far as the viewer may read them (R-2335).
  const inTheWay = (failed instanceof ApiProblem ? failed.extensions.employees ?? [] : []) as string[];
  const incomplete = !from || !last || fromTyping || lastTyping || reason.trim() === '' || (kind === 'employees' ? typed.length + kept.length === 0 || unknown.length > 0 || lookup.pending || lookup.error !== null : kind === 'unit' ? unit === '' : conditions.length === 0);
  return (
    <Dialog title={t(row ? 'trail.who.change' : 'trail.who.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="secondary" isDisabled={incomplete} isPending={look.isPending} onPress={() => look.mutate()}>{t('trail.who.preview')}</Button>
        <Button variant="primary" isDisabled={incomplete || preview === null || preview.includesYou || preview.total === 0} isPending={save.isPending} onPress={() => save.mutate()}>{t(preview?.needsSecondPerson ? 'trail.send' : 'trail.save')}</Button>
      </>)}>
      <div className="erp-stack">
        {failed && <Banner tone="danger" title={refusal(failed)}>{inTheWay.length > 0 ? <p data-customer-data><bdi>{inTheWay.join(', ')}</bdi></p> : null}</Banner>}
        <SelectField label={t('trail.target')} value={kind} onChange={changed((v: string) => setKind(v as TrailTarget))}
          options={(['employees', 'rule', 'unit'] as const).map((k) => ({ id: k, label: t(`trail.target.${k}`) }))} />
        {kind === 'employees' && <TextField label={t('trail.numbers')} help={t('trail.numbers.help')} value={numbers} onChange={changed(setNumbers)} isRequired={kept.length === 0}
          error={unknown.length > 0 ? t('trail.numbers.unknown', { list: unknown.join(', ') }) : lookup.error ? refusal(lookup.error) : null} />}
        {kind === 'employees' && kept.length > 0 && <p className="erp-small">{t('trail.kept', { count: kept.length })}</p>}
        {kind === 'unit' && <SelectField label={t('trail.target.unit')} options={[{ id: '', label: t('trail.pick') }, ...names.units]} value={unit} onChange={changed(setUnit)} />}
        {kind === 'unit' && <CheckboxField label={t('trail.who.below')} isSelected={below} onChange={changed(setBelow)} />}
        {kind === 'rule' && <RuleEditor type={{ attributes: ATTRIBUTES } as PolicyType} companyId={company} names={{ records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] }}
          conditions={conditions} error={conditions.length === 0 ? t('trail.rule.need') : null} onChange={changed(setConditions)} />}
        <DateField label={t('trail.who.first')} help={t('trail.who.first.help', { day: f.day(earliest) })} isRequired value={from} onChange={changed((v: unknown) => setFrom(toDay(v)))} onUnfinished={setFromTyping} />
        <DateField label={t('trail.who.last')} isRequired value={last} onChange={changed((v: unknown) => setLast(toDay(v)))} onUnfinished={setLastTyping} />
        <TextAreaField label={t('trail.who.reason')} isRequired value={reason} onChange={setReason} maxLength={500} />
        {preview && (
          <Banner tone={preview.includesYou || preview.total === 0 ? 'warning' : 'info'} title={t('trail.reaches', { count: preview.total })}>
            {preview.includesYou && <p>{t('trail.includesYou')}</p>}
            {preview.includesProtected && <p>{t('trail.includesProtected')}</p>}
            {(preview.inAll ?? 0) > preview.total && <p>{t('trail.inAll', { count: preview.inAll ?? 0 })}</p>}
            {preview.needsSecondPerson && <p>{t('trail.needsSecond')}</p>}
            <ul>{preview.people.slice(0, 20).map((p) => <li key={p.employmentId} data-customer-data><bdi>{p.employeeNo}{p.name ? ` · ${p.name}` : ''}</bdi></li>)}</ul>
            {preview.total > Math.min(preview.people.length, 20) && <p>{t('trail.more.people', { count: preview.total - Math.min(preview.people.length, 20) })}</p>}
          </Banner>
        )}
      </div>
    </Dialog>
  );
}
