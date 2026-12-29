// The ordinary hire page filled in from an accepted offer (G15, R-3529 to R-3531; FR-HRM-REC-11, FR-HRM-EMP-02, FR-XM-28): names, contacts and city of the candidate, the date, department and title of the
// offer. Education and experience are proposed line by line; what nobody ticks is not saved. Nothing of it is kept as an unfinished hire, because the offer fills the form again. Somebody who works here
// already is moved, not hired a second time.
import { useState, type ReactNode } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { offerHireApi, type HirePrefill } from '../../api/employee-offer';
import { recruitmentApi } from '../../api/recruitment';
import { useShell } from '../../shell/context';
import { HireWizard } from './employee-hire';
import { emptyHire, toHireBody, type HireForm, type Problems, type Step } from './employee-hire-model';
import { CatalogueSelect, nameOf, personName } from './employee-pickers';
import { OfferStructureField } from './employee-offer-pay';
import './employees-messages';

/** What the offer adds to the form of a hire. */
interface Extra { structureId: string; taken: string[]; moveKind: string; moveReason: string }
export interface Proposed { key: string; kind: 'education' | 'experience'; title: string }

export function proposals(profile: HirePrefill['profile']): Proposed[] {
  return (['education', 'experience'] as const).flatMap((kind) => (profile?.[kind] ?? []).map((title, i) => ({ key: `${kind}:${i}`, kind, title })));
}

/** The form as the offer fills it in; a person who worked here before is taken as the same person. */
export function fromOffer(p: HirePrefill, managerLabel: string): HireForm {
  const contact = (kind: string) => p.hire.contacts.find((c) => c.kind === kind)?.value ?? '';
  return {
    ...emptyHire(), firstName: p.hire.person.firstName ?? '', lastName: p.hire.person.lastName ?? '', mobile: contact('phone'), emailPersonal: contact('email'), addressCity: p.city ?? '',
    ...(p.own && !p.own.current ? { personId: p.own.personId, personLabel: [p.hire.person.firstName, p.hire.person.lastName].filter(Boolean).join(' ') || p.own.employeeNo } : {}),
    companyId: p.hire.companyId, employeeType: p.hire.employeeType ?? '', joiningDate: p.hire.joiningDate, orgUnitId: p.hire.assignment.orgUnitId, title: p.hire.assignment.title,
    managerId: managerLabel ? p.hire.assignment.managerEmploymentId ?? '' : '', managerLabel,
  };
}

/** The body of the hire: the ordinary one, the ticked lines as qualifications, and the word that the manager was taken away when the request had named one. */
export function offerBody(p: HirePrefill, form: HireForm, extra: Extra) {
  const { person, assignment, ...rest } = toHireBody(form);
  const qualifications = proposals(p.profile).filter((x) => extra.taken.includes(x.key)).map((x) => ({ kind: x.kind, title: x.title }));
  const cleared = { ...assignment, ...(form.managerId === '' ? { clear: ['managerEmploymentId'] } : {}) };
  const move = p.own?.current ? { kind: extra.moveKind, reasonCode: extra.moveReason } : undefined;
  return {
    hire: move ? { assignment: cleared } : { ...rest, ...(person ? { person: { ...person, ...(qualifications.length ? { qualifications } : {}) } } : {}), assignment: cleared },
    structureId: extra.structureId || null, reasonCode: move && p.pay ? (move.kind === 'promotion' ? 'promotion_pay' : 'structure_change') : null, rowVersion: p.rowVersion, ...(move ? { move } : {}),
  };
}

export default function HireFromOffer({ offerId }: { offerId: string }) {
  const { t } = useText();
  const { can } = useShell();
  const allowed = can('hrm.offers.hire');
  const load = useQuery({
    queryKey: ['hrm', 'offer-hire', offerId], enabled: allowed, gcTime: 0, staleTime: Infinity, retry: false, refetchOnWindowFocus: false,
    queryFn: async ({ signal }) => {
      const prefill = await offerHireApi.prefill(offerId, signal);
      const manager = prefill.hire.assignment.managerEmploymentId;
      const found = manager ? await employeesApi.byIds([manager], signal).catch(() => null) : null;
      const row = found?.items[0];
      return { prefill, manager: row ? personName(row) || row.employeeNo : '' };
    },
  });
  const head = <PageHeader title={t('emp.offer.title')} />;
  if (!allowed) return <div className="erp-page">{head}<EmptyState title={t('emp.hire.denied')} /></div>;
  if (load.isPending) return <div className="erp-page">{head}<Skeleton /></div>;
  if (load.isError) return <div className="erp-page">{head}<ErrorPanel message={load.error instanceof ApiProblem && load.error.status === 403 ? t('emp.hire.denied') : t('emp.error.load')} /></div>;
  const { prefill, manager } = load.data;
  if (!prefill.ready) return <div className="erp-page">{head}<EmptyState title={t('emp.offer.notReady')}>{t('emp.offer.notReady.body')}</EmptyState></div>;
  if (prefill.own?.current && !prefill.own.sameCompany) return <div className="erp-page">{head}<EmptyState title={t('emp.offer.otherCompany')}>{t('emp.offer.otherCompany.body')}</EmptyState></div>;
  return <Loaded offerId={offerId} prefill={prefill} manager={manager} />;
}

function Loaded({ offerId, prefill, manager }: { offerId: string; prefill: HirePrefill; manager: string }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const move = !!prefill.own?.current;
  const [extra, setExtra] = useState<Extra>({ structureId: '', taken: [], moveKind: '', moveReason: '' });
  const [initial] = useState(() => fromOffer(prefill, manager));
  const catalogue = useQuery({ queryKey: ['hrm', 'employment-catalogue'], queryFn: ({ signal }) => employeesApi.employmentCatalogue(signal), staleTime: 300_000, enabled: move });
  const lines = proposals(prefill.profile);
  const steps: Step[] = [...(move ? [] : ['person', 'identifiers', 'contacts'] as const), 'employment', ...(prefill.pay ? ['pay'] as const : []), ...(move ? [] : ['bank'] as const), 'review'];
  const patch = (p: Partial<Extra>) => setExtra((e) => ({ ...e, ...p }));

  const problems = (step: Step): Problems => ({
    ...(step === 'pay' && extra.structureId === '' ? { structureId: 'emp.error.required' } : {}),
    ...(step === 'employment' && move && extra.moveKind === '' ? { moveKind: 'emp.error.required' } : {}),
    ...(step === 'employment' && move && extra.moveReason === '' ? { moveReason: 'emp.error.required' } : {}),
  });
  const part = (step: Step, form: HireForm, error: (field: string) => string | null, set: (p: Partial<HireForm>) => void): ReactNode => {
    if (step === 'pay') return <OfferStructureField structures={prefill.pay?.structures ?? []} value={extra.structureId} onChange={(structureId) => patch({ structureId })} error={error('structureId')} />;
    if (step === 'identifiers' && prefill.nationalId && form.personId === '') return <TakeIdentity candidate={prefill.nationalId} candidateId={prefill.candidateId} set={set} />;
    if (step === 'contacts' && lines.length > 0 && form.personId === '') {
      return (
        <fieldset className="erp-stack">
          <legend>{t('emp.offer.profile')}</legend>
          <p className="erp-muted">{t('emp.offer.profile.help')}</p>
          {lines.map((l) => (
            <CheckboxField key={l.key} label={`${t(`emp.offer.${l.kind}` as MessageKey)}: ${l.title}`} isSelected={extra.taken.includes(l.key)}
              onChange={(on) => patch({ taken: on ? [...extra.taken, l.key] : extra.taken.filter((k) => k !== l.key) })} />
          ))}
        </fieldset>
      );
    }
    if (step === 'employment' && move) {
      const kinds = catalogue.data?.kinds ?? [];
      return (
        <div className="erp-emp-grid">
          <SelectField label={t('emp.field.moveKind')} isRequired options={(['transfer', 'promotion'] as const).map((k) => ({ id: k, label: t(`emp.offer.move.${k}`) }))} value={extra.moveKind} onChange={(moveKind) => patch({ moveKind, moveReason: '' })} error={error('moveKind')} />
          <CatalogueSelect label={t('emp.field.moveReason')} isRequired items={kinds.find((k) => k.code === extra.moveKind)?.reasons ?? []} value={extra.moveReason} onChange={(moveReason) => patch({ moveReason })} error={error('moveReason')} />
        </div>
      );
    }
    return null;
  };
  const chosen = prefill.pay?.structures.find((s) => s.id === extra.structureId);
  return (
    <HireWizard initial={initial} recordId={null} draftRow={null} writable offer={{
      id: offerId, steps, move, problems, part,
      note: move ? t('emp.offer.move.intro', { number: prefill.own?.employeeNo ?? '' }) : t('emp.offer.intro'),
      review: [
        ...(chosen ? [[t('emp.field.structure'), nameOf(chosen.name, locale === 'ur' ? 'ur' : 'en', chosen.code)] as [string, string]] : []),
        ...(extra.taken.length > 0 ? [[t('emp.offer.profile'), lines.filter((l) => extra.taken.includes(l.key)).map((l) => l.title).join('; ')] as [string, string]] : []),
      ],
      hire: async (form) => {
        const done = await offerHireApi.hire(offerId, offerBody(prefill, form, extra));
        return { id: done.employmentId, done: t(!move ? 'emp.hire.done' : done.move === 'pending_approval' ? 'emp.offer.movedWaiting' : 'emp.offer.moved'), pay: done.compensation === 'none' ? null : t(`emp.offer.paid.${done.compensation}` as MessageKey), failed: done.compensation === 'failed' };
      },
    }} />
  );
}

/** The candidate's own number is fetched only when somebody asks for it; the server writes each look to the access log. It goes into the form and nowhere else. */
function TakeIdentity({ candidate, candidateId, set }: { candidate: NonNullable<HirePrefill['nationalId']>; candidateId: string; set: (p: Partial<HireForm>) => void }) {
  const { t, server } = useText();
  const { can } = useShell();
  const [busy, setBusy] = useState(false);
  const [refused, setRefused] = useState<string | null>(null);
  const take = async () => {
    setBusy(true);
    setRefused(null);
    try {
      const catalogue = await employeesApi.personCatalogue();
      const value = await recruitmentApi.revealId(candidateId);
      const kind = catalogue.identifierKinds.find((k) => k.code === value.kind);
      set({ idValue: value.value ?? '', idKind: kind?.code ?? '', idCountry: kind && kind.country !== '*' ? kind.country : '' });
    } catch (e) { setRefused((e instanceof ApiProblem ? server(e.key) : null) ?? t('emp.error.generic')); }
    setBusy(false);
  };
  return (
    <div className="erp-row erp-wrap">
      <p>{t('emp.offer.identity', { last4: candidate.last4 ?? '' })}</p>
      {can('hrm.candidates.reveal_id') && <Button variant="secondary" isPending={busy} onPress={() => { void take(); }}>{t('emp.offer.identity.take')}</Button>}
      {refused && <Banner tone="danger">{refused}</Banner>}
    </div>
  );
}
