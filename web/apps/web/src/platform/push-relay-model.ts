// Pure rules of the console's push relay page (slice S1.77a Build item 3): the values the server answers with, the relay settings that are not set, and the
// check of raised limits and of a registration window before they are sent (the server checks them again and refuses with
// errors.platform.push_relay.limit_invalid or .window_invalid).
import type { PushRelayLimits, PushRelayOverview, PushRelayWindowInput } from './api';

/** The largest limit a licence can be given (the server's PushRelayConsole.MaxLimit). */
export const MAX_LIMIT = 10_000_000;

export const LICENCE_STATUSES = ['active', 'blocked'] as const;
export const KEY_STATES = ['active', 'retiring', 'retired', 'revoked'] as const;
export const OUTCOMES = ['pending', 'delivered', 'invalid_token', 'unregistered', 'retry'] as const;
export const WINDOW_STATES = ['open', 'used', 'closed', 'expired'] as const;

/** A registration window lasts 1 to 72 whole hours; a licence code is at most 40 characters (the server's checks, errors.platform.push_relay.window_invalid). */
export const MAX_WINDOW_HOURS = 72;
export const MAX_CODE_LENGTH = 40;

/** The relay's refusal codes kept on a licence (`errors.push_relay.<code>` without its prefix). */
export const REFUSALS = [
  'not_configured', 'signature_missing', 'signature_invalid', 'time_outside_window', 'replayed', 'key_unknown', 'key_revoked', 'key_taken', 'endorsement_required',
  'endorsement_invalid', 'licence_invalid', 'licence_older', 'not_on_premises', 'not_licensed', 'licence_expired', 'licence_blocked', 'content_refused', 'limits_not_set',
  'rate_limited', 'in_progress', 'provider_unavailable', 'registration_closed', 'licence_stale',
] as const;

/** The relay settings of this host; a null one makes the relay refuse. */
export const SETTINGS = ['ratePerMinute', 'ratePerDay', 'nonceWindowSeconds', 'deliveryRetentionDays'] as const;
export type RelaySetting = (typeof SETTINGS)[number];

export type LimitProblem = 'whole' | 'max' | 'order';

export interface LimitCheck { limits: PushRelayLimits | null; minute: LimitProblem | null; day: LimitProblem | null }

/** The settings that are not set (the relay refuses every send until they are). */
export function missingSettings(overview: Pick<PushRelayOverview, RelaySetting>): RelaySetting[] {
  return SETTINGS.filter((s) => overview[s] === null);
}

/** Whether the relay can deliver at all: switched on, a provider and every setting set. */
export function relayReady(overview: Pick<PushRelayOverview, 'enabled' | 'providerConfigured' | RelaySetting>): boolean {
  return overview.enabled && overview.providerConfigured && missingSettings(overview).length === 0;
}

/** Known refusal codes have a text; any other is shown as the code itself. */
export function isKnownRefusal(code: string): code is (typeof REFUSALS)[number] {
  return (REFUSALS as readonly string[]).includes(code);
}

const EASTERN = /[۰-۹٠-٩]/g;

/** Urdu (Eastern Arabic-Indic) and Arabic-Indic digits read as Western digits. */
function westernDigits(text: string): string {
  return text.replace(EASTERN, (d) => String((d.codePointAt(0) ?? 0) - (d >= '۰' ? 0x06f0 : 0x0660)));
}

/** One limit as typed: empty = back to the relay's setting; otherwise a positive whole number up to MAX_LIMIT (Urdu digits are read too). */
export function parseLimit(text: string): { value: number | null; problem: LimitProblem | null } {
  const plain = westernDigits(text.trim());
  if (plain === '') return { value: null, problem: null };
  if (!/^\d+$/.test(plain)) return { value: null, problem: 'whole' };
  const value = Number(plain);
  if (value < 1) return { value: null, problem: 'whole' };
  if (value > MAX_LIMIT) return { value: null, problem: 'max' };
  return { value, problem: null };
}

/** Both limits as typed, with per minute never above per day; `limits` is what is sent when nothing is wrong. */
export function checkLimits(perMinute: string, perDay: string): LimitCheck {
  const minute = parseLimit(perMinute);
  const day = parseLimit(perDay);
  const order = minute.value !== null && day.value !== null && minute.value > day.value;
  const result: LimitCheck = { limits: null, minute: minute.problem ?? (order ? 'order' : null), day: day.problem };
  if (result.minute === null && result.day === null) result.limits = { ratePerMinute: minute.value, ratePerDay: day.value };
  return result;
}

export type WindowProblem = { code: 'required' | 'long' | null; hours: 'range' | null };

/** A registration window as typed: the licence code (required, at most 40 characters) and 1 to 72 whole hours; `input` is what is sent when nothing is wrong. */
export function checkWindow(licenceCode: string, hours: string, reason: string): WindowProblem & { input: PushRelayWindowInput | null } {
  const code = licenceCode.trim();
  const plain = westernDigits(hours.trim());
  const value = /^\d{1,3}$/.test(plain) ? Number(plain) : 0;
  const problem: WindowProblem = {
    code: code === '' ? 'required' : code.length > MAX_CODE_LENGTH ? 'long' : null,
    hours: value >= 1 && value <= MAX_WINDOW_HOURS ? null : 'range',
  };
  const ready = problem.code === null && problem.hours === null && reason.trim() !== '';
  return { ...problem, input: ready ? { licenceCode: code, hours: value, reason: reason.trim() } : null };
}
