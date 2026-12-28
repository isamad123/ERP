// The offer, hire and talent-pool screens of staff (slice S1.66c; FR-HRM-REC-10 to -12, BR-12, FR-XM-32): offers with their lines, the approval, sending on the secure link, a new
// version, the company's countersignature, the hire of an accepted offer, talent pools with their search, and erasing a candidate on request. The server decides every rule; these
// screens send and show, and show a refusal in the server's words. Amounts appear only for those who may read them.
import { useState } from 'react';
import { parseDate } from '@internationalized/date';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, DateField, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { offersApi, type HireOut, type Offer, type OfferRow, type OfferStatus, type OfferWrite } from '../../api/recruitment-offers';
import { recruitmentApi } from '../../api/recruitment';
import { useShell } from '../../shell/context';
import { linked } from '../../shell/linked';
import './recruitment-messages';
import './recruitment-offers-messages';

const KEY = ['hrm', 'recruitment', 'offers'];
const EMPLOYEE_TYPES = ['permanent', 'contract', 'probation', 'intern', 'daily_wage', 'consultant', 'part_time'];

import { AddPoolMember } from './recruitment-changes';

function useRefusal() {
  const { t, server } = useText();
  return (e: unknown): string => (e instanceof ApiProblem ? server(e.key) ?? t('off.err.other') : t('off.err.other'));
}

function useDay() {
  const { locale, timeZone, numbers } = useLocaleSettings();
  return (value: string | null | undefined) => (value ? formatDate(value, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
}

function Loading() {
  const { t } = useText();
  return <><Skeleton lines={4} /><span className="erp-visually-hidden" role="status">{t('off.loading')}</span></>;
}

function Failed({ error, retry }: { error: unknown; retry: () => void }) {
  const { t } = useText();
  const denied = error instanceof ApiProblem && error.status === 403;
  return <ErrorPanel message={denied ? t('off.denied') : t('off.error')} reference={error instanceof ApiProblem ? error.reference : null} action={denied ? undefined : <Button onPress={retry}>{t('off.retry')}</Button>} />;
}

const tone = (s: OfferStatus) => (s === 'accepted' || s === 'approved' || s === 'sent' ? 'approved' : s === 'rejected' || s === 'declined' || s === 'withdrawn' || s === 'expired' ? 'rejected' : s === 'pending' ? 'pending' : s === 'draft' ? 'draft' : 'inactive');

// ------------------------------------------------------------------ offers

export function OffersTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const day = useDay();
  const list = useQuery({ queryKey: [...KEY, 'list', companyId], queryFn: ({ signal }) => offersApi.list(null, signal) });
  const [open, setOpen] = useState(() => linked('offer'));
  const [making, setMaking] = useState(false);
  if (list.isPending) return <Loading />;
  if (list.isError) return <Failed error={list.error} retry={() => { void list.refetch(); }} />;
  return (
    <div className="erp-stack">
      {writable && can('hrm.offers.manage', companyId) && <div><Button variant="primary" onPress={() => setMaking(true)}>{t('off.new')}</Button></div>}
      {list.data.items.length === 0 ? <EmptyState title={t('off.empty')} /> : (
        <ScrollRegion label={t('off.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('off.table')}</caption>
            <thead><tr><th scope="col">{t('off.candidate')}</th><th scope="col">{t('off.role')}</th><th scope="col">{t('off.version')}</th><th scope="col">{t('off.start')}</th><th scope="col">{t('off.until')}</th><th scope="col">{t('off.status')}</th><th scope="col"><span className="erp-visually-hidden">{t('off.actions')}</span></th></tr></thead>
            <tbody>
              {list.data.items.map((o: OfferRow) => (
                <tr key={o.id}>
                  <td>{o.candidateName}</td><td>{o.jobTitle}</td><td>{o.version}</td><td>{day(o.startDate)}</td><td>{day(o.expiresAt)}</td>
                  <td><StatusChip status={tone(o.status)} label={t(`off.status.${o.status}` as 'off.status.draft')} /></td>
                  <td><Button variant="quiet" onPress={() => setOpen(o.id)}>{t('off.open')}</Button></td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {making && <OfferForm companyId={companyId} offerId={null} onClose={() => setMaking(false)} onSaved={(id) => { setMaking(false); setOpen(id); }} />}
      {open && <OfferDialog id={open} companyId={companyId} onClose={() => setOpen(null)} />}
    </div>
  );
}

interface LineDraft { componentCode: string; amount: string; currencyCode: string }

function OfferForm({ companyId, offerId, onClose, onSaved }: { companyId: string; offerId: string | null; onClose: () => void; onSaved: (id: string) => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const existing = useQuery({ queryKey: [...KEY, 'one', offerId], queryFn: ({ signal }) => offersApi.get(offerId ?? '', signal), enabled: offerId !== null });
  const apps = useQuery({ queryKey: [...KEY, 'applications', companyId], queryFn: ({ signal }) => recruitmentApi.applications(companyId, false, signal), enabled: offerId === null });
  const [application, setApplication] = useState<string | null>(null);
  const [title, setTitle] = useState<string | null>(null);
  const [start, setStart] = useState<string | null>(null);
  const [until, setUntil] = useState<string | null>(null);
  const [template, setTemplate] = useState<string | null>(null);
  const [lines, setLines] = useState<LineDraft[] | null>(null);
  const o = existing.data;
  const shownTitle = title ?? o?.jobTitle ?? '';
  const shownStart = start ?? o?.startDate ?? null;
  const shownUntil = until ?? (o ? o.expiresAt.slice(0, 10) : null);
  const shownLines: LineDraft[] = lines ?? (o?.lines.map((l) => ({ componentCode: l.componentCode, amount: l.amount ?? '', currencyCode: l.currencyCode })) ?? [{ componentCode: '', amount: '', currencyCode: '' }]);
  const save = useMutation({
    mutationFn: () => {
      const body: OfferWrite = {
        ...(offerId ? {} : { applicationId: application ?? '' }), jobTitle: shownTitle, startDate: shownStart ?? '', expiresAt: `${shownUntil ?? ''}T23:59:59Z`, language: 'en', termsTemplateCode: template ?? o?.termsTemplateCode ?? 'standard',
        lines: shownLines.filter((l) => l.componentCode.trim()).map((l) => ({ componentCode: l.componentCode.trim(), amount: Number(l.amount), currencyCode: l.currencyCode.trim().toUpperCase() })),
        ...(o ? { rowVersion: o.rowVersion } : {}),
      };
      return offerId ? offersApi.update(offerId, body) : offersApi.create(body);
    },
    onSuccess: async (saved) => { await queryClient.invalidateQueries({ queryKey: KEY }); onSaved(saved.id); },
  });
  const setLine = (i: number, patch: Partial<LineDraft>) => setLines(shownLines.map((l, n) => (n === i ? { ...l, ...patch } : l)));
  return (
    <Dialog title={offerId ? t('off.edit') : t('off.new')} isOpen onOpenChange={(v) => { if (!v) onClose(); }} drawer>
      <div className="erp-stack">
        {offerId === null && (
          <SelectField label={t('off.application')} options={(apps.data?.items ?? []).filter((a) => a.status === 'active').map((a) => ({ id: a.id, label: `${a.candidate ? `${a.candidate.firstName ?? ''} ${a.candidate.lastName ?? ''}`.trim() : t('off.candidate')} · ${a.postingTitle}` }))} value={application} onChange={setApplication} />
        )}
        <TextField label={t('off.role')} value={shownTitle} onChange={setTitle} maxLength={200} />
        <DateField label={t('off.start')} value={shownStart ? parseDate(shownStart) : null} onChange={(v) => setStart(v ? v.toString() : null)} />
        <DateField label={t('off.until')} value={shownUntil ? parseDate(shownUntil) : null} onChange={(v) => setUntil(v ? v.toString() : null)} />
        <TextField label={t('off.template')} value={template ?? o?.termsTemplateCode ?? 'standard'} onChange={setTemplate} />
        <fieldset className="erp-stack">
          <legend>{t('off.lines')}</legend>
          {shownLines.map((l, i) => (
            <div key={i} className="erp-careers-actions">
              <TextField label={t('off.component')} value={l.componentCode} onChange={(v) => setLine(i, { componentCode: v })} />
              <TextField label={t('off.amount')} inputMode="numeric" value={l.amount} onChange={(v) => setLine(i, { amount: v })} />
              <TextField label={t('off.currency')} value={l.currencyCode} onChange={(v) => setLine(i, { currencyCode: v })} maxLength={3} />
            </div>
          ))}
          <div><Button variant="secondary" onPress={() => setLines([...shownLines, { componentCode: '', amount: '', currencyCode: shownLines[0]?.currencyCode ?? '' }])}>{t('off.addLine')}</Button></div>
        </fieldset>
        {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
        <div className="erp-careers-actions">
          <Button variant="primary" isPending={save.isPending} isDisabled={!shownTitle || !shownStart || !shownUntil || (offerId === null && !application)} onPress={() => save.mutate()}>{t('off.save')}</Button>
          <Button variant="quiet" onPress={onClose}>{t('off.cancel')}</Button>
        </div>
      </div>
    </Dialog>
  );
}

function OfferDialog({ id, companyId, onClose }: { id: string; companyId: string; onClose: () => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const day = useDay();
  const toast = useToast();
  const queryClient = useQueryClient();
  const row = useQuery({ queryKey: [...KEY, 'one', id], queryFn: ({ signal }) => offersApi.get(id, signal) });
  const [reason, setReason] = useState('');
  const [editing, setEditing] = useState(false);
  const [hiring, setHiring] = useState(false);
  const [retrying, setRetrying] = useState(false);
  const act = useMutation({
    mutationFn: async (fn: (o: Offer) => Promise<unknown>) => { if (row.data) await fn(row.data); },
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: KEY }); },
  });
  const o = row.data;
  const manage = writable && can('hrm.offers.manage', companyId);
  const run = (fn: (o: Offer) => Promise<unknown>, done?: string) => act.mutate(fn, done ? { onSuccess: () => toast.success(done) } : undefined);
  return (
    <Dialog title={t('off.dialog')} isOpen onOpenChange={(v) => { if (!v) onClose(); }} drawer>
      {row.isPending && <Loading />}
      {row.isError && <Failed error={row.error} retry={() => { void row.refetch(); }} />}
      {o && (
        <div className="erp-stack">
          <h3>{o.jobTitle} <StatusChip status={tone(o.status)} label={t(`off.status.${o.status}` as 'off.status.draft')} /></h3>
          <p className="erp-muted">{t('off.versionOf', { version: o.version })} · {t('off.start')} {day(o.startDate)} · {t('off.until')} {day(o.expiresAt)}</p>
          {o.status === 'accepted' && <Banner tone="info">{t('off.acceptedAt', { date: day(o.respondedAt) })} {o.countersignedAt ? t('off.countersigned', { date: day(o.countersignedAt) }) : t('off.needsCountersign')}</Banner>}
          {o.status === 'declined' && o.declineReason && <Banner tone="warning">{o.declineReason}</Banner>}
          {o.endReason && <Banner tone="warning">{o.endReason}</Banner>}
          <ScrollRegion label={t('off.lines')}>
            <table className="erp-table erp-run-table">
              <caption>{t('off.lines')}</caption>
              <thead><tr><th scope="col">{t('off.component')}</th><th scope="col">{t('off.amount')}</th></tr></thead>
              <tbody>{o.lines.map((l) => <tr key={l.id}><td>{l.componentCode}</td><td>{l.amount === null ? t('off.hidden') : `${l.amount} ${l.currencyCode}`}</td></tr>)}</tbody>
            </table>
          </ScrollRegion>
          {o.termsText && <section aria-labelledby="off-terms"><h4 id="off-terms">{t('off.terms')}</h4><p className="erp-careers-terms">{o.termsText}</p></section>}
          {o.documentSha256 && <p className="erp-muted">{t('off.hash', { hash: o.documentSha256 })}</p>}
          {act.isError && <Banner tone="danger">{refusal(act.error)}</Banner>}
          {manage && (
            <div className="erp-careers-actions">
              {o.status === 'draft' && <Button variant="secondary" onPress={() => setEditing(true)}>{t('off.edit')}</Button>}
              {o.status === 'draft' && <Button variant="primary" isPending={act.isPending} onPress={() => run((x) => offersApi.submit(x.id, x.rowVersion), t('off.submitted'))}>{t('off.submit')}</Button>}
              {o.status === 'approved' && <Button variant="primary" isPending={act.isPending} onPress={() => run((x) => offersApi.send(x.id, x.rowVersion), t('off.sent'))}>{t('off.send')}</Button>}
              {o.status === 'sent' && <Button variant="secondary" isPending={act.isPending} onPress={() => run((x) => offersApi.resend(x.id, x.rowVersion), t('off.resent'))}>{t('off.resend')}</Button>}
              {['sent', 'declined', 'expired', 'rejected', 'approved'].includes(o.status) && <Button variant="secondary" isPending={act.isPending} onPress={() => run((x) => offersApi.newVersion(x.id, reason, x.rowVersion), t('off.newVersioned'))}>{t('off.newVersion')}</Button>}
              {['approved', 'sent'].includes(o.status) && <Button variant="danger" isPending={act.isPending} isDisabled={reason.trim().length === 0} onPress={() => run((x) => offersApi.withdraw(x.id, reason.trim(), x.rowVersion), t('off.withdrawn'))}>{t('off.withdraw')}</Button>}
            </div>
          )}
          {manage && ['approved', 'sent', 'declined', 'expired', 'rejected'].includes(o.status) && <TextAreaField label={t('off.reason')} value={reason} onChange={setReason} maxLength={1000} />}
          {o.status === 'accepted' && !o.countersignedAt && writable && can('hrm.offers.countersign', companyId) && (
            <div><Button variant="primary" isPending={act.isPending} onPress={() => run((x) => offersApi.countersign(x.id, x.rowVersion), t('off.countersignedToast'))}>{t('off.countersign')}</Button></div>
          )}
          {o.status === 'accepted' && o.countersignedAt && !o.employmentId && writable && can('hrm.offers.hire', companyId) && (
            <div><Button variant="primary" onPress={() => setHiring(true)}>{t('off.hire')}</Button></div>
          )}
          {o.employmentId && (
            <Banner tone={o.compensationState === 'failed' ? 'danger' : o.compensationState === 'waiting_for_approval' ? 'warning' : 'success'}>
              {t('off.hired', { date: day(o.hiredAt) })}{' '}
              {o.compensationState === 'waiting_for_approval' ? t('off.payWaiting') : o.compensationState === 'failed' ? t('off.payFailed') : o.compensationState === 'none' ? t('off.payNone') : t('off.payAssigned')}
            </Banner>
          )}
          {o.employmentId && o.compensationState === 'failed' && writable && can('hrm.offers.hire', companyId) && (
            <div><Button variant="primary" onPress={() => setRetrying(true)}>{t('off.payRetry')}</Button></div>
          )}
        </div>
      )}
      {editing && o && <OfferForm companyId={companyId} offerId={o.id} onClose={() => setEditing(false)} onSaved={() => setEditing(false)} />}
      {hiring && o && <HireDialog offer={o} onClose={() => setHiring(false)} />}
      {retrying && o && <PayRetryDialog offer={o} onClose={() => setRetrying(false)} />}
    </Dialog>
  );
}

/** The pay step of a hire that failed, tried again with a salary structure and a reason (review S1.66c M5): the hire itself stands, only the pay request is made again. */
function PayRetryDialog({ offer, onClose }: { offer: Offer; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const prefill = useQuery({ queryKey: [...KEY, 'prefill', offer.id], queryFn: ({ signal }) => offersApi.prefill(offer.id, signal) });
  const companyId = prefill.data?.hire.companyId ?? '';
  const structures = useQuery({ queryKey: [...KEY, 'structures', companyId], queryFn: () => import('../../api/client').then((c) => c.requestJson<{ items: { id: string; code: string }[] }>('GET', `/api/hrm/salary-structures?companyId=${encodeURIComponent(companyId)}`)), enabled: companyId !== '' });
  const [structure, setStructure] = useState<string | null>(null);
  const [reasonCode, setReasonCode] = useState('initial_pay');
  const retry = useMutation({
    mutationFn: () => offersApi.retryPay(offer.id, { hire: null, structureId: structure, reasonCode, rowVersion: offer.rowVersion }),
    onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: KEY }); onClose(); },
  });
  return (
    <Dialog title={t('off.payRetryTitle')} isOpen onOpenChange={(v) => { if (!v) onClose(); }}>
      <div className="erp-stack">
        {(prefill.isPending || structures.isPending) && <Loading />}
        <SelectField label={t('off.structure')} options={(structures.data?.items ?? []).map((x) => ({ id: x.id, label: x.code }))} value={structure} onChange={setStructure} />
        <TextField label={t('off.payReason')} value={reasonCode} onChange={setReasonCode} />
        {retry.isError && <Banner tone="danger">{refusal(retry.error)}</Banner>}
        <div className="erp-careers-actions">
          <Button variant="primary" isPending={retry.isPending} isDisabled={!structure} onPress={() => retry.mutate()}>{t('off.payRetry')}</Button>
          <Button variant="quiet" onPress={onClose}>{t('off.cancel')}</Button>
        </div>
      </div>
    </Dialog>
  );
}

function HireDialog({ offer, onClose }: { offer: Offer; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const queryClient = useQueryClient();
  const prefill = useQuery({ queryKey: [...KEY, 'prefill', offer.id], queryFn: ({ signal }) => offersApi.prefill(offer.id, signal) });
  const [gender, setGender] = useState<string | null>(null);
  const [kind, setKind] = useState<string | null>(null);
  const [branch, setBranch] = useState<string | null>(null);
  const [structure, setStructure] = useState<string | null>(null);
  const [reasonCode, setReasonCode] = useState('initial_pay');
  const companyId = prefill.data?.hire.companyId ?? '';
  const branches = useQuery({ queryKey: [...KEY, 'branches', companyId], queryFn: () => import('../../api/client').then((c) => c.requestJson<{ items: { id: string; code: string; nameI18n: Record<string, string> }[] }>('GET', `/api/org/branches?companyId=${encodeURIComponent(companyId)}`)), enabled: companyId !== '' });
  const structures = useQuery({ queryKey: [...KEY, 'structures', companyId], queryFn: () => import('../../api/client').then((c) => c.requestJson<{ items: { id: string; code: string }[] }>('GET', `/api/hrm/salary-structures?companyId=${encodeURIComponent(companyId)}`)), enabled: companyId !== '' && offer.lines.length > 0 });
  const [done, setDone] = useState<HireOut | null>(null);
  const hire = useMutation({
    mutationFn: () => {
      const p = prefill.data;
      return offersApi.hire(offer.id, {
        hire: { person: { ...(p?.hire.person ?? { firstName: '', lastName: '' }), gender }, employeeType: kind ?? p?.hire.employeeType, assignment: { branchId: branch } },
        structureId: structure, reasonCode: offer.lines.length > 0 ? reasonCode : null, rowVersion: offer.rowVersion,
      });
    },
    onSuccess: async (r) => { setDone(r); await queryClient.invalidateQueries({ queryKey: KEY }); },
  });
  return (
    <Dialog title={t('off.hireTitle')} isOpen onOpenChange={(v) => { if (!v) onClose(); }}>
      {prefill.isPending && <Loading />}
      {prefill.isError && <Failed error={prefill.error} retry={() => { void prefill.refetch(); }} />}
      {prefill.data && !done && (
        <div className="erp-stack">
          <p>{t('off.hireIntro', { name: `${prefill.data.hire.person.firstName} ${prefill.data.hire.person.lastName}`.trim() })}</p>
          <SelectField label={t('off.gender')} options={['female', 'male', 'other'].map((g) => ({ id: g, label: t(`off.gender.${g}` as 'off.gender.female') }))} value={gender} onChange={setGender} />
          <SelectField label={t('off.employeeType')} options={EMPLOYEE_TYPES.map((k) => ({ id: k, label: k }))} value={kind ?? prefill.data.hire.employeeType} onChange={setKind} />
          <SelectField label={t('off.branch')} options={(branches.data?.items ?? []).map((b) => ({ id: b.id, label: `${b.nameI18n['en'] ?? b.code}` }))} value={branch} onChange={setBranch} />
          {offer.lines.length > 0 && (
            <>
              <SelectField label={t('off.structure')} options={(structures.data?.items ?? []).map((s) => ({ id: s.id, label: s.code }))} value={structure} onChange={setStructure} />
              <TextField label={t('off.payReason')} value={reasonCode} onChange={setReasonCode} />
            </>
          )}
          {hire.isError && <Banner tone="danger">{refusal(hire.error)}</Banner>}
          <div className="erp-careers-actions">
            <Button variant="primary" isPending={hire.isPending} isDisabled={!gender || !branch || (offer.lines.length > 0 && !structure)} onPress={() => hire.mutate()}>{t('off.hireConfirm')}</Button>
            <Button variant="quiet" onPress={onClose}>{t('off.cancel')}</Button>
          </div>
        </div>
      )}
      {done && (
        <div className="erp-stack">
          <Banner tone="success">{t('off.hireDone')}</Banner>
          <p>{done.compensation === 'assigned' ? t('off.payAssigned') : done.compensation === 'waiting_for_approval' ? t('off.payWaiting') : done.compensation === 'failed' ? t('off.payFailed') : t('off.payNone')}</p>
          <div><Button onPress={onClose}>{t('off.close')}</Button></div>
        </div>
      )}
    </Dialog>
  );
}

// ------------------------------------------------------------------ talent pools

export function PoolsTab({ companyId }: { companyId: string }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const refusal = useRefusal();
  const day = useDay();
  const toast = useToast();
  const queryClient = useQueryClient();
  const pools = useQuery({ queryKey: [...KEY, 'pools'], queryFn: ({ signal }) => offersApi.pools(signal) });
  const [skill, setSkill] = useState('');
  const [role, setRole] = useState('');
  const [place, setPlace] = useState('');
  const [applied, setApplied] = useState({ skill: '', role: '', location: '' });
  const [pool, setPool] = useState<string | null>(null);
  const [code, setCode] = useState('');
  const [name, setName] = useState('');
  const search = useQuery({ queryKey: [...KEY, 'search', pool, applied], queryFn: ({ signal }) => (pool ? offersApi.members(pool, applied, signal) : offersApi.search(applied, signal)) });
  const create = useMutation({ mutationFn: () => offersApi.createPool({ companyId, code: code.trim(), name: name.trim() }), onSuccess: async () => { setCode(''); setName(''); toast.success(t('off.pool.created')); await queryClient.invalidateQueries({ queryKey: KEY }); } });
  const remove = useMutation({ mutationFn: (m: { poolId: string; candidateId: string }) => offersApi.removeMember(m.poolId, m.candidateId, 'removed'), onSuccess: async () => { await queryClient.invalidateQueries({ queryKey: KEY }); } });
  const manage = writable && can('hrm.talent_pools.manage', companyId);
  return (
    <div className="erp-stack">
      {pools.isPending && <Loading />}
      {pools.isError && <Failed error={pools.error} retry={() => { void pools.refetch(); }} />}
      {pools.data && (
        <>
          <SelectField label={t('off.pool.pick')} options={[{ id: '', label: t('off.pool.all') }, ...pools.data.items.map((p) => ({ id: p.id, label: `${p.name['en'] ?? p.code} (${p.members})` }))]} value={pool ?? ''} onChange={(v) => setPool(v || null)} />
          {manage && (
            <fieldset className="erp-careers-actions">
              <legend>{t('off.pool.new')}</legend>
              <TextField label={t('off.pool.code')} value={code} onChange={setCode} maxLength={40} />
              <TextField label={t('off.pool.name')} value={name} onChange={setName} maxLength={200} />
              <Button variant="secondary" isPending={create.isPending} isDisabled={!code.trim() || !name.trim()} onPress={() => create.mutate()}>{t('off.pool.create')}</Button>
            </fieldset>
          )}
          {create.isError && <Banner tone="danger">{refusal(create.error)}</Banner>}
          {manage && pool && can('hrm.candidates.read', companyId) && <AddPoolMember key={pool} companyId={companyId} poolId={pool} />}
        </>
      )}
      <form className="erp-careers-actions" onSubmit={(e) => { e.preventDefault(); setApplied({ skill: skill.trim(), role: role.trim(), location: place.trim() }); }} aria-label={t('off.pool.search')}>
        <TextField label={t('off.pool.skill')} value={skill} onChange={setSkill} />
        <TextField label={t('off.pool.role')} value={role} onChange={setRole} />
        <TextField label={t('off.pool.place')} value={place} onChange={setPlace} />
        <Button type="submit" variant="primary">{t('off.pool.find')}</Button>
      </form>
      {search.isPending && <Loading />}
      {search.isError && <Failed error={search.error} retry={() => { void search.refetch(); }} />}
      {search.data && (search.data.items.length === 0 ? <EmptyState title={t('off.pool.none')} /> : (
        <ScrollRegion label={t('off.pool.table')}>
          <table className="erp-table erp-run-table">
            <caption className="erp-visually-hidden">{t('off.pool.table')}</caption>
            <thead><tr><th scope="col">{t('off.candidate')}</th><th scope="col">{t('off.pool.place')}</th><th scope="col">{t('off.pool.skill')}</th><th scope="col">{t('off.pool.review')}</th><th scope="col"><span className="erp-visually-hidden">{t('off.actions')}</span></th></tr></thead>
            <tbody>
              {search.data.items.map((m) => (
                <tr key={m.memberId}>
                  <td>{m.name}</td><td>{m.city}</td><td>{m.skills.join(', ')}</td><td>{day(m.reviewAt)}</td>
                  <td>{manage && <Button variant="quiet" isPending={remove.isPending} onPress={() => remove.mutate({ poolId: m.poolId, candidateId: m.candidateId })}>{t('off.pool.remove')}</Button>}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </ScrollRegion>
      ))}
    </div>
  );
}
