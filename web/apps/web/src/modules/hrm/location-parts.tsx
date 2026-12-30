// Shared pieces of the location screens (slice S1.64c Build item 19; FR-HRM-ATT-67 to -73, ROL-03, PRV-08): refusals in the server's words, the two gates in front of
// positions (the acceptable-use acknowledgement and, when the company asks, the purpose of the look), the verdict labels, and the evidence drawer of one phone punch.
// A position is shown only as the server answered it, only while the screen shows it; nothing is written to browser storage or a log.
import { useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, ErrorPanel, RadioGroupField, Skeleton, StatusChip, TextAreaField, type Status } from '@erp/ui';
import type { MapTexts } from '@erp/ui/map';
import { formatDate, formatDateTime, formatDecimal, formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { locationApi, type Evidence, type MapSite, type Precision } from '../../api/location';
import './location-messages';
import './requests-messages';
import './location.css';

export const LOCATION_KEY = ['hrm', 'location'] as const;

/**
 * Texts of refusals of S1.64c the server catalogue may not carry yet: the screen shows the server's own text when it has one, else these words of the same meaning,
 * else the generic sentence.
 */
const FALLBACK: Record<string, MessageKey> = {
  'errors.hrm.location.use_not_acknowledged': 'loc.error.useNotAcknowledged',
  'errors.hrm.location.purpose_required': 'loc.error.purposeRequired',
  'errors.hrm.location.purpose_too_long': 'loc.error.purposeTooLong',
  'errors.hrm.location.evidence_permission': 'loc.error.evidencePermission',
  'errors.hrm.location.executive_off': 'loc.error.executiveOff',
  'errors.hrm.location.map.range_too_long': 'loc.error.rangeTooLong',
  'errors.hrm.location.map.range_order': 'loc.error.rangeOrder',
  'errors.hrm.location.map.date_and_range': 'loc.error.dateAndRange',
  'errors.hrm.location.map.precision_invalid': 'loc.error.precisionInvalid',
  'errors.hrm.location.use_version': 'loc.error.useVersion',
  'errors.hrm.location.use_language': 'loc.error.useLanguage',
  'errors.hrm.location_purpose.basis_required': 'loc.error.basisRequired',
  'errors.hrm.location_purpose.status_invalid': 'loc.error.statusInvalid',
  'errors.hrm.location_purpose.text_required': 'loc.error.textRequired',
  'errors.hrm.location_purpose.text_too_long': 'loc.error.textTooLong',
  'errors.hrm.location_purpose.retention_invalid': 'loc.error.retentionInvalid',
  'errors.hrm.location_purpose.roles_invalid': 'loc.error.rolesInvalid',
  'errors.hrm.location_purpose.dpia_template_missing': 'loc.error.dpiaMissing',
};

/** A refusal in the server's words (its field error first), or the screen's words of the same meaning. */
export function useLocationRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('loc.error.network');
      const key = Object.values(error.fieldErrors)[0]?.[0] ?? error.key;
      const fallback = FALLBACK[key];
      return server(key) ?? (fallback ? t(fallback) : t('loc.error.generic'));
    }
    return t('loc.error.generic');
  };
}

/** Which gate a refusal is: the acceptable use not yet acknowledged (409), or a purpose the company asks for (400 on the field purpose). */
export function gateOf(error: unknown): 'use' | 'purpose' | null {
  if (!(error instanceof ApiProblem)) return null;
  if (error.status === 409 && error.key === 'errors.hrm.location.use_not_acknowledged') return 'use';
  if (error.status === 400 && (error.fieldErrors.purpose ?? []).length > 0) return 'purpose';
  return null;
}

export function isForbidden(error: unknown): boolean {
  return error instanceof ApiProblem && error.status === 403;
}

/** Numbers, days and instants in the person's language, time zone and digits. */
export function useLocationFormat() {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang: 'en' | 'ur' = locale === 'ur' ? 'ur' : 'en';
  return {
    lang,
    count: (n: number) => formatInteger(n, numbers),
    day: (iso: string) => formatDate(`${iso}T12:00:00Z`, lang, timeZone, numbers),
    instant: (iso: string) => formatDateTime(iso, lang, timeZone, numbers),
    metres: (m: number | null | undefined) => (m === null || m === undefined ? '' : t('loc.metres', { metres: formatDecimal(String(m), numbers, 0) })),
    coordinate: (v: number) => formatDecimal(v.toFixed(6), { ...numbers, digits: 'western' }),
  };
}

const RESULT_STATUS: Record<string, Status> = {
  inside: 'approved', outside: 'rejected', accuracy_insufficient: 'pending', location_unavailable: 'on_hold', services_disabled: 'on_hold', mock_suspected: 'blocked',
  unrecognized_location: 'info',
};

/** The verdict of a punch's location check as a chip with its words. A punch at the place of a field duty is no punch from a wrong place (R-3787): it says where it was. */
export function ResultChip({ result, atFieldDuty }: { result: string | null; atFieldDuty?: boolean | undefined }) {
  const { t } = useText();
  if (result && atFieldDuty) return <StatusChip status="approved" label={t('loc.result.at_field_duty')} />;
  if (!result) return <span className="erp-muted">{t('loc.result.none')}</span>;
  return <StatusChip status={RESULT_STATUS[result] ?? 'info'} label={t(`loc.result.${result}` as MessageKey)} />;
}

const EXCEPTION_STATUS: Record<string, Status> = { open: 'pending', accepted: 'approved', rejected: 'rejected', regularized: 'approved', closed: 'inactive' };

export function ExceptionChip({ kind, status }: { kind: string; status: string }) {
  const { t } = useText();
  return (
    <span className="erp-row erp-wrap">
      <span>{t(`exc.kind.${kind}` as MessageKey)}</span>
      <StatusChip status={EXCEPTION_STATUS[status] ?? 'info'} label={t(`exc.status.${status}` as MessageKey)} />
    </span>
  );
}

/**
 * The acceptable-use text and its acknowledgement (FR-HRM-ROL-03, R-975): what the viewer agrees to before any position is shown to them. The text is the screen's
 * own (keys named by the server); the acknowledgement records its version and the language it was read in.
 */
export function UseGate({ onAcknowledged }: { onAcknowledged: () => void }) {
  const { t } = useText();
  const { lang } = useLocationFormat();
  const refusal = useLocationRefusal();
  const client = useQueryClient();
  const use = useQuery({ queryKey: [...LOCATION_KEY, 'use'], queryFn: ({ signal }) => locationApi.use(signal) });
  const acknowledge = useMutation({
    mutationFn: (version: number) => locationApi.acknowledgeUse(version, lang),
    onSuccess: async () => { await client.invalidateQueries({ queryKey: [...LOCATION_KEY, 'use'] }); onAcknowledged(); },
  });
  if (use.isPending) return <Skeleton lines={4} />;
  if (use.isError) return <ErrorPanel title={t('loc.use.loadError')} message={refusal(use.error)} />;
  return (
    <section className="erp-stack" aria-labelledby="loc-use-title">
      <h3 id="loc-use-title">{t('hrm.location.use.title')}</h3>
      <p className="erp-loc-use">{t('hrm.location.use.body')}</p>
      <p className="erp-small erp-muted">{t('loc.use.version', { version: use.data.version })}</p>
      {acknowledge.isError && <Banner tone="danger" title={refusal(acknowledge.error)}>{null}</Banner>}
      <div><Button variant="primary" isPending={acknowledge.isPending} onPress={() => acknowledge.mutate(use.data.version)}>{t('loc.use.acknowledge')}</Button></div>
    </section>
  );
}

/** The purpose of a look at positions, asked when the company requires one (R-976); kept only for the request it goes with. */
export function PurposeForm({ onSubmit, error }: { onSubmit: (purpose: string) => void; error?: string | null }) {
  const { t } = useText();
  const [purpose, setPurpose] = useState('');
  return (
    <form className="erp-stack" aria-label={t('loc.purpose.title')} onSubmit={(e) => { e.preventDefault(); if (purpose.trim()) onSubmit(purpose.trim()); }}>
      <p>{t('loc.purpose.help')}</p>
      <TextAreaField label={t('loc.purpose.label')} isRequired value={purpose} onChange={setPurpose} maxLength={500} error={error ?? null} />
      <div><Button variant="primary" type="submit" isDisabled={purpose.trim() === ''}>{t('loc.purpose.continue')}</Button></div>
    </form>
  );
}

const RISK_FLAGS = ['mock_reported', 'mock_seen_on_device', 'clock_skew', 'late_sync', 'sent_later_said_online'] as const;

/**
 * The evidence of one phone punch (slice S1.64c Build item 14; FR-HRM-ATT-72, -73): the punch, the verdict and how it was reached, the phone's facts and risk signals,
 * the position when it is still kept (else why not), and the exception. The acceptable use and the purpose are asked in the drawer itself when the server wants them.
 */
export function EvidenceDrawer({ eventId, onClose }: { eventId: string; onClose: () => void }) {
  const { t } = useText();
  const refusal = useLocationRefusal();
  const [purpose, setPurpose] = useState<string | undefined>(undefined);
  const evidence = useQuery({
    queryKey: [...LOCATION_KEY, 'evidence', eventId, purpose ?? ''],
    queryFn: ({ signal }) => locationApi.evidence(eventId, purpose, signal),
    gcTime: 0,
  });
  const gate = evidence.isError ? gateOf(evidence.error) : null;
  return (
    <Dialog title={t('loc.evidence.title')} drawer isOpen onOpenChange={(open) => { if (!open) onClose(); }}>
      {evidence.isPending && <Skeleton lines={8} />}
      {gate === 'use' && <UseGate onAcknowledged={() => { void evidence.refetch(); }} />}
      {gate === 'purpose' && <PurposeForm onSubmit={setPurpose} error={purpose ? refusal(evidence.error) : null} />}
      {evidence.isError && gate === null && <ErrorPanel title={t('loc.evidence.loadError')} message={refusal(evidence.error)} />}
      {evidence.data && <EvidenceFacts evidence={evidence.data} />}
    </Dialog>
  );
}

function EvidenceFacts({ evidence: v }: { evidence: Evidence }) {
  const { t } = useText();
  const f = useLocationFormat();
  const flags = RISK_FLAGS.filter((k) => v.riskFlags[k] === true);
  const fact = (label: MessageKey, value: ReactNode) => <><dt>{t(label)}</dt><dd>{value}</dd></>;
  return (
    <div className="erp-stack">
      <dl className="erp-loc-facts">
        {fact('loc.col.employee', <bdi>{v.employeeNo}</bdi>)}
        {fact('loc.col.day', f.day(v.workDate))}
        {fact('loc.evidence.capturedAt', f.instant(v.capturedAt))}
        {fact('loc.evidence.deviceTime', v.deviceTime ? f.instant(v.deviceTime) : t('loc.none'))}
        {fact('loc.evidence.receivedAt', f.instant(v.receivedAt))}
        {fact('loc.col.direction', v.direction ? t(`loc.direction.${v.direction}` as MessageKey) : t('loc.none'))}
        {fact('loc.col.result', <ResultChip result={v.result} atFieldDuty={v.atFieldDuty} />)}
        {fact('loc.evidence.mode', t(`loc.mode.${v.mode}` as MessageKey))}
        {fact('loc.col.distance', v.distanceM !== null ? f.metres(v.distanceM) : t('loc.none'))}
        {fact('loc.evidence.band', v.distanceBand ? t(`loc.band.${v.distanceBand}` as MessageKey) : t('loc.none'))}
        {fact('loc.evidence.network', v.syncedLater ? t('loc.evidence.offline') : t('loc.evidence.online'))}
        {fact('loc.evidence.phone', <bdi>{[v.platform, v.appVersion].filter(Boolean).join(' ') || t('loc.none')}</bdi>)}
        {fact('loc.evidence.risk', flags.length === 0 ? t('loc.evidence.noRisk') : <ul className="erp-loc-list">{flags.map((k) => <li key={k}>{t(`loc.risk.${k}` as MessageKey)}</li>)}</ul>)}
        {fact('loc.evidence.reason', v.reason ? <bdi>{v.reason}</bdi> : t('loc.none'))}
        {!v.positionHidden && fact('loc.evidence.position', v.position
          ? <span dir="ltr">{`${f.coordinate(v.position.latitude)}, ${f.coordinate(v.position.longitude)}`}{v.position.accuracyM !== null ? ` ± ${f.metres(v.position.accuracyM)}` : ''}</span>
          : v.purgedAt ? t('loc.evidence.purged', { day: f.instant(v.purgedAt) }) : t('loc.evidence.notKept'))}
        {fact('loc.evidence.cell', v.cell ? <span dir="ltr">{v.cell}</span> : t('loc.none'))}
        {fact('loc.evidence.retention', v.retentionUntil ? f.day(v.retentionUntil) : t('loc.none'))}
      </dl>
      {v.exception && (
        <section className="erp-stack" aria-labelledby="loc-evidence-exception">
          <h3 id="loc-evidence-exception">{t('loc.evidence.exception')}</h3>
          <dl className="erp-loc-facts">
            {fact('loc.col.exception', <ExceptionChip kind={v.exception.kind} status={v.exception.status} />)}
            {fact('loc.col.severity', v.exception.severity ? t(`loc.severity.${v.exception.severity}` as MessageKey) : t('loc.none'))}
            {fact('loc.col.review', v.exception.review ? t(`loc.review.${v.exception.review}` as MessageKey) : t('loc.none'))}
            {fact('loc.evidence.decidedAt', v.exception.decidedAt ? f.instant(v.exception.decidedAt) : t('loc.none'))}
          </dl>
        </section>
      )}
      <p className="erp-small erp-muted">{t('loc.evidence.logged')}</p>
    </div>
  );
}

/** The words of the shared map component on the location screens. */
export function useMapTexts(): MapTexts {
  const { t } = useText();
  return {
    table: t('loc.map.table'), name: t('loc.map.name'), kind: t('loc.map.kind'), where: t('loc.map.where'), size: t('loc.map.size'), circle: t('loc.map.circle'),
    polygon: t('loc.map.polygon'), marker: t('loc.map.marker'), cluster: (count) => t('loc.map.cluster', { count }), radius: (metres) => t('loc.map.radius', { metres }),
    corners: (count) => t('loc.map.corners', { count }), grid: t('loc.map.grid'), empty: t('loc.map.empty'),
  };
}

/** A site's name in the person's language, its code, or the word for an unknown site. */
export function siteLabel(site: MapSite | undefined, lang: 'en' | 'ur', unknown: string): string {
  if (!site) return unknown;
  return site.name?.[lang] ?? site.name?.en ?? site.code ?? unknown;
}

/** The gate in front of positions (R-975, R-976): the acceptable use, or the purpose of the look; closing it goes on without positions. */
export function PositionGate({ gate, error, onAcknowledged, onPurpose, onWithout }: { gate: 'use' | 'purpose'; error: string | null; onAcknowledged: () => void; onPurpose: (purpose: string) => void; onWithout: () => void }) {
  const { t } = useText();
  return (
    <Dialog title={t(gate === 'use' ? 'loc.use.dialog' : 'loc.purpose.title')} isOpen onOpenChange={(open) => { if (!open) onWithout(); }}
      actions={(close) => <Button variant="quiet" onPress={close}>{t('loc.use.withoutPositions')}</Button>}>
      {gate === 'use' ? <UseGate onAcknowledged={onAcknowledged} /> : <PurposeForm onSubmit={onPurpose} error={error} />}
    </Dialog>
  );
}

/** How precisely positions are shown, for a viewer who may see them. */
export function PrecisionField({ value, exact, onChange }: { value: Precision; exact: boolean | undefined; onChange: (value: Precision) => void }) {
  const { t } = useText();
  return <RadioGroupField label={t('loc.map.precision')} value={value} onChange={(v) => onChange(v as Precision)} options={(['site', 'grid', 'exact'] as const).filter((p) => p !== 'exact' || exact !== false).map((p) => ({ id: p, label: t(`loc.precision.${p}` as MessageKey) }))} />;
}

/** The map cell or the coordinates of a point, when the answer holds them. */
export function PointPlace({ point: p }: { point: { latitude: number | null; longitude: number | null; cell: string | null } }) {
  const f = useLocationFormat();
  return p.latitude !== null && p.longitude !== null ? <span dir="ltr">{p.cell ?? `${f.coordinate(p.latitude)}, ${f.coordinate(p.longitude)}`}</span> : null;
}
