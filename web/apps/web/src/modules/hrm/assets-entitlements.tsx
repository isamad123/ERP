// What each kind of employee is entitled to of the items that are used up (slice S1.99; FR-HRM-AST-04, R-3046): the item, how many, how often. The tab records what somebody is due; handing it out is not recorded here
// and the tab says so. An entitlement set by mistake is taken back.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, EmptyState, ScrollRegion, SelectField, Skeleton, StatusChip, TextField, useToast } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem, lost } from '../../api/client';
import { assetsApi, type AssetType, type Entitlement } from '../../api/assets';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import { wholeNumber } from '../payroll/salary-model';
import { ASSETS_KEY, AssetDialog, AssetProblem, useAssetFormat } from './assets-parts';

const MONTHS = 120;
/** It was set since this page read it (R-3127): this was not saved; what stands there now is read and shown, and a second press saves over it knowingly. */
const meanwhile = (e: unknown) => e instanceof ApiProblem && e.status === 409 && e.key === 'errors.data.concurrency';
const keyOf = (company: string) => [...ASSETS_KEY, 'entitlements', company];
const whole = (typed: string, most: number): number | null => { const n = wholeNumber(typed); return n !== null && n <= most ? n : null; };

export default function Entitlements({ company, manage, types }: { company: string; manage: boolean; types: AssetType[] }) {
  const { t } = useText();
  const f = useAssetFormat();
  const { numbers } = useLocaleSettings();
  const { writable } = useShell();
  const toast = useToast();
  const [editing, setEditing] = useState<Entitlement | 'new' | null>(null);
  const [ending, setEnding] = useState<Entitlement | null>(null);
  const [adding, setAdding] = useState(false);
  const list = useQuery({ queryKey: keyOf(company), queryFn: ({ signal }) => assetsApi.entitlements(company, signal), retry: false, refetchOnMount: 'always' });
  const kinds = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000, retry: false });
  const items = types.filter((x) => x.kind === 'consumable');
  const usable = items.filter((x) => x.status === 'active');
  const itemOf = (id: string) => { const x = items.find((i) => i.id === id); return x ? f.name(x.name, x.code) : ''; };
  const kindOf = (code: string) => f.name(kinds.data?.employeeTypes.find((k) => k.code === code)?.name, code);
  const rows = (list.data ?? []).filter((e) => e.status === 'active');
  return (
    <section className="erp-stack" aria-label={t('ast.tab.entitlements')}>
      <p className="erp-muted">{t('ast.ent.help')}</p>
      {manage && (
        <div className="erp-row erp-wrap">
          <Button variant="primary" isDisabled={!writable || usable.length === 0 || !kinds.data} onPress={() => setEditing('new')}>{t('ast.ent.add')}</Button>
          <Button isDisabled={!writable} onPress={() => setAdding(true)}>{t('ast.ent.item.add')}</Button>
          {usable.length === 0 && <span className="erp-muted">{t('ast.ent.noItems')}</span>}
          {kinds.isError && <span className="erp-muted">{t('ast.ent.noKinds')}</span>}
        </div>)}
      {list.isPending && <Skeleton lines={3} />}
      {lost(list) && <AssetProblem error={list.error} retry={() => { void list.refetch(); }} />}
      {!lost(list) && list.data && (rows.length === 0 ? <EmptyState title={t('ast.ent.empty')} /> : (
        <ScrollRegion label={t('ast.tab.entitlements')}>
          <table className="erp-table erp-table-stack" aria-label={t('ast.tab.entitlements')}>
            <thead><tr><th scope="col">{t('ast.ent.who')}</th><th scope="col">{t('ast.ent.item')}</th><th scope="col">{t('ast.ent.quantity')}</th><th scope="col">{t('ast.ent.often')}</th>{manage && <th scope="col">{t('ast.actions')}</th>}</tr></thead>
            <tbody>{rows.map((e) => {
              const both = { who: kindOf(e.employeeType), item: itemOf(e.assetTypeId) };
              const active = usable.some((x) => x.id === e.assetTypeId);
              return (
                <tr key={e.id}>
                  <th scope="row"><bdi>{both.who}</bdi></th><td><bdi>{both.item}</bdi> {!active && <StatusChip status="inactive" label={t('ast.status.retired')} />}</td><td>{formatInteger(e.quantity, numbers)}</td><td>{t('ast.ent.every', { count: e.cycleMonths })}</td>
                  {manage && <td><span className="erp-row erp-wrap">
                    {active && <Button variant="quiet" isDisabled={!writable} aria-label={t('ast.ent.change.of', both)} onPress={() => setEditing(e)}>{t('ast.ent.change')}</Button>}
                    <Button variant="quiet" isDisabled={!writable} aria-label={t('ast.ent.end.of', both)} onPress={() => setEnding(e)}>{t('ast.ent.end')}</Button>
                  </span></td>}
                </tr>);
            })}</tbody>
          </table>
        </ScrollRegion>))}
      {editing && <SetDialog company={company} all={list.data ?? []} row={editing === 'new' ? null : editing} rows={rows} items={usable} kinds={(kinds.data?.employeeTypes ?? []).map((k) => ({ id: k.code, label: f.name(k.name, k.code) }))} names={{ itemOf, kindOf }} onClose={() => setEditing(null)} />}
      {ending && (
        <AssetDialog title={t('ast.ent.end.title')} action={t('ast.ent.end')} danger done={t('ast.ent.ended')} onClose={() => setEnding(null)} onRefused={(e) => { if (!meanwhile(e)) return null; setEnding(null); toast.error(t('ast.ent.meanwhile.end')); return ''; }}
          send={() => assetsApi.setEntitlement({ companyId: company, assetTypeId: ending.assetTypeId, employeeType: ending.employeeType, quantity: ending.quantity, cycleMonths: ending.cycleMonths, ended: true, rowVersion: ending.rowVersion })}>
          <p>{t('ast.ent.end.body', { who: kindOf(ending.employeeType), item: itemOf(ending.assetTypeId) })}</p>
        </AssetDialog>)}
      {adding && <ItemDialog company={company} onClose={() => setAdding(false)} />}
    </section>
  );
}

function SetDialog({ company, all, row, rows, items, kinds, names, onClose }: {
  company: string; all: Entitlement[]; row: Entitlement | null; rows: Entitlement[]; items: AssetType[]; kinds: { id: string; label: string }[]; names: { itemOf: (id: string) => string; kindOf: (code: string) => string }; onClose: () => void;
}) {
  const { t } = useText();
  const f = useAssetFormat();
  const [item, setItem] = useState(row?.assetTypeId ?? (items.length === 1 ? items[0]?.id ?? '' : ''));
  const [kind, setKind] = useState(row?.employeeType ?? '');
  const [quantity, setQuantity] = useState(row ? String(row.quantity) : '');
  const [months, setMonths] = useState(row ? String(row.cycleMonths) : '');
  const count = whole(quantity, 999_999);
  const cycle = whole(months, MONTHS);
  const [seen, setSeen] = useState<number | null>(row ? row.rowVersion : 0); // the version this person saw; null: another one stands there, and the list is read again
  const stands = all.find((r) => r.assetTypeId === item && r.employeeType === kind);
  const over = seen === null; // told once, the next press saves over what is shown
  const client = useQueryClient();
  /** Whether what is typed stands there as the list was read last: after a lost answer it was saved then, and nobody else did it (R-3131). */
  const isSaved = () => !!client.getQueryData<Entitlement[]>(keyOf(company))?.some((r) => r.assetTypeId === item && r.employeeType === kind && r.status === 'active' && r.quantity === count && r.cycleMonths === cycle);
  const same = row === null && !over ? rows.find((r) => r.assetTypeId === item && r.employeeType === kind) : undefined;
  return (
    <AssetDialog title={row ? t('ast.ent.change.of', { who: names.kindOf(row.employeeType), item: names.itemOf(row.assetTypeId) }) : t('ast.ent.add')} action={t('ast.save')} done={t('ast.ent.saved')} onClose={onClose} isSaved={isSaved} list={all}
      isDisabled={!item || !kind || count === null || cycle === null || !!same} send={() => assetsApi.setEntitlement({ companyId: company, assetTypeId: item, employeeType: kind, quantity: count ?? 0, cycleMonths: cycle ?? 0, rowVersion: seen ?? stands?.rowVersion ?? 0 })}
      onRefused={(e) => { if (!meanwhile(e)) return null; setSeen(null); return ''; }}>
      {over && <Banner tone="warning">{stands?.status === 'active' ? t('ast.ent.meanwhile', { quantity: stands.quantity, count: stands.cycleMonths }) : t('ast.ent.meanwhile.gone')}</Banner>}
      {row === null && <SelectField label={t('ast.ent.who')} isRequired value={kind || null} onChange={(k) => { setKind(k); setSeen(0); }} options={kinds} />}
      {row === null && <SelectField label={t('ast.ent.item')} isRequired value={item || null} onChange={(i) => { setItem(i); setSeen(0); }} options={items.map((x) => ({ id: x.id, label: f.name(x.name, x.code) }))} error={same ? t('ast.ent.same') : null} />}
      <TextField label={t('ast.ent.quantity')} isRequired inputMode="numeric" maxLength={6} value={quantity} onChange={setQuantity} error={quantity.trim() !== '' && count === null ? t('ast.ent.quantity.bad') : null} />
      <TextField label={t('ast.ent.months')} help={t('ast.ent.months.help')} isRequired inputMode="numeric" maxLength={3} value={months} onChange={setMonths} error={months.trim() !== '' && cycle === null ? t('ast.ent.months.bad') : null} />
    </AssetDialog>
  );
}

function ItemDialog({ company, onClose }: { company: string; onClose: () => void }) {
  const { t } = useText();
  const [en, setEn] = useState('');
  const [ur, setUr] = useState('');
  const [code, setCode] = useState('');
  return (
    <AssetDialog title={t('ast.ent.item.add')} action={t('ast.save')} done={t('ast.ent.item.added')} onClose={onClose} isDisabled={!en.trim() || !code.trim()}
      send={() => assetsApi.createType({ companyId: company, code: code.trim(), name: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, kind: 'consumable', requiresAck: false })}>
      <p>{t('ast.ent.item.help')}</p>
      <TextField label={t('ast.types.en')} isRequired maxLength={200} value={en} onChange={setEn} />
      <TextField label={t('ast.types.ur')} maxLength={200} value={ur} onChange={setUr} />
      <TextField label={t('ast.types.code')} help={t('ast.types.code.help')} isRequired isCode maxLength={60} value={code} onChange={setCode} />
    </AssetDialog>
  );
}
