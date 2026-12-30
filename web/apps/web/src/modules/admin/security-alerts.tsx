// Security alert rules (slice S1.98; FR-ADM-SEC-03): what is watched and who is told. Adding, changing and ending count at once; the people a rule tells learn of every change (S1.74a1 review L6). The alerts the product
// always sends are not rules and cannot be switched off. What a rule may say is the server's decision, shown in its words.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, Dialog, EmptyState, NumberField, PageHeader, SelectField, StatusChip, TextField, useToast, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { access } from '../../api/access';
import { ApiProblem } from '../../api/client';
import { ALERT_KINDS, securityApi, type AlertRule } from '../../api/security';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { Loaded, useFormats } from './ops-parts';
import { ConfirmDialog, useChangeProblem, useUsers } from './security-parts';
import { PersonPicker } from './users-parts';
import './configure.css';

const KEY = ['iam', 'security-alert-rules'];
const CHANGED = 'errors.data.concurrency_conflict';
type Kind = (typeof ALERT_KINDS)[number];
const known = (kind: string): kind is Kind => (ALERT_KINDS as readonly string[]).includes(kind);

function useRoleNames() {
  const { locale } = useLocaleSettings();
  const { can } = useShell();
  const roles = useQuery({ queryKey: ['iam', 'roles', 'all'], queryFn: access.roles, staleTime: 30_000, enabled: can('iam.roles.read') });
  const options: Option[] = (roles.data ?? []).filter((r) => r.isActive).map((r) => ({ id: r.code, label: nameOf(r.nameI18n, locale) || r.code, detail: r.code }));
  return { options, nameOfRole: (code: string) => options.find((o) => o.id === code)?.label ?? code };
}

export default function SecurityAlertsScreen() {
  const { t } = useText();
  const { can, writable } = useShell();
  useDocumentTitle(t('sec.alerts.title'));
  const allowed = can('iam.security_alerts.read');
  const manage = writable && can('iam.security_alerts.manage');
  const [open, setOpen] = useState<{ kind: 'add' } | { kind: 'change' | 'switch' | 'end'; rule: AlertRule } | null>(null);
  const rules = useQuery({ queryKey: KEY, queryFn: ({ signal }) => securityApi.rules(signal), refetchOnMount: 'always', enabled: allowed });
  return (
    <div className="erp-page">
      <PageHeader title={t('sec.alerts.title')} description={t('sec.alerts.description')} actions={manage && rules.isSuccess ? <Button variant="primary" onPress={() => setOpen({ kind: 'add' })}>{t('sec.alerts.add')}</Button> : undefined} />
      {!allowed ? <Banner tone="danger">{t('ops.denied')}</Banner> : (
        <Loaded query={rules} denied={t('sec.allCompanies')}>{(items) => items.length === 0 ? <EmptyState title={t('sec.alerts.none')}>{t('sec.alerts.none.body')}</EmptyState> : <Rules rules={items} manage={manage} open={(kind, rule) => setOpen({ kind, rule })} />}</Loaded>
      )}
      {open && (open.kind === 'add' || open.kind === 'change') && <RuleDialog rule={open.kind === 'change' ? open.rule : null} onClose={() => setOpen(null)} />}
      {open && (open.kind === 'end' || open.kind === 'switch') && <Step kind={open.kind} rule={open.rule} onClose={() => setOpen(null)} />}
    </div>
  );
}

/** What a rule watches and whom it tells, in words. Somebody whose account is not active is told nothing by the job, and the words say so (review S1.98 L5). */
function useRuleWords(rules: AlertRule[]) {
  const { t } = useText();
  const f = useFormats();
  const { nameOfRole } = useRoleNames();
  const user = useUsers(rules.flatMap((r) => r.recipientUserIds));
  const person = (id: string) => { const u = user(id); return u && (u.status === 'active' ? u.displayName : t('sec.alerts.notActive', { name: u.displayName })); };
  return {
    person,
    watches: (r: AlertRule) => !known(r.kind) ? r.kind : t(`sec.alerts.kind.${r.kind}.text` as MessageKey, { count: f.int(r.threshold ?? 0), minutes: r.windowMinutes ?? 0 }),
    told: (r: AlertRule) => {
      const names = r.recipientUserIds.map(person);
      const unknown = names.filter((x) => x === null).length;
      return [...r.recipientRoleCodes.map((c) => t('sec.alerts.everyone', { role: nameOfRole(c) })), ...names.filter((x) => x !== null), ...(unknown > 0 ? [t('sec.alerts.people', { count: unknown })] : [])];
    },
  };
}

function Rules({ rules, manage, open }: { rules: AlertRule[]; manage: boolean; open: (kind: 'change' | 'switch' | 'end', rule: AlertRule) => void }) {
  const { t } = useText();
  const f = useFormats();
  const { watches, told } = useRuleWords(rules);
  return (
    <table className="erp-table erp-table-stack" aria-label={t('sec.alerts.title')}>
      <thead><tr>
        <th scope="col">{t('sec.alerts.rule')}</th><th scope="col">{t('sec.alerts.watches')}</th><th scope="col">{t('sec.alerts.tells')}</th><th scope="col">{t('sec.alerts.state')}</th>
        {manage && <th scope="col"><span className="erp-visually-hidden">{t('sec.actions')}</span></th>}
      </tr></thead>
      <tbody>
        {rules.map((r) => (
          <tr key={r.id}>
            <th scope="row"><bdi>{r.name}</bdi> <bdi className="erp-code erp-small erp-muted">{r.code}</bdi></th>
            <td>{watches(r)}</td>
            <td>
              <ul className="erp-config-list">{told(r).map((x) => <li key={x}><bdi>{x}</bdi></li>)}</ul>
              {r.reaches === 0 && <StatusChip status="pending" label={t('sec.alerts.reachesNobody')} />}
            </td>
            <td>
              <StatusChip status={r.endedAt ? 'inactive' : r.active ? 'active' : 'draft'} label={t(r.endedAt ? 'sec.alerts.ended' : r.active ? 'sec.alerts.on' : 'sec.alerts.off')} />
              {r.endedAt ? <div className="erp-small">{f.when(r.endedAt)}</div> : r.active && r.checkedUntil && <div className="erp-small erp-muted">{t('sec.alerts.checked', { when: f.when(r.checkedUntil) })}</div>}
            </td>
            {manage && (
              <td>{!r.endedAt && (
                <span className="erp-row erp-wrap">
                  <Button variant="quiet" aria-label={`${t('sec.change')}: ${r.name}`} onPress={() => open('change', r)}>{t('sec.change')}</Button>
                  <Button variant="quiet" aria-label={`${t(r.active ? 'sec.alerts.switchOff' : 'sec.alerts.switchOn')}: ${r.name}`} onPress={() => open('switch', r)}>{t(r.active ? 'sec.alerts.switchOff' : 'sec.alerts.switchOn')}</Button>
                  <Button variant="quiet" aria-label={`${t('sec.end')}: ${r.name}`} onPress={() => open('end', r)}>{t('sec.end')}</Button>
                </span>
              )}</td>
            )}
          </tr>
        ))}
      </tbody>
    </table>
  );
}

function Step({ kind, rule, onClose }: { kind: 'switch' | 'end'; rule: AlertRule; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const what = kind === 'end' ? 'end' : rule.active ? 'switchOff' : 'switchOn';
  return (
    <ConfirmDialog title={t(`sec.alerts.${what}.title` as MessageKey, { rule: rule.name })} confirmLabel={kind === 'end' ? t('sec.end') : t(`sec.alerts.${what}` as MessageKey)} danger={kind === 'end'} onClose={onClose}
      onConfirm={async () => {
        try { await (kind === 'end' ? securityApi.endRule(rule.id) : securityApi.changeRule(rule.id, { active: !rule.active, rowVersion: rule.rowVersion })); } finally { await client.invalidateQueries({ queryKey: KEY }); }
        toast.success(t(`sec.alerts.${what}.done` as MessageKey, { rule: rule.name }));
      }}>
      <p>{t(`sec.alerts.${what}.effect` as MessageKey)}</p>
    </ConfirmDialog>
  );
}

function RuleDialog({ rule, onClose }: { rule: AlertRule | null; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const refusal = useChangeProblem();
  const { options, nameOfRole } = useRoleNames();
  // What a colleague saved while this was open: the next save replaces that, after the page has said what it is (review S1.98 L2).
  const [now, setNow] = useState<AlertRule | null>(null);
  const words = useRuleWords([...(rule ? [rule] : []), ...(now ? [now] : [])]);
  const [code, setCode] = useState(rule?.code ?? '');
  const [name, setName] = useState(rule?.name ?? '');
  const [kind, setKind] = useState<Kind | null>(rule && known(rule.kind) ? rule.kind : null);
  const [count, setCount] = useState<number | null>(rule?.threshold ?? null);
  const [minutes, setMinutes] = useState<number | null>(rule?.windowMinutes ?? null);
  const [people, setPeople] = useState<Option[]>(() => (rule?.recipientUserIds ?? []).map((id) => ({ id, label: '' })));
  const [roles, setRoles] = useState<string[]>(rule?.recipientRoleCodes ?? []);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const counted = kind === 'repeated_failures' || kind === 'bulk_export' || kind === 'evidence_access';
  const timed = kind === 'repeated_failures';
  const save = async () => {
    // A number counts when its field is left, so the button cannot wait for it: what is missing is said here (review S1.98 L1).
    if ((counted && count === null) || (timed && minutes === null)) { setError(t('sec.alerts.numbers')); return; }
    setBusy(true);
    setError(null);
    const body = { name: name.trim(), threshold: counted ? count : null, windowMinutes: timed ? minutes : null, recipientUserIds: people.map((p) => p.id), recipientRoleCodes: roles };
    try {
      await (rule ? securityApi.changeRule(rule.id, { ...body, rowVersion: (now ?? rule).rowVersion }) : securityApi.addRule({ ...body, code: code.trim(), ...(kind ? { kind } : {}), active: true }));
      await client.invalidateQueries({ queryKey: KEY });
      toast.success(t('sec.alerts.saved', { rule: name.trim() }));
      onClose();
    } catch (e) {
      setError(refusal(e));
      const fresh = await client.fetchQuery({ queryKey: KEY, queryFn: ({ signal }) => securityApi.rules(signal), staleTime: 0 }).catch(() => null);
      const theirs = e instanceof ApiProblem && e.key === CHANGED ? fresh?.find((r) => r.id === rule?.id && !r.endedAt) : undefined;
      if (theirs) { setNow(theirs); setError(null); }
    } finally {
      setBusy(false);
    }
  };
  return (
    <Dialog title={rule ? t('sec.alerts.change.title', { rule: rule.name }) : t('sec.alerts.add')} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('common.cancel')}</Button>
          <Button variant="primary" isPending={busy} isDisabled={!kind || !name.trim() || (!rule && !code.trim())} onPress={() => { void save(); }}>{t('sec.save')}</Button>
        </>
      )}>
      <div className="erp-stack">
        {!rule && <TextField label={t('sec.alerts.code')} help={t('sec.alerts.code.help')} value={code} onChange={setCode} maxLength={40} isCode isRequired />}
        <TextField label={t('sec.alerts.name')} help={t('sec.alerts.name.help')} value={name} onChange={setName} maxLength={200} isRequired />
        <SelectField label={t('sec.alerts.watches')} {...(rule ? { help: t('sec.alerts.fixed'), isDisabled: true } : {})} value={kind} onChange={(id) => { if (known(id)) setKind(id); }}
          options={ALERT_KINDS.map((k) => ({ id: k, label: t(`sec.alerts.kind.${k}` as MessageKey) }))} isRequired />
        {counted && <NumberField label={t(timed ? 'sec.alerts.times' : kind === 'evidence_access' ? 'sec.alerts.looks' : 'sec.alerts.rows')} {...(timed ? {} : { help: t(kind === 'evidence_access' ? 'sec.alerts.looks.help' : 'sec.alerts.rows.help') })} value={count ?? Number.NaN} onChange={(v) => setCount(Number.isNaN(v) ? null : v)} minValue={1} isRequired />}
        {timed && <NumberField label={t('sec.alerts.minutes')} help={t('sec.alerts.minutes.help')} value={minutes ?? Number.NaN} onChange={(v) => setMinutes(Number.isNaN(v) ? null : v)} minValue={1} isRequired />}
        <fieldset className="erp-fieldset">
          <legend className="erp-label">{t('sec.alerts.tells')}</legend>
          <Chosen items={[...roles.map((c) => ({ id: `role:${c}`, label: t('sec.alerts.everyone', { role: nameOfRole(c) }) })), ...people.map((p) => ({ id: p.id, label: p.label || words.person(p.id) || t('sec.alerts.people', { count: 1 }) }))]}
            onRemove={(id) => (id.startsWith('role:') ? setRoles(roles.filter((c) => `role:${c}` !== id)) : setPeople(people.filter((p) => p.id !== id)))} />
          {options.length > 0 && <SelectField key={`role-${roles.length}`} label={t('sec.alerts.addRole')} value={null} onChange={(id) => setRoles([...roles, id])} options={options.filter((o) => !roles.includes(o.id))} />}
          <PersonPicker key={`person-${people.length}`} label={t('sec.alerts.addPerson')} value={null} onChange={(o) => { if (o && !people.some((p) => p.id === o.id)) setPeople([...people, o]); }} />
        </fieldset>
        {now && <Banner tone="warning" title={t('sec.alerts.changed')}>{t('sec.alerts.changed.body', { name: now.name, watches: words.watches(now), told: words.told(now).join(', ') })}</Banner>}
        {error && <Banner tone="danger">{error}</Banner>}
      </div>
    </Dialog>
  );
}

function Chosen({ items, onRemove }: { items: { id: string; label: string }[]; onRemove: (id: string) => void }) {
  const { t } = useText();
  if (items.length === 0) return <p className="erp-small erp-muted">{t('sec.alerts.nobody')}</p>;
  return (
    <ul className="erp-config-list">
      {items.map((i) => <li key={i.id} className="erp-row erp-wrap"><bdi>{i.label}</bdi><Button variant="quiet" aria-label={`${t('sec.remove')}: ${i.label}`} onPress={() => onRemove(i.id)}>{t('sec.remove')}</Button></li>)}
    </ul>
  );
}
