// One company asset (slice S1.89 part b; FR-HRM-AST-01, -02) at `/assets/:id`, where the notice "an employee wants to give an item back" leads: what it is, who has it, every time it was given out and came back, and
// the steps that are possible now. Nothing here deducts anything from anybody (R-1561).
import { useCallback, useState } from 'react';
import { useParams } from 'react-router';
import { useQuery } from '@tanstack/react-query';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, ComboBoxField, EmptyState, Link, PageHeader, ScrollRegion, Skeleton, TextAreaField, type Option } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { assetsApi, type AssetRow, type IssueRow } from '../../api/assets';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import { personName } from '../hr/employee-pickers';
import { Attention, usePeople, useTypes } from './assets';
import { AssetFields, bodyOf, draftOf } from './assets-form';
import { ASSETS_KEY, ASSETS_PATH, AssetDialog, AssetProblem, AssetStatus, CONFIDENTIAL, ConditionField, DayField, useAssetFormat } from './assets-parts';

type Step = 'give' | 'back' | 'lost' | 'change' | 'retire';

export default function AssetItem() {
  const { id = '' } = useParams();
  const { t } = useText();
  const f = useAssetFormat();
  const { can, writable } = useShell();
  const [step, setStep] = useState<Step | null>(null);
  useDocumentTitle(t('ast.one'));
  const item = useQuery({ queryKey: [...ASSETS_KEY, 'one', id], queryFn: ({ signal }) => assetsApi.one(id, signal), ...CONFIDENTIAL });
  const a = item.data?.asset;
  const types = useTypes(a?.companyId ?? '');
  const who = usePeople((item.data?.history ?? []).map((i) => i.employmentId));
  if (!a || !item.data) {
    return (
      <div className="erp-page"><PageHeader title={t('ast.one')} actions={<Link href={ASSETS_PATH}>{t('ast.back')}</Link>} />
        {item.isError ? <AssetProblem error={item.error} retry={() => { void item.refetch(); }} /> : <Skeleton lines={6} />}</div>
    );
  }
  const type = types.data?.find((x) => x.id === a.assetTypeId);
  const out = item.data.history.find((i) => i.status === 'issued');
  const issue = can('hrm.assets.issue', a.companyId);
  const manage = can('hrm.assets.manage', a.companyId);
  const close = () => setStep(null);
  const steps: { id: Step; show: boolean; primary?: boolean }[] = [
    { id: 'give', show: issue && a.status === 'in_stock', primary: true }, { id: 'back', show: issue && !!out, primary: true }, { id: 'lost', show: issue && !!out },
    { id: 'change', show: manage && a.status !== 'retired' }, { id: 'retire', show: manage && a.status !== 'issued' && a.status !== 'retired' },
  ];
  return (
    <div className="erp-page">
      <PageHeader title={a.tag} description={f.name(type?.name, a.typeCode)} actions={<Link href={ASSETS_PATH}>{t('ast.back')}</Link>} />
      {out?.returnRequestedAt && <Banner tone="info" title={t('ast.asked', { day: f.on(out.returnRequestedAt) })}>{out.returnRequestNote && <bdi>{out.returnRequestNote}</bdi>}</Banner>}
      <dl className="erp-case-facts">
        <div><dt>{t('ast.status')}</dt><dd><AssetStatus status={a.status} /></dd></div>
        {out && <div><dt>{t('ast.holder')}</dt><dd><bdi>{who(out.employmentId, out.employeeNo)}</bdi> <Attention h={out} asks={type?.requiresAck ?? false} /></dd></div>}
        <div><dt>{t('ast.condition')}</dt><dd>{t(`ast.condition.${a.condition}` as MessageKey)}</dd></div>
        {a.description && <div><dt>{t('ast.what')}</dt><dd><bdi>{a.description}</bdi></dd></div>}
        {a.acquiredOn && <div><dt>{t('ast.acquired')}</dt><dd>{f.day(a.acquiredOn)}</dd></div>}
        {a.serial && <div><dt>{t('ast.serial')}</dt><dd><bdi>{a.serial}</bdi></dd></div>}
        {a.recoveryValue && <div><dt>{t('ast.value')}</dt><dd>{f.value(a.recoveryValue)}</dd></div>}
      </dl>
      <div className="erp-row">
        {steps.filter((s) => s.show).map((s) => <Button key={s.id} variant={s.primary ? 'primary' : 'secondary'} isDisabled={!writable} onPress={() => setStep(s.id)}>{t(`ast.do.${s.id}`)}</Button>)}
      </div>
      <section className="erp-stack" aria-labelledby="asset-history">
        <h2 id="asset-history">{t('ast.history')}</h2>
        {item.data.history.length === 0 ? <EmptyState title={t('ast.history.empty')} /> : (
          <ScrollRegion label={t('ast.history')}>
            <table className="erp-table erp-table-stack">
              <caption className="erp-visually-hidden">{t('ast.history')}</caption>
              <thead><tr><th scope="col">{t('ast.holder')}</th><th scope="col">{t('ast.given')}</th><th scope="col">{t('ast.confirmed')}</th><th scope="col">{t('ast.returned')}</th><th scope="col">{t('ast.status')}</th></tr></thead>
              <tbody>{item.data.history.map((i) => (
                <tr key={i.id}>
                  <th scope="row"><bdi>{who(i.employmentId, i.employeeNo)}</bdi></th>
                  <td>{f.day(i.issuedOn)} · {t(`ast.condition.${i.conditionOut}` as MessageKey)}{i.expectedReturnOn && <div className="erp-muted">{t('ast.due', { day: f.day(i.expectedReturnOn) })}</div>}</td>
                  <td>{i.acknowledgedAt ? f.on(i.acknowledgedAt) : t(type && !type.requiresAck ? 'ast.confirmed.notNeeded' : 'ast.confirmed.no')}</td>
                  <td>{i.returnedOn && <>{f.day(i.returnedOn)} · {t(`ast.condition.${i.conditionIn}` as MessageKey)}{i.returnNote && <div className="erp-muted"><bdi>{i.returnNote}</bdi></div>}</>}</td>
                  <td>{i.status === 'issued' ? t('ast.history.now') : <AssetStatus status={i.status} />}</td>
                </tr>))}</tbody>
            </table>
          </ScrollRegion>)}
      </section>
      {step === 'give' && <Give asset={a} asks={type?.requiresAck ?? false} onClose={close} />}
      {step === 'back' && out && <TakeBack issue={out} asset={a} onClose={close} />}
      {step === 'lost' && out && <AssetDialog title={t('ast.do.lost')} action={t('ast.do.lost')} danger done={t('ast.lost.done')} onClose={close} send={() => assetsApi.lost(out.id)}>
        <p>{t('ast.lost.body')}</p></AssetDialog>}
      {step === 'change' && <Change asset={a} restricted={can('hrm.assets.read_value', a.companyId)} onClose={close} />}
      {step === 'retire' && <AssetDialog title={t('ast.do.retire')} action={t('ast.do.retire')} danger done={t('ast.retire.done')} onClose={close} send={() => assetsApi.retire(a.id)}>
        <p>{t('ast.retire.body')}</p></AssetDialog>}
    </div>
  );
}

const PRESENT = ['active', 'on_notice'];

function Give({ asset, asks, onClose }: { asset: AssetRow; asks: boolean; onClose: () => void }) {
  const { t } = useText();
  const [to, setTo] = useState<Option | null>(null);
  const [due, setDue] = useState('');
  const [condition, setCondition] = useState(asset.condition);
  // Only people who work in the asset's company now: nobody else can be given one.
  const { companyId } = asset;
  const search = useCallback(async (text: string, signal: AbortSignal): Promise<Option[]> => {
    if (text.trim().length < 2) return [];
    const page = await employeesApi.list({ search: text.trim(), companyId, limit: 25 }, signal);
    return page.items.filter((r) => PRESENT.includes(r.status)).map((r) => ({ id: r.id, label: personName(r) || r.employeeNo, detail: r.employeeNo }));
  }, [companyId]);
  return (
    <AssetDialog title={t('ast.do.give')} action={t('ast.do.give')} done={t(asks ? 'ast.give.done.ack' : 'ast.give.done')} onClose={onClose} isDisabled={!to}
      send={() => assetsApi.issue(asset.id, { employmentId: to?.id ?? '', condition, ...(due ? { expectedReturnOn: due } : {}) })}>
      <ComboBoxField label={t('ast.give.to')} help={t('ast.give.to.help')} isRequired search={search} value={to} onChange={setTo} />
      <ConditionField label={t('ast.condition.out')} value={condition} onChange={setCondition} />
      <DayField label={t('ast.give.due')} help={t('ast.give.due.help')} value={due} onChange={setDue} />
      <p className="erp-muted">{t(asks ? 'ast.give.ack' : 'ast.give.noAck')}</p>
    </AssetDialog>
  );
}

function TakeBack({ issue, asset, onClose }: { issue: IssueRow; asset: AssetRow; onClose: () => void }) {
  const { t } = useText();
  const [condition, setCondition] = useState('');
  const [note, setNote] = useState('');
  return (
    <AssetDialog title={t('ast.do.back')} action={t('ast.do.back')} done={t('ast.back.done')} onClose={onClose} isDisabled={!condition}
      send={() => assetsApi.takeBack(issue.id, { condition, ...(note.trim() ? { note: note.trim() } : {}) })}>
      <p>{t('ast.back.was', { condition: t(`ast.condition.${issue.conditionOut}` as MessageKey), tag: asset.tag })}</p>
      <ConditionField label={t('ast.condition.in')} value={condition} onChange={setCondition} />
      <TextAreaField label={t('ast.note')} help={t('ast.note.help')} maxLength={500} value={note} onChange={setNote} />
    </AssetDialog>
  );
}

function Change({ asset, restricted, onClose }: { asset: AssetRow; restricted: boolean; onClose: () => void }) {
  const { t } = useText();
  const [before] = useState(() => draftOf(asset));
  const [draft, setDraft] = useState(before);
  const body = bodyOf(draft, before);
  return (
    <AssetDialog title={t('ast.do.change')} action={t('ast.save')} done={t('ast.saved')} onClose={onClose} isDisabled={!draft.valid || Object.keys(body).length === 0} send={() => assetsApi.update(asset.id, body)}>
      <AssetFields draft={draft} before={before} onChange={setDraft} restricted={restricted} />
    </AssetDialog>
  );
}
