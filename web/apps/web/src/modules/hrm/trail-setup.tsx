// The company's trail rules, the switch with the legal review and the trail notice (slice S1.81d, CR-199 Part B; R-1911, R-1914, R-1934 to R-1936, R-1949). The server
// holds rules that record more or show a role more for a second person, refuses the switch until everything is there, and writes who sees a trail into the notice.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { settingsApi } from '../../api/settings';
import { trailsApi, type TrailNoticeVersion, type TrailPolicy, type TrailRulesWrite, type TrailViewer } from '../../api/trails';
import { useShell } from '../../shell/context';
import { useCompanyChoice } from './live-parts';
import { useEmployeeNumbers } from './trail-numbers';
import { TRAILS_KEY, useTrailFormat, useTrailRefusal } from './trail-parts';

const STATUS: Record<TrailNoticeVersion['status'], Status> = { draft: 'draft', published: 'active', superseded: 'inactive' };
const ENABLED = 'hrm.trail.enabled';
const REVIEW_BY = 'hrm.trail.legal_review_by';
const REVIEW_ON = 'hrm.trail.legal_review_on';
const NUMBERS = ['sampleIntervalMinutes', 'minMovementM', 'accuracyCeilingM', 'maxPointsPerDay', 'maxMinutesPerDay', 'graceMinutes', 'retentionDays', 'displayDelayMinutes', 'batteryFloorPercent', 'approvalAbove'] as const;
const PAUSE_NUMBERS = ['pausesPerDay', 'pauseMaxMinutes'] as const;
/** The fields whose limit or second person the label does not say. */
const EXPLAINED: readonly string[] = ['retentionDays', 'displayDelayMinutes', 'approvalAbove'];
type NumberName = (typeof NUMBERS)[number] | (typeof PAUSE_NUMBERS)[number];

function CompanyField({ company, setCompany, options }: ReturnType<typeof useCompanyChoice>) {
  const { t } = useText();
  return options.length > 1 ? <SelectField label={t('trail.company')} options={options} value={company} onChange={setCompany} /> : null;
}

function usePolicy(company: string) {
  return useQuery({ queryKey: [...TRAILS_KEY, 'policy', company], queryFn: ({ signal }) => trailsApi.policy(company, signal), enabled: !!company });
}

export function TrailRulesPanel() {
  const { t } = useText();
  const refusal = useTrailRefusal();
  const choice = useCompanyChoice();
  const policy = usePolicy(choice.company);
  // What waits for a second person is not in force: the form goes back to the rules that are (review L3).
  const [sent, setSent] = useState(0);
  return (
    <div className="erp-stack">
      <CompanyField {...choice} />
      {policy.isLoading && <Skeleton lines={6} />}
      {policy.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(policy.error)} />}
      {policy.data?.missing && <Missing missing={policy.data.missing} />}
      {policy.data && <RulesForm key={`${choice.company}:${policy.data.rules?.versionNo ?? 0}:${sent}`} company={choice.company} data={policy.data} onSent={() => setSent((n) => n + 1)} />}
    </div>
  );
}

/** What still keeps trails from being recorded, in the server's words. */
function Missing({ missing }: { missing: string }) {
  const { t, server } = useText();
  return <Banner tone="warning" title={server(missing) ?? t('trail.error.generic')}>{null}</Banner>;
}

function RulesForm({ company, data, onSent }: { company: string; data: TrailPolicy; onSent: () => void }) {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const toast = useToast();
  const { writable } = useShell();
  const client = useQueryClient();
  const rules = data.rules;
  const [values, setValues] = useState<Record<NumberName, string>>(() => Object.fromEntries([...NUMBERS, ...PAUSE_NUMBERS].map((n) => [n, rules?.[n] == null ? '' : String(rules[n])])) as Record<NumberName, string>);
  const [pause, setPause] = useState(rules?.pauseAllowed ?? false);
  const [viewers, setViewers] = useState<TrailViewer[]>(() => rules?.viewers.map(({ role, reach, periods, route, times }) => ({ role, reach, periods, route, times })) ?? [{ role: 'line_manager', reach: 'direct', periods: true, route: true, times: true }]);
  const [reason, setReason] = useState('');
  const [guarded, setGuarded] = useState(() => data.protectedPeople.map((p) => p.employeeNo).join(', '));
  const lookup = useEmployeeNumbers(company, guarded, rules?.protectedEmploymentIds ?? [], data.protectedPeople);
  const unknown = lookup.unknown;
  const save = useMutation({
    mutationFn: () => {
      const numbers = Object.fromEntries([...NUMBERS, ...(pause ? PAUSE_NUMBERS : [])].flatMap((n) => (values[n].trim() === '' ? [] : [[n, Number(values[n])]])));
      return trailsApi.savePolicy({
        companyId: company, ...numbers, pauseAllowed: pause, viewers, reason: reason.trim() || null, basedOn: rules?.versionNo ?? 0,
        protectedEmploymentIds: [...lookup.found, ...lookup.hidden],
      } as TrailRulesWrite);
    },
    onSuccess: async (answer) => {
      toast.success(t(answer.status === 'pending' ? 'trail.sent' : 'trail.saved'));
      await client.invalidateQueries({ queryKey: [...TRAILS_KEY, 'policy'] });
      if (answer.status === 'pending') onSent();
    },
  });
  const { server } = useText();
  const errors = save.error instanceof ApiProblem ? save.error.fieldErrors : {};
  // Whose number is in the way, as far as the viewer may read them (R-2333).
  const refused = (save.error instanceof ApiProblem ? save.error.extensions.employees ?? [] : []) as string[];
  const errorOf = (name: string) => {
    const key = errors[name]?.[0];
    return key ? server(key) ?? t('trail.error.generic') : null;
  };
  const number = (n: NumberName) => <TextField key={n} label={t(`trail.rules.${n}` as MessageKey)} {...(EXPLAINED.includes(n) ? { help: t(`trail.rules.${n}.help` as MessageKey) } : {})} inputMode="numeric" value={values[n]}
    onChange={(v) => setValues({ ...values, [n]: v.replace(/\D/g, '') })} error={errorOf(n)} />;
  const viewer = (i: number, patch: Partial<TrailViewer>) => setViewers(viewers.map((v, j) => (j === i ? { ...v, ...patch } : v)));
  return (
    <form className="erp-stack erp-trail-fields" onSubmit={(e) => { e.preventDefault(); save.mutate(); }}>
      {data.changeWaiting && <Banner tone="info" title={t('trail.rules.waiting')}>{null}</Banner>}
      <p className="erp-small erp-muted">{rules ? t('trail.rules.version', { version: f.count(rules.versionNo) }) : t('trail.rules.none')}</p>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      {NUMBERS.map(number)}
      <CheckboxField label={t('trail.rules.pauseAllowed')} isSelected={pause} onChange={setPause} />
      {pause && PAUSE_NUMBERS.map(number)}
      <TextField label={t('trail.rules.protected')} help={t('trail.rules.protected.help')} value={guarded} onChange={setGuarded}
        error={unknown.length > 0 ? t('trail.numbers.unknown', { list: unknown.join(', ') }) : lookup.error ? refusal(lookup.error) : [errorOf('protectedEmploymentIds'), refused.join(', ')].filter(Boolean).join(' ') || null} />
      {lookup.hidden.length > 0 && <p className="erp-small">{t('trail.protected.hidden', { count: lookup.hidden.length })}</p>}
      <fieldset className="erp-stack">
        <legend>{t('trail.viewers.title')}</legend>
        <p className="erp-small erp-muted">{t('trail.viewers.help')}</p>
        {viewers.map((v, i) => (
          <div key={i} className="erp-card erp-stack erp-trail-card" role="group" aria-label={t('trail.viewers.line', { no: i + 1 })}>
            <div className="erp-row erp-wrap erp-loc-controls">
              <TextField label={t('trail.viewers.role')} value={v.role} onChange={(role) => viewer(i, { role })} error={errorOf(`viewers[${i}]`)} />
              <SelectField label={t('trail.viewers.reach')} value={v.reach} onChange={(reach) => viewer(i, { reach: reach as TrailViewer['reach'] })}
                options={(['direct', 'below'] as const).map((r) => ({ id: r, label: t(`trail.viewers.reach.${r}`) }))} />
            </div>
            <div className="erp-row erp-wrap">
              {(['periods', 'route', 'times'] as const).map((p) => <CheckboxField key={p} label={t(`trail.viewers.${p}`)} isSelected={v[p]}
                onChange={(on) => viewer(i, { [p]: on, ...(p === 'times' && on ? { route: true } : {}), ...(p === 'route' && !on ? { times: false } : {}) })} />)}
              <Button variant="quiet" onPress={() => setViewers(viewers.filter((_, j) => j !== i))}>{t('trail.viewers.remove')}</Button>
            </div>
            <p className="erp-small">{rules?.viewers.find((r) => r.role === v.role && r.reach === v.reach && r.periods === v.periods && r.route === v.route && r.times === v.times)?.text?.[f.lang]}</p>
          </div>
        ))}
        {viewers.length === 0 && <p className="erp-small">{t('trail.viewers.none')}</p>}
        <div><Button variant="secondary" onPress={() => setViewers([...viewers, { role: '', reach: 'direct', periods: true, route: false, times: false }])}>{t('trail.viewers.add')}</Button></div>
      </fieldset>
      <TextAreaField label={t('trail.rules.reason')} value={reason} onChange={setReason} maxLength={500} />
      <p className="erp-small">{t('trail.rules.stops')}</p>
      <div><Button variant="primary" type="submit" isDisabled={!writable || unknown.length > 0 || lookup.pending || lookup.error !== null} isPending={save.isPending}>{t('trail.rules.save')}</Button></div>
    </form>
  );
}

export function TrailSwitch() {
  const { t, server } = useText();
  const refusal = useTrailRefusal();
  const choice = useCompanyChoice();
  const policy = usePolicy(choice.company);
  const data = policy.data;
  return (
    <div className="erp-stack">
      <CompanyField {...choice} />
      {policy.isLoading && <Skeleton lines={4} />}
      {policy.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(policy.error)} />}
      {data && (
        <>
          <p role="status">{t(data.enabled ? 'trail.switch.on' : 'trail.switch.off')}</p>
          {data.missing && <Banner tone="warning" title={server(data.missing) ?? t('trail.error.generic')}>{null}</Banner>}
          <LegalReview key={choice.company} company={choice.company} />
          <SwitchButton company={choice.company} enabled={data.enabled} />
        </>
      )}
    </div>
  );
}

function useSetting(key: string, company: string) {
  return useQuery({ queryKey: [...TRAILS_KEY, 'setting', key, company], queryFn: () => settingsApi.detail(key, company), enabled: !!company, staleTime: 0 });
}

function LegalReview({ company }: { company: string }) {
  const { t } = useText();
  const refusal = useTrailRefusal();
  const toast = useToast();
  const { writable } = useShell();
  const client = useQueryClient();
  const by = useSetting(REVIEW_BY, company);
  const on = useSetting(REVIEW_ON, company);
  const [who, setWho] = useState<string | null>(null);
  const [date, setDate] = useState<string | null>(null);
  const [reason, setReason] = useState('');
  const current = { who: String(by.data?.setting.value ?? ''), date: String(on.data?.setting.value ?? '') };
  const values = { who: who ?? current.who, date: date ?? current.date };
  const save = useMutation({
    mutationFn: async () => {
      const target = { layer: 'company' as const, scopeId: company };
      if (values.who !== current.who) await settingsApi.set(REVIEW_BY, target, values.who.trim(), reason.trim());
      if (values.date !== current.date) await settingsApi.set(REVIEW_ON, target, values.date.trim(), reason.trim());
    },
    onSuccess: () => { toast.success(t('trail.saved')); setReason(''); },
    onSettled: () => client.invalidateQueries({ queryKey: TRAILS_KEY }),
  });
  return (
    <form className="erp-card erp-stack erp-trail-card" aria-labelledby="trail-legal" onSubmit={(e) => { e.preventDefault(); save.mutate(); }}>
      <h3 id="trail-legal">{t('trail.legal.title')}</h3>
      {(by.isError || on.isError) && <ErrorPanel title={t('trail.error.title')} message={refusal(by.error ?? on.error)} />}
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      <TextField label={t('trail.legal.by')} value={values.who} onChange={setWho} maxLength={200} />
      <TextField label={t('trail.legal.on')} help={t('trail.legal.on.help')} value={values.date} onChange={setDate} maxLength={10} />
      <TextField label={t('trail.legal.reason')} value={reason} onChange={setReason} isRequired />
      <div><Button variant="secondary" type="submit" isDisabled={!writable || reason.trim() === '' || (values.who === current.who && values.date === current.date)} isPending={save.isPending}>{t('trail.save')}</Button></div>
    </form>
  );
}

function SwitchButton({ company, enabled }: { company: string; enabled: boolean }) {
  const { t } = useText();
  const refusal = useTrailRefusal();
  const toast = useToast();
  const { writable } = useShell();
  const client = useQueryClient();
  const [asking, setAsking] = useState(false);
  const [reason, setReason] = useState('');
  const change = useMutation({
    mutationFn: () => settingsApi.set(ENABLED, { layer: 'company', scopeId: company }, !enabled, reason.trim()),
    onSuccess: async (answer) => { toast.success(t(answer.outcome === 'pending' ? 'trail.sent' : 'trail.saved')); setAsking(false); setReason(''); await client.invalidateQueries({ queryKey: TRAILS_KEY }); },
  });
  return (
    <div>
      <Button variant={enabled ? 'secondary' : 'primary'} isDisabled={!writable} onPress={() => { change.reset(); setAsking(true); }}>{t(enabled ? 'trail.switch.turnOff' : 'trail.switch.turnOn')}</Button>
      {asking && (
        <Dialog title={t(enabled ? 'trail.switch.turnOff' : 'trail.switch.turnOn')} role="alertdialog" isOpen onOpenChange={(open) => { if (!open) setAsking(false); }}
          actions={(close) => (<>
            <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
            <Button variant="primary" isDisabled={reason.trim() === ''} isPending={change.isPending} onPress={() => change.mutate()}>{t(enabled ? 'trail.switch.turnOff' : 'trail.switch.turnOn')}</Button>
          </>)}>
          {change.isError && <Banner tone="danger" title={refusal(change.error)}>{null}</Banner>}
          <p>{t(enabled ? 'trail.switch.off.body' : 'trail.switch.on.body')}</p>
          <TextField label={t('trail.legal.reason')} value={reason} onChange={setReason} isRequired />
        </Dialog>
      )}
    </div>
  );
}

export function TrailNotices() {
  const { t } = useText();
  const f = useTrailFormat();
  const refusal = useTrailRefusal();
  const { writable } = useShell();
  const choice = useCompanyChoice();
  const [drafting, setDrafting] = useState(false);
  const [publishing, setPublishing] = useState<TrailNoticeVersion | null>(null);
  const policy = usePolicy(choice.company);
  const notices = useQuery({ queryKey: [...TRAILS_KEY, 'notices', choice.company], queryFn: ({ signal }) => trailsApi.notices(choice.company, signal), enabled: !!choice.company });
  const versions = notices.data?.versions ?? [];
  return (
    <div className="erp-stack">
      <CompanyField {...choice} />
      {policy.data?.missing && <Missing missing={policy.data.missing} />}
      {notices.data && <div><Button variant="primary" isDisabled={!writable} onPress={() => setDrafting(true)}>{t('trail.notice.new')}</Button></div>}
      {notices.isLoading && <Skeleton lines={4} />}
      {notices.isError && <ErrorPanel title={t('trail.error.title')} message={refusal(notices.error)} />}
      {notices.data && (versions.length === 0 ? <EmptyState title={t('trail.notice.none')} /> : versions.map((v) => (
        <section key={v.versionNo} className="erp-card erp-stack erp-trail-card" aria-labelledby={`trail-notice-${v.versionNo}`}>
          <div className="erp-row erp-wrap">
            <h3 id={`trail-notice-${v.versionNo}`}>{t('trail.notice.version', { version: f.count(v.versionNo) })}</h3>
            <StatusChip status={STATUS[v.status]} label={t(`trail.notice.status.${v.status}`)} />
            {v.publishedAt && <span className="erp-muted">{f.instant(v.publishedAt)}</span>}
            {v.status !== 'draft' && <span className="erp-muted">{t('trail.notice.answers', { accepted: v.accepted, declined: v.declined, withdrawn: v.withdrawn })}</span>}
          </div>
          {v.texts.map((text) => (
            <article key={text.language} lang={text.language} dir={text.language === 'ur' ? 'rtl' : 'ltr'}>
              <h4 data-customer-data>{text.title}</h4>
              <p className="erp-loc-use" data-customer-data>{text.body}</p>
              {v.whoSees?.[text.language] && <p className="erp-loc-use erp-small">{v.whoSees[text.language]}</p>}
            </article>
          ))}
          {v.status === 'draft' && <div><Button variant="primary" isDisabled={!writable} onPress={() => setPublishing(v)}>{t('trail.notice.publish')}</Button></div>}
        </section>
      )))}
      {drafting && <DraftDialog company={choice.company} from={versions.find((v) => v.status === 'draft') ?? versions[0]} onClose={() => setDrafting(false)} />}
      {publishing && <PublishDialog company={choice.company} version={publishing} onClose={() => setPublishing(null)} />}
    </div>
  );
}

function DraftDialog({ company, from, onClose }: { company: string; from: TrailNoticeVersion | undefined; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useTrailRefusal();
  const client = useQueryClient();
  const of = (language: string) => from?.texts.find((x) => x.language === language);
  const [en, setEn] = useState({ title: of('en')?.title ?? '', body: of('en')?.body ?? '' });
  const [ur, setUr] = useState({ title: of('ur')?.title ?? '', body: of('ur')?.body ?? '' });
  const urdu = ur.title.trim() !== '' || ur.body.trim() !== '';
  const save = useMutation({
    mutationFn: () => trailsApi.draftNotice(company, [{ language: 'en', title: en.title.trim(), body: en.body }, ...(urdu ? [{ language: 'ur', title: ur.title.trim(), body: ur.body }] : [])]),
    onSuccess: async () => { toast.success(t('trail.saved')); await client.invalidateQueries({ queryKey: [...TRAILS_KEY, 'notices'] }); onClose(); },
  });
  const ready = en.title.trim() !== '' && en.body.trim() !== '' && (!urdu || (ur.title.trim() !== '' && ur.body.trim() !== ''));
  return (
    <Dialog title={t('trail.notice.new')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!ready} onPress={() => save.mutate()}>{t('trail.save')}</Button>
      </>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      <p className="erp-small erp-muted">{t('trail.notice.draft.help')}</p>
      <TextField label={t('trail.notice.enTitle')} isRequired value={en.title} onChange={(title) => setEn({ ...en, title })} maxLength={200} />
      <TextAreaField label={t('trail.notice.enBody')} isRequired value={en.body} onChange={(body) => setEn({ ...en, body })} maxLength={20000} />
      <TextField label={t('trail.notice.urTitle')} value={ur.title} onChange={(title) => setUr({ ...ur, title })} maxLength={200} />
      <TextAreaField label={t('trail.notice.urBody')} value={ur.body} onChange={(body) => setUr({ ...ur, body })} maxLength={20000} />
    </Dialog>
  );
}

function PublishDialog({ company, version, onClose }: { company: string; version: TrailNoticeVersion; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const refusal = useTrailRefusal();
  const client = useQueryClient();
  const publish = useMutation({
    mutationFn: () => trailsApi.publishNotice(company, version.versionNo),
    onSuccess: async () => { toast.success(t('trail.saved')); await client.invalidateQueries({ queryKey: [...TRAILS_KEY] }); onClose(); },
  });
  return (
    <Dialog title={t('trail.notice.publish')} role="alertdialog" isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('common.cancel')}</Button>
        <Button variant="primary" isPending={publish.isPending} onPress={() => publish.mutate()}>{t('trail.notice.publish')}</Button>
      </>)}>
      {publish.isError && <Banner tone="danger" title={refusal(publish.error)}>{null}</Banner>}
      <p>{t('trail.notice.publish.body')}</p>
    </Dialog>
  );
}
