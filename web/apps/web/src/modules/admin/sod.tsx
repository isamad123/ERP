// Segregation of duties (slice S1.63c Build item 14; FR-KRN-IAM-15, FR-ADM-ROL-08): the customer's rules with the modules' suggestions (inactive until added),
// the report of people who hold both sides of a rule today (acknowledge with a note, export), and the findings (refusals, warnings, acknowledgements). Adding,
// changing and ending a rule waits for a second person while sensitive-role approval is on; the server decides everything again and the screen shows its answers.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, Tabs, TextField, useToast } from '@erp/ui';
import { EngineProvider, ExportButton, useDocumentTitle, type EngineApi } from '@erp/engine';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, sendText } from '../../api/client';
import { sod, type SodChange, type SodConflict, type SodRule, type SodSeverity, type SodSuggestion } from '../../api/sod';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { ReasonDialog } from './users-parts';
import './users.css';
import './sod-messages';

const KEY = ['iam', 'sod'] as const;
const exportApi: EngineApi = { send: sendText };

type Dialog =
  | { kind: 'add'; suggestion: SodSuggestion }
  | { kind: 'write' }
  | { kind: 'severity'; rule: SodRule }
  | { kind: 'end'; rule: SodRule }
  | { kind: 'acknowledge'; line: SodConflict };

export default function SodScreen() {
  const { t } = useText();
  const { can, writable, facts } = useShell();
  useDocumentTitle(t('sod.title'));
  const [tab, setTab] = useState('rules');
  const [dialog, setDialog] = useState<Dialog | null>(null);
  // Review S1.63c M2: without the add-on the rules in force still apply, so they stay readable and can be ended; adding and changing need the add-on.
  const licensed = facts.features.has('iam.sod');
  const mayManage = writable && can('iam.sod.manage');
  const manage = mayManage && licensed;
  return (
    <div className="erp-page">
      <PageHeader title={t('sod.title')} description={t('sod.description')} />
      {!licensed && <p role="note" className="erp-muted">{t('sod.unlicensed')}</p>}
      <Tabs label={t('sod.title')} selectedKey={tab} onSelectionChange={setTab} tabs={[
        { id: 'rules', title: t('sod.tab.rules'), content: <RulesTab manage={manage} canEnd={mayManage} licensed={licensed} open={setDialog} /> },
        { id: 'conflicts', title: t('sod.tab.conflicts'), content: <ConflictsTab manage={manage} open={setDialog} /> },
        { id: 'findings', title: t('sod.tab.findings'), content: <FindingsTab /> },
      ]} />
      {dialog && <SodDialog dialog={dialog} onClose={() => setDialog(null)} />}
    </div>
  );
}

function useNames() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  return {
    name: (names: Record<string, string> | null | undefined, code: string) => nameOf(names ?? {}, locale) || code,
    scope: (scope: string) => t(`sod.scope.${scope === 'document' ? 'document' : 'user'}` as MessageKey),
    severity: (severity: SodSeverity) => t(`sod.severity.${severity}` as MessageKey),
  };
}

function Loading<T>({ query, children }: { query: { isPending: boolean; isError: boolean; error: unknown; data?: T; refetch: () => unknown }; children: (data: T) => React.ReactNode }) {
  const { t } = useText();
  if (query.isPending) return <Skeleton lines={5} />;
  if (query.isError || query.data === undefined) {
    const problem = query.error instanceof ApiProblem ? query.error : null;
    return <ErrorPanel message={problem?.status === 403 ? t('sod.denied') : t('sod.loadError')} reference={problem?.reference ?? null}
      action={<Button variant="primary" onPress={() => { void query.refetch(); }}>{t('common.retry')}</Button>} />;
  }

  return <>{children(query.data)}</>;
}

function RulesTab({ manage, canEnd, licensed, open }: { manage: boolean; canEnd: boolean; licensed: boolean; open: (d: Dialog) => void }) {
  const { t } = useText();
  const { locale, timeZone } = useLocaleSettings();
  const names = useNames();
  const rules = useQuery({ queryKey: [...KEY, 'rules'], queryFn: ({ signal }) => sod.rules(false, signal), refetchOnMount: 'always' });
  const suggestions = useQuery({ queryKey: [...KEY, 'suggestions'], queryFn: ({ signal }) => sod.suggestions(signal), refetchOnMount: 'always', enabled: licensed });
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (
    <div className="erp-stack">
      <section aria-labelledby="sod-rules" className="erp-stack">
        <h2 id="sod-rules">{t('sod.rules.title')}</h2>
        {manage && <div><Button variant="primary" onPress={() => open({ kind: 'write' })}>{t('sod.write')}</Button></div>}
        <Loading query={rules}>{(items) => items.length === 0 ? <EmptyState title={t('sod.rules.empty')}>{t('sod.rules.empty.body')}</EmptyState> : (
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('sod.rules.title')}</caption>
            <thead><tr>
              <th scope="col">{t('sod.col.rule')}</th><th scope="col">{t('sod.col.scope')}</th><th scope="col">{t('sod.col.sides')}</th><th scope="col">{t('sod.col.severity')}</th>
              <th scope="col">{t('sod.col.from')}</th>{canEnd && <th scope="col"><span className="erp-visually-hidden">{t('sod.col.actions')}</span></th>}
            </tr></thead>
            <tbody>
              {items.map((r) => (
                <tr key={r.id}>
                  <th scope="row"><bdi>{names.name(r.name, r.code)}</bdi> <span className="erp-small erp-muted erp-code">{r.code}</span></th>
                  <td>{names.scope(r.scope)}</td>
                  <td><Sides left={r.left} right={r.right} /></td>
                  <td><StatusChip status={r.severity === 'block' ? 'blocked' : 'pending'} label={names.severity(r.severity)} /></td>
                  <td>{formatDate(r.validFrom, lang, timeZone)}</td>
                  {canEnd && (
                    <td><span className="erp-row erp-wrap">
                      {manage && <Button variant="quiet" aria-label={t('sod.severity.change.for', { rule: names.name(r.name, r.code) })} onPress={() => open({ kind: 'severity', rule: r })}>{t('sod.severity.change')}</Button>}
                      <Button variant="quiet" aria-label={t('sod.end.for', { rule: names.name(r.name, r.code) })} onPress={() => open({ kind: 'end', rule: r })}>{t('sod.end')}</Button>
                    </span></td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
        )}</Loading>
      </section>
      {licensed && <section aria-labelledby="sod-suggestions" className="erp-stack">
        <h2 id="sod-suggestions">{t('sod.suggestions.title')}</h2>
        <p className="erp-muted">{t('sod.suggestions.body')}</p>
        <Loading query={suggestions}>{(items) => items.length === 0 ? <EmptyState title={t('sod.suggestions.empty')} /> : (
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('sod.suggestions.title')}</caption>
            <thead><tr>
              <th scope="col">{t('sod.col.rule')}</th><th scope="col">{t('sod.col.scope')}</th><th scope="col">{t('sod.col.sides')}</th><th scope="col">{t('sod.col.severity')}</th>
              <th scope="col">{t('sod.col.state')}</th>
            </tr></thead>
            <tbody>
              {items.map((s) => (
                <tr key={s.code}>
                  <th scope="row"><span className="erp-stack"><bdi>{names.name(s.name, s.code)}</bdi><span className="erp-small erp-muted">{names.name(s.description, '')}</span></span></th>
                  <td>{names.scope(s.scope)}</td>
                  <td><Sides left={s.left} right={s.right} /></td>
                  <td>{names.severity(s.severity)}</td>
                  <td>{s.activeRuleId ? <StatusChip status="active" label={t('sod.suggestion.added')} />
                    : manage ? <Button variant="quiet" aria-label={t('sod.add.for', { rule: names.name(s.name, s.code) })} onPress={() => open({ kind: 'add', suggestion: s })}>{t('sod.add')}</Button>
                      : <StatusChip status="inactive" label={t('sod.suggestion.inactive')} />}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}</Loading>
      </section>}
    </div>
  );
}

/** What a user rule meets today (review S1.63c M1): the roles that alone hold both sides and how many people hold both; read only, asked as the sides are typed. */
function Impact({ left, right }: { left: string; right: string }) {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const names = useNames();
  const ready = left !== '' && right !== '' && left !== right;
  const query = useQuery({ queryKey: [...KEY, 'impact', left, right], queryFn: ({ signal }) => sod.impact(left, right, signal), enabled: ready });
  if (!ready) return null;
  return (
    <section aria-labelledby="sod-impact" aria-live="polite" className="erp-stack">
      <h3 id="sod-impact" className="erp-h4">{t('sod.impact.title')}</h3>
      {query.isPending ? <p className="erp-muted">{t('sod.impact.loading')}</p>
        : query.isError || !query.data ? <p className="erp-muted">{t('sod.impact.error')}</p>
          : <>
            <p>{query.data.roles.length === 0 ? t('sod.impact.noRoles')
              : t('sod.impact.roles', { roles: query.data.roles.map((r) => names.name(r.name, r.code)).join(locale === 'ur' ? '، ' : ', ') })}</p>
            <p>{t('sod.impact.people', { count: formatInteger(query.data.people, numbers) })}</p>
          </>}
    </section>
  );
}

function Sides({ left, right }: { left: string; right: string }) {
  const { t } = useText();
  return <span className="erp-stack"><bdi className="erp-code">{left}</bdi><span className="erp-small erp-muted">{t('sod.and')}</span><bdi className="erp-code">{right}</bdi></span>;
}

function ConflictsTab({ manage, open }: { manage: boolean; open: (d: Dialog) => void }) {
  const { t } = useText();
  const { can, activeCompany } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const names = useNames();
  const conflicts = useQuery({ queryKey: [...KEY, 'conflicts'], queryFn: ({ signal }) => sod.conflicts(signal), refetchOnMount: 'always' });
  const lang = locale === 'ur' ? 'ur' : 'en';
  const columns = ['displayName', 'username', 'ruleName', 'severity', 'leftRole', 'rightRole', 'acknowledgedAt', 'acknowledgedNote']
    .map((field) => ({ field, label: t(`sod.export.${field}` as MessageKey) }));
  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('sod.conflicts.body')}</p>
      {can('itg.exports.run') && (
        <div><EngineProvider api={exportApi}><ExportButton source="iam.sod_conflicts" title={t('sod.tab.conflicts')} columns={columns} query={{}} companyId={activeCompany?.id ?? null} /></EngineProvider></div>
      )}
      <Loading query={conflicts}>{(items) => items.length === 0 ? <EmptyState title={t('sod.conflicts.empty')}>{t('sod.conflicts.empty.body')}</EmptyState> : (
        <table className="erp-table erp-table-stack">
          <caption className="erp-visually-hidden">{t('sod.tab.conflicts')}</caption>
          <thead><tr>
            <th scope="col">{t('sod.col.person')}</th><th scope="col">{t('sod.col.rule')}</th><th scope="col">{t('sod.col.roles')}</th><th scope="col">{t('sod.col.severity')}</th>
            <th scope="col">{t('sod.col.acknowledged')}</th>{manage && <th scope="col"><span className="erp-visually-hidden">{t('sod.col.actions')}</span></th>}
          </tr></thead>
          <tbody>
            {items.map((l) => (
              <tr key={`${l.ruleId}-${l.userId}`}>
                <th scope="row"><span className="erp-stack"><bdi>{l.displayName}</bdi><bdi className="erp-small erp-muted erp-code">{l.username}</bdi></span></th>
                <td><bdi>{names.name(l.ruleName, l.ruleCode)}</bdi></td>
                <td><span className="erp-stack"><bdi>{t('sod.via', { role: l.leftRole, via: l.leftVia })}</bdi><bdi>{t('sod.via', { role: l.rightRole, via: l.rightVia })}</bdi></span></td>
                <td>{names.severity(l.severity)}</td>
                <td>{l.acknowledgedAt
                  ? <span className="erp-stack"><span>{formatDateTime(l.acknowledgedAt, lang, timeZone, numbers)}</span><bdi className="erp-small">{l.acknowledgedNote}</bdi></span>
                  : <span className="erp-muted">{t('sod.notAcknowledged')}</span>}</td>
                {manage && <td><Button variant="quiet" aria-label={t('sod.acknowledge.for', { name: l.displayName })} onPress={() => open({ kind: 'acknowledge', line: l })}>{t('sod.acknowledge')}</Button></td>}
              </tr>
            ))}
          </tbody>
        </table>
      )}</Loading>
    </div>
  );
}

function FindingsTab() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const names = useNames();
  const findings = useQuery({ queryKey: [...KEY, 'findings'], queryFn: ({ signal }) => sod.findings(signal), refetchOnMount: 'always' });
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (
    <Loading query={findings}>{(items) => items.length === 0 ? <EmptyState title={t('sod.findings.empty')}>{t('sod.findings.empty.body')}</EmptyState> : (
      <table className="erp-table erp-table-stack">
        <caption className="erp-visually-hidden">{t('sod.tab.findings')}</caption>
        <thead><tr>
          <th scope="col">{t('sod.col.when')}</th><th scope="col">{t('sod.col.person')}</th><th scope="col">{t('sod.col.rule')}</th><th scope="col">{t('sod.col.kind')}</th>
          <th scope="col">{t('sod.col.outcome')}</th><th scope="col">{t('sod.col.by')}</th><th scope="col">{t('sod.col.note')}</th>
        </tr></thead>
        <tbody>
          {items.map((f) => (
            <tr key={f.id}>
              <td>{formatDateTime(f.at, lang, timeZone, numbers)}</td>
              <th scope="row"><bdi>{f.userName ?? t('sod.unknownPerson')}</bdi></th>
              <td><bdi>{names.name(f.ruleName, f.ruleCode)}</bdi></td>
              <td>{t(`sod.kind.${f.kind}` as MessageKey)}</td>
              <td><StatusChip status={f.outcome === 'refused' ? 'rejected' : f.outcome === 'warned' ? 'pending' : 'active'} label={t(`sod.outcome.${f.outcome}` as MessageKey)} /></td>
              <td><bdi>{f.byName ?? t('sod.unknownPerson')}</bdi></td>
              <td><bdi>{f.note ?? ''}</bdi></td>
            </tr>
          ))}
        </tbody>
      </table>
    )}</Loading>
  );
}

function SodDialog({ dialog, onClose }: { dialog: Dialog; onClose: () => void }) {
  const { t } = useText();
  const names = useNames();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [severity, setSeverity] = useState<SodSeverity>(dialog.kind === 'add' ? dialog.suggestion.severity : dialog.kind === 'severity' ? (dialog.rule.severity === 'block' ? 'warn' : 'block') : 'block');
  const [code, setCode] = useState('');
  const [nameEn, setNameEn] = useState('');
  const [nameUr, setNameUr] = useState('');
  const [scope, setScope] = useState<'user' | 'document'>('user');
  const [left, setLeft] = useState('');
  const [right, setRight] = useState('');
  const severities = [{ id: 'block', label: names.severity('block') }, { id: 'warn', label: names.severity('warn') }];
  const done = (answer: SodChange, doneKey: MessageKey) => {
    void queryClient.invalidateQueries({ queryKey: KEY });
    if (answer.outcome === 'pending') toast.info(t('sod.pending'));
    else toast.success(t(doneKey));
  };

  if (dialog.kind === 'acknowledge') {
    const l = dialog.line;
    return (
      <ReasonDialog isOpen title={t('sod.acknowledge.title', { name: l.displayName })} confirmLabel={t('sod.acknowledge')}
        effect={t('sod.acknowledge.effect', { name: l.displayName, rule: names.name(l.ruleName, l.ruleCode) })} onClose={onClose}
        onConfirm={async (note) => { done(await sod.acknowledge(l.ruleId, l.userId, note), 'sod.acknowledge.done'); }} />
    );
  }

  if (dialog.kind === 'end') {
    const r = dialog.rule;
    return (
      <ReasonDialog isOpen danger title={t('sod.end.title', { rule: names.name(r.name, r.code) })} confirmLabel={t('sod.end')} effect={t('sod.end.effect')} onClose={onClose}
        onConfirm={async (reason) => { done(await sod.end(r.id, reason), 'sod.end.done'); }} />
    );
  }

  if (dialog.kind === 'severity') {
    const r = dialog.rule;
    return (
      <ReasonDialog isOpen title={t('sod.severity.change.title', { rule: names.name(r.name, r.code) })} confirmLabel={t('sod.severity.change')}
        effect={t(severity === 'block' ? 'sod.severity.block.effect' : 'sod.severity.warn.effect')} onClose={onClose}
        onConfirm={async (reason) => { done(await sod.change(r.id, { severity, reason, rowVersion: r.rowVersion }), 'sod.severity.change.done'); }}>
        <SelectField label={t('sod.col.severity')} value={severity} onChange={(v) => setSeverity(v as SodSeverity)} options={severities} />
      </ReasonDialog>
    );
  }

  if (dialog.kind === 'add') {
    const s = dialog.suggestion;
    return (
      <ReasonDialog isOpen title={t('sod.add.title', { rule: names.name(s.name, s.code) })} confirmLabel={t('sod.add')}
        effect={t(severity === 'block' ? 'sod.severity.block.effect' : 'sod.severity.warn.effect')} onClose={onClose}
        onConfirm={async (reason) => { done(await sod.add({ suggestionCode: s.code, severity, reason }), 'sod.add.done'); }}>
        <SelectField label={t('sod.col.severity')} value={severity} onChange={(v) => setSeverity(v as SodSeverity)} options={severities} />
        {s.scope === 'user' && <Impact left={s.left} right={s.right} />}
      </ReasonDialog>
    );
  }

  return (
    <ReasonDialog isOpen title={t('sod.write.title')} confirmLabel={t('sod.write')} effect={t(scope === 'user' ? 'sod.write.effect.user' : 'sod.write.effect.document')} onClose={onClose}
      isDisabled={!code.trim() || !(nameEn.trim() || nameUr.trim()) || !left.trim() || !right.trim()}
      onConfirm={async (reason) => {
        done(await sod.add({ code: code.trim(), name: { en: nameEn.trim(), ur: nameUr.trim() }, scope, severity, left: left.trim(), right: right.trim(), reason }), 'sod.add.done');
      }}>
      <TextField label={t('sod.field.code')} help={t('sod.field.code.help')} isRequired value={code} onChange={setCode} />
      <TextField label={t('sod.field.nameEn')} value={nameEn} onChange={setNameEn} />
      <TextField label={t('sod.field.nameUr')} value={nameUr} onChange={setNameUr} />
      <SelectField label={t('sod.col.scope')} value={scope} onChange={(v) => setScope(v === 'document' ? 'document' : 'user')}
        options={[{ id: 'user', label: names.scope('user') }, { id: 'document', label: names.scope('document') }]} />
      <TextField label={t('sod.field.left')} help={t(scope === 'user' ? 'sod.field.side.help.user' : 'sod.field.side.help.document')} isRequired value={left} onChange={setLeft} />
      <TextField label={t('sod.field.right')} isRequired value={right} onChange={setRight} />
      <SelectField label={t('sod.col.severity')} value={severity} onChange={(v) => setSeverity(v as SodSeverity)} options={severities} />
      {scope === 'user' && <Impact left={left.trim()} right={right.trim()} />}
    </ReasonDialog>
  );
}
