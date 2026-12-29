// Calibration and the 9-box talent grid of a review cycle (slice S1.73e over S1.73c; FR-HRM-PRF-05, PRF-06, FR-XM-32): `/performance/calibration`. Calibration shows the spread of ratings against the
// customer's own guideline and proposes changes that a second person approves in the approvals inbox; the grid places people by performance (worked out from the review score) and potential (by hand).
// The inbox links a change to `/performance/calibration/<id>`: the cycle holding that change is then the one shown. A review's own rating is never changed here.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useParams } from 'react-router';
import { Banner, Button, CheckboxField, Dialog, EmptyState, Link, NumberField, ScrollRegion, SelectField, Tabs, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { orgUnits as unitApi } from '@erp/generated/api/org';
import { performanceApi, type Cycle } from '../../api/performance';
import { talentApi, type Calibration, type CycleRules, type Grid, type GridMember, type GridRules, type Guideline } from '../../api/talent';
import { useShell } from '../../shell/context';
import { nameOf } from '../hr/employee-pickers';
import { Frame, Loaded, useFieldErrors, useRefusal, who } from './talent-parts';
import { everyPage } from '../../api/every-page';

const CALIBRATE = 'hrm.calibration_adjustments.manage';
const GRID = 'hrm.talent_placements.manage';

export default function CalibrationScreen() {
  const { t } = useText();
  const { can } = useShell();
  const { '*': linked } = useParams();
  const calibrate = can(CALIBRATE);
  const grid = can(GRID);
  const allowed = (calibrate || grid) && can('hrm.review_cycles.read');
  const [chosen, setChosen] = useState('');
  const [tab, setTab] = useState('calibration');
  const cycles = useQuery({ queryKey: ['hrm', 'talent', 'cycles'], queryFn: ({ signal }) => performanceApi.cycles(undefined, signal), enabled: allowed });
  // A link from the approvals inbox names the change, not the cycle: look for it in the cycles that are not closed.
  const found = useQuery({
    queryKey: ['hrm', 'talent', 'linked', linked],
    enabled: allowed && calibrate && !!linked && !!cycles.data,
    queryFn: async ({ signal }) => {
      for (const c of (cycles.data ?? []).filter((x) => x.status !== 'closed' && x.status !== 'draft')) {
        const answer = await talentApi.calibration(c.id, signal);
        if (answer.pending.some((p) => p.adjustmentId === linked)) return c.id;
      }
      return '';
    },
  });
  return (
    <Frame name="nav.calibration" intro="tal.cal.description" allowed={allowed}>
      <Loaded query={cycles}>{(list) => {
        const open = list.filter((c) => c.status !== 'draft');
        if (open.length === 0) return <EmptyState title={t('tal.cal.noCycles')}>{t('tal.cal.noCycles.body')}</EmptyState>;
        const first = open.find((c) => c.status !== 'closed') ?? open[0];
        const cycle = open.find((c) => c.id === (chosen || found.data)) ?? first;
        if (!cycle) return null;
        const tabs = [
          ...(calibrate ? [{ id: 'calibration', title: t('tal.cal.tab'), content: <CalibrationTab key={cycle.id} cycle={cycle} highlight={linked} /> }] : []),
          ...(grid ? [{ id: 'grid', title: t('tal.grid.tab'), content: <GridTab key={cycle.id} cycle={cycle} /> }] : []),
        ];
        return (
          <div className="erp-stack">
            {linked && found.data === '' && <Banner tone="info" title={t('tal.cal.linkGone')}>{null}</Banner>}
            <div className="erp-tal-fields"><SelectField label={t('tal.cycle')} value={cycle.id} onChange={setChosen} options={open.map((c) => ({ id: c.id, label: c.name }))} /></div>
            <Tabs label={t('tal.cal.tabs')} selectedKey={tabs.some((x) => x.id === tab) ? tab : (tabs[0]?.id ?? 'calibration')} onSelectionChange={setTab} tabs={tabs} />
          </div>);
      }}</Loaded>
    </Frame>
  );
}

function CalibrationTab({ cycle, highlight }: { cycle: Cycle; highlight?: string | undefined }) {
  const { t } = useText();
  const { writable } = useShell();
  const { numbers, locale } = useLocaleSettings();
  const data = useQuery({ queryKey: ['hrm', 'talent', 'calibration', cycle.id], queryFn: ({ signal }) => talentApi.calibration(cycle.id, signal) });
  const rules = useQuery({ queryKey: ['hrm', 'talent', 'rules', cycle.id], queryFn: ({ signal }) => talentApi.cycleRules(cycle.id, signal) });
  const units = useQuery({ queryKey: ['hrm', 'talent', 'units', cycle.companyId], queryFn: () => everyPage((page) => unitApi.list({ companyId: cycle.companyId, sort: 'code', ...page })), retry: false });
  const [dialog, setDialog] = useState<'guideline' | 'propose' | null>(null);
  const unitName = (id: string | null) => {
    const unit = units.data?.find((u) => u.id === id);
    return unit ? nameOf(unit.nameI18n, locale === 'ur' ? 'ur' : 'en', unit.code) : t('tal.cal.unit.unknown');
  };
  const editable = writable && cycle.status !== 'closed';
  return (
    <Loaded query={data}>{(c: Calibration) => (
      <div className="erp-stack">
        <p>{t('tal.cal.summary', { total: c.total, adjusted: c.adjusted })}</p>
        {editable && (
          <div className="erp-row erp-wrap">
            <Button variant="primary" isDisabled={c.total === 0} onPress={() => setDialog('propose')}>{t('tal.cal.propose')}</Button>
            <Button isDisabled={!rules.data} onPress={() => setDialog('guideline')}>{t('tal.cal.guideline.edit')}</Button>
          </div>)}
        {c.breaches.length > 0 && (
          <Banner tone="warning" title={t('tal.cal.breaches')}>
            <ul>{c.breaches.map((b) => <li key={b.rating}>{t('tal.cal.breach', { rating: b.rating, percent: formatDecimal(String(b.percent), numbers), max: formatDecimal(String(b.maxPercent), numbers) })}</li>)}</ul>
          </Banner>)}
        {c.total === 0 ? <EmptyState title={t('tal.cal.empty')}>{t('tal.cal.empty.body')}</EmptyState> : (
          <>
            <CountTable label={t('tal.cal.distribution')} first={t('tal.cal.rating')} rows={[{ key: 'all', title: t('tal.cal.everyone'), total: c.total, counts: c.counts }]} limits={c.guideline} />
            <CountTable label={t('tal.cal.byUnit')} first={t('tal.cal.unit')} rows={c.byUnit.map((u) => ({ key: u.unitId ?? 'none', title: unitName(u.unitId), total: u.total, counts: u.counts }))} />
            <CountTable label={t('tal.cal.byManager')} first={t('tal.cal.manager')} rows={c.byManager.map((m) => ({ key: m.managerEmploymentId ?? 'none', title: m.managerEmploymentId ? who(m) : t('tal.cal.manager.none'), total: m.total, counts: m.counts }))} />
          </>)}
        <section className="erp-stack" aria-label={t('tal.cal.pending')}>
          <h2>{t('tal.cal.pending')}</h2>
          {c.pending.length === 0 ? <p className="erp-muted">{t('tal.cal.pending.empty')}</p> : (
            <ul className="erp-tal-cards">
              {c.pending.map((p) => (
                <li key={p.adjustmentId} className="erp-card erp-tal-card" aria-current={p.adjustmentId === highlight ? 'true' : undefined}>
                  <h3><bdi>{who(p)}</bdi></h3>
                  <p>{t('tal.cal.pending.change', { from: p.original, to: p.proposed })}</p>
                  <p className="erp-tal-text">{p.reason}</p>
                  <p><Link href="/approvals">{t('tal.toApprovals')}</Link></p>
                </li>))}
            </ul>)}
        </section>
        {dialog === 'guideline' && rules.data && <GuidelineDialog cycle={rules.data} counts={c.counts} onClose={() => setDialog(null)} />}
        {dialog === 'propose' && <ProposeDialog cycle={cycle} onClose={() => setDialog(null)} />}
      </div>)}</Loaded>
  );
}

function CountTable({ label, first, rows, limits }: { label: string; first: string; rows: { key: string; title: string; total: number; counts: Record<string, number> }[]; limits?: Guideline | null }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const ratings = [...new Set([...rows.flatMap((r) => Object.keys(r.counts)), ...(limits?.ratings.map((r) => r.rating) ?? [])])].sort();
  return (
    <section className="erp-stack" aria-label={label}>
      <h2>{label}</h2>
      <ScrollRegion label={label}>
        <table className="erp-table erp-tal-table">
          <caption className="erp-visually-hidden">{label}</caption>
          <thead><tr><th scope="col">{first}</th>{ratings.map((r) => <th key={r} scope="col">{t('tal.cal.ratingValue', { rating: r })}</th>)}<th scope="col">{t('tal.total')}</th></tr></thead>
          <tbody>
            {rows.map((row) => (
              <tr key={row.key}><th scope="row"><bdi>{row.title}</bdi></th>{ratings.map((r) => <td key={r}>{formatInteger(row.counts[r] ?? 0, numbers)}</td>)}<td>{formatInteger(row.total, numbers)}</td></tr>))}
            {limits && (
              <tr><th scope="row">{t('tal.cal.limit')}</th>{ratings.map((r) => { const limit = limits.ratings.find((x) => x.rating === r); return <td key={r}>{limit ? t('tal.percent', { value: formatDecimal(String(limit.maxPercent), numbers) }) : ''}</td>; })}<td /></tr>)}
          </tbody>
        </table>
      </ScrollRegion>
    </section>
  );
}

function GuidelineDialog({ cycle, counts, onClose }: { cycle: CycleRules; counts: Record<string, number>; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const start = cycle.calibrationGuideline?.ratings.map((r) => ({ rating: r.rating, max: r.maxPercent })) ?? Object.keys(counts).map((rating) => ({ rating, max: 100 }));
  const [rows, setRows] = useState<{ rating: string; max: number | undefined }[]>(start.length > 0 ? start : [{ rating: '', max: undefined }]);
  const [enforce, setEnforce] = useState(cycle.calibrationGuideline?.enforce ?? false);
  const save = useMutation({
    mutationFn: (guideline: Guideline | null) => talentApi.setGuideline(cycle.id, guideline, cycle.rowVersion),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'talent'] }); onClose(); },
  });
  const set = (i: number, patch: Partial<{ rating: string; max: number | undefined }>) => setRows((list) => list.map((r, at) => (at === i ? { ...r, ...patch } : r)));
  const complete = rows.length > 0 && rows.every((r) => r.rating.trim() !== '' && r.max !== undefined);
  return (
    <Dialog title={t('tal.cal.guideline.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        {cycle.calibrationGuideline && <Button variant="danger" onPress={() => save.mutate(null)}>{t('tal.cal.guideline.remove')}</Button>}
        <Button variant="primary" isDisabled={!complete} isPending={save.isPending} onPress={() => save.mutate({ enforce, ratings: rows.map((r) => ({ rating: r.rating.trim(), maxPercent: r.max ?? 0 })) })}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        {rows.map((r, i) => (
          <div key={i} className="erp-tal-fields">
            <TextField label={t('tal.cal.guideline.rating', { n: i + 1 })} value={r.rating} onChange={(v) => set(i, { rating: v })} isCode />
            <NumberField label={t('tal.cal.guideline.max', { n: i + 1 })} minValue={0} maxValue={100} {...(r.max === undefined ? {} : { value: r.max })} onChange={(v) => set(i, { max: Number.isNaN(v) ? undefined : v })} />
          </div>))}
        <div><Button onPress={() => setRows((list) => [...list, { rating: '', max: undefined }])}>{t('tal.cal.guideline.add')}</Button></div>
        <CheckboxField label={t('tal.cal.guideline.enforce')} help={t('tal.cal.guideline.enforce.help')} isSelected={enforce} onChange={setEnforce} />
      </div>
    </Dialog>
  );
}

function ProposeDialog({ cycle, onClose }: { cycle: Cycle; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const fieldErrors = useFieldErrors();
  const client = useQueryClient();
  const people = useQuery({ queryKey: ['hrm', 'talent', 'signed-off', cycle.id], queryFn: ({ signal }) => performanceApi.participants(cycle.id, signal) });
  const [participantId, setParticipant] = useState('');
  const [rating, setRating] = useState('');
  const [reason, setReason] = useState('');
  const save = useMutation({
    mutationFn: () => talentApi.propose(cycle.id, { participantId, newRating: rating.trim(), reason: reason.trim() }),
    onSuccess: async () => { toast.success(t('tal.cal.proposed')); await client.invalidateQueries({ queryKey: ['hrm', 'talent'] }); onClose(); },
  });
  const errors = save.isError ? fieldErrors(save.error) : {};
  const options = (people.data ?? []).filter((p) => p.status === 'signed_off').map((p) => ({ id: p.id, label: who(p) }));
  return (
    <Dialog title={t('tal.cal.propose')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!participantId || rating.trim() === '' || reason.trim() === ''} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.cal.send')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && Object.keys(errors).length === 0 && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        <p className="erp-muted">{t('tal.cal.propose.help')}</p>
        <SelectField label={t('tal.employee')} isRequired options={options} value={participantId || null} onChange={setParticipant} />
        <TextField label={t('tal.cal.newRating')} isRequired isCode value={rating} onChange={setRating} {...(errors.newRating ? { error: errors.newRating } : {})} />
        <TextAreaField label={t('tal.reason')} isRequired value={reason} onChange={setReason} maxLength={4000} {...(errors.reason ? { error: errors.reason } : {})} />
      </div>
    </Dialog>
  );
}

function GridTab({ cycle }: { cycle: Cycle }) {
  const { writable } = useShell();
  const rules = useQuery({ queryKey: ['hrm', 'talent', 'rules', cycle.id], queryFn: ({ signal }) => talentApi.cycleRules(cycle.id, signal) });
  const [editing, setEditing] = useState(false);
  const [placing, setPlacing] = useState<GridMember | null>(null);
  const editable = writable && cycle.status !== 'closed';
  return (
    <Loaded query={rules}>{(c) => <GridBody cycle={c} editable={editable} onEdit={() => setEditing(true)} onPlace={setPlacing}>
      {editing && <RulesDialog cycle={c} onClose={() => setEditing(false)} />}
      {placing && c.gridRules && <PlaceDialog cycleId={cycle.id} rules={c.gridRules} member={placing} onClose={() => setPlacing(null)} />}
    </GridBody>}</Loaded>
  );
}

function GridBody({ cycle, editable, onEdit, onPlace, children }: { cycle: CycleRules; editable: boolean; onEdit: () => void; onPlace: (m: GridMember) => void; children: React.ReactNode }) {
  const { t } = useText();
  const data = useQuery({ queryKey: ['hrm', 'talent', 'grid', cycle.id, cycle.rowVersion], queryFn: ({ signal }) => talentApi.grid(cycle.id, signal), enabled: !!cycle.gridRules });
  const edit = editable ? <div><Button onPress={onEdit}>{t('tal.grid.rules.edit')}</Button></div> : null;
  if (!cycle.gridRules) return <div className="erp-stack"><EmptyState title={t('tal.grid.noRules')}>{t('tal.grid.noRules.body')}</EmptyState>{edit}{children}</div>;
  return (
    <div className="erp-stack">
      {edit}
      <Loaded query={data}>{(g) => <GridTables grid={g} editable={editable} onPlace={onPlace} />}</Loaded>
      {children}
    </div>
  );
}

function GridTables({ grid, editable, onPlace }: { grid: Grid; editable: boolean; onPlace: (m: GridMember) => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const count = (p: string, q: string) => formatInteger(grid.cells.find((c) => c.performanceBand === p && c.potentialBand === q)?.count ?? 0, numbers);
  return (
    <div className="erp-stack">
      <p>{t('tal.grid.unplaced', { count: grid.unplaced })}</p>
      <ScrollRegion label={t('tal.grid.title')}>
        <table className="erp-table erp-tal-table">
          <caption>{t('tal.grid.title')}</caption>
          <thead><tr><th scope="col">{t('tal.grid.axes')}</th>{grid.potentialBands.map((q) => <th key={q} scope="col"><bdi>{q}</bdi></th>)}</tr></thead>
          <tbody>{grid.performanceBands.map((p) => <tr key={p}><th scope="row"><bdi>{p}</bdi></th>{grid.potentialBands.map((q) => <td key={q}>{count(p, q)}</td>)}</tr>)}</tbody>
        </table>
      </ScrollRegion>
      {grid.members.length === 0 ? <EmptyState title={t('tal.cal.empty')}>{t('tal.cal.empty.body')}</EmptyState> : (
        <ScrollRegion label={t('tal.grid.people')}>
          <table className="erp-table erp-tal-table">
            <caption className="erp-visually-hidden">{t('tal.grid.people')}</caption>
            <thead><tr><th scope="col">{t('tal.employee')}</th><th scope="col">{t('tal.grid.performance')}</th><th scope="col">{t('tal.grid.potential')}</th><th scope="col">{t('tal.reason')}</th><th scope="col"><span className="erp-visually-hidden">{t('tal.actions')}</span></th></tr></thead>
            <tbody>
              {grid.members.map((m) => (
                <tr key={m.employmentId}>
                  <th scope="row"><bdi>{who(m)}</bdi></th>
                  <td><bdi>{m.performanceBand ?? t('tal.none')}</bdi> <span className="erp-muted">{t(`tal.grid.source.${m.performanceSource}` as MessageKey)}</span></td>
                  <td><bdi>{m.potentialBand ?? t('tal.none')}</bdi></td>
                  <td className="erp-tal-text">{m.reason ?? ''}</td>
                  <td>{editable && <Button aria-label={t('tal.grid.placeFor', { person: who(m) })} onPress={() => onPlace(m)}>{t('tal.grid.place')}</Button>}</td>
                </tr>))}
            </tbody>
          </table>
        </ScrollRegion>)}
    </div>
  );
}

function RulesDialog({ cycle, onClose }: { cycle: CycleRules; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const [bands, setBands] = useState<{ code: string; min: number | undefined }[]>(cycle.gridRules?.performanceBands.map((b) => ({ code: b.code, min: b.minScore })) ?? [{ code: '', min: undefined }]);
  const [potential, setPotential] = useState((cycle.gridRules?.potentialBands ?? []).join('\n'));
  const save = useMutation({
    mutationFn: (rules: GridRules | null) => talentApi.setGridRules(cycle.id, rules, cycle.rowVersion),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'talent'] }); onClose(); },
  });
  const set = (i: number, patch: Partial<{ code: string; min: number | undefined }>) => setBands((list) => list.map((b, at) => (at === i ? { ...b, ...patch } : b)));
  const codes = potential.split('\n').map((x) => x.trim()).filter(Boolean);
  const complete = codes.length > 0 && bands.length > 0 && bands.every((b) => b.code.trim() !== '' && b.min !== undefined);
  return (
    <Dialog title={t('tal.grid.rules.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!complete} isPending={save.isPending} onPress={() => save.mutate({ performanceBands: bands.map((b) => ({ code: b.code.trim(), minScore: b.min ?? 0 })), potentialBands: codes })}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        {bands.map((b, i) => (
          <div key={i} className="erp-tal-fields">
            <TextField label={t('tal.grid.rules.band', { n: i + 1 })} value={b.code} onChange={(v) => set(i, { code: v })} />
            <NumberField label={t('tal.grid.rules.min', { n: i + 1 })} {...(b.min === undefined ? {} : { value: b.min })} onChange={(v) => set(i, { min: Number.isNaN(v) ? undefined : v })} />
          </div>))}
        <div><Button onPress={() => setBands((list) => [...list, { code: '', min: undefined }])}>{t('tal.grid.rules.add')}</Button></div>
        <TextAreaField label={t('tal.grid.rules.potential')} help={t('tal.grid.rules.potential.help')} isRequired value={potential} onChange={setPotential} />
      </div>
    </Dialog>
  );
}

function PlaceDialog({ cycleId, rules, member, onClose }: { cycleId: string; rules: GridRules; member: GridMember; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const AUTO = '_auto';
  const [potential, setPotential] = useState(member.potentialBand ?? '');
  const [performance, setPerformance] = useState(member.performanceSource === 'manual' ? member.performanceBand ?? AUTO : AUTO);
  const [reason, setReason] = useState(member.reason ?? '');
  const manual = performance !== AUTO;
  const save = useMutation({
    mutationFn: () => talentApi.place(cycleId, member.employmentId, { potentialBand: potential, performanceBand: manual ? performance : null, reason: reason.trim() || null }),
    onSuccess: async () => { toast.success(t('tal.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'talent', 'grid', cycleId] }); onClose(); },
  });
  return (
    <Dialog title={t('tal.grid.placeFor', { person: who(member) })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => <>
        <Button variant="quiet" onPress={close}>{t('tal.cancel')}</Button>
        <Button variant="primary" isDisabled={!potential || (manual && reason.trim() === '')} isPending={save.isPending} onPress={() => save.mutate()}>{t('tal.save')}</Button>
      </>}>
      <div className="erp-tal-form">
        {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
        <SelectField label={t('tal.grid.potential')} isRequired value={potential || null} onChange={setPotential} options={rules.potentialBands.map((q) => ({ id: q, label: q }))} />
        <SelectField label={t('tal.grid.performance')} value={performance} onChange={setPerformance}
          options={[{ id: AUTO, label: t('tal.grid.performance.auto', { band: member.workedOutBand ?? t('tal.none') }) }, ...rules.performanceBands.map((b) => ({ id: b.code, label: b.code }))]} />
        <TextAreaField label={t('tal.reason')} isRequired={manual} value={reason} onChange={setReason} maxLength={4000} />
      </div>
    </Dialog>
  );
}
