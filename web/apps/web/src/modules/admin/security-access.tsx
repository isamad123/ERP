// "Can this person do this, and why?" (slice S1.98; FR-ADM-ROL-05): a person, an action and, if wanted, one record and one field. The answer is the server's own access engine asked role by role (S1.74a1, R-1262); the
// page puts it into words. It says nothing about a record the asker may not see themselves. Opened from the menu and as a tab of the user record.
import { useCallback, useState, type FormEvent } from 'react';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, ComboBoxField, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextField, type Option } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { access } from '../../api/access';
import { securityApi, type AccessAnswerRole, type AccessExplanation, type AccessQuestion } from '../../api/security';
import { nameOf } from '../../api/workflow';
import { companyName, useShell } from '../../shell/context';
import { EmployeePicker } from '../hr/employee-pickers';
import { useFormats, useProblemText } from './ops-parts';
import { IN_MEMORY, isTable, useFieldsOf, useNames } from './security-parts';
import { PersonPicker } from './users-parts';
import './users.css';

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const LEVELS = ['hidden', 'masked'];
const SCOPES = ['own', 'direct_team', 'subtree', 'org_units', 'branches', 'companies', 'all'];
const NO_FIELD = 'none';
const resourceOf = (permission: string) => permission.slice(0, Math.max(0, permission.lastIndexOf('.')));

export default function AccessCheckScreen() {
  const { t } = useText();
  useDocumentTitle(t('sec.check.title'));
  return (
    <div className="erp-page">
      <PageHeader title={t('sec.check.title')} description={t('sec.check.description')} />
      <AccessCheck />
    </div>
  );
}

/** `user`: the person is known already (the user record); otherwise the page asks for one. */
export function AccessCheck({ user }: { user?: { id: string; name: string } }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const { can, me } = useShell();
  const names = useNames();
  const [person, setPerson] = useState<Option | null>(user ? { id: user.id, label: user.name } : null);
  const [action, setAction] = useState<Option | null>(null);
  const [record, setRecord] = useState<Option | null>(null);
  const [recordId, setRecordId] = useState('');
  const [number, setNumber] = useState('');
  const [company, setCompany] = useState<string | null>(null);
  const [field, setField] = useState(NO_FIELD);
  const [asked, setAsked] = useState<{ question: AccessQuestion; person: string; action: string; record: string | null } | null>(null);
  const allowed = can('iam.access.explain');
  const catalogue = useQuery({ queryKey: ['iam', 'permission-catalog'], queryFn: access.catalog, staleTime: 300_000, enabled: allowed && can('iam.permissions.read') });
  const list = catalogue.data;
  const search = useCallback(async (text: string): Promise<Option[]> => {
    const words = text.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const all = (list ?? []).map((e) => ({ id: e.code, label: server(e.descriptionKey) ?? e.code, detail: e.code }));
    return all.filter((o) => words.every((w) => `${o.label} ${o.detail}`.toLowerCase().includes(w))).slice(0, 30);
  }, [list, server]);
  const resource = action ? resourceOf(action.id) : '';
  const table = isTable(resource) ? resource : null;
  const fields = useFieldsOf(table);
  const answer = useQuery({ queryKey: ['iam', 'access-explain', asked?.question], queryFn: ({ signal }) => (asked ? securityApi.explain(asked.question, signal) : Promise.reject(new Error('nothing asked'))), enabled: asked !== null, ...IN_MEMORY });
  if (!allowed) return <Banner tone="danger">{t('ops.denied')}</Banner>;
  // A record of people is found by name; an employee the asker cannot read by the number (G26, R-3926); any other kind is named by its id, as in the audit search.
  const people = resource === 'hrm.employments' || resource === 'hrm.persons';
  const picks = resource === 'iam.users' ? 'user' : people ? 'employee' : 'id';
  const numbered = people && record === null ? number.trim() : '';
  const companyId = company ?? me.companies[0]?.id;
  const typed = recordId.trim();
  const wrongId = picks === 'id' && typed !== '' && !UUID.test(typed);
  const choose = (o: Option | null) => { setAction(o); setRecord(null); setRecordId(''); setNumber(''); setField(NO_FIELD); };
  const ask = (event: FormEvent) => {
    event.preventDefault();
    if (!person || !action || wrongId) return;
    const id = table === null ? undefined : picks === 'id' ? typed || undefined : record?.id;
    setAsked({ question: { userId: person.id, permission: action.id, recordId: id, ...(numbered && companyId ? { companyId, recordNumber: numbered } : {}), field: table !== null && field !== NO_FIELD ? field : undefined }, person: person.label, action: action.label, record: id ? (record?.label ?? typed) : numbered || null });
    if (asked && asked.question.userId === person.id && asked.question.permission === action.id && asked.question.recordId === id && (asked.question.recordNumber ?? '') === numbered) void answer.refetch();
  };
  return (
    <div className="erp-stack">
      <form className="erp-filters" aria-label={t('sec.check.question')} onSubmit={ask}>
        {!user && <PersonPicker label={t('sec.check.person')} value={person} onChange={setPerson} isRequired />}
        {catalogue.isError || !can('iam.permissions.read')
          ? <TextField label={t('sec.check.action')} help={t('sec.check.action.code')} value={action?.id ?? ''} onChange={(v) => choose(v.trim() ? { id: v.trim(), label: v.trim() } : null)} isCode isRequired />
          : catalogue.isPending ? <Skeleton lines={1} />
            : <ComboBoxField label={t('sec.check.action')} help={action ? t('sec.chosen', { name: action.label }) : t('sec.check.action.help')} value={action} onChange={choose} search={search} isRequired />}
        {table !== null && (
          <>
            {picks === 'user' && <PersonPicker key={resource} label={t('sec.check.record', { list: names.table(table) })} help={t('sec.check.record.optional')} value={record} onChange={setRecord} />}
            {picks === 'employee' && can('hrm.employments.read') && <EmployeePicker key={resource} label={t('sec.check.record', { list: names.table(table) })} help={t('sec.check.record.optional')} mode={resource === 'hrm.persons' ? 'person' : 'employment'} value={record} onChange={setRecord} />}
            {people && record === null && <TextField label={t('sec.check.number')} help={t('sec.check.number.help')} value={number} onChange={setNumber} maxLength={64} isCode />}
            {people && record === null && number.trim() !== '' && me.companies.length > 1 && <SelectField label={t('sec.check.number.company')} value={companyId ?? null} onChange={setCompany} options={me.companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))} />}
            {picks === 'id' && <TextField label={t('sec.check.record', { list: names.table(table) })} help={t('sec.check.record.id')} value={recordId} onChange={setRecordId} isCode error={wrongId ? t('sec.check.record.invalid') : null} />}
            {fields.data && <SelectField label={t('sec.check.field')} value={field} onChange={setField} options={[{ id: NO_FIELD, label: t('sec.check.field.none') }, ...fields.data.map((f) => ({ id: f.field, label: names.field(table, f.field), detail: f.field }))]} />}
          </>
        )}
        <Button type="submit" variant="primary" isDisabled={!person || !action || wrongId}>{t('sec.check.ask')}</Button>
      </form>
      {asked === null ? <p className="erp-muted">{t('sec.check.start')}</p>
        : answer.isFetching ? <Skeleton lines={5} />
          : answer.isError ? <Refused error={answer.error} retry={() => { void answer.refetch(); }} />
            : answer.data && <Answer a={answer.data} person={asked.person} action={asked.action} record={asked.record} />}
    </div>
  );
}

function Refused({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const text = useProblemText();
  const problem = error instanceof ApiProblem ? error : null;
  if (problem?.status === 404) return <Banner tone="info" title={t('sec.check.nothing')}>{t('sec.check.nothing.body')}</Banner>;
  return <ErrorPanel message={problem?.status === 403 ? t('ops.denied') : text(error)} reference={problem?.reference ?? null} action={problem?.status === 403 ? undefined : <Button variant="primary" onPress={retry}>{t('common.retry')}</Button>} />;
}

function Answer({ a, person, action, record }: { a: AccessExplanation; person: string; action: string; record: string | null }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me } = useShell();
  const f = useFormats();
  const names = useNames();
  const { can } = useShell();
  const roles = useQuery({ queryKey: ['iam', 'roles', 'all'], queryFn: access.roles, staleTime: 30_000, enabled: can('iam.roles.read') });
  const roleName = (r: AccessAnswerRole) => { const found = roles.data?.find((x) => x.id === r.roleId); return found ? nameOf(found.nameI18n, locale) || r.roleCode : r.roleCode; };
  const company = (id: string | null) => { const c = id === null ? null : me.companies.find((x) => x.id === id); return id === null ? t('sec.check.allCompanies') : c ? companyName(c, locale) : t('sec.check.otherCompany'); };
  const via = (source: string) => (source.startsWith('group:') ? t('sec.check.viaGroup', { group: source.slice(6) }) : t('sec.check.direct'));
  // What the server would do: shown only, or changed as well when a role leaves the field open and holds the right to change the record (review S1.98 M2). Some records are changed by other functions only.
  const level = (l: string | null, changes: boolean | null) => (l === null ? '–' : l === 'editable' || l === 'read_only' ? t(changes ? 'sec.level.editable' : changes === null ? 'sec.level.depends' : 'sec.level.read_only') : LEVELS.includes(l) ? t(`sec.level.${l}` as MessageKey) : l);
  const yes = (v: boolean | null) => (v === null ? '–' : t(v ? 'sec.yes' : 'sec.no'));
  const values = { person, action, record: record ?? '' };
  const ofRecord = a.recordId !== null || !!a.recordNumber;
  return (
    <section className="erp-stack" aria-label={t('sec.check.answer')}>
      {!a.accountActive && <Banner tone="warning" title={t('sec.check.inactive')}>{t('sec.check.inactive.body')}</Banner>}
      <Banner tone={!a.accountActive ? 'info' : a.allowed ? 'success' : 'warning'} title={t(a.allowed ? 'sec.yes' : 'sec.no')}>
        {t(record ? (a.allowed ? 'sec.check.may.record' : 'sec.check.mayNot.record') : a.allowed ? 'sec.check.may' : 'sec.check.mayNot', values)}
        {a.allowed && !record && a.roles.some((r) => r.holdsPermission && r.scope !== 'all') && isTable(a.resource) && <> {t('sec.check.scopeNote')}</>}
        {a.unread && <> {t('sec.check.unread')}</>}
      </Banner>
      {a.field && <p>{t('sec.check.fieldAnswer', { field: names.field(a.resource, a.field), level: level(a.fieldLevel, a.changesField) })}{a.fieldClass && <> {t('sec.check.fieldClass', { kind: t(`sec.class.${a.fieldClass}` as MessageKey) })}</>}</p>}
      <h2 className="erp-h3">{t('sec.check.why')}</h2>
      {a.roles.length === 0 ? <p>{t('sec.check.noRoles')}</p> : (
        <table className="erp-table erp-table-stack" aria-label={t('sec.check.why')}>
          <thead><tr>
            <th scope="col">{t('sec.check.role')}</th><th scope="col">{t('sec.check.held')}</th><th scope="col">{t('sec.check.gives')}</th><th scope="col">{t('sec.check.scope')}</th>
            {ofRecord && <th scope="col">{t('sec.check.reaches')}</th>}{a.field && <th scope="col">{t('sec.check.field')}</th>}
          </tr></thead>
          <tbody>
            {a.roles.map((r, i) => (
              <tr key={`${r.roleId}:${r.source}:${r.companyId ?? ''}:${i}`}>
                <th scope="row"><bdi>{roleName(r)}</bdi></th>
                <td><bdi>{via(r.source)}</bdi>, <bdi>{company(r.companyId)}</bdi>, {r.validTo ? t('sec.check.until', { date: f.day(r.validTo) }) : t('sec.check.noEnd')}</td>
                <td><StatusChip status={r.holdsPermission ? 'approved' : 'inactive'} label={yes(r.holdsPermission)} /></td>
                <td>{r.scope === null ? t('sec.scope.none') : SCOPES.includes(r.scope) ? t(`sec.scope.${r.scope}` as MessageKey) : r.scope}</td>
                {ofRecord && <td>{yes(r.reachesRecord)}</td>}
                {a.field && <td>{level(r.fieldLevel, r.changesField)}{r.fieldRule && <div className="erp-small erp-muted">{t(r.fieldRule === 'default' ? 'sec.rule.default' : r.fieldRule.includes('class:') ? 'sec.rule.class' : 'sec.rule.field')}</div>}</td>}
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </section>
  );
}
