// Shared fixtures of the location screen tests (slice S1.64c): the shell and the stubbed server come from the expense kit (a shell with chosen permissions, a server that
// records every call); here are the answers the location endpoints give. Every position is fictional.
import type { Evidence, MapAnswer, MapPointRow, NoticeVersion, OwnExceptionRow, OwnLocation, PurposeRow } from '../../api/location';

export { COMPANY, json, problem, posts, sent, serve, shell, show } from './expense-test-kit';

export const SITE = { siteId: 's1', locationId: 'l1', code: 'KHI-F', name: { en: 'Karachi factory', ur: 'کراچی فیکٹری' }, status: 'active', centre: { latitude: 24.8607, longitude: 67.0011 } };

export const point = (extra: Partial<MapPointRow> = {}): MapPointRow => ({
  eventId: 'ev1', employmentId: 'e1', employeeNo: 'E-101', workDate: '2027-03-10', capturedAt: '2027-03-10T04:05:00Z', direction: 'in', result: 'outside', atFieldDuty: false, siteId: 's1',
  syncedLater: false, exception: { id: 'x1', kind: 'outside_fence', status: 'open' }, distanceM: 420, latitude: 24.865, longitude: 67.015, accuracyM: null, cell: '24.86,67.01', ...extra,
});

export const mapAnswer = (extra: Partial<MapAnswer> = {}): MapAnswer => ({
  companyId: '00000000-0000-7000-8000-000000000001', from: '2027-03-10', to: '2027-03-10', oneDay: true, precision: 'grid', evidence: true, truncated: false,
  map: { tileUrl: null, attribution: null }, sites: [SITE],
  counts: { points: 1, people: 1, inside: 0, outside: 1, atFieldDuty: 0, exceptions: 1, openExceptions: 1, syncedLater: 0 }, points: [point()], ...extra,
});

export const evidence = (extra: Partial<Evidence> = {}): Evidence => ({
  eventId: 'ev1', employmentId: 'e1', employeeNo: 'E-101', workDate: '2027-03-10', capturedAt: '2027-03-10T04:05:00Z', deviceTime: '2027-03-10T04:05:02Z', receivedAt: '2027-03-10T04:05:03Z',
  direction: 'in', duplicate: false, locationStatus: 'ok', result: 'outside', atFieldDuty: false, mode: 'B', policyVersionId: 'p1', siteId: 's1', fenceId: 'f1', distanceM: 420, distanceBand: 'medium',
  networkStatus: 'online', syncedLater: false, platform: 'android', appVersion: '1.1.0', riskFlags: { mock_reported: false, clock_skew: true }, reason: 'Gate 2 was closed',
  position: null, cell: '24.86,67.01', retentionUntil: '2027-09-10', purgedAt: null, purgeReason: null,
  exception: { id: 'x1', kind: 'outside_fence', status: 'open', severity: 'medium', review: 'hr', distanceM: 420, decidedAt: null }, ...extra,
});

export const USE = { version: 1, titleKey: 'hrm.location.use.title', bodyKey: 'hrm.location.use.body', acknowledged: false, acknowledgedAt: null };

export const purpose = (extra: Partial<PurposeRow> = {}): PurposeRow => ({
  id: 'pp1', code: 'punch_position', dataCategory: 'Position of a phone punch', purpose: 'To check attendance at an authorised workplace', legalBasis: null, retentionMonths: null,
  accessRoles: [], reviewDate: null, note: null, status: 'to_review', reviewedAt: null, reviewedBy: null, rowVersion: 1, ...extra,
});

export const notice = (extra: Partial<NoticeVersion> = {}): NoticeVersion => ({
  versionNo: 1, status: 'published', publishedAt: '2027-03-01T05:00:00Z', acknowledgements: 12,
  texts: [{ id: 'n1', language: 'en', title: 'How we use your location', body: 'Your position is checked at each phone punch.' }, { id: 'n2', language: 'ur', title: 'آپ کا مقام', body: 'ہر پنچ پر مقام دیکھا جاتا ہے۔' }],
  ...extra,
});

export const ownLocation = (extra: Partial<OwnLocation> = {}): OwnLocation => ({
  eventId: 'ev1', workDate: '2027-03-10', capturedAt: '2027-03-10T04:05:00Z', receivedAt: '2027-03-10T06:00:00Z', syncedLater: true, direction: 'in', duplicate: false, result: 'outside', atFieldDuty: false,
  distanceBand: 'medium', distanceM: 420, siteId: 's1', mode: 'B', position: { latitude: 24.865, longitude: 67.015, accuracyM: 12 }, exception: { id: 'x1', kind: 'outside_fence', status: 'open', severity: 'medium', review: 'manager', decidedAt: null },
  ...extra,
});

export const ownException = (extra: Partial<OwnExceptionRow> = {}): OwnExceptionRow => ({
  id: 'x1', workDate: '2027-03-10', eventId: 'ev1', kind: 'outside_fence', status: 'open', severity: 'medium', review: 'manager', distanceM: 420, reason: 'Gate 2 was closed',
  instanceId: 'w1', decidedAt: null, rowVersion: 4, reviewStatus: 'returned', ...extra,
});
