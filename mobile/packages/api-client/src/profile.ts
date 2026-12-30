// The profile functions of the app's client layer (slice S1.68c Build items 12 to 15; FR-HRM-MOB-60 to -63, EMP-08, SSP-04, OFF-01, MUX-08, MUX-09; R-1110 to R-1119).
// It holds NO business rule (MOB-02, GHR-12): it reads the server's profile, one's own payment accounts, the rules of change requests and the requests themselves, and builds the
// requests the S1.26a endpoints take. Whether a change applies at once or waits for HR, whether a value is acceptable and who may approve it (never the person themself, FR-XM-32) are
// the server's answers, shown in plain words. A draft is only the person's form values on the phone; sending needs a connection (R-1114).
import type { ApiClient } from './client.ts';
import type { KeyValueStore } from './types.ts';
import type { Tone } from './attendance.ts';
import type { Uploader } from './uploads.ts';
import { withdrawLeave } from './leave.ts';

const ROOT = '/api/hrm/me';
/** The owner type the profile photo's file is uploaded to; the id is the person (R-1111). */
export const PHOTO_OWNER_TYPE = 'hrm.person_photos';

const str = (v: unknown): string | null => (typeof v === 'string' && v.length > 0 ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const obj = (v: unknown): Record<string, unknown> => (typeof v === 'object' && v !== null && !Array.isArray(v) ? (v as Record<string, unknown>) : {});
const list = (v: unknown): Record<string, unknown>[] => (Array.isArray(v) ? v.filter((x): x is Record<string, unknown> => typeof x === 'object' && x !== null) : []);
const i18n = (v: unknown): Record<string, string> => Object.fromEntries(Object.entries(obj(v)).filter((e): e is [string, string] => typeof e[1] === 'string'));
const strings = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string') : []);

// ------------------------------------------------------------------ the profile (item 12)
export interface ProfileView {
  employmentId: string;
  employeeNo: string;
  status: string;
  employeeType: string;
  joiningDate: string | null;
  confirmationDate: string | null;
  expectedEndDate: string | null;
  person: { firstName: string; middleName: string | null; lastName: string | null; nameLocal: string | null; gender: string | null; dateOfBirth: string | null; maritalStatus: string | null; nationalityCode: string | null };
  contacts: { id: string; kind: string; value: string; isPrimary: boolean }[];
  addresses: { id: string; kind: string; address: Record<string, string>; validFrom: string | null }[];
  relations: { id: string; relation: string; fullName: string; phone: string | null; dateOfBirth: string | null; isDependent: boolean; isEmergencyContact: boolean }[];
  /** Always masked by the server: the last digits only. */
  identifiers: { id: string; kind: string; countryCode: string | null; last4: string | null; expiryDate: string | null }[];
}

export function readProfile(raw: unknown): ProfileView {
  const p = obj(raw);
  const person = obj(p.person);
  return {
    employmentId: str(p.employmentId) ?? '', employeeNo: str(p.employeeNo) ?? '', status: str(p.status) ?? '', employeeType: str(p.employeeType) ?? '',
    joiningDate: str(p.joiningDate), confirmationDate: str(p.confirmationDate), expectedEndDate: str(p.expectedEndDate),
    person: {
      firstName: str(person.firstName) ?? '', middleName: str(person.middleName), lastName: str(person.lastName), nameLocal: str(person.nameLocal), gender: str(person.gender),
      dateOfBirth: str(person.dateOfBirth), maritalStatus: str(person.maritalStatus), nationalityCode: str(person.nationalityCode),
    },
    contacts: list(p.contacts).map((c) => ({ id: str(c.id) ?? '', kind: str(c.kind) ?? '', value: str(c.value) ?? '', isPrimary: c.isPrimary === true })),
    addresses: list(p.addresses).map((a) => ({ id: str(a.id) ?? '', kind: str(a.kind) ?? '', address: Object.fromEntries(Object.entries(obj(a.address)).map(([k, v]) => [k, String(v ?? '')])), validFrom: str(a.validFrom) })),
    relations: list(p.relations).map((r) => ({
      id: str(r.id) ?? '', relation: str(r.relation) ?? '', fullName: str(r.fullName) ?? '', phone: str(r.phone), dateOfBirth: str(r.dateOfBirth), isDependent: r.isDependent === true, isEmergencyContact: r.isEmergencyContact === true,
    })),
    identifiers: list(p.identifiers).map((i) => ({ id: str(i.id) ?? '', kind: str(i.kind) ?? '', countryCode: str(i.countryCode), last4: str(i.last4), expiryDate: str(i.expiryDate) })),
  };
}

export interface NamedPlace {
  code: string;
  name: Record<string, string>;
}

export interface ProfileSummary {
  employmentId: string;
  job: {
    title: string;
    validFrom: string | null;
    isActing: boolean;
    position: { code: string; title: string } | null;
    grade: NamedPlace | null;
    orgUnit: NamedPlace | null;
    branch: NamedPlace | null;
    location: NamedPlace | null;
    manager: { employmentId: string; employeeNo: string; name: string } | null;
  } | null;
  qualifications: { id: string; kind: string; title: string; institution: string | null; startDate: string | null; endDate: string | null; expiryDate: string | null; gradeOrLevel: string | null }[];
  photo: { fileId: string | null; mode: 'direct' | 'approval'; waiting: boolean; personId: string };
  mobile: { documentsCacheAllowed: boolean; downloadAllowedTypes: string[]; bankRevealSeconds: number };
}

const place = (v: unknown): NamedPlace | null => {
  const p = obj(v);
  return str(p.code) ? { code: str(p.code) as string, name: i18n(p.name) } : null;
};

export function readProfileSummary(raw: unknown): ProfileSummary {
  const p = obj(raw);
  const job = p.job === null || p.job === undefined ? null : obj(p.job);
  const photo = obj(p.photo);
  const mobile = obj(p.mobile);
  const manager = job ? obj(job.manager) : {};
  const position = job ? obj(job.position) : {};
  return {
    employmentId: str(p.employmentId) ?? '',
    job: job
      ? {
          title: str(job.title) ?? '', validFrom: str(job.validFrom), isActing: job.isActing === true,
          position: str(position.code) ? { code: str(position.code) as string, title: str(position.title) ?? '' } : null,
          grade: place(job.grade), orgUnit: place(job.orgUnit), branch: place(job.branch), location: place(job.location),
          manager: str(manager.employmentId) ? { employmentId: str(manager.employmentId) as string, employeeNo: str(manager.employeeNo) ?? '', name: str(manager.name) ?? '' } : null,
        }
      : null,
    qualifications: list(p.qualifications).map((q) => ({
      id: str(q.id) ?? '', kind: str(q.kind) ?? '', title: str(q.title) ?? '', institution: str(q.institution), startDate: str(q.startDate), endDate: str(q.endDate), expiryDate: str(q.expiryDate), gradeOrLevel: str(q.gradeOrLevel),
    })),
    photo: { fileId: str(photo.fileId), mode: photo.mode === 'direct' ? 'direct' : 'approval', waiting: photo.waiting === true, personId: str(photo.personId) ?? '' },
    mobile: { documentsCacheAllowed: mobile.documentsCacheAllowed === true, downloadAllowedTypes: strings(mobile.downloadAllowedTypes), bankRevealSeconds: num(mobile.bankRevealSeconds) ?? 15 },
  };
}

export async function fetchProfile(api: ApiClient): Promise<{ profile: ProfileView; summary: ProfileSummary }> {
  const [profile, summary] = await Promise.all([api.json('GET', `${ROOT}/profile`), api.json('GET', `${ROOT}/profile/summary`)]);
  return { profile: readProfile(profile.body), summary: readProfileSummary(summary.body) };
}

/** Only the summary (the documents screens need its phone settings, not the whole profile). */
export async function fetchProfileSummary(api: ApiClient, employmentId?: string): Promise<ProfileSummary> {
  return readProfileSummary((await api.json('GET', `${ROOT}/profile/summary${employmentId ? `?employmentId=${encodeURIComponent(employmentId)}` : ''}`)).body);
}

/** The photo's bytes (a picture of the person: the server checks who may read it). */
export async function fetchPhoto(api: ApiClient, fileId: string): Promise<Uint8Array> {
  return (await api.download(`/api/doc/attachments/${encodeURIComponent(fileId)}/content`)).body;
}

// ------------------------------------------------------------------ own payment accounts (item 13)
export interface BankAccount {
  id: string;
  paymentMode: string;
  accountTitle: string | null;
  /** Masked by the server: the last digits only. */
  accountNumber: string | null;
  iban: string | null;
  validFrom: string | null;
  validTo: string | null;
  /** What goes to it: `remainder` (what is left), `percent` or `amount`, with the value as text. */
  share: string;
  value: string | null;
  bankId: string | null;
  rowVersion: number;
}

export interface BankRequest {
  id: string;
  /** `pending`, `approved`, `rejected`, `expired` or `withdrawn`. */
  status: string;
  requestedAt: string | null;
  reason: string | null;
  /** The last four characters of the accounts the pay shall go to, never more; not of one that stops. */
  last4: string[];
}

/** One's own payment accounts and the request to change them (G4, R-3620): the company says whether one may ask, a request always waits for a second person. */
export interface OwnBank {
  accounts: BankAccount[];
  upcoming: BankAccount[];
  firstDay: string;
  mayAsk: boolean;
  request: BankRequest | null;
}

const bankAccounts = (raw: unknown): BankAccount[] => list(raw).map((a) => ({
  id: str(a.id) ?? '', paymentMode: str(a.paymentMode) ?? '', accountTitle: str(a.accountTitle), accountNumber: str(a.accountNumber), iban: str(a.iban), validFrom: str(a.validFrom), validTo: str(a.validTo),
  share: str(a.splitKind) ?? 'remainder', value: a.splitValue == null ? null : String(a.splitValue), bankId: str(a.bankId), rowVersion: num(a.rowVersion) ?? 0,
}));

export function readOwnBank(raw: unknown): OwnBank {
  const body = obj(raw);
  const r = obj(body.request);
  return {
    accounts: bankAccounts(body.items), upcoming: bankAccounts(body.upcoming), firstDay: str(body.firstDay) ?? '', mayAsk: body.mayAsk === true,
    request: str(r.id) ? { id: str(r.id) ?? '', status: str(r.status) ?? '', requestedAt: str(r.requestedAt), reason: str(r.reason), last4: list(r.changes).filter((c) => c.action !== 'end').map((c) => str(c.last4)).filter((x): x is string => x !== null) } : null,
  };
}

export async function fetchOwnBank(api: ApiClient): Promise<OwnBank> {
  return readOwnBank((await api.json('GET', `${ROOT}/bank-accounts`)).body);
}

export async function fetchBankAccounts(api: ApiClient): Promise<BankAccount[]> {
  return (await fetchOwnBank(api)).accounts;
}

export interface BankName { id: string; name: Record<string, string> }

/** The banks and wallet providers an account can be with. */
export async function fetchBanks(api: ApiClient): Promise<BankName[]> {
  return list(obj((await api.json('GET', '/api/ref/banks?limit=200')).body).items).filter((b) => b.isActive !== false).map((b) => ({ id: str(b.id) ?? '', name: { en: str(b.code) ?? '', ...(obj(b.nameI18n) as Record<string, string>) } }));
}

/** What the form about an account holds. It lives in the open form only: never in the store, a draft, the outbox or a log. */
export interface BankForm {
  paymentMode: string; bankId: string; title: string; iban: string; number: string; from: string;
  /** `remainder`, `percent`, `amount`, or `none`: no more pay to this account. */
  share: string; value: string;
  /** What the account that takes the rest so far gets from then on: `none`, `percent` or `amount`. */
  other: string; otherValue: string;
}

const withBank = (f: BankForm) => f.paymentMode === 'bank_transfer' || f.paymentMode === 'mobile_wallet';
const exact = (typed: string): string => typed.trim().replace(/[۰-۹]/g, (d) => String(d.charCodeAt(0) - 0x06f0)).replace(/٫/g, '.');
const isShare = (kind: string, typed: string) => (kind !== 'percent' && kind !== 'amount') || (/^\d{1,15}(\.\d{1,4})?$/.test(exact(typed)) && Number(exact(typed)) > 0);

const others = (f: BankForm, target: BankAccount | null, bank: OwnBank) =>
  (f.share === 'remainder' && target?.share !== 'remainder' ? [...bank.accounts, ...bank.upcoming].filter((a) => a.share === 'remainder' && a.id !== target?.id && (!a.validTo || a.validTo > exact(f.from))) : []);

/** The account that takes the rest of the pay on that day and has to make room, when this one shall take it. */
export const restNow = (f: BankForm, target: BankAccount | null, bank: OwnBank): BankAccount | null => others(f, target, bank).find((a) => (a.validFrom ?? '') <= exact(f.from)) ?? null;

/** The account that takes the rest from a later day (R-3716): a new one gets it until then, one that stands cannot. The server lists what starts later by its day. */
export const restPlanned = (f: BankForm, target: BankAccount | null, bank: OwnBank): BankAccount | null => others(f, target, bank).find((a) => (a.validFrom ?? '') > exact(f.from)) ?? null;

/** What is missing before the request can be sent, by the name of the entry. */
export function bankGaps(f: BankForm, target: BankAccount | null, bank: OwnBank): string[] {
  const gaps: string[] = [];
  if (!/^\d{4}-\d{2}-\d{2}$/.test(exact(f.from))) gaps.push('from');
  if (f.share === 'none') return gaps;
  if (target && restPlanned(f, target, bank)) gaps.push('share');
  if (withBank(f)) {
    if (!f.bankId) gaps.push('bank');
    if (!f.title.trim()) gaps.push('title');
    if (!f.iban.trim() && !f.number.trim() && !(target && target.bankId === f.bankId && target.paymentMode === f.paymentMode)) gaps.push('iban');
  }
  if (!isShare(f.share, f.value) || (restNow(f, target, bank) && !isShare(f.other, f.otherValue))) gaps.push('value');
  return gaps;
}

/** The changes of one request: this account, and the one that took the rest so far with it. The server checks every rule. */
export function bankChanges(f: BankForm, target: BankAccount | null, bank: OwnBank): Record<string, unknown>[] {
  const from = exact(f.from);
  const at = (a: BankAccount) => ({ id: a.id, rowVersion: a.rowVersion });
  if (target && f.share === 'none') return [{ action: 'end', ...at(target), validTo: from }];
  const share = (kind: string, value: string) => ({ splitKind: kind, ...(kind === 'remainder' ? {} : { splitValue: exact(value) }) });
  const details = (stored: BankAccount | null) => {
    if (!withBank(f)) return { paymentMode: f.paymentMode };
    const [iban, accountNumber] = [f.iban.trim(), f.number.trim()];
    return {
      paymentMode: f.paymentMode, bankId: f.bankId, accountTitle: f.title.trim(), ...(iban ? { iban } : {}), ...(accountNumber ? { accountNumber } : {}),
      // An IBAN and a number name one account: one typed alone takes the stored other one away.
      ...(accountNumber && !iban && stored?.iban ? { clearIban: true } : {}), ...(iban && !accountNumber && stored?.accountNumber ? { clearAccountNumber: true } : {}),
    };
  };
  const now = restNow(f, target, bank);
  const until = target ? null : restPlanned(f, target, bank)?.validFrom;
  // Nothing was paid yet by an account that starts that very day: it takes the new details itself.
  if (!target && now && f.other === 'none' && now.validFrom === from) return [{ action: 'change', ...at(now), effectiveFrom: from, ...details(now) }];
  return [
    target ? { action: 'change', ...at(target), effectiveFrom: from, ...details(target), ...share(f.share, f.value) } : { action: 'add', validFrom: from, ...(until ? { validTo: until } : {}), ...details(null), ...share(f.share, f.value) },
    ...(now ? [f.other === 'none' ? { action: 'end', ...at(now), validTo: from } : { action: 'change', ...at(now), effectiveFrom: from, ...share(f.other, f.otherValue) }] : []),
  ];
}

/** Asks for the change: the server wants a fresh proof first, as for the full number, and always holds it for a second person. */
export async function requestBankChange(api: ApiClient, changes: Record<string, unknown>[]): Promise<void> {
  await api.json('POST', `${ROOT}/bank-accounts/requests`, { changes });
}

export async function withdrawBankRequest(api: ApiClient, id: string): Promise<void> {
  await api.json('POST', `${ROOT}/bank-accounts/requests/${encodeURIComponent(id)}/withdraw`, {});
}

export interface RevealedAccount {
  accountNumber: string | null;
  iban: string | null;
}

/** The full number, for a short time on the screen: the server wants a fresh proof first (`errors.iam.step_up.required`) and writes the access log. */
export async function revealBankAccount(api: ApiClient, id: string): Promise<RevealedAccount> {
  const body = obj((await api.json('GET', `${ROOT}/bank-accounts/${encodeURIComponent(id)}/reveal`)).body);
  return { accountNumber: str(body.accountNumber), iban: str(body.iban) };
}

// ------------------------------------------------------------------ change requests (item 14)
export type ChangeKind = 'contact' | 'emergency_contact' | 'address' | 'dependent' | 'marital_status' | 'photo';
export type ChangeMode = 'direct' | 'approval' | 'not_allowed';

export interface ChangeRules {
  kinds: { kind: string; mode: ChangeMode }[];
  contactKinds: string[];
  addressKinds: string[];
  relations: { code: string; name: Record<string, string> }[];
  maritalStatuses: { code: string; name: Record<string, string> }[];
}

export function readChangeRules(raw: unknown): ChangeRules {
  const p = obj(raw);
  const mode = (v: unknown): ChangeMode => (v === 'direct' || v === 'approval' ? v : 'not_allowed');
  const coded = (v: unknown) => list(v).map((c) => ({ code: str(c.code) ?? '', name: i18n(c.name) })).filter((c) => c.code);
  return { kinds: list(p.kinds).map((k) => ({ kind: str(k.kind) ?? '', mode: mode(k.mode) })), contactKinds: strings(p.contactKinds), addressKinds: strings(p.addressKinds), relations: coded(p.relations), maritalStatuses: coded(p.maritalStatuses) };
}

export async function fetchChangeRules(api: ApiClient): Promise<ChangeRules> {
  return readChangeRules((await api.json('GET', `${ROOT}/change-rules`)).body);
}

export interface ChangeRow {
  id: string;
  kind: string;
  status: string;
  summary: string;
  createdAt: string | null;
  instanceId: string | null;
  returned: boolean;
  returnReason: string | null;
  /** The entry as it was sent, for "correct and send again" (G14); only the person who asked may. */
  proposed: Record<string, unknown>;
  canResend: boolean;
  rowVersion: number;
}

export function readChangeRows(raw: unknown): ChangeRow[] {
  return list(obj(raw).items).map((r) => ({
    id: str(r.id) ?? '', kind: str(r.kind) ?? '', status: str(r.status) ?? '', summary: str(r.summary) ?? '', createdAt: str(r.createdAt), instanceId: str(r.instanceId), returned: r.returned === true, returnReason: str(r.returnReason), proposed: obj(r.proposed), canResend: r.canResend === true, rowVersion: typeof r.rowVersion === 'number' ? r.rowVersion : 0,
  }));
}

export async function fetchChangeRequests(api: ApiClient): Promise<ChangeRow[]> {
  return readChangeRows((await api.json('GET', `${ROOT}/change-requests`)).body);
}

/** The chip of a change request: its word and tone (text and a mark on the screen, never colour alone, MUX-05). */
export function changeChip(row: Pick<ChangeRow, 'status' | 'returned'>): { code: string; tone: Tone } {
  if (row.returned && row.status === 'submitted') return { code: 'returned', tone: 'wait' };
  switch (row.status) {
    case 'applied':
      return { code: 'applied', tone: 'ok' };
    case 'submitted':
      return { code: 'pending', tone: 'wait' };
    case 'rejected':
      return { code: 'rejected', tone: 'bad' };
    case 'withdrawn':
    case 'cancelled':
      return { code: 'withdrawn', tone: 'info' };
    default:
      return { code: 'other', tone: 'info' };
  }
}

export interface ChangeInput {
  kind: ChangeKind;
  /** The row being changed; null adds a new one. */
  entityId: string | null;
  proposed: Record<string, unknown>;
}

/** Which fields a person left empty that the kind needs: the form's own check before it asks the server (the server checks everything again). */
export function changeGaps(input: ChangeInput): string[] {
  const text = (name: string) => typeof input.proposed[name] === 'string' && (input.proposed[name] as string).trim().length > 0;
  switch (input.kind) {
    case 'contact':
      return ['kind', 'value'].filter((f) => !text(f));
    case 'emergency_contact':
    case 'dependent':
      return ['relation', 'fullName'].filter((f) => !text(f));
    case 'address': {
      const gaps = text('kind') ? [] : ['kind'];
      const address = obj(input.proposed.address);
      if (!Object.values(address).some((v) => typeof v === 'string' && v.trim().length > 0)) gaps.push('address');
      return gaps;
    }
    case 'marital_status':
      return text('maritalStatus') ? [] : ['maritalStatus'];
    case 'photo':
      return text('fileId') ? [] : ['fileId'];
    default:
      return ['kind'];
  }
}

/** Trims every text and drops empty ones, so the server gets the values the person meant (an unfilled field is not "clear this value"). */
export function changeBody(input: ChangeInput): { kind: ChangeKind; entityId: string | null; proposed: Record<string, unknown> } {
  const clean = (v: unknown): unknown => {
    if (typeof v === 'string') return v.trim();
    if (typeof v === 'object' && v !== null && !Array.isArray(v)) {
      return Object.fromEntries(Object.entries(v).map(([k, x]) => [k, clean(x)]).filter(([, x]) => x !== '' && x !== undefined && x !== null));
    }
    return v;
  };
  return { kind: input.kind, entityId: input.entityId, proposed: clean(input.proposed) as Record<string, unknown> };
}

export interface ChangeSent {
  id: string;
  status: string;
  instanceId: string | null;
}

/** Sends a change request (a connection is needed: the company checks the value and decides whether it applies at once). */
export async function sendChange(api: ApiClient, input: ChangeInput): Promise<ChangeSent> {
  const body = obj((await api.json('POST', `${ROOT}/change-requests`, changeBody(input))).body);
  return { id: str(body.id) ?? '', status: str(body.status) ?? '', instanceId: str(body.instanceId) };
}

/** A sent-back change, corrected and sent again (needs a connection, like the first send). */
export async function resendChange(api: ApiClient, id: string, rowVersion: number, input: ChangeInput): Promise<ChangeSent> {
  const body = obj((await api.json('PUT', `${ROOT}/change-requests/${encodeURIComponent(id)}`, { proposed: changeBody(input).proposed, rowVersion })).body);
  return { id: str(body.id) ?? '', status: str(body.status) ?? '', instanceId: str(body.instanceId) };
}

/** Withdraws a waiting or returned change (the workflow's own withdraw, like a leave request). */
export const withdrawChange = withdrawLeave;

export interface ChangeDraft extends ChangeInput {
  id: string;
  savedAt: string;
}

/**
 * Change drafts kept on the phone (OFF-01: a draft offline, the send needs the server). A draft is only the person's form values; it is erased with the encrypted store at
 * sign-out and wipe, and removed once the server has the request. A draft of a profile photo is never kept (the picture is a file, not a form value).
 */
export class ChangeDrafts {
  static readonly key = 'hrm.profile.change_drafts';

  constructor(private readonly kv: KeyValueStore) {}

  async list(): Promise<ChangeDraft[]> {
    try {
      const raw = JSON.parse((await this.kv.get(ChangeDrafts.key)) ?? '[]') as unknown;
      return list(raw).flatMap((d) => (str(d.id) && str(d.kind) && d.kind !== 'photo' ? [{ id: str(d.id) as string, kind: d.kind as ChangeKind, entityId: str(d.entityId), proposed: obj(d.proposed), savedAt: str(d.savedAt) ?? '' }] : []))
        .sort((a, b) => b.savedAt.localeCompare(a.savedAt));
    } catch {
      return [];
    }
  }

  async save(draft: ChangeDraft): Promise<void> {
    if (draft.kind === 'photo') return;
    const others = (await this.list()).filter((d) => d.id !== draft.id);
    await this.kv.set(ChangeDrafts.key, JSON.stringify([draft, ...others]));
  }

  async remove(id: string): Promise<void> {
    const rest = (await this.list()).filter((d) => d.id !== id);
    if (rest.length === 0) await this.kv.remove(ChangeDrafts.key);
    else await this.kv.set(ChangeDrafts.key, JSON.stringify(rest));
  }

  async clear(): Promise<void> {
    await this.kv.remove(ChangeDrafts.key);
  }
}

// ------------------------------------------------------------------ the photo (item 15)
/** The device-side checks of a profile photo (R-1116). They only save a useless upload: the server and HR judge the picture, and nothing here looks at a face. */
export const PHOTO_MAX_BYTES = 2_000_000;
export const PHOTO_MIN_SIDE = 200;
/** A JPEG with fewer compressed bytes per pixel than this is nearly flat: blurred, covered or dark. A size heuristic only. */
export const PHOTO_MIN_BYTES_PER_PIXEL = 0.04;

export interface ImageSize {
  kind: 'jpeg' | 'png';
  width: number;
  height: number;
}

/** The kind and pixel size of a JPEG or PNG read from its header (null for anything else or a damaged header). */
export function readImageSize(bytes: Uint8Array): ImageSize | null {
  if (bytes.length > 24 && bytes[0] === 0x89 && bytes[1] === 0x50 && bytes[2] === 0x4e && bytes[3] === 0x47) {
    const at = (i: number) => (((bytes[i] as number) << 24) | ((bytes[i + 1] as number) << 16) | ((bytes[i + 2] as number) << 8) | (bytes[i + 3] as number)) >>> 0;
    const width = at(16);
    const height = at(20);
    return width > 0 && height > 0 ? { kind: 'png', width, height } : null;
  }
  if (bytes.length > 4 && bytes[0] === 0xff && bytes[1] === 0xd8) {
    let i = 2;
    while (i + 9 < bytes.length) {
      if (bytes[i] !== 0xff) return null;
      const marker = bytes[i + 1] as number;
      if (marker === 0xd8 || marker === 0x01 || (marker >= 0xd0 && marker <= 0xd7)) {
        i += 2;
        continue;
      }
      const length = ((bytes[i + 2] as number) << 8) | (bytes[i + 3] as number);
      if (marker >= 0xc0 && marker <= 0xcf && marker !== 0xc4 && marker !== 0xc8 && marker !== 0xcc) {
        const height = ((bytes[i + 5] as number) << 8) | (bytes[i + 6] as number);
        const width = ((bytes[i + 7] as number) << 8) | (bytes[i + 8] as number);
        return width > 0 && height > 0 ? { kind: 'jpeg', width, height } : null;
      }
      if (length < 2) return null;
      i += 2 + length;
    }
  }
  return null;
}

export type PhotoProblem = 'not_image' | 'too_large' | 'too_small' | 'looks_flat';

/** What is wrong with a picked or taken photo, in the order a person fixes it; empty means it may be sent. */
export function photoProblems(bytes: Uint8Array): PhotoProblem[] {
  const size = readImageSize(bytes);
  if (!size) return ['not_image'];
  const problems: PhotoProblem[] = [];
  if (bytes.length > PHOTO_MAX_BYTES) problems.push('too_large');
  if (Math.min(size.width, size.height) < PHOTO_MIN_SIDE) problems.push('too_small');
  else if (size.kind === 'jpeg' && bytes.length / (size.width * size.height) < PHOTO_MIN_BYTES_PER_PIXEL) problems.push('looks_flat');
  return problems;
}

/** Uploads the photo to the person's own record and returns its file id (resumable by the person's id, like every upload). */
export async function uploadPhoto(uploader: Uploader, personId: string, bytes: Uint8Array, fileName: string): Promise<string> {
  const done = await uploader.run(`photo.${personId}`, { ownerType: PHOTO_OWNER_TYPE, ownerId: personId, fileName, isSensitive: false, bytes });
  if (!done.fileId) throw new Error('the upload gave no file');
  return done.fileId;
}

// ------------------------------------------------------------------ plain-language codes (MUX-08)
/**
 * The text key of a refusal of the profile functions, under `pf.reason.*` in the app's catalogue: the last part of the server's code. The server's own wording is in its catalogues; the
 * app carries the same words. Unknown codes fall back to the generic text, never to the raw code.
 */
export function profileReasonCode(code: string | null): string {
  if (!code) return 'generic';
  const known: Record<string, string> = {
    'errors.client.offline': 'offline',
    'errors.iam.device.blocked': 'device_blocked',
    'errors.iam.device.not_trusted': 'device_not_trusted',
    'errors.iam.step_up.required': 'step_up',
    'errors.auth.reauthentication_failed': 'proof_failed',
    'errors.access.forbidden': 'forbidden',
    'errors.workflow.sod_conflict': 'own_request',
    'errors.data.required': 'required',
    'errors.hrm.bank_account.unreadable': 'unreadable',
    'errors.hrm.bank_account.reveal_masked': 'reveal_masked',
    'errors.hrm.me.no_employment': 'no_employment',
  };
  if (known[code]) return known[code] as string;
  const own = /^errors\.hrm\.ssp\.([a-z_]+)$/.exec(code);
  if (own) return own[1] as string;
  const bank = /^errors\.hrm\.bank_account\.([a-z_0-9]+)$/.exec(code);
  if (bank) return `bank_${bank[1]}`;
  const address = /^errors\.hrm\.address\.([a-z_]+)$/.exec(code);
  return address ? (address[1] as string) : 'generic';
}
