// The sections of an employee's profile that are lists of rows (slice S1.21a Build items 4 and 5; FR-HRM-EMP-01, -05, -06): contacts, addresses, family and emergency contacts, qualifications, identifiers,
// and statutory registrations. One panel draws them from a small description (fields, columns, endpoints), so every section edits through its own S1.20 endpoint and shows the server's error next to the
// field. Masked values (identifiers, registration numbers) are shown by their last four characters; "Show" (with the permission) asks the server for the full value once, which logs the view, and it is
// hidden again when the person leaves the tab.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, TextField, useToast, type Option } from '@erp/ui';
import { formatDate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi, type Named, type Section } from '../../api/employees';
import { useShell } from '../../shell/context';
import { IsoDateField, nameOf } from './employee-pickers';
import { useRefusal } from './employees-common';
import './employees-messages';

const NOT_SET = '__none';

type Row = Record<string, unknown> & { id: string; rowVersion: number };
export interface FieldDef {
  name: string;
  type: 'text' | 'date' | 'choice' | 'bool';
  required?: boolean;
  choices?: readonly string[];
  /** The choices of a choice field made by the page (contribution schemes). */
  options?: Option[];
  /** Choices from the server's catalogue instead of a fixed list. */
  catalogue?: 'relations' | 'identifierKinds' | 'maritalStatuses';
  /** Only when adding (an identifier's value is not changed by typing over a mask). */
  addOnly?: boolean;
  /** A detail the server can empty (gap part G3, B16): emptying a filled one is sent as `clear`. */
  clearable?: boolean;
  maxLength?: number;
}
export interface SectionDef {
  id: string;
  title: MessageKey;
  fields: FieldDef[];
  columns: string[];
  /** Permission prefix of the section's table, e.g. `hrm.person_contacts`. */
  permission: string;
  load: () => Promise<{ items: unknown[] }>;
  add: (body: Record<string, unknown>) => Promise<unknown>;
  change: (row: Row, body: Record<string, unknown>) => Promise<unknown>;
  remove: (row: Row) => Promise<unknown>;
  /** The field holding a masked value and the call that reveals it (permission `<prefix>.reveal`). */
  masked?: { field: string; display: (row: Row) => string; reveal: (row: Row) => Promise<string | null> };
  /** The first column of a row names it in the dialogs and in the aria labels of its buttons. */
  rowName: (row: Row) => string;
  /** One row that is changed but never added or deleted (the person's own details). */
  single?: boolean;
}

/** A value the server masked for the reader's role (field security: "****" and at most the last four characters). */
const isMasked = (value: unknown): value is string => typeof value === 'string' && value.startsWith('****');
const dotted = (obj: Record<string, unknown>, path: string): unknown => path.split('.').reduce<unknown>((o, k) => (o && typeof o === 'object' ? (o as Record<string, unknown>)[k] : undefined), obj);
const setDotted = (target: Record<string, unknown>, path: string, value: unknown) => {
  const parts = path.split('.');
  let cursor = target;
  parts.slice(0, -1).forEach((p) => { cursor = (cursor[p] ??= {}) as Record<string, unknown>; });
  cursor[parts[parts.length - 1] ?? path] = value;
};

export function SectionPanel({ def, ownerKey, canWrite }: { def: SectionDef; ownerKey: string; canWrite: boolean }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const refusal = useRefusal();
  const toast = useToast();
  const queryClient = useQueryClient();
  const [editing, setEditing] = useState<Row | 'new' | null>(null);
  const [removing, setRemoving] = useState<Row | null>(null);
  const [revealed, setRevealed] = useState<Record<string, string>>({});
  const key = ['hrm', 'section', def.id, ownerKey];
  const rows = useQuery({ queryKey: key, queryFn: async () => (await def.load()).items as Row[] });
  const catalogue = useQuery({ queryKey: ['hrm', 'person-catalogue'], queryFn: ({ signal }) => employeesApi.personCatalogue(signal), staleTime: 300_000 });
  const reveal = useMutation({
    mutationFn: async (row: Row) => ({ id: row.id, value: (await def.masked?.reveal(row)) ?? '' }),
    onSuccess: ({ id, value }) => setRevealed((r) => ({ ...r, [id]: value })),
    onError: (e) => toast.error(refusal(e)),
  });
  const remove = useMutation({
    mutationFn: (row: Row) => def.remove(row),
    onSuccess: async () => { toast.success(t('emp.section.removed')); setRemoving(null); await queryClient.invalidateQueries({ queryKey: key }); },
    onError: (e) => { toast.error(refusal(e)); setRemoving(null); },
  });
  const catalogueItems = (c: FieldDef['catalogue']): Named[] => (c === 'relations' ? catalogue.data?.relations : c === 'maritalStatuses' ? catalogue.data?.maritalStatuses : catalogue.data?.identifierKinds) ?? [];
  const show = (row: Row, column: string): React.ReactNode => {
    const value = dotted(row, column);
    const field = def.fields.find((f) => f.name === column);
    if (def.masked && column === def.masked.field) {
      const full = revealed[row.id];
      return (
        <span className="erp-row">
          <bdi>{full ?? (value ? def.masked.display(row) : '')}</bdi>
          {can(`${def.permission}.reveal`) && (full === undefined
            ? <Button variant="quiet" isPending={reveal.isPending && reveal.variables?.id === row.id} onPress={() => reveal.mutate(row)}>{t('emp.section.show', { name: def.rowName(row) })}</Button>
            : <Button variant="quiet" onPress={() => setRevealed((r) => Object.fromEntries(Object.entries(r).filter(([k]) => k !== row.id)))}>{t('emp.section.hide', { name: def.rowName(row) })}</Button>)}
        </span>
      );
    }
    // A value the role sees masked (R-534: the server sends "****" and the last four characters) is shown as it came, never read as a date or a choice; a masked
    // object (an address) arrives as one masked text in place of its parts.
    const root = column.includes('.') ? row[column.slice(0, column.indexOf('.'))] : undefined;
    if (isMasked(value) || (value === undefined && isMasked(root))) return <bdi dir="ltr">{String(isMasked(value) ? value : root)}</bdi>;
    if (typeof value === 'boolean') return value ? t('emp.yes') : t('emp.no');
    if (value === null || value === undefined || value === '') return '';
    if (field?.type === 'date') return <bdi>{formatDate(`${String(value)}T12:00:00Z`, lang, timeZone, numbers)}</bdi>;
    if (field?.type === 'choice' && field.catalogue) return nameOf(catalogueItems(field.catalogue).find((c) => c.code === value)?.name, lang, String(value));
    if (field?.options) return <bdi>{field.options.find((o) => o.id === value)?.label ?? String(value)}</bdi>;
    if (field?.type === 'choice') return t(`emp.choice.${String(value)}` as MessageKey);
    return <bdi>{String(value)}</bdi>;
  };
  const columnLabel = (c: string) => t(`emp.field.${c.replace('.', '_')}` as MessageKey);
  return (
    <div className="erp-stack">
      <div className="erp-row erp-wrap">
        <h2 className="erp-emp-h3">{t(def.title)}</h2>
        {canWrite && !def.single && <Button variant="secondary" isDisabled={!writable} onPress={() => setEditing('new')}>{t('emp.section.add')}</Button>}
      </div>
      {rows.isPending && <Skeleton />}
      {rows.isError && (rows.error instanceof ApiProblem && rows.error.status === 403 ? <EmptyState title={t('emp.section.denied')} /> : <ErrorPanel title={t('emp.error.load')} message={refusal(rows.error)} />)}
      {rows.isSuccess && (rows.data.length === 0 ? <EmptyState title={t('emp.section.empty')} /> : (
        <ScrollRegion label={t(def.title)}>
          <table className="erp-table erp-emp-table" aria-label={t(def.title)}>
            <thead><tr>{def.columns.map((c) => <th key={c} scope="col">{columnLabel(c)}</th>)}{canWrite && <th scope="col"><span className="erp-visually-hidden">{t('emp.col.actions')}</span></th>}</tr></thead>
            <tbody>
              {rows.data.map((row) => (
                <tr key={row.id}>
                  {def.columns.map((c) => <td key={c}>{show(row, c)}</td>)}
                  {canWrite && (
                    <td className="erp-row">
                      <Button variant="quiet" isDisabled={!writable} aria-label={t('emp.section.edit', { name: def.rowName(row) })} onPress={() => setEditing(row)}>{t('emp.section.change')}</Button>
                      {!def.single && <Button variant="quiet" isDisabled={!writable} aria-label={t('emp.section.remove', { name: def.rowName(row) })} onPress={() => setRemoving(row)}>{t('emp.section.delete')}</Button>}
                    </td>
                  )}
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
      {editing && <RowDialog def={def} row={editing === 'new' ? null : editing} catalogues={catalogueItems} onClose={() => setEditing(null)} onSaved={async () => { setEditing(null); await queryClient.invalidateQueries({ queryKey: key }); }} />}
      {removing && (
        <Dialog title={t('emp.section.delete.title', { name: def.rowName(removing) })} isOpen onOpenChange={(open) => { if (!open) setRemoving(null); }}
          actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="danger" isPending={remove.isPending} onPress={() => remove.mutate(removing)}>{t('emp.section.delete')}</Button></>)}>
          <p>{t('emp.section.delete.body')}</p>
        </Dialog>
      )}
    </div>
  );
}

function RowDialog({ def, row, catalogues, onClose, onSaved }: { def: SectionDef; row: Row | null; catalogues: (c: FieldDef['catalogue']) => Named[]; onClose: () => void; onSaved: () => Promise<void> }) {
  const { t, server } = useText();
  const { locale } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const fields = def.fields.filter((f) => row === null || !f.addOnly);
  const [values, setValues] = useState<Record<string, unknown>>(() => Object.fromEntries(fields.map((f) => [f.name, row ? dotted(row, f.name) ?? (f.type === 'bool' ? false : '') : f.type === 'bool' ? false : ''])));
  const [problem, setProblem] = useState<ApiProblem | null>(null);
  const [own, setOwn] = useState<Record<string, boolean>>({});
  const save = useMutation({
    mutationFn: () => {
      const body: Record<string, unknown> = row ? { rowVersion: row.rowVersion } : {};
      const emptied: string[] = [];
      for (const f of fields) {
        const v = values[f.name];
        if (v === '' || v === undefined || (v === null)) {
          const before = row ? dotted(row, f.name) : undefined;
          if (f.clearable && before !== undefined && before !== null && before !== '') emptied.push(f.name);
          continue;
        }
        setDotted(body, f.name, v);
      }
      if (emptied.length > 0) body.clear = emptied;
      return row ? def.change(row, body) : def.add(body);
    },
    onSuccess: onSaved,
    onError: (e) => setProblem(e instanceof ApiProblem ? e : null),
  });
  const submit = () => {
    const missing = Object.fromEntries(fields.filter((f) => f.required && (values[f.name] === '' || values[f.name] === undefined)).map((f) => [f.name, true]));
    setOwn(missing);
    if (Object.keys(missing).length === 0) { setProblem(null); save.mutate(); }
  };
  const err = (f: FieldDef): string | null => {
    if (own[f.name]) return t('emp.error.required');
    const key = problem ? Object.keys(problem.fieldErrors).find((k) => k.replace(/\[\d+\]/g, '').split('.').pop() === f.name.split('.').pop()) : undefined;
    const first = key ? problem?.fieldErrors[key]?.[0] : undefined;
    return first ? server(first) ?? first : null;
  };
  const general = problem && Object.keys(problem.fieldErrors).length === 0 ? (server(problem.key) ?? t('emp.error.generic')) : null;
  const label = (f: FieldDef) => t(`emp.field.${f.name.replace('.', '_')}` as MessageKey);
  return (
    <Dialog title={t(row ? 'emp.section.edit.title' : 'emp.section.add.title', { section: t(def.title) })} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('emp.dialog.cancel')}</Button><Button variant="primary" isPending={save.isPending} onPress={submit}>{t('emp.section.save')}</Button></>)}>
      {general && <Banner tone="danger" title={general}>{null}</Banner>}
      <div className="erp-stack">
        {fields.map((f) => {
          const value = values[f.name];
          const set = (v: unknown) => setValues((s) => ({ ...s, [f.name]: v }));
          if (f.type === 'bool') return <CheckboxField key={f.name} label={label(f)} isSelected={value === true} onChange={set} />;
          if (f.type === 'date') return <IsoDateField key={f.name} label={label(f)} value={String(value ?? '')} onChange={set} error={err(f)} {...(f.required ? { isRequired: true } : {})} />;
          if (f.type === 'choice') {
            const options = f.options ?? (f.catalogue ? catalogues(f.catalogue).map((c) => ({ id: c.code, label: nameOf(c.name, lang, c.code) })) : (f.choices ?? []).map((c) => ({ id: c, label: t(`emp.choice.${c}` as MessageKey) })));
            const offered = f.clearable ? [{ id: NOT_SET, label: t('emp.choice.notSet') }, ...options] : options;
            return <SelectField key={f.name} label={label(f)} options={offered} value={f.clearable && !value ? NOT_SET : String(value ?? '')} onChange={(v) => set(v === NOT_SET ? '' : v)} error={err(f)} {...(f.required ? { isRequired: true } : {})} />;
          }
          return <TextField key={f.name} label={label(f)} value={String(value ?? '')} onChange={set} error={err(f)} {...(f.required ? { isRequired: true } : {})} {...(f.addOnly ? { isCode: true, autoComplete: 'off' } : {})} {...(f.maxLength ? { maxLength: f.maxLength } : {})} />;
        })}
      </div>
    </Dialog>
  );
}

/** The five person sections and the registrations, as descriptions for the panel. */
export function personSections(personId: string): Record<'contacts' | 'addresses' | 'relations' | 'qualifications' | 'identifiers', SectionDef> {
  const person = (section: Section) => ({
    add: (b: Record<string, unknown>) => employeesApi.addRow(personId, section, b),
    change: (r: Row, b: Record<string, unknown>) => employeesApi.changeRow(personId, section, r.id, b),
    remove: (r: Row) => employeesApi.removeRow(personId, section, r.id, r.rowVersion),
  });
  const text = (r: Row, f: string) => String(r[f] ?? '');
  return {
    contacts: { id: 'contacts', title: 'emp.tab.contacts', permission: 'hrm.person_contacts', columns: ['kind', 'value', 'isPrimary'], rowName: (r) => text(r, 'value'), load: () => employeesApi.contacts(personId), ...person('contacts'),
      fields: [{ name: 'kind', type: 'choice', required: true, choices: ['mobile', 'phone', 'phone_work', 'email_personal', 'email_work', 'other'] }, { name: 'value', type: 'text', required: true }, { name: 'isPrimary', type: 'bool' }] },
    addresses: { id: 'addresses', title: 'emp.tab.addresses', permission: 'hrm.person_addresses', columns: ['kind', 'address.line1', 'address.city', 'validFrom'], rowName: (r) => text(r, 'kind'), load: () => employeesApi.addresses(personId), ...person('addresses'),
      fields: [{ name: 'kind', type: 'choice', required: true, choices: ['permanent', 'current', 'mailing'] }, { name: 'address.line1', type: 'text', required: true }, { name: 'address.city', type: 'text' }, { name: 'validFrom', type: 'date' }] },
    relations: { id: 'relations', title: 'emp.tab.family', permission: 'hrm.person_relations', columns: ['relation', 'fullName', 'phone', 'isDependent', 'isEmergencyContact'], rowName: (r) => text(r, 'fullName'), load: () => employeesApi.relations(personId), ...person('relations'),
      fields: [{ name: 'relation', type: 'choice', catalogue: 'relations', required: true }, { name: 'fullName', type: 'text', required: true }, { name: 'dateOfBirth', type: 'date' }, { name: 'phone', type: 'text' }, { name: 'isDependent', type: 'bool' }, { name: 'isEmergencyContact', type: 'bool' }] },
    qualifications: { id: 'qualifications', title: 'emp.tab.qualifications', permission: 'hrm.person_qualifications', columns: ['kind', 'title', 'institution', 'endDate', 'expiryDate'], rowName: (r) => text(r, 'title'), load: () => employeesApi.qualifications(personId), ...person('qualifications'),
      fields: [{ name: 'kind', type: 'choice', required: true, choices: ['education', 'experience', 'language', 'certification'] }, { name: 'title', type: 'text', required: true }, { name: 'institution', type: 'text' }, { name: 'startDate', type: 'date' }, { name: 'endDate', type: 'date' }, { name: 'expiryDate', type: 'date' }, { name: 'gradeOrLevel', type: 'text' }] },
    identifiers: { id: 'identifiers', title: 'emp.tab.identifiers', permission: 'hrm.person_identifiers', columns: ['kind', 'valueLast4', 'expiryDate'], rowName: (r) => text(r, 'kind'), load: () => employeesApi.identifiers(personId), ...person('identifiers'),
      masked: { field: 'valueLast4', display: (r) => `*****${String(r.valueLast4 ?? '')}`, reveal: async (r) => (await employeesApi.revealIdentifier(personId, r.id)).value },
      fields: [{ name: 'kind', type: 'choice', catalogue: 'identifierKinds', required: true, addOnly: true }, { name: 'countryCode', type: 'text', required: true, addOnly: true }, { name: 'value', type: 'text', required: true, addOnly: true }, { name: 'issueDate', type: 'date' }, { name: 'expiryDate', type: 'date' }] },
  };
}

export function registrationSection(employmentId: string, schemes: Option[] = []): SectionDef {
  const text = (r: Row, f: string) => String(r[f] ?? '');
  return {
    id: 'statutory', title: 'emp.tab.statutory', permission: 'hrm.employment_statutory_registrations', columns: ['scheme', 'registrationNo', 'isApplicable', 'validFrom'], rowName: (r) => text(r, 'scheme'),
    load: () => employeesApi.statutory(employmentId),
    add: (b) => employeesApi.addStatutory(employmentId, b), change: (r, b) => employeesApi.changeStatutory(r.id, b), remove: (r) => employeesApi.removeStatutory(r.id, r.rowVersion),
    masked: { field: 'registrationNo', display: (r) => String(r.registrationNo ?? ''), reveal: async (r) => (await employeesApi.revealStatutory(r.id)).registrationNo },
    // Gap part G2 (FR-HRM-PAY-20): the scheme is chosen from the company's contribution schemes where the person may read policies; else it is typed, as before.
    fields: [{ name: 'scheme', type: schemes.length > 0 ? 'choice' : 'text', ...(schemes.length > 0 ? { options: schemes } : {}), required: true, addOnly: true }, { name: 'isApplicable', type: 'bool' }, { name: 'exemptionReason', type: 'text' }, { name: 'registrationNo', type: 'text', addOnly: true }, { name: 'validFrom', type: 'date' }],
  };
}

/** The person's own details: one row, changed but never added or deleted. */
export function personalSection(personId: string): SectionDef {
  return {
    id: 'personal', title: 'emp.tab.personal', permission: 'hrm.persons', single: true, rowName: (r) => String(r.firstName ?? ''),
    columns: ['firstName', 'middleName', 'lastName', 'nameLocal', 'fatherOrSpouseName', 'gender', 'dateOfBirth', 'maritalStatus', 'nationalityCode'],
    load: async () => ({ items: [await employeesApi.person(personId)] }),
    add: () => Promise.reject(new Error('not offered')), remove: () => Promise.reject(new Error('not offered')),
    change: (_row, body) => employeesApi.updatePerson(personId, body),
    fields: [{ name: 'firstName', type: 'text', required: true }, { name: 'middleName', type: 'text', clearable: true }, { name: 'lastName', type: 'text', clearable: true }, { name: 'nameLocal', type: 'text', clearable: true }, { name: 'fatherOrSpouseName', type: 'text', clearable: true },
      { name: 'gender', type: 'choice', choices: ['male', 'female', 'other', 'unspecified'] }, { name: 'dateOfBirth', type: 'date', clearable: true }, { name: 'maritalStatus', type: 'choice', catalogue: 'maritalStatuses', clearable: true }, { name: 'nationalityCode', type: 'text', clearable: true, maxLength: 2 }],
  };
}
