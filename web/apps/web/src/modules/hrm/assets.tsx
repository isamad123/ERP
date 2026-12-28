// The register of company assets (slice S1.89 part b; FR-HRM-AST-01, -02): `/assets` lists what the company owns, who has it and what waits for somebody (not confirmed, asked to give back, late); a second tab holds
// the types. One asset is `/assets/:id` (assets-item.tsx). The serial number is on show only for a reader the server gives it to.
import { useState } from 'react';
import { Route, Routes, useNavigate } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Button, CheckboxField, EmptyState, Link, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, Tabs, TextField } from '@erp/ui';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { STATUSES, WAITING, assetsApi, type AssetType, type Holder } from '../../api/assets';
import { salaryApi } from '../../api/salary';
import { companyName, useShell } from '../../shell/context';
import AssetItem from './assets-item';
import Entitlements from './assets-entitlements';
import { AssetFields, emptyAsset, bodyOf } from './assets-form';
import { ASSETS_KEY, ASSETS_PATH, AssetDialog, AssetProblem, AssetStatus, CONFIDENTIAL, useAssetFormat } from './assets-parts';

const PAGE = 50;

export default function AssetsScreen() {
  return <Routes><Route index element={<Register />} /><Route path=":id" element={<AssetItem />} /></Routes>;
}

/** The items that are used up are types of the same register, so the tab waits for them. */
function EntitlementsTab({ company, manage }: { company: string; manage: boolean }) {
  const types = useTypes(company);
  if (types.isPending) return <Skeleton lines={3} />;
  if (types.data === undefined) return <AssetProblem error={types.error} retry={() => { void types.refetch(); }} />;
  return <Entitlements company={company} manage={manage} types={types.data} />;
}

/** The types of a company; a page of items needs their names. */
export function useTypes(companyId: string) {
  return useQuery({ queryKey: [...ASSETS_KEY, 'types', companyId], queryFn: ({ signal }) => assetsApi.types(companyId, signal), enabled: companyId !== '', retry: false });
}

/** The names behind employment ids, as far as this person may read them (the employee list applies its own rules). */
export function usePeople(ids: string[]) {
  const { can } = useShell();
  const wanted = [...new Set(ids)].sort().slice(0, 100);
  const people = useQuery({ queryKey: [...ASSETS_KEY, 'people', wanted], queryFn: async ({ signal }) => (await salaryApi.people(wanted, signal)).items, enabled: wanted.length > 0 && can('hrm.employments.read'), ...CONFIDENTIAL });
  return (id: string, no: string | null) => {
    const p = people.data?.find((x) => x.id === id)?.person;
    return [[p?.firstName, p?.middleName, p?.lastName].filter(Boolean).join(' '), no].filter(Boolean).join(' · ');
  };
}

function Register() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me, can, activeCompany } = useShell();
  useDocumentTitle(t('ast.title'));
  const companies = me.companies.filter((c) => can('hrm.assets.issue', c.id) || can('hrm.assets.manage', c.id));
  const [chosen, setChosen] = useState<string | null>(null);
  const company = chosen ?? companies.find((c) => c.id === activeCompany?.id)?.id ?? companies[0]?.id ?? '';
  const manage = company !== '' && can('hrm.assets.manage', company);
  if (company === '') return <div className="erp-page"><PageHeader title={t('ast.title')} /><EmptyState title={t('ast.denied')} /></div>;
  return (
    <div className="erp-page">
      <PageHeader title={t('ast.title')} description={t('ast.description')} />
      {companies.length > 1 && <SelectField label={t('ast.company')} options={companies.map((c) => ({ id: c.id, label: companyName(c, locale) }))} value={company} onChange={setChosen} />}
      <Tabs key={company} label={t('ast.title')} tabs={[
        { id: 'items', title: t('ast.tab.items'), content: <Items company={company} manage={manage} /> },
        { id: 'types', title: t('ast.tab.types'), content: <Types company={company} manage={manage} /> },
        { id: 'entitlements', title: t('ast.tab.entitlements'), content: <EntitlementsTab company={company} manage={manage} /> }, // S1.99
      ]} />
    </div>
  );
}

function Items({ company, manage }: { company: string; manage: boolean }) {
  const { t } = useText();
  const { numbers } = useLocaleSettings();
  const { can, writable } = useShell();
  const f = useAssetFormat();
  const navigate = useNavigate();
  const [status, setStatus] = useState('');
  const [typeId, setTypeId] = useState('');
  const [waiting, setWaiting] = useState('');
  const [typed, setTyped] = useState('');
  const [search, setSearch] = useState('');
  const [page, setPage] = useState(0);
  const [adding, setAdding] = useState(false);
  const types = useTypes(company);
  const list = useQuery({
    queryKey: [...ASSETS_KEY, 'list', company, status, typeId, waiting, search, page], ...CONFIDENTIAL,
    queryFn: ({ signal }) => assetsApi.list({ companyId: company, status, typeId, waiting, search, limit: PAGE, offset: page * PAGE }, signal),
  });
  const holders = new Map((list.data?.holders ?? []).map((h) => [h.assetId, h]));
  const who = usePeople([...holders.values()].map((h) => h.employmentId));
  const pick = (set: (v: string) => void) => (v: string) => { set(v === '-' ? '' : v); setPage(0); };
  const any = { id: '-', label: t('ast.all') };
  const kinds = (types.data ?? []).filter((x) => x.kind === 'asset');
  const typeOf = (id: string, code: string | null) => f.name(types.data?.find((x) => x.id === id)?.name, code);
  const serial = can('hrm.assets.read_value', company);
  const usable = kinds.filter((x) => x.status === 'active');
  const count = (n: number) => formatInteger(n, numbers);
  return (
    <section className="erp-stack" aria-label={t('ast.tab.items')}>
      <div className="erp-case-filters">
        <SelectField label={t('ast.status')} value={status || '-'} onChange={pick(setStatus)} options={[any, ...STATUSES.map((s) => ({ id: s, label: t(`ast.status.${s}` as MessageKey) }))]} />
        <SelectField label={t('ast.type')} value={typeId || '-'} onChange={pick(setTypeId)} options={[any, ...kinds.map((x) => ({ id: x.id, label: f.name(x.name, x.code) }))]} />
        <SelectField label={t('ast.waiting')} value={waiting || '-'} onChange={pick(setWaiting)} options={[any, ...WAITING.map((w) => ({ id: w, label: t(`ast.waiting.${w}` as MessageKey) }))]} />
        <form onSubmit={(e) => { e.preventDefault(); setSearch(typed.trim()); setPage(0); }}><TextField type="search" label={t('ast.search')} help={t('ast.search.help')} value={typed} onChange={setTyped} onBlur={() => { setSearch(typed.trim()); setPage(0); }} /></form>
      </div>
      {manage && <div className="erp-row"><Button variant="primary" isDisabled={!writable || usable.length === 0} onPress={() => setAdding(true)}>{t('ast.add')}</Button>
        {types.isSuccess && usable.length === 0 && <span className="erp-muted">{t('ast.add.noTypes')}</span>}</div>}
      {list.isPending && <Skeleton lines={5} />}
      {list.isError && <AssetProblem error={list.error} retry={() => { void list.refetch(); }} />}
      {list.data?.assets.length === 0 && <EmptyState title={t(status || typeId || waiting || search ? 'ast.empty.filter' : 'ast.empty')} />}
      {list.data && list.data.assets.length > 0 && (<>
        <ScrollRegion label={t('ast.list')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('ast.list')}</caption>
            <thead><tr><th scope="col">{t('ast.tag')}</th><th scope="col">{t('ast.type')}</th>{serial && <th scope="col">{t('ast.serial')}</th>}<th scope="col">{t('ast.condition')}</th><th scope="col">{t('ast.status')}</th><th scope="col">{t('ast.holder')}</th></tr></thead>
            <tbody>{list.data.assets.map((a) => {
              const h = holders.get(a.id);
              return (
                <tr key={a.id}>
                  <th scope="row"><Link href={`${ASSETS_PATH}/${a.id}`}><bdi>{a.tag}</bdi></Link>{a.description && <div className="erp-muted"><bdi>{a.description}</bdi></div>}</th>
                  <td>{typeOf(a.assetTypeId, a.typeCode)}</td>{serial && <td><bdi>{a.serial}</bdi></td>}<td>{t(`ast.condition.${a.condition}` as MessageKey)}</td><td><AssetStatus status={a.status} /></td>
                  <td>{h && <><bdi>{who(h.employmentId, h.employeeNo)}</bdi> <Attention h={h} asks={types.data?.find((x) => x.id === a.assetTypeId)?.requiresAck ?? false} /></>}</td>
                </tr>);
            })}</tbody>
          </table>
        </ScrollRegion>
        <div className="erp-row">
          <span className="erp-muted">{t('ast.count', { from: count(page * PAGE + 1), to: count(page * PAGE + list.data.assets.length), total: count(list.data.total) })}</span>
          {page > 0 && <Button variant="quiet" onPress={() => setPage(page - 1)}>{t('ast.previous')}</Button>}
          {(page + 1) * PAGE < list.data.total && <Button variant="quiet" onPress={() => setPage(page + 1)}>{t('ast.next')}</Button>}
        </div>
      </>)}
      {adding && <NewAsset company={company} types={usable} onClose={() => setAdding(false)} onDone={(id) => { void navigate(`${ASSETS_PATH}/${id}`); }} />}
    </section>
  );
}

/** What waits for somebody at an asset that is out: the return the person asked for first, then the missing confirmation; a late one says the day. */
export function Attention({ h, asks }: { h: Pick<Holder, 'returnRequestedAt' | 'acknowledgedAt' | 'expectedReturnOn'>; asks: boolean }) {
  const { t } = useText();
  const { timeZone } = useLocaleSettings();
  const f = useAssetFormat();
  const today = new Intl.DateTimeFormat('en-CA', { timeZone }).format(new Date());
  return (
    <span className="erp-row">
      {h.returnRequestedAt && <StatusChip status="pending" label={t('ast.waiting.return_asked')} />}
      {asks && !h.acknowledgedAt && <StatusChip status="on_hold" label={t('ast.waiting.unconfirmed')} />}
      {h.expectedReturnOn && h.expectedReturnOn < today && <StatusChip status="blocked" label={t('ast.late', { day: f.day(h.expectedReturnOn) })} />}
    </span>
  );
}

function NewAsset({ company, types, onClose, onDone }: { company: string; types: AssetType[]; onClose: () => void; onDone: (id: string) => void }) {
  const { t } = useText();
  const f = useAssetFormat();
  const [typeId, setTypeId] = useState(types.length === 1 ? types[0]?.id ?? '' : '');
  const [tag, setTag] = useState('');
  const [draft, setDraft] = useState(emptyAsset);
  return (
    <AssetDialog title={t('ast.add')} action={t('ast.save')} done={t('ast.added')} onClose={onClose} onDone={(a) => onDone(a.id)} isDisabled={!typeId || !tag.trim() || !draft.valid}
      send={() => assetsApi.create({ companyId: company, assetTypeId: typeId, tag: tag.trim(), ...bodyOf(draft) })}>
      <SelectField label={t('ast.type')} isRequired value={typeId || null} onChange={setTypeId} options={types.map((x) => ({ id: x.id, label: f.name(x.name, x.code) }))} />
      <TextField label={t('ast.tag')} help={t('ast.tag.help')} isRequired isCode maxLength={60} value={tag} onChange={setTag} />
      <AssetFields draft={draft} onChange={setDraft} restricted />
    </AssetDialog>
  );
}

function Types({ company, manage }: { company: string; manage: boolean }) {
  const { t } = useText();
  const f = useAssetFormat();
  const { writable } = useShell();
  const types = useTypes(company);
  const [adding, setAdding] = useState(false);
  const [ending, setEnding] = useState<AssetType | null>(null);
  const rows = (types.data ?? []).filter((x) => x.kind === 'asset');
  return (
    <section className="erp-stack" aria-label={t('ast.tab.types')}>
      <p className="erp-muted">{t('ast.types.help')}</p>
      {manage && <div className="erp-row"><Button variant="primary" isDisabled={!writable} onPress={() => setAdding(true)}>{t('ast.types.add')}</Button></div>}
      {types.isPending && <Skeleton lines={3} />}
      {types.isError && <AssetProblem error={types.error} retry={() => { void types.refetch(); }} />}
      {types.isSuccess && rows.length === 0 && <EmptyState title={t('ast.types.empty')} />}
      {rows.length > 0 && (
        <ScrollRegion label={t('ast.tab.types')}>
          <table className="erp-table erp-table-stack">
            <caption className="erp-visually-hidden">{t('ast.tab.types')}</caption>
            <thead><tr><th scope="col">{t('ast.types.name')}</th><th scope="col">{t('ast.types.code')}</th><th scope="col">{t('ast.types.ack')}</th><th scope="col">{t('ast.status')}</th>{manage && <th scope="col">{t('ast.actions')}</th>}</tr></thead>
            <tbody>{rows.map((x) => (
              <tr key={x.id}>
                <th scope="row">{f.name(x.name, x.code)}</th><td><bdi>{x.code}</bdi></td><td>{t(x.requiresAck ? 'ast.yes' : 'ast.no')}</td>
                <td><StatusChip status={x.status === 'active' ? 'active' : 'inactive'} label={t(x.status === 'active' ? 'ast.types.active' : 'ast.status.retired')} /></td>
                {manage && <td>{x.status === 'active' && <Button variant="quiet" isDisabled={!writable} aria-label={t('ast.types.retire.for', { name: f.name(x.name, x.code) })} onPress={() => setEnding(x)}>{t('ast.types.retire')}</Button>}</td>}
              </tr>))}</tbody>
          </table>
        </ScrollRegion>)}
      {adding && <NewType company={company} onClose={() => setAdding(false)} />}
      {ending && <AssetDialog title={t('ast.types.retire')} action={t('ast.types.retire')} danger done={t('ast.types.retired')} onClose={() => setEnding(null)} send={() => assetsApi.retireType(ending.id)}>
        <p>{t('ast.types.retire.body', { name: f.name(ending.name, ending.code) })}</p></AssetDialog>}
    </section>
  );
}

function NewType({ company, onClose }: { company: string; onClose: () => void }) {
  const { t } = useText();
  const [en, setEn] = useState('');
  const [ur, setUr] = useState('');
  const [code, setCode] = useState('');
  const [ack, setAck] = useState(true);
  return (
    <AssetDialog title={t('ast.types.add')} action={t('ast.save')} done={t('ast.types.added')} onClose={onClose} isDisabled={!en.trim() || !code.trim()}
      send={() => assetsApi.createType({ companyId: company, code: code.trim(), name: { en: en.trim(), ...(ur.trim() ? { ur: ur.trim() } : {}) }, kind: 'asset', requiresAck: ack })}>
      <TextField label={t('ast.types.en')} isRequired maxLength={200} value={en} onChange={setEn} />
      <TextField label={t('ast.types.ur')} maxLength={200} value={ur} onChange={setUr} />
      <TextField label={t('ast.types.code')} help={t('ast.types.code.help')} isRequired isCode maxLength={60} value={code} onChange={setCode} />
      <CheckboxField label={t('ast.types.ack.ask')} help={t('ast.types.ack.help')} isSelected={ack} onChange={setAck} />
    </AssetDialog>
  );
}
