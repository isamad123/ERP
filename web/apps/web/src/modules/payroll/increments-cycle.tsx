// A round of raises, made or corrected (slice S1.44a; S1.97; G8, CR-236; FR-HRM-CMP-02, FR-HRM-PRF-09): its own file because the page beside it only shows and moves rounds.
import { useState } from 'react';
import { Banner, Button, SelectField, TextField } from '@erp/ui';
import { useText } from '@erp/i18n';
import { incrementApi, type Component, type Cycle, type CycleChange, type Guidelines, type ReviewChoice } from '../../api/increments';
import { AudienceField, conditionsOf, draftsOf } from '../hrm/engagement-parts';
import { decimalText, isDay } from './salary-model';
import { ChangeDialog, DayField } from './salary-parts';
import './increments-messages';

export const INCREMENTS_KEY = ['hrm', 'increments'];
const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

/**
 * A new cycle, or the correction of one (S1.97, R-2945): a correction sends only what was changed. Once the cycle is open its date and component are what the proposals were made from, so only the name and
 * the budget and the suggested percentages are offered; a budget the person may not see is not offered, and one that is set cannot be emptied (the server keeps the old value for an empty one). G8 (CR-236,
 * R-3318): who takes part (the rule editor of the policies), the review cycle that gives the ratings, and a percentage for each rating, which the server only suggests.
 */
export function CycleDialog({ companyId, choices, cycle, onDone, onClose }: { companyId: string; choices: { basisComponents?: Component[]; reviewCycles?: ReviewChoice[] }; cycle: Cycle | null; onDone: (id: string) => Promise<void> | void; onClose: () => void }) {
  const { t } = useText();
  // What stood in the form when it was filled: a value somebody else changes meanwhile is not sent back over theirs (R-3087).
  const [before] = useState({ name: cycle?.name ?? '', date: cycle?.effectiveDate.slice(0, 10) ?? '', budget: cycle?.budget?.amount ?? '', basis: cycle?.basisComponentId ?? null, who: draftsOf(cycle?.eligibilityRule), review: cycle?.reviewCycleId ?? null,
    percents: Object.fromEntries((cycle?.guidelines?.ratings ?? []).map((r) => [r.rating, String(r.percent)])) as Record<string, string> });
  const [v, setV] = useState(before);
  const [tried, setTried] = useState(false);
  const set = (part: Partial<typeof v>) => setV({ ...v, ...part });
  const draft = cycle === null || cycle.status === 'draft';
  const budget = v.budget.trim();
  const unreadable = budget !== '' && decimalText(budget) === null;
  const emptied = cycle !== null && before.budget !== '' && budget === '';
  const components = choices.basisComponents ?? [];
  const bases = components.some((c) => c.id === before.basis) || !before.basis ? components : [{ id: before.basis, code: t('inc.edit.sameComponent') }, ...components];
  const reviews = choices.reviewCycles ?? [];
  // The ratings the linked review can give; with none known, the ones that have a percentage and one more to type.
  const known = reviews.find((r) => r.id === v.review)?.ratings ?? [];
  const ratings = [...new Set([...known, ...Object.keys(v.percents)])];
  const [other, setOther] = useState('');
  const bad = (text: string) => text.trim() !== '' && decimalText(text) === null;
  const guidelines = (): Guidelines => ({ ratings: ratings.filter((r) => (v.percents[r] ?? '').trim() !== '').map((r) => ({ rating: r, percent: decimalText(v.percents[r] ?? '') ?? '' })) });
  const change: CycleChange = {
    ...(v.name.trim() !== before.name ? { name: v.name.trim() } : {}), ...(draft && v.date !== before.date ? { effectiveDate: v.date } : {}),
    ...(budget !== '' && decimalText(budget) !== before.budget ? { budgetAmount: decimalText(budget) ?? '' } : {}), ...(draft && v.basis && v.basis !== before.basis ? { basisComponentId: v.basis } : {}),
    ...(draft && !same(v.who, before.who) ? { eligibilityRule: { conditions: conditionsOf(v.who) } } : {}), ...(draft && v.review && v.review !== before.review ? { reviewCycleId: v.review } : {}),
    ...(!same(v.percents, before.percents) ? { guidelines: guidelines() } : {}),
  };
  const nothing = cycle !== null && Object.keys(change).length === 0;
  return (
    <ChangeDialog<{ id: string } | unknown> title={cycle ? t('inc.edit.of', { name: cycle.name }) : t('inc.new')} action={t(cycle ? 'inc.edit.save' : 'inc.new.save')} reload={INCREMENTS_KEY} onClose={onClose}
      {...(cycle && !draft ? { help: t('inc.edit.open') } : {})}
      ready={() => { setTried(true); return v.name.trim() !== '' && isDay(v.date) && v.basis !== null && !unreadable && !emptied && !nothing && !Object.values(v.percents).some(bad); }}
      send={() => (cycle ? incrementApi.change(cycle.id, change) : incrementApi.create({ companyId, name: v.name.trim(), effectiveDate: v.date, budgetAmount: decimalText(budget), basisComponentId: v.basis ?? '', eligibilityRule: { conditions: conditionsOf(v.who) }, guidelines: guidelines(), reviewCycleId: v.review }))}
      onDone={(made) => onDone(cycle?.id ?? (made as { id: string }).id)}>
      <TextField label={t('inc.new.name')} value={v.name} onChange={(name) => set({ name })} isRequired error={tried && v.name.trim() === '' ? t('inc.edit.needName') : null} />
      {draft && <DayField label={t('inc.new.date')} value={v.date} onChange={(date) => set({ date })} error={tried && !isDay(v.date) ? t('sal.need.date') : null} />}
      {(cycle === null || cycle.budget) && <TextField label={t(cycle ? 'inc.edit.budget' : 'inc.new.budget')} autoComplete="off" maxLength={24} value={v.budget} onChange={(b) => set({ budget: b })} error={unreadable ? t('sal.need.number') : emptied ? t('inc.edit.budgetEmpty') : null} />}
      {draft && <SelectField label={t('inc.new.basis')} isRequired options={bases.map((c) => ({ id: c.id, label: c.code }))} value={v.basis} onChange={(basis) => set({ basis })} error={tried && v.basis === null ? t('sal.need.choice') : null} />}
      {draft && <AudienceField legend={t('inc.who')} companyId={companyId} conditions={v.who} onChange={(who) => set({ who })} />}
      {draft && (reviews.length > 0 || before.review) && <SelectField label={t('inc.review')} help={t('inc.review.help')} options={[...(reviews.some((r) => r.id === before.review) || !before.review ? [] : [{ id: before.review, label: t('inc.edit.sameReview') }]), ...reviews.map((r) => ({ id: r.id, label: r.name }))]} value={v.review} onChange={(review) => set({ review })} />}
      <fieldset className="erp-fieldset"><legend className="erp-label">{t('inc.percents')}</legend>
        <p className="erp-small erp-muted">{t('inc.percents.help')}</p>
        {ratings.map((r) => <TextField key={r} label={t('inc.percents.of', { rating: r })} inputMode="decimal" maxLength={9} value={v.percents[r] ?? ''} onChange={(x) => set({ percents: { ...v.percents, [r]: x } })} error={bad(v.percents[r] ?? '') ? t('sal.need.number') : null} />)}
        {known.length === 0 && (
          <div className="erp-row">
            <TextField label={t('inc.percents.rating')} maxLength={50} value={other} onChange={setOther} />
            <Button variant="secondary" isDisabled={!other.trim() || ratings.includes(other.trim())} onPress={() => { set({ percents: { ...v.percents, [other.trim()]: '' } }); setOther(''); }}>{t('inc.percents.add')}</Button>
          </div>
        )}
      </fieldset>
      {tried && nothing && <Banner tone="info">{t('ans.nothing')}</Banner>}
    </ChangeDialog>
  );
}
