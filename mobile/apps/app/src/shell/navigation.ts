// The navigation of the shell (S1.65c item 12; FR-HRM-MUX-01 to -04, MOB-11 to -14, MOB-34, GHR-16, E2E-F1). Pure: which tabs and menu entries a person sees, in what
// state, and where a deep link goes. The screens' content belongs to S1.68 and later; they register themselves here.
import { offers } from '@erp/mobile-api-client';
import type { PolicyView } from '@erp/mobile-api-client';
import type { MessageKey } from '@erp/mobile-i18n';
import type { ReactNode } from 'react';
import { hasControl } from './text';

export type TabCode = 'home' | 'attendance' | 'tasks' | 'leave' | 'profile';

export interface Destination {
  code: string;
  label: MessageKey;
  /** The licensed feature key (D-24) the policy's feature list must hold; the menu shows nothing that is not licensed (GHR-16). */
  feature: string;
  /** The function code of `iam.device.trusted_functions` when the function needs a trusted phone. */
  trustedFunction?: string;
}

export const TABS: readonly (Destination & { code: TabCode })[] = [
  { code: 'home', label: 'nav.home', feature: 'platform.base' },
  { code: 'attendance', label: 'nav.attendance', feature: 'hrm.core' },
  { code: 'tasks', label: 'nav.tasks', feature: 'hrm.tasks' },
  { code: 'leave', label: 'nav.leave', feature: 'hrm.core' },
  { code: 'profile', label: 'nav.profile', feature: 'hrm.core' },
];

/** Everything else a person may open from the Services menu; each is registered by the slice that builds its screen (S1.68 to S1.71). */
export const SERVICES: readonly Destination[] = [
  { code: 'payslips', label: 'nav.payslips', feature: 'hrm.payroll', trustedFunction: 'payslip' },
  { code: 'documents', label: 'nav.documents', feature: 'hrm.core' },
  { code: 'requests', label: 'nav.requests', feature: 'hrm.core' },
  { code: 'learning', label: 'nav.learning', feature: 'hrm.learning' },
  { code: 'performance', label: 'nav.performance', feature: 'hrm.performance' },
  // S1.71a: announcements (with polls, surveys and policies), the staff directory and search
  { code: 'announcements', label: 'nav.announcements', feature: 'hrm.core' },
  { code: 'directory', label: 'nav.directory', feature: 'hrm.relations' },
  { code: 'search', label: 'nav.search', feature: 'hrm.core' },
  // S1.71b: internal jobs (hidden where recruitment is not licensed), and the benefits and tax declaration, behind the phone gate of pay (R-1490, R-1500)
  { code: 'jobs', label: 'nav.jobs', feature: 'hrm.recruitment' },
  { code: 'benefits', label: 'nav.benefits', feature: 'hrm.payroll', trustedFunction: 'payslip' },
  { code: 'tax', label: 'nav.tax', feature: 'hrm.payroll', trustedFunction: 'payslip' },
  // S1.71c: the person's own assets, leaving the company, and their own grievances (never anybody else's case: S1.71 finding 3)
  { code: 'assets', label: 'nav.assets', feature: 'hrm.relations' },
  { code: 'exit', label: 'nav.exit', feature: 'hrm.core' },
  { code: 'cases', label: 'nav.cases', feature: 'hrm.relations' },
  // S1.81e: the person's own work-time trail (the web's `/me/trails`)
  { code: 'trails', label: 'nav.trails', feature: 'hrm.field_trails' },
];

export type Availability = 'ready' | 'not_licensed' | 'not_built' | 'needs_trust';

/** The screens built so far (a registry filled by each slice's `registerMobileScreen`). A destination with no screen is "not available", never a blank page. */
export class ScreenRegistry {
  private readonly built = new Map<string, ((id: string | null) => ReactNode) | undefined>();

  /** `registerMobileScreen`: the slice that builds a screen registers its code and, when it has one, its content. A deep link's id (a request, a task) is handed to the content (S1.68b). */
  register(code: string, render?: (id: string | null) => ReactNode): void {
    this.built.set(code, render);
  }

  render(code: string, id: string | null = null): ReactNode {
    return this.built.get(code)?.(id) ?? null;
  }

  has(code: string): boolean {
    return this.built.has(code);
  }
}

export function availability(policy: PolicyView, destination: Destination, registry: ScreenRegistry): Availability {
  if (!offers(policy, destination.feature)) return 'not_licensed';
  if (destination.trustedFunction && !offers(policy, destination.feature, destination.trustedFunction)) return 'needs_trust';
  return registry.has(destination.code) || destination.code === 'home' ? 'ready' : 'not_built';
}

/** The tabs: always the five, in order; one that is not licensed or built shows its clear "not available" state when opened. */
export function tabs(policy: PolicyView, registry: ScreenRegistry): { destination: Destination; availability: Availability }[] {
  return TABS.map((destination) => ({ destination, availability: availability(policy, destination, registry) }));
}

/** The Services menu lists only what is licensed (GHR-16); a licensed one with no screen yet says "not available" when opened (never a dead entry that does nothing). */
export function servicesMenu(policy: PolicyView, registry: ScreenRegistry): { destination: Destination; availability: Availability }[] {
  return SERVICES.filter((d) => offers(policy, d.feature)).map((destination) => ({ destination, availability: availability(policy, destination, registry) }));
}

export type WorkspaceCode = 'manager' | 'hr' | 'payroll' | 'executive';

/**
 * The "My view / workspace" switch (MOB-34): shown only when the person has such a role (from the permissions the server gave) AND the workspace is built AND licensed.
 * Until a workspace slice registers `workspace.<code>`, the switch stays hidden: never a dead entry (E2E-F1).
 */
export function workspaces(policy: PolicyView, registry: ScreenRegistry, roleWorkspaces: readonly WorkspaceCode[]): WorkspaceCode[] {
  return roleWorkspaces.filter((w) => registry.has(`workspace.${w}`) && offers(policy, w === 'payroll' ? 'hrm.payroll' : 'hrm.core'));
}

// ------------------------------------------------------------------ deep links (MUX-10)
export interface DeepLink {
  destination: string;
  id: string | null;
}

/** The web paths a notification's `link` can carry, mapped to the app's destinations. A path no one maps opens Home (the notification list). */
const LINK_MAP: readonly (readonly [RegExp, string])[] = [
  // The workflow's own link of a leave request (`/time/leave/requests/<id>`) comes before the general time and attendance pattern (S1.68b).
  [/^\/time\/leave(\/|$)/, 'leave'],
  [/^\/me\/shifts(\/|$)/, 'attendance.shifts'], // G25: the message about a published roster
  [/^\/(time|attendance)(\/|$)/, 'attendance'],
  [/^\/(approvals|me\/tasks|tasks|people\/workspace)(\/|$)/, 'tasks'],
  [/^\/(leave|me\/leave)(\/|$)/, 'leave'],
  [/^\/me\/(profile|requests|delegation)(\/|$)/, 'profile'],
  [/^\/me\/payslips(\/|$)/, 'payslips'],
  // S1.71a: the links of announcements, polls, surveys and helpdesk tickets; a policy notice is `/me/letters?policy=<id>`.
  [/^\/announcements(\/|$)/, 'announcements'],
  [/^\/polls(\/|$)/, 'announcements.polls'],
  [/^\/surveys(\/|$)/, 'announcements.surveys'],
  [/^\/helpdesk(\/|$)/, 'requests'],
  // S1.71c: the notice of an issued asset, and the person's own exit and grievances. The case team's links (`/cases/…`) open no case on the phone: they go to Home like any unknown path.
  [/^\/me\/assets(\/|$)/, 'assets'],
  [/^\/(me\/(separation|settlement)|people\/separations)(\/|$)/, 'exit'],
  [/^\/me\/cases(\/|$)/, 'cases'],
  [/^\/me\/trails(\/|$)/, 'trails'],
  // S1.71d (R-2901): the notice of an approver's question opens the person's own requests that wait for an answer.
  [/^\/sent-requests(\/|$)/, 'requests.sent'],
  // S1.68c: the vault's and the letters' own links (`/me/documents?paper=<id>`, `/me/letters?letter=<id>`) open the documents function; a letter opens on its letters tab.
  [/^\/me\/letters(\/|$)/, 'documents.letters'],
  [/^\/me\/documents(\/|$)/, 'documents'],
  [/^\/learning(\/|$)/, 'learning'],
  [/^\/performance(\/|$)/, 'performance'],
];

/**
 * Reads a link from a push or a notification: a path of the company's own site (`/me/payslips/…`) or the app's own scheme (`erpmobile://payslips/<id>`). Any other scheme, any host
 * and anything with `..` or control characters is refused (null): a link never takes the person outside the app or the fixed company host.
 */
export function parseDeepLink(raw: string | null | undefined): DeepLink | null {
  if (!raw || raw.length > 300 || hasControl(raw) || raw.includes('\\')) return null;
  const scheme = /^erpmobile:\/\/([a-z][a-z0-9_.]{0,40})(?:\/([A-Za-z0-9-]{1,80}))?\/?$/.exec(raw);
  if (scheme) return { destination: scheme[1] as string, id: scheme[2] ?? null };
  if (!raw.startsWith('/') || raw.startsWith('//') || raw.includes('..')) return null;
  const path = (raw.split(/[?#]/)[0] as string);
  const hit = LINK_MAP.find(([pattern]) => pattern.test(path));
  const id = /\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})(?:\/\d{4}-\d\d-\d\d)?\/?$/i.exec(path)?.[1] ?? null; // a day may follow (G25: whose shifts, from when)
  let destination = hit ? hit[1] : 'home';
  if (destination === 'documents.letters' && /[?&]policy=[0-9a-f-]{36}(?:&|#|$)/i.test(raw)) destination = 'announcements.policies';
  // S1.68d: the payslip notice's link names the payslip in its query (`/me/payslips?slip=<id>`); only that one parameter is read, and only as an id.
  const slip = destination === 'payslips' && id === null ? /[?&]slip=([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})(?:&|#|$)/i.exec(raw)?.[1] ?? null : null;
  return { destination, id: id ?? slip };
}

/** A link that arrives before the person is signed in or while the phone is locked waits here and is opened once, after the checks (MUX-10). */
export class PendingLink {
  private link: DeepLink | null = null;

  hold(link: DeepLink | null): void {
    this.link = link;
  }

  /** Takes the held link once; a second call gives null. */
  take(): DeepLink | null {
    const l = this.link;
    this.link = null;
    return l;
  }
}

/** Where a link finally goes: its destination when it is available, otherwise that destination's clear "not available" state; unknown codes open Home. */
export function openLink(policy: PolicyView, registry: ScreenRegistry, link: DeepLink): { destination: string; availability: Availability } {
  // A function's own sub-screen (`leave.decision`, S1.68b) is opened by its dotted code when its slice registered it; licensing follows its parent function.
  const dot = link.destination.indexOf('.');
  if (dot > 0 && registry.has(link.destination)) {
    const parent = [...TABS, ...SERVICES].find((d) => d.code === link.destination.slice(0, dot));
    if (parent && offers(policy, parent.feature)) return { destination: link.destination, availability: 'ready' };
  }
  const known = [...TABS, ...SERVICES].find((d) => d.code === link.destination);
  if (!known) return { destination: 'home', availability: 'ready' };
  return { destination: known.code, availability: availability(policy, known, registry) };
}
