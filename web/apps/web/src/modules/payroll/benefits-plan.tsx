// A benefit plan, made or changed (slice S1.44a; G8, CR-236; FR-HRM-CMP-05, R-3310 to R-3312): who may be enrolled, who and what is covered, the deduction of the premium, the yearly limit and how approved claims
// are paid. A change sends only what was changed; what the customer keeps in the coverage beside these fields stays. The components come by name with the list of plans (HR may not read pay components).
import { useMemo, useState } from 'react';
import { Banner, CheckboxField, SelectField, TextField, type Option } from '@erp/ui';
import { intlLocale, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { benefitsApi, PAID_VIA, PLAN_KINDS, type Component, type Coverage, type PaidVia, type Plan, type PlanInput, type PlanList } from '../../api/benefits';
import { AudienceField, conditionsOf, draftsOf } from '../hrm/engagement-parts';
import { KEY, planName, useShown } from './benefits-common';
import { decimalText } from './salary-model';
import { ChangeDialog } from './salary-parts';

const levelsOf = (text: string) => [...new Set(text.split(',').map((x) => x.trim()).filter(Boolean))];
/** What this form writes itself of a plan's coverage; everything else in it stays as it is. */
const OWN = new Set(['dependentsAllowed', 'maxDependents', 'levels', 'yearlyLimit', 'yearlyLimits', 'limitYearStartMonth']);
const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

export function PlanDialog({ companyId, plan, choices, onDone, onClose }: { companyId: string; plan: Plan | null; choices: PlanList; onDone: () => Promise<void> | void; onClose: () => void }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const { lang } = useShown();
  const old: Coverage = plan?.coverage ?? { dependentsAllowed: true };
  const [before] = useState({
    code: plan?.code ?? '', name: plan ? planName(plan.name, '', lang) : '', kind: plan?.kind ?? 'medical', provider: plan?.provider ?? '', who: draftsOf(plan?.eligibilityRule), dependants: old.dependentsAllowed !== false,
    max: old.maxDependents === undefined ? '' : String(old.maxDependents), levels: (old.levels ?? []).join(', '), premium: plan?.employeePremiumComponentId ?? null, limit: old.yearlyLimit === undefined ? '' : String(old.yearlyLimit),
    byLevel: Object.fromEntries(Object.entries(old.yearlyLimits ?? {}).map(([k, x]) => [k, String(x)])) as Record<string, string>, month: old.limitYearStartMonth === undefined ? null : String(old.limitYearStartMonth),
    paidVia: plan?.claimsPaidVia ?? 'outside', carrier: plan?.claimComponentId ?? null,
  });
  const [v, setV] = useState(before);
  const [tried, setTried] = useState(false);
  const set = (part: Partial<typeof v>) => setV({ ...v, ...part });
  const months = useMemo(() => {
    const name = new Intl.DateTimeFormat(intlLocale(lang, numbers), { month: 'long', timeZone: 'UTC' });
    return Array.from({ length: 12 }, (_, i) => ({ id: String(i + 1), label: name.format(new Date(Date.UTC(2000, i, 1))) }));
  }, [lang, numbers]);

  const levels = levelsOf(v.levels);
  const typed = [['', v.limit] as const, ...levels.map((l) => [l, v.byLevel[l] ?? ''] as const)];
  const wrong = (text: string) => (text.trim() !== '' && !(Number(decimalText(text)) > 0) ? t('sal.need.number') : null);
  const limited = typed.some(([, x]) => x.trim() !== '');
  const whole = /^\d{0,3}$/.test(v.max.trim());
  const needed = (missing: boolean) => (tried && missing ? t('sal.need.choice') : null);
  const byCompany = v.paidVia !== 'outside';
  const coverage = (): Coverage => {
    const kept = Object.fromEntries(Object.entries(old).filter(([k]) => !OWN.has(k)));
    const own = levels.filter((l) => (v.byLevel[l] ?? '').trim() !== '');
    return {
      ...kept, dependentsAllowed: v.dependants, ...(v.dependants && v.max.trim() !== '' ? { maxDependents: Number(v.max) } : {}), ...(levels.length > 0 ? { levels } : {}),
      ...(v.limit.trim() !== '' ? { yearlyLimit: decimalText(v.limit) ?? '' } : {}), ...(own.length > 0 ? { yearlyLimits: Object.fromEntries(own.map((l) => [l, decimalText(v.byLevel[l] ?? '') ?? ''])) } : {}),
      ...(limited && v.month ? { limitYearStartMonth: Number(v.month) } : {}),
    };
  };
  const touched = (...keys: (keyof typeof v)[]) => plan === null || keys.some((k) => !same(v[k], before[k]));
  const body = (): PlanInput => ({
    ...(plan ? {} : { companyId, code: v.code.trim(), kind: v.kind }),
    ...(touched('name') ? { name: { ...plan?.name, [lang]: v.name.trim() } } : {}), ...(touched('provider') ? { provider: v.provider.trim() } : {}),
    ...(touched('who') ? { eligibilityRule: { conditions: conditionsOf(v.who) } } : {}), ...(touched('dependants', 'max', 'levels', 'limit', 'byLevel', 'month') ? { coverage: coverage() } : {}),
    ...(touched('premium') && (v.premium || plan) ? (v.premium ? { employeePremiumComponentId: v.premium } : { noPremiumComponent: true }) : {}), ...(touched('paidVia', 'carrier') ? { claimsPaidVia: v.paidVia as PaidVia, ...(v.carrier ? { claimComponentId: v.carrier } : {}) } : {}),
  });
  const nothing = plan !== null && Object.keys(body()).length === 0;
  const components = (list: Component[] | undefined, now: string | null): Option[] => {
    const options = (list ?? []).map((c) => ({ id: c.id, label: planName(c.name, c.code, lang), detail: c.code }));
    return now && !options.some((o) => o.id === now) ? [{ id: now, label: t('ben.plan.sameComponent'), detail: '' }, ...options] : options;
  };
  const ready = () => {
    setTried(true);
    return !nothing && (plan !== null || v.code.trim() !== '') && v.name.trim() !== '' && (!v.dependants || whole) && typed.every(([, x]) => !wrong(x)) && !(limited && !v.month) && !(byCompany && !v.carrier);
  };
  return (
    <ChangeDialog title={plan ? t('ben.plan.changeOf', { plan: plan.code }) : t('ben.plan.new')} action={t(plan ? 'ben.edit.save' : 'ben.plan.save')} reload={KEY} onClose={onClose} ready={ready}
      send={() => (plan ? benefitsApi.changePlan(plan.id, { ...body(), rowVersion: plan.rowVersion }) : benefitsApi.createPlan(body()))} onDone={onDone}>
      {!plan && <TextField label={t('ben.plan.code')} value={v.code} onChange={(code) => set({ code })} isRequired error={needed(v.code.trim() === '')} />}
      <TextField label={t('ben.plan.name')} value={v.name} onChange={(name) => set({ name })} isRequired error={needed(v.name.trim() === '')} />
      {!plan && <SelectField label={t('ben.plan.kind')} options={PLAN_KINDS.map((k) => ({ id: k, label: t(`ben.kind.${k}` as MessageKey) }))} value={v.kind} onChange={(kind) => set({ kind })} />}
      <TextField label={t('ben.plan.provider')} value={v.provider} onChange={(provider) => set({ provider })} />
      <AudienceField legend={t('ben.plan.who')} companyId={companyId} conditions={v.who} onChange={(who) => set({ who })} />
      <CheckboxField label={t('ben.plan.dependents')} isSelected={v.dependants} onChange={(dependants) => set({ dependants })} />
      {v.dependants && <TextField label={t('ben.plan.max')} inputMode="numeric" value={v.max} onChange={(max) => set({ max })} error={whole ? null : t('sal.need.number')} />}
      <TextField label={t('ben.plan.levels')} help={t('ben.plan.levels.help')} value={v.levels} onChange={(x) => set({ levels: x })} />
      <SelectField label={t('ben.plan.component')} options={[{ id: '', label: t('ben.plan.component.none') }, ...components(choices.premiumComponents, before.premium)]} value={v.premium ?? ''} onChange={(premium) => set({ premium: premium || null })} />
      <fieldset className="erp-fieldset"><legend className="erp-label">{t('ben.plan.limit')}</legend>
        <p className="erp-small erp-muted">{t('ben.plan.limit.help')}</p>
        {typed.map(([level, text]) => <TextField key={level} label={level ? t('ben.plan.limit.level', { level }) : t('ben.plan.limit.all')} autoComplete="off" maxLength={24} value={text} error={wrong(text)}
          onChange={(x) => set(level ? { byLevel: { ...v.byLevel, [level]: x } } : { limit: x })} />)}
        {limited && <SelectField label={t('ben.plan.limit.month')} isRequired options={months} value={v.month} onChange={(month) => set({ month })} error={needed(!v.month)} />}
      </fieldset>
      <SelectField label={t('ben.plan.paidVia')} help={t(`ben.plan.paidVia.${v.paidVia}` as MessageKey)} options={PAID_VIA.map((w) => ({ id: w, label: t(`ben.via.${w}` as MessageKey) }))} value={v.paidVia} onChange={(paidVia) => set({ paidVia: paidVia as PaidVia })} />
      {byCompany && <SelectField label={t('ben.plan.carrier')} help={t('ben.plan.carrier.help')} isRequired options={components(choices.claimComponents, before.carrier)} value={v.carrier} onChange={(carrier) => set({ carrier })} error={needed(!v.carrier)} />}
      {tried && nothing && <Banner tone="info">{t('ans.nothing')}</Banner>}
    </ChangeDialog>
  );
}
