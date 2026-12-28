// Attendance sites and geo-fences (slice S1.64a Build items 2 to 6; FR-HRM-ATT-23 to -34, FR-KRN-GEO-02): the list of sites of a company, and a site's page with its
// lifecycle, the map of its boundaries (shared MapView: no tile provider unless the customer set one), the boundary editor (point, circle, polygon, typed coordinates or a
// GeoJSON file, checked by the server with overlap warnings), the versions of each boundary, who the site applies to with a preview, and the people it reaches.
// The server decides everything; this screen shows its answers and refusals in words. Keyboard users type coordinates; a click on the map only fills the same fields.
import { useMemo, useState } from 'react';
import { Link, Route, Routes, useNavigate, useParams } from 'react-router';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { parseAbsolute, parseDate, toCalendarDate, toTime, type CalendarDate } from '@internationalized/date';
import { useDocumentTitle } from '@erp/engine';
import { Banner, Button, CheckboxField, DateField, Dialog, EmptyState, ErrorPanel, PageHeader, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { MapView, type MapPoint, type MapShape, type MapTexts } from '@erp/ui/map';
import { formatDate, formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem, lost } from '../../api/client';
import type { PolicyType } from '../../api/policies';
import { SITE_KINDS, sitesApi, type ApplicabilityRow, type RuleCondition, type FenceInput, type FenceRow, type Geometry, type Overlap, type PeopleAnswer, type SiteDetail, type SiteRow } from '../../api/sites';
import { useShell } from '../../shell/context';
import { RuleEditor } from '../hr/policy-assignments';
import { useTypes } from '../hr/policies-common';
import { toInputs, type DraftCondition } from '../hr/policies-model';
import { StaleNote, keepOr, Meanwhile, useAnswerWords, useChange } from '../../app/answer';
import { zonedToIso } from '../zoned-time';
import './sites-messages';

const KEY = ['hrm', 'sites'] as const;
const ATTRIBUTES: PolicyType['attributes'] = ['unit', 'location', 'branch', 'grade', 'employee_type'];
const STATUS_CHIP: Record<string, Status> = { draft: 'draft', pending: 'pending', active: 'active', inactive: 'inactive', archived: 'inactive' };

function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) {
      if (error.status === 0) return t('site.error.network');
      const field = Object.values(error.fieldErrors)[0]?.[0];
      return server(field ?? error.key) ?? t('site.error.generic');
    }
    return t('site.error.generic');
  };
}

function useMapTexts(): MapTexts {
  const { t } = useText();
  return {
    table: t('site.map.table'), name: t('site.map.name'), kind: t('site.map.kind'), where: t('site.map.where'), size: t('site.map.size'), circle: t('site.shape.circle'),
    polygon: t('site.shape.polygon'), marker: t('site.map.marker'), cluster: (count) => t('site.map.cluster', { count }), radius: (metres) => t('site.map.radius', { metres }),
    corners: (count) => t('site.map.corners', { count }), grid: t('site.map.grid'), empty: t('site.map.empty'),
  };
}

const toDate = (v: string | null | undefined): CalendarDate | null => (v ? parseDate(v) : null);

export default function SitesScreen() {
  return (
    <Routes>
      <Route index element={<SiteList />} />
      <Route path=":id" element={<SitePage />} />
    </Routes>
  );
}

// ------------------------------------------------------------------ list

function SiteList() {
  const { t } = useText();
  const { can, me, activeCompany } = useShell();
  const { locale } = useLocaleSettings();
  useDocumentTitle(t('site.title'));
  const navigate = useNavigate();
  const refusal = useRefusal();
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [status, setStatus] = useState('');
  const [creating, setCreating] = useState(false);
  const list = useQuery({ queryKey: [...KEY, 'list', company, status], queryFn: ({ signal }) => sitesApi.list({ companyId: company, status }, signal), enabled: can('hrm.attendance_sites.read') });
  if (!can('hrm.attendance_sites.read')) return <div className="erp-page"><PageHeader title={t('site.title')} /><EmptyState title={t('site.denied')} /></div>;
  const lang = locale === 'ur' ? 'ur' : 'en';
  const companies = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  return (
    <div className="erp-page">
      <PageHeader title={t('site.title')} description={t('site.description')}
        actions={(can('hrm.attendance_sites.manage') || can('hrm.attendance_sites.temporary')) ? <Button variant="primary" onPress={() => setCreating(true)}>{t('site.new')}</Button> : undefined} />
      <div className="erp-stack">
        <div className="erp-row erp-wrap">
          {companies.length > 1 && <SelectField label={t('site.company')} options={companies} value={company} onChange={setCompany} />}
          <SelectField label={t('site.filter.status')} value={status} onChange={setStatus}
            options={[{ id: '', label: t('site.filter.all') }, ...['draft', 'pending', 'active', 'inactive', 'archived'].map((s) => ({ id: s, label: t(`site.status.${s}` as MessageKey) }))]} />
        </div>
        {list.isPending ? <Skeleton /> : list.error ? <ErrorPanel title={t('site.loadError')} message={refusal(list.error)} /> : list.data.items.length === 0
          ? <EmptyState title={t('site.empty')}>{t('site.empty.body')}</EmptyState>
          : (
            <table className="erp-table erp-table-stack">
              <caption className="erp-sr-only">{t('site.title')}</caption>
              <thead><tr>
                <th scope="col">{t('site.col.location')}</th><th scope="col">{t('site.col.kind')}</th><th scope="col">{t('site.col.status')}</th>
                <th scope="col">{t('site.col.from')}</th><th scope="col">{t('site.col.to')}</th><th scope="col">{t('site.col.boundaries')}</th>
              </tr></thead>
              <tbody>
                {list.data.items.map((s) => (
                  <tr key={s.id}>
                    <th scope="row"><Link to={s.id}>{siteName(s, lang)}</Link>{s.temporary && <span className="erp-small erp-muted"> · {t('site.temporary')}</span>}</th>
                    <td>{t(`site.kind.${s.kind}` as MessageKey)}</td>
                    <td><StatusChip status={STATUS_CHIP[s.status] ?? 'draft'} label={t(`site.status.${s.status}` as MessageKey)} /></td>
                    <td>{s.effectiveFrom ? formatDate(s.effectiveFrom, lang, 'UTC') : ''}</td>
                    <td>{s.effectiveTo ? formatDate(s.effectiveTo, lang, 'UTC') : ''}</td>
                    <td>{s.boundaries ?? ''}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
      </div>
      {creating && <NewSiteDialog company={company} onClose={(id) => { setCreating(false); if (id) navigate(id); }} />}
    </div>
  );
}

const siteName = (s: SiteRow, lang: 'en' | 'ur') => (s.locationName?.[lang] ?? s.locationName?.en ?? s.locationCode ?? s.locationId);

function NewSiteDialog({ company, onClose }: { company: string; onClose: (id: string | null) => void }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const refusal = useRefusal();
  const client = useQueryClient();
  const manager = can('hrm.attendance_sites.manage');
  const locations = useQuery({ queryKey: [...KEY, 'locations', company], queryFn: ({ signal }) => sitesApi.locations(company, signal) });
  const [location, setLocation] = useState('');
  const [kind, setKind] = useState<string>(manager ? 'office' : 'temporary_field');
  const [temporary, setTemporary] = useState(!manager);
  const [expiryDay, setExpiryDay] = useState<CalendarDate | null>(null);
  const [expiryTime, setExpiryTime] = useState('18:00');
  const [note, setNote] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const expiresAt = temporary && expiryDay && /^\d{2}:\d{2}$/.test(expiryTime) ? new Date(`${expiryDay.toString()}T${expiryTime}:00`).toISOString() : null;
  const save = useMutation({
    mutationFn: () => sitesApi.create({ companyId: company, locationId: location, kind, temporary, expiresAt, note: note.trim() || undefined }),
    onSuccess: async (row) => { await client.invalidateQueries({ queryKey: KEY }); onClose(row.id); },
    onError: (e) => setProblem(refusal(e)),
  });
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (
    <Dialog title={t('site.new.title')} isOpen onOpenChange={(open) => { if (!open) onClose(null); }}
      actions={(close) => (<>
        <Button variant="quiet" onPress={close}>{t('site.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!writable || location === '' || (temporary && !expiresAt)} onPress={() => { setProblem(null); save.mutate(); }}>{t('site.save')}</Button>
      </>)}>
      {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
      <p className="erp-small erp-muted">{t('site.new.help')}</p>
      <SelectField label={t('site.col.location')} isRequired value={location} onChange={setLocation}
        options={[{ id: '', label: t('site.choose') }, ...(locations.data?.items ?? []).map((l) => ({ id: l.id, label: `${l.code} · ${l.nameI18n[lang] ?? l.nameI18n.en ?? ''}` }))]} />
      <SelectField label={t('site.col.kind')} value={kind} onChange={setKind} options={SITE_KINDS.map((k) => ({ id: k, label: t(`site.kind.${k}` as MessageKey) }))} />
      <CheckboxField label={t('site.temporary.ask')} isSelected={temporary} isDisabled={!manager} onChange={setTemporary} />
      {temporary && (<>
        <DateField label={t('site.expires.day')} isRequired value={expiryDay} onChange={(v) => setExpiryDay(v as CalendarDate | null)} />
        <TextField label={t('site.expires.time')} help={t('site.expires.time.help')} value={expiryTime} onChange={setExpiryTime} />
      </>)}
      <TextAreaField label={t('site.note')} value={note} onChange={setNote} maxLength={2000} />
    </Dialog>
  );
}

// ------------------------------------------------------------------ one site

function SitePage() {
  const { id = '' } = useParams();
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const refusal = useRefusal();
  const detail = useQuery({ queryKey: [...KEY, 'one', id], queryFn: ({ signal }) => sitesApi.get(id, signal) });
  const lang = locale === 'ur' ? 'ur' : 'en';
  useDocumentTitle(detail.data ? siteName(detail.data.site, lang) : t('site.title'));
  if (detail.isPending) return <div className="erp-page"><Skeleton /></div>;
  if (detail.data === undefined || lost(detail)) return <div className="erp-page"><PageHeader title={t('site.title')} /><ErrorPanel title={t('site.loadError')} message={refusal(detail.error)} /></div>;
  const d = detail.data;
  const s = d.site;
  return (
    <div className="erp-page">
      <PageHeader title={siteName(s, lang)} description={`${t(`site.kind.${s.kind}` as MessageKey)} · ${s.locationCode ?? ''}`} />
      <div className="erp-stack">
        <StaleNote query={detail} />
        <section className="erp-card erp-stack" aria-labelledby="site-life">
          <h2 id="site-life" className="erp-h2">{t('site.life')}</h2>
          <div className="erp-row erp-wrap">
            <StatusChip status={STATUS_CHIP[s.status] ?? 'draft'} label={t(`site.status.${s.status}` as MessageKey)} />
            {s.effectiveFrom && <span>{t('site.from', { day: formatDate(s.effectiveFrom, lang, 'UTC') })}</span>}
            {s.effectiveTo && <span>{t('site.to', { day: formatDate(s.effectiveTo, lang, 'UTC') })}</span>}
            {s.temporary && s.expiresAt && <span>{t('site.expires', { at: formatDateTime(s.expiresAt, lang, timeZone, numbers) })}</span>}
          </div>
          {s.status === 'pending' && <Banner tone="info" title={t('site.pending')}>{null}</Banner>}
          {s.endReason && <p className="erp-small erp-muted">{t('site.endReason', { reason: s.endReason === 'expired' ? t('site.expired') : s.endReason })}</p>}
          {s.note && <p dir="auto">{s.note}</p>}
          <Lifecycle detail={d} />
        </section>
        <Boundaries detail={d} />
        {d.applicability && <Applicability detail={d} />}
      </div>
    </div>
  );
}

/**
 * Kind, note and the last moment of a temporary site (S1.97, FR-HRM-ATT-23); the location and the dates have their own actions. Only what was changed here is sent: the rest is what the site says now, not what it said when
 * the form was filled (R-3087).
 */
function ChangeSiteDialog({ site, onClose }: { site: SiteRow; onClose: () => void }) {
  const { t } = useText();
  const { timeZone, locale, numbers } = useLocaleSettings();
  const toast = useToast();
  const client = useQueryClient();
  const reread = () => client.invalidateQueries({ queryKey: KEY });
  const change = useChange(useAnswerWords(t('site.error.generic')), reread);
  const [was] = useState({ kind: site.kind, note: site.note ?? '', expiresAt: site.expiresAt ?? null });
  const ends = was.expiresAt ? parseAbsolute(was.expiresAt, timeZone) : null;
  const first = { day: ends ? toCalendarDate(ends).toString() : '', time: ends ? toTime(ends).toString().slice(0, 5) : '' };
  const [kind, setKind] = useState(was.kind);
  const [note, setNote] = useState(was.note);
  const [day, setDay] = useState<CalendarDate | null>(ends ? toCalendarDate(ends) : null);
  const [time, setTime] = useState(first.time);
  const moment = day && /^([01]\d|2[0-3]):[0-5]\d$/.test(time) ? zonedToIso(day.toString(), time, timeZone) : null;
  const moved = (day?.toString() ?? '') !== first.day || time !== first.time;
  const save = () => {
    void change.run(() => sitesApi.update(site.id, { kind: keepOr(was.kind, kind, site.kind), note: keepOr(was.note, note.trim(), site.note ?? ''), ...(site.temporary && moved ? { expiresAt: moment } : {}), rowVersion: site.rowVersion }),
      async () => { toast.success(t('site.saved')); onClose(); await reread(); });
  };
  const at = (iso: string | null | undefined) => (iso ? formatDateTime(iso, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
  const name = (k: string) => t(`site.kind.${k}` as MessageKey);
  return (
    <Dialog title={t('site.change.title')} isOpen onOpenChange={(open) => { if (!open && !change.busy) onClose(); }}
      actions={() => (<>
        <Button variant="quiet" isDisabled={change.busy} onPress={onClose}>{t('site.cancel')}</Button>
        <Button variant="primary" isPending={change.busy} isDisabled={site.temporary && moment === null} onPress={save}>{t('site.save')}</Button>
      </>)}>
      {change.problem && <Banner tone="danger" title={change.problem}>{null}</Banner>}
      <Meanwhile values={[[t('site.col.kind'), name(was.kind), name(kind), name(site.kind)], [t('site.note'), was.note, note.trim(), site.note ?? ''], [t('site.expires.day'), at(was.expiresAt), at(moved ? moment : was.expiresAt), at(site.expiresAt)]]} />
      <SelectField label={t('site.col.kind')} value={kind} onChange={setKind} options={SITE_KINDS.map((k) => ({ id: k, label: name(k) }))} />
      {site.temporary && (<>
        <DateField label={t('site.expires.day')} isRequired value={day} onChange={(v) => setDay(v as CalendarDate | null)} />
        <TextField label={t('site.expires.time')} help={t('site.expires.time.help')} value={time} onChange={setTime} />
      </>)}
      <TextAreaField label={t('site.note')} value={note} onChange={setNote} maxLength={2000} />
    </Dialog>
  );
}

function Lifecycle({ detail }: { detail: SiteDetail }) {
  const { t } = useText();
  const { can, writable, me } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const s = detail.site;
  const [changing, setChanging] = useState(false);
  const [dialog, setDialog] = useState<'activate' | 'deactivate' | 'archive' | null>(null);
  const [day, setDay] = useState<CalendarDate | null>(toDate(detail.today));
  const [reason, setReason] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const act = useMutation({
    mutationFn: () => dialog === 'activate' ? sitesApi.activate(s.id, { from: s.status === 'draft' ? day?.toString() : undefined, rowVersion: s.rowVersion })
      : dialog === 'deactivate' ? sitesApi.deactivate(s.id, { from: day?.toString(), reason: reason.trim(), rowVersion: s.rowVersion })
      : sitesApi.archive(s.id, { reason: reason.trim(), rowVersion: s.rowVersion }),
    onSuccess: async (row) => {
      toast.success(row.status === 'pending' ? t('site.sentForApproval') : t('site.saved'));
      setDialog(null);
      await client.invalidateQueries({ queryKey: KEY });
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const manager = can('hrm.attendance_sites.manage');
  const own = s.temporary && can('hrm.attendance_sites.temporary');
  const buttons: { key: 'activate' | 'deactivate' | 'archive'; show: boolean }[] = [
    { key: 'activate', show: (s.status === 'draft' && (manager || own)) || (s.status === 'inactive' && manager && !!s.effectiveTo && s.effectiveTo > detail.today) },
    { key: 'deactivate', show: s.status === 'active' && manager },
    { key: 'archive', show: manager && (s.status === 'draft' || (s.status === 'inactive' && !!s.effectiveTo && s.effectiveTo <= detail.today)) },
  ];
  // S1.97: what the server lets a person change: HR everything but a waiting or archived site, a supervisor the temporary one they made while it is a draft.
  const mayChange = s.status !== 'pending' && s.status !== 'archived' && (manager || (own && s.status === 'draft' && s.createdBy === me.userId));
  return (
    <>
      <div className="erp-row erp-wrap">
        {mayChange && <Button variant="secondary" isDisabled={!writable} onPress={() => setChanging(true)}>{t('site.change')}</Button>}
        {buttons.filter((b) => b.show).map((b) => (
          <Button key={b.key} variant={b.key === 'activate' ? 'primary' : 'secondary'} isDisabled={!writable} onPress={() => { setProblem(null); setReason(''); setDialog(b.key); }}>{t(`site.${b.key}` as MessageKey)}</Button>
        ))}
      </div>
      {changing && <ChangeSiteDialog site={s} onClose={() => setChanging(false)} />}
      {dialog && (
        <Dialog title={t(`site.${dialog}.title` as MessageKey)} isOpen onOpenChange={(open) => { if (!open) setDialog(null); }}
          actions={(close) => (<>
            <Button variant="quiet" onPress={close}>{t('site.cancel')}</Button>
            <Button variant="primary" isPending={act.isPending} isDisabled={!writable || (dialog !== 'activate' && reason.trim() === '')} onPress={() => { setProblem(null); act.mutate(); }}>{t(`site.${dialog}` as MessageKey)}</Button>
          </>)}>
          {problem && <Banner tone="danger" title={problem}>{null}</Banner>}
          <p className="erp-small erp-muted">{t(`site.${dialog}.help` as MessageKey)}</p>
          {(dialog === 'deactivate' || (dialog === 'activate' && s.status === 'draft')) && <DateField label={t('site.day')} value={day} onChange={(v) => setDay(v as CalendarDate | null)} />}
          {dialog !== 'activate' && <TextAreaField label={t('site.reason')} isRequired value={reason} onChange={setReason} maxLength={2000} />}
        </Dialog>
      )}
    </>
  );
}

// ------------------------------------------------------------------ boundaries

const toMapShape = (f: { id: string; geometry: Geometry }, label: string, tone: MapShape['tone']): MapShape => ({
  id: f.id, kind: f.geometry.shape, center: f.geometry.center, radiusM: f.geometry.radiusM, vertices: f.geometry.vertices, label, tone,
});

/** "24.8607, 67.0011" per line into points; null when a line is not two numbers. */
export function parseVertices(text: string): MapPoint[] | null {
  const lines = text.split(/\r?\n/).map((l) => l.trim()).filter((l) => l !== '');
  const points = lines.map((l) => l.split(/[,\s]+/).filter((x) => x !== '').map(Number));
  const out: MapPoint[] = [];
  for (const [latitude, longitude, ...rest] of points) {
    if (latitude === undefined || longitude === undefined || rest.length > 0 || !Number.isFinite(latitude) || !Number.isFinite(longitude)) return null;
    out.push({ latitude, longitude });
  }
  return out;
}

function Boundaries({ detail }: { detail: SiteDetail }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const texts = useMapTexts();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const s = detail.site;
  const lang = locale === 'ur' ? 'ur' : 'en';
  const fences = detail.fences ?? [];
  const editable = can('hrm.geo_fences.manage') && s.status !== 'archived';
  const [shape, setShape] = useState<'circle' | 'polygon'>('circle');
  const [fenceNo, setFenceNo] = useState('');
  const [lat, setLat] = useState('');
  const [lon, setLon] = useState('');
  const [radius, setRadius] = useState(detail.limits.minRadiusM ? String(detail.limits.minRadiusM) : '100');
  const [corners, setCorners] = useState('');
  const [from, setFrom] = useState<CalendarDate | null>(null);
  const [label, setLabel] = useState('');
  const [source, setSource] = useState<'drawn' | 'typed' | 'imported'>('typed');
  const [check, setCheck] = useState<{ problems: string[]; overlaps: Overlap[] } | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const [file, setFile] = useState<{ name: string | null; geometry: Geometry }[] | null>(null);

  const draft: FenceInput | null = useMemo(() => {
    if (shape === 'circle') {
      const c = { latitude: Number(lat), longitude: Number(lon) };
      return lat.trim() !== '' && lon.trim() !== '' && Number.isFinite(c.latitude) && Number.isFinite(c.longitude) && Number(radius) > 0 ? { shape, center: c, radiusM: Number(radius) } : null;
    }
    const vertices = parseVertices(corners);
    return vertices && vertices.length > 0 ? { shape, vertices } : null;
  }, [shape, lat, lon, radius, corners]);

  const shapes: MapShape[] = [
    ...fences.filter((f) => !f.withdrawn && (f.inForce || f.validFrom > detail.today)).map((f) =>
      toMapShape(f, t('site.fence.label', { no: f.fenceNo, version: f.versionNo, name: f.label ?? '' }), f.inForce ? 'primary' : 'muted')),
    ...(draft ? [{ id: 'draft', kind: draft.shape, center: draft.center ?? null, radiusM: draft.radiusM ?? null, vertices: draft.vertices ?? [], label: t('site.fence.draft'), tone: 'draft' as const }] : []),
  ];
  const pick = (p: MapPoint) => {
    setSource('drawn');
    setCheck(null);
    if (shape === 'circle') { setLat(String(p.latitude)); setLon(String(p.longitude)); }
    else setCorners((c) => `${c.trim() === '' ? '' : `${c.trim()}\n`}${p.latitude}, ${p.longitude}`);
  };
  const body = (): FenceInput => ({ ...(draft ?? { shape }), fenceNo: fenceNo === '' ? null : Number(fenceNo), validFrom: from?.toString() ?? null, label: label.trim() || undefined, source });
  const verify = useMutation({
    mutationFn: () => sitesApi.checkFence({ ...body(), companyId: s.companyId, siteId: s.id }),
    onSuccess: (a) => setCheck({ problems: Object.values(a.problems).flat(), overlaps: a.overlaps }),
    onError: (e) => setProblem(refusal(e)),
  });
  const save = useMutation({
    mutationFn: () => sitesApi.addFence(s.id, body()),
    onSuccess: async (a) => {
      toast.success(a.overlaps.length > 0 ? t('site.fence.savedOverlap', { count: a.overlaps.length }) : t('site.fence.saved'));
      setLat(''); setLon(''); setCorners(''); setCheck(null); setFile(null); setLabel('');
      await client.invalidateQueries({ queryKey: KEY });
    },
    onError: (e) => setProblem(refusal(e)),
  });
  const withdraw = useMutation({
    mutationFn: (f: FenceRow) => sitesApi.withdrawFence(f.id, f.rowVersion),
    onSuccess: async () => { toast.success(t('site.fence.withdrawn')); await client.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => setProblem(refusal(e)),
  });
  const read = useMutation({
    mutationFn: (text: string) => sitesApi.readFile(s.companyId, text),
    onSuccess: (a) => { if (a.valid) setFile(a.shapes); else setProblem(a.problems.map((p) => `${p.path}: ${p.key}`).join('; ')); },
    onError: (e) => setProblem(refusal(e)),
  });
  const takeImported = (g: Geometry, name: string | null) => {
    setShape(g.shape); setSource('imported'); setCheck(null); setLabel(name ?? '');
    if (g.shape === 'circle' && g.center) { setLat(String(g.center.latitude)); setLon(String(g.center.longitude)); setRadius(String(g.radiusM ?? '')); }
    else setCorners(g.vertices.map((v) => `${v.latitude}, ${v.longitude}`).join('\n'));
  };
  const numbers = [...new Set(fences.map((f) => f.fenceNo))].sort((a, b) => a - b);

  return (
    <section className="erp-card erp-stack" aria-labelledby="site-fences">
      <h2 id="site-fences" className="erp-h2">{t('site.fences')}</h2>
      {detail.fences === null ? <p className="erp-small erp-muted">{t('site.fences.hidden')}</p> : (<>
        <MapView label={t('site.map.label', { site: siteName(s, lang) })} shapes={shapes} tileUrl={detail.map.tileUrl} attribution={detail.map.attribution} texts={texts}
          onPick={editable && writable ? pick : undefined} />
        {problem && <Banner tone="danger" title={problem} onDismiss={() => setProblem(null)}>{null}</Banner>}
        {editable && (
          <fieldset className="erp-fieldset erp-stack">
            <legend className="erp-label">{t('site.fence.add')}</legend>
            <p className="erp-small erp-muted">{t('site.fence.help')}</p>
            <div className="erp-row erp-wrap">
              <SelectField label={t('site.fence.shape')} value={shape} onChange={(v) => { setShape(v as 'circle' | 'polygon'); setCheck(null); }}
                options={[{ id: 'circle', label: t('site.shape.circle') }, { id: 'polygon', label: t('site.shape.polygon') }]} />
              <SelectField label={t('site.fence.number')} value={fenceNo} onChange={setFenceNo}
                options={[{ id: '', label: t('site.fence.newNumber') }, ...numbers.map((n) => ({ id: String(n), label: t('site.fence.changeNumber', { no: n }) }))]} />
              <DateField label={t('site.fence.from')} help={t('site.fence.from.help')} value={from} onChange={(v) => setFrom(v as CalendarDate | null)} />
            </div>
            {shape === 'circle' ? (
              <div className="erp-row erp-wrap">
                <TextField label={t('site.lat')} inputMode="text" value={lat} onChange={(v) => { setLat(v); setSource('typed'); setCheck(null); }} />
                <TextField label={t('site.lon')} inputMode="text" value={lon} onChange={(v) => { setLon(v); setSource('typed'); setCheck(null); }} />
                <TextField label={t('site.radius')} inputMode="text" value={radius} onChange={(v) => { setRadius(v); setCheck(null); }}
                  help={detail.limits.minRadiusM || detail.limits.maxRadiusM ? t('site.radius.limits', { min: detail.limits.minRadiusM ?? '–', max: detail.limits.maxRadiusM ?? '–' }) : undefined} />
              </div>
            ) : (
              <TextAreaField label={t('site.corners')} help={t('site.corners.help')} value={corners} onChange={(v) => { setCorners(v); setSource('typed'); setCheck(null); }} />
            )}
            <TextField label={t('site.fence.name')} value={label} onChange={setLabel} maxLength={200} />
            <div className="erp-field">
              <label className="erp-label" htmlFor="site-geojson">{t('site.file')}</label>
              <input id="site-geojson" type="file" accept=".geojson,.json,application/geo+json,application/json"
                onChange={async (e) => { const f = e.target.files?.[0]; if (f) read.mutate(await f.text()); }} />
              <p className="erp-small erp-muted">{t('site.file.help')}</p>
            </div>
            {file && file.length > 0 && (
              <ul className="erp-stack">
                {file.map((f, i) => (
                  <li key={i} className="erp-row erp-wrap">
                    <span>{f.name ?? t('site.file.unnamed', { n: i + 1 })} · {t(`site.shape.${f.geometry.shape}` as MessageKey)}</span>
                    <Button variant="secondary" onPress={() => takeImported(f.geometry, f.name)}>{t('site.file.use')}</Button>
                  </li>
                ))}
              </ul>
            )}
            {check && (check.problems.length > 0
              ? <Banner tone="danger" title={t('site.check.problems')}>{check.problems.map((k) => <div key={k}>{t(k as MessageKey)}</div>)}</Banner>
              : check.overlaps.length > 0
                ? <Banner tone="warning" title={t('site.check.overlaps')}>{check.overlaps.map((o) => <div key={`${o.siteId}${o.fenceNo}`}>{t('site.check.overlap', { site: o.locationCode ?? o.siteId, no: o.fenceNo })}</div>)}</Banner>
                : <Banner tone="success" title={t('site.check.ok')}>{null}</Banner>)}
            <div className="erp-row erp-wrap">
              <Button variant="secondary" isDisabled={!draft} isPending={verify.isPending} onPress={() => { setProblem(null); verify.mutate(); }}>{t('site.check')}</Button>
              <Button variant="primary" isDisabled={!draft || !writable} isPending={save.isPending} onPress={() => { setProblem(null); save.mutate(); }}>{t('site.fence.save')}</Button>
            </div>
          </fieldset>
        )}
        <table className="erp-table erp-table-stack">
          <caption>{t('site.versions')}</caption>
          <thead><tr>
            <th scope="col">{t('site.fence.number')}</th><th scope="col">{t('site.version')}</th><th scope="col">{t('site.fence.shape')}</th><th scope="col">{t('site.fence.from')}</th>
            <th scope="col">{t('site.col.to')}</th><th scope="col">{t('site.col.status')}</th><th scope="col">{t('site.col.actions')}</th>
          </tr></thead>
          <tbody>
            {fences.length === 0 && <tr><td colSpan={7}>{t('site.fences.none')}</td></tr>}
            {fences.map((f) => (
              <tr key={f.id}>
                <th scope="row">{f.fenceNo}{f.label ? ` · ${f.label}` : ''}</th><td>{f.versionNo}</td><td>{t(`site.shape.${f.geometry.shape}` as MessageKey)}</td>
                <td>{formatDate(f.validFrom, lang, 'UTC')}</td><td>{f.validTo ? formatDate(f.validTo, lang, 'UTC') : ''}</td>
                <td>{t(f.withdrawn ? 'site.fence.isWithdrawn' : f.inForce ? 'site.fence.inForce' : f.validFrom > detail.today ? 'site.fence.future' : 'site.fence.ended')}</td>
                <td>{f.canWithdraw && editable && <Button variant="quiet" isDisabled={!writable} onPress={() => withdraw.mutate(f)}>{t('site.fence.withdraw')}</Button>}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </>)}
    </section>
  );
}

// ------------------------------------------------------------------ applicability

function Applicability({ detail }: { detail: SiteDetail }) {
  const { t } = useText();
  const { can, writable } = useShell();
  const { locale } = useLocaleSettings();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const types = useTypes();
  const s = detail.site;
  const lang = locale === 'ur' ? 'ur' : 'en';
  const rows = detail.applicability ?? [];
  const manage = can('hrm.site_applicability.manage') && s.status !== 'archived';
  const [kind, setKind] = useState<'primary' | 'secondary'>('primary');
  const [conditions, setConditions] = useState<DraftCondition[]>([]);
  const [precedence, setPrecedence] = useState('10');
  const [from, setFrom] = useState<CalendarDate | null>(toDate(detail.today));
  const [to, setTo] = useState<CalendarDate | null>(null);
  const [preview, setPreview] = useState<PeopleAnswer | null>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const names = { records: {}, customFields: [], employeeTypes: types.data?.employeeTypes ?? [] };
  const rule = (): { conditions: RuleCondition[] } => ({ conditions: (toInputs([{ key: 'rule', policyId: '', precedence: 1, conditions }])[0]?.rule.conditions ?? []) as RuleCondition[] });
  const people = useQuery({ queryKey: [...KEY, 'people', s.id], queryFn: ({ signal }) => sitesApi.employees(s.id, undefined, signal), enabled: s.status === 'active' || s.status === 'inactive' });
  const invalidate = () => client.invalidateQueries({ queryKey: KEY });
  const add = useMutation({
    mutationFn: () => sitesApi.addApplicability(s.id, { kind, rule: rule(), precedence: Number(precedence), validFrom: from?.toString() ?? detail.today, validTo: to?.toString() ?? null }),
    onSuccess: async () => { toast.success(t('site.who.saved')); setConditions([]); setPreview(null); await invalidate(); },
    onError: (e) => setProblem(refusal(e)),
  });
  const look = useMutation({ mutationFn: () => sitesApi.preview(s.companyId, rule(), from?.toString()), onSuccess: setPreview, onError: (e) => setProblem(refusal(e)) });
  const end = useMutation({ mutationFn: (r: ApplicabilityRow) => sitesApi.endApplicability(r.id, detail.today, r.rowVersion), onSuccess: invalidate, onError: (e) => setProblem(refusal(e)) });
  const remove = useMutation({ mutationFn: (r: ApplicabilityRow) => sitesApi.removeApplicability(r.id, r.rowVersion), onSuccess: invalidate, onError: (e) => setProblem(refusal(e)) });
  const describe = (r: ApplicabilityRow) => r.employmentId ? t('site.who.one') : (r.rule?.conditions.length ?? 0) === 0 ? t('site.who.everyone')
    : (r.rule?.conditions ?? []).map((c) => `${t(`site.attr.${c.attribute}` as MessageKey)} ${t(`site.op.${c.operator}` as MessageKey)} ${c.values.length}`).join(' · ');
  return (
    <section className="erp-card erp-stack" aria-labelledby="site-who">
      <h2 id="site-who" className="erp-h2">{t('site.who')}</h2>
      {problem && <Banner tone="danger" title={problem} onDismiss={() => setProblem(null)}>{null}</Banner>}
      <table className="erp-table erp-table-stack">
        <caption className="erp-sr-only">{t('site.who')}</caption>
        <thead><tr>
          <th scope="col">{t('site.who.kind')}</th><th scope="col">{t('site.who.target')}</th><th scope="col">{t('site.who.precedence')}</th>
          <th scope="col">{t('site.col.from')}</th><th scope="col">{t('site.col.to')}</th><th scope="col">{t('site.col.actions')}</th>
        </tr></thead>
        <tbody>
          {rows.length === 0 && <tr><td colSpan={6}>{t('site.who.none')}</td></tr>}
          {rows.map((r) => (
            <tr key={r.id}>
              <th scope="row">{t(`site.who.${r.kind}` as MessageKey)}</th><td>{describe(r)}</td><td>{r.precedence}</td>
              <td>{formatDate(r.validFrom, lang, 'UTC')}</td><td>{r.validTo ? formatDate(r.validTo, lang, 'UTC') : ''}</td>
              <td>
                {manage && r.canRemove && <Button variant="quiet" isDisabled={!writable} onPress={() => remove.mutate(r)}>{t('site.who.remove')}</Button>}
                {manage && !r.canRemove && (!r.validTo || r.validTo > detail.today) && <Button variant="quiet" isDisabled={!writable} onPress={() => end.mutate(r)}>{t('site.who.end')}</Button>}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {manage && (
        <fieldset className="erp-fieldset erp-stack">
          <legend className="erp-label">{t('site.who.add')}</legend>
          <div className="erp-row erp-wrap">
            <SelectField label={t('site.who.kind')} value={kind} onChange={(v) => setKind(v as 'primary' | 'secondary')}
              options={[{ id: 'primary', label: t('site.who.primary') }, { id: 'secondary', label: t('site.who.secondary') }]} />
            <TextField label={t('site.who.precedence')} help={t('site.who.precedence.help')} inputMode="numeric" value={precedence} onChange={setPrecedence} />
            <DateField label={t('site.col.from')} value={from} onChange={(v) => setFrom(v as CalendarDate | null)} />
            <DateField label={t('site.col.to')} value={to} onChange={(v) => setTo(v as CalendarDate | null)} />
          </div>
          <RuleEditor type={{ attributes: ATTRIBUTES } as PolicyType} companyId={s.companyId} names={names} conditions={conditions} error={null} onChange={(c) => { setConditions(c); setPreview(null); }} />
          {preview && (
            <Banner tone="info" title={t('site.who.reaches', { count: preview.total })}>
              <ul>{preview.people.slice(0, 20).map((p) => <li key={p.employmentId}>{p.employeeNo}{p.name ? ` · ${p.name}` : ''}</li>)}</ul>
              {preview.total > 20 && <p className="erp-small">{t('site.who.more', { count: preview.total - Math.min(20, preview.people.length) })}</p>}
            </Banner>
          )}
          <div className="erp-row erp-wrap">
            <Button variant="secondary" isPending={look.isPending} onPress={() => { setProblem(null); look.mutate(); }}>{t('site.who.preview')}</Button>
            <Button variant="primary" isDisabled={!writable || !/^\d+$/.test(precedence)} isPending={add.isPending} onPress={() => { setProblem(null); add.mutate(); }}>{t('site.who.save')}</Button>
          </div>
        </fieldset>
      )}
      {people.data && (
        <div className="erp-stack">
          <h3 className="erp-h3">{t('site.people', { primary: people.data.primary ?? 0, secondary: people.data.secondary ?? 0 })}</h3>
          {people.data.people.length === 0 ? <p className="erp-small erp-muted">{t('site.people.none')}</p> : (
            <table className="erp-table erp-table-stack">
              <caption className="erp-sr-only">{t('site.people.caption')}</caption>
              <thead><tr><th scope="col">{t('site.people.no')}</th><th scope="col">{t('site.people.name')}</th><th scope="col">{t('site.who.kind')}</th></tr></thead>
              <tbody>
                {people.data.people.map((p) => (
                  <tr key={p.employmentId}><th scope="row">{p.employeeNo}</th><td>{p.name ?? ''}</td><td>{p.role ? t(`site.who.${p.role}` as MessageKey) : ''}</td></tr>
                ))}
              </tbody>
            </table>
          )}
          {people.data.notShown > 0 && <p className="erp-small erp-muted">{t('site.people.notShown', { count: people.data.notShown })}</p>}
        </div>
      )}
    </section>
  );
}
