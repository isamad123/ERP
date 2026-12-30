// Localisation of the web application (slice S1.12a, Build item 4; rulings Q5, Q6, Q22). English and Urdu in 1.0, Urdu
// right to left (D-42: no Arabic or Hijri in 1.0). Web texts are ICU messages (react-intl); server texts (problem titles
// and field errors are keys) are looked up as plain text, because they are written for the server, not in ICU syntax.
import { createContext, useContext, useMemo, useSyncExternalStore, type ReactNode } from 'react';
import { IntlProvider, useIntl } from 'react-intl';
import en from '../messages/en.json';
// Texts of the settings, feature-flag and sign-in-page screens (S1.15a), numbering and approval routes (S1.15c), HR policies (S1.23a) live in their own files, loaded with those screens
// (`registerMessages`), so they do not weigh on the shell's script budget (spec 13 FR-UX-PRF-01). Only the types come from here.
import type configEn from '../messages/config.en.json';
import type menuEn from '../messages/menu.en.json';
import type numberingEn from '../messages/numbering.en.json';
import type routesEn from '../messages/routes.en.json';
import type importsEn from '../messages/imports.en.json';
import type expensesEn from '../messages/expenses.en.json';
import type learningEn from '../messages/learning.en.json';
import type payRunsEn from '../messages/payruns.en.json';
import type journalsEn from '../messages/journals.en.json';
import type paymentsEn from '../messages/payments.en.json';
import type payslipsEn from '../messages/payslips.en.json';
import type trainingEn from '../messages/training.en.json';
import type talentEn from '../messages/talent.en.json';
import type timesheetsEn from '../messages/timesheets.en.json';
import type approvalsMonitorEn from '../messages/approvals-monitor.en.json';
import type proofFilesEn from '../messages/proof-files.en.json';
import type selfEn from '../messages/self.en.json';
import type selfJobsEn from '../messages/self-jobs.en.json';
import type contractsEn from '../messages/contracts.en.json';
import type tripsEn from '../messages/trips.en.json';
import type assetsEn from '../messages/assets.en.json';
import type privacyEn from '../messages/privacy.en.json';
import type incrementsEn from '../messages/increments.en.json';
import type benefitsEn from '../messages/benefits.en.json';
import type fundEn from '../messages/fund.en.json';
import type fundsEn from '../messages/funds.en.json';
import type parallelEn from '../messages/parallel.en.json';
import type usersAuthenticatorEn from '../messages/users-authenticator.en.json';
import type approvalsTogetherEn from '../messages/approvals-together.en.json';
import type phonesEn from '../messages/phones.en.json';
import type platformFleetEn from '../messages/platformFleet.en.json';
import type supportAccessEn from '../messages/supportAccess.en.json';
import type platformSupportEn from '../messages/platformSupport.en.json';
import type platformPushRelayEn from '../messages/platformPushRelay.en.json';
import type sodEn from '../messages/sod.en.json';
import type taxEn from '../messages/tax.en.json';
import type hrReportsEn from '../messages/hrReports.en.json';
import type offCycleEn from '../messages/offcycle.en.json';
import type settlementsEn from '../messages/settlements.en.json';
import type performanceEn from '../messages/performance.en.json';
import type formsEn from '../messages/forms.en.json';
import type reviewsEn from '../messages/reviews.en.json';
import type exportsEn from '../messages/exports.en.json';
import type apiClientsEn from '../messages/apiClients.en.json';
import type reportsEn from '../messages/reports.en.json';
import type opsEn from '../messages/ops.en.json';
import type adminHelpEn from '../messages/adminHelp.en.json';
import type configureChangesEn from '../messages/configure-changes.en.json';
import type platformEstateEn from '../messages/platformEstate.en.json';
import type platformLeavingEn from '../messages/platformLeaving.en.json';
import type accessKeysEn from '../messages/access-keys.en.json';
import type connectorsFilesEn from '../messages/connectors-files.en.json';
import type exportsAdminEn from '../messages/exports-admin.en.json';
import type securityEn from '../messages/security.en.json';
import type payrollExceptionsEn from '../messages/payrollExceptions.en.json';
import type connectorsEn from '../messages/connectors.en.json';
import type currenciesEn from '../messages/currencies.en.json';
import type languagesEn from '../messages/languages.en.json';
import type attendanceEn from '../messages/attendance.en.json';
import type devicesEn from '../messages/devices.en.json';
import type rostersEn from '../messages/rosters.en.json';
import type setupEn from '../messages/setup.en.json';
import type payEn from '../messages/pay.en.json';
import type notifyEn from '../messages/notify.en.json';
import type whatIfEn from '../messages/whatif.en.json';
import type salaryEn from '../messages/salary.en.json';
import type salaryBandsEn from '../messages/salary-bands.en.json';
import type companySetupEn from '../messages/companySetup.en.json';
import type employeeAccountsEn from '../messages/employeeAccounts.en.json';
import type answerEn from '../messages/answer.en.json';
import type executiveEn from '../messages/executive.en.json';
import type mobileReportsEn from '../messages/mobileReports.en.json';
import type doctemplatesEn from '../messages/doctemplates.en.json';
import type policiesEn from '../messages/policies.en.json';
import type packsEn from '../messages/packs.en.json';
import type positionsEn from '../messages/positions.en.json';
import type postoolsEn from '../messages/postools.en.json';
import type requestsEn from '../messages/requests.en.json';
import type attendanceDaysEn from '../messages/attendance-days.en.json';
import type periodsEn from '../messages/periods.en.json';
import type leaveTypesEn from '../messages/leave-types.en.json';
import type leaveEn from '../messages/leave.en.json';
import type attendanceReportsEn from '../messages/attendance-reports.en.json';
import type leaveCalendarEn from '../messages/leave-calendar.en.json';
import type leaveReportsEn from '../messages/leave-reports.en.json';
import type loansEn from '../messages/loans.en.json';
import type documentsEn from '../messages/documents.en.json';
import type employeesEn from '../messages/employees.en.json';
import type employeeChangesEn from '../messages/employeeChanges.en.json';
import type checklistsEn from '../messages/checklists.en.json';
import type leaveRestrictionsEn from '../messages/leaveRestrictions.en.json';
import type separationsEn from '../messages/separations.en.json';
import type platformEn from '../messages/platform.en.json';
import type platformCustomersEn from '../messages/platformCustomers.en.json';
import type lettersEn from '../messages/letters.en.json';
import type portalEn from '../messages/portal.en.json';
import type complianceEn from '../messages/compliance.en.json';
import type managerEn from '../messages/manager.en.json';
import type workspaceEn from '../messages/workspace.en.json';
import type publicationsEn from '../messages/publications.en.json';
import type recruitmentEn from '../messages/recruitment.en.json';
import type recruitmentFlowEn from '../messages/recruitmentFlow.en.json';
import type recruitmentOffersEn from '../messages/recruitmentOffers.en.json';
import type recruitmentReportsEn from '../messages/recruitmentReports.en.json';
import type sitesEn from '../messages/sites.en.json';
import type inboxEn from '../messages/inbox.en.json';
import type locationEn from '../messages/location.en.json';
import type trailsEn from '../messages/trails.en.json';
import type tasksEn from '../messages/tasks.en.json';
import type helpdeskEn from '../messages/helpdesk.en.json';
import type homeSetupEn from '../messages/homeSetup.en.json';
import type engagementEn from '../messages/engagement.en.json';
import type casesEn from '../messages/cases.en.json';
import type anonymousReportEn from '../messages/anonymousReport.en.json';
import type translationsEn from '../messages/translations.en.json';
import type pageDesignEn from '../messages/pagedesign.en.json';
import serverEn from './generated/server.en.json';
import { pseudoCatalogue, pseudoText } from './pseudo';
import { DEFAULT_NUMBERS, directionOf, LEFT_OUT, type Locale, type NumberPreferences, type HijriPrefs } from './format';

export * from './format';
export { pseudoText, pseudoCatalogue, PSEUDO_OPEN, PSEUDO_CLOSE } from './pseudo';

/** Languages a person can choose; `pseudo` exists only in tests (it is never offered on a screen). */
export const LANGUAGES: readonly Locale[] = ['en', 'ur'];
export type UiLocale = Locale | 'pseudo';

type Catalogue = Record<string, string>;

// English ships with the shell; the Urdu catalogues (web texts, platform server texts, module server texts) are their own chunk,
// fetched by `loadLocale('ur')` before the first Urdu screen is drawn (R-291: the shell script budget, spec 13 FR-UX-PRF-01).
const WEB: Record<Locale, Catalogue> = { en: strip(en), ur: {} };
// Platform server texts ship with the shell; the business modules' texts arrive as their own chunk right after start-up (below).
const SERVER: Record<Locale, Catalogue> = { en: { ...serverEn }, ur: {} };

function strip(catalogue: Record<string, string>): Catalogue {
  return Object.fromEntries(Object.entries(catalogue).filter(([key]) => !key.startsWith('_')));
}

export type MessageKey = keyof typeof answerEn | keyof typeof menuEn | keyof typeof leaveRestrictionsEn | keyof typeof performanceEn | keyof typeof en | keyof typeof configEn | keyof typeof numberingEn | keyof typeof routesEn | keyof typeof notifyEn | keyof typeof doctemplatesEn | keyof typeof payEn | keyof typeof paymentsEn | keyof typeof setupEn | keyof typeof attendanceEn | keyof typeof devicesEn | keyof typeof rostersEn | keyof typeof policiesEn | keyof typeof positionsEn | keyof typeof packsEn | keyof typeof importsEn | keyof typeof exportsEn | keyof typeof apiClientsEn | keyof typeof reportsEn | keyof typeof requestsEn | keyof typeof attendanceDaysEn | keyof typeof attendanceReportsEn | keyof typeof opsEn | keyof typeof adminHelpEn | keyof typeof configureChangesEn | keyof typeof accessKeysEn | keyof typeof platformEstateEn | keyof typeof exportsAdminEn | keyof typeof connectorsFilesEn | keyof typeof connectorsEn | keyof typeof currenciesEn | keyof typeof leaveEn | keyof typeof leaveCalendarEn | keyof typeof periodsEn | keyof typeof leaveTypesEn | keyof typeof leaveReportsEn | keyof typeof loansEn | keyof typeof expensesEn | keyof typeof documentsEn | keyof typeof formsEn | keyof typeof reviewsEn | keyof typeof learningEn | keyof typeof lettersEn | keyof typeof checklistsEn | keyof typeof publicationsEn | keyof typeof payRunsEn | keyof typeof journalsEn | keyof typeof separationsEn | keyof typeof employeesEn | keyof typeof platformEn | keyof typeof employeeChangesEn | keyof typeof platformCustomersEn | keyof typeof portalEn | keyof typeof complianceEn | keyof typeof managerEn | keyof typeof workspaceEn | keyof typeof payslipsEn | keyof typeof taxEn | keyof typeof hrReportsEn | keyof typeof trainingEn | keyof typeof offCycleEn | keyof typeof incrementsEn | keyof typeof benefitsEn | keyof typeof settlementsEn | keyof typeof languagesEn | keyof typeof fundEn | keyof typeof fundsEn | keyof typeof parallelEn | keyof typeof phonesEn | keyof typeof platformFleetEn | keyof typeof supportAccessEn | keyof typeof platformSupportEn | keyof typeof platformPushRelayEn | keyof typeof recruitmentEn | keyof typeof recruitmentFlowEn | keyof typeof recruitmentOffersEn | keyof typeof sitesEn | keyof typeof sodEn | keyof typeof inboxEn | keyof typeof locationEn | keyof typeof tasksEn | keyof typeof postoolsEn | keyof typeof whatIfEn | keyof typeof recruitmentReportsEn | keyof typeof executiveEn | keyof typeof helpdeskEn | keyof typeof casesEn | keyof typeof anonymousReportEn | keyof typeof translationsEn | keyof typeof pageDesignEn | keyof typeof mobileReportsEn | keyof typeof engagementEn | keyof typeof talentEn | keyof typeof trailsEn | keyof typeof tripsEn | keyof typeof salaryEn | keyof typeof homeSetupEn | keyof typeof assetsEn | keyof typeof privacyEn | keyof typeof timesheetsEn | keyof typeof salaryBandsEn | keyof typeof companySetupEn | keyof typeof employeeAccountsEn | keyof typeof selfEn | keyof typeof selfJobsEn | keyof typeof contractsEn | keyof typeof securityEn | keyof typeof approvalsMonitorEn | keyof typeof proofFilesEn | keyof typeof payrollExceptionsEn | keyof typeof platformLeavingEn | keyof typeof usersAuthenticatorEn | keyof typeof approvalsTogetherEn;

let registryVersion = 0;
const listeners = new Set<() => void>();

/** Adds the texts of a lazily loaded screen to the catalogues; mounted roots pick them up at once. */
export function registerMessages(extra: Record<Locale, Record<string, string>>): void {
  for (const locale of LANGUAGES) { Object.assign(WEB[locale], strip(extra[locale])); syncOverrides(locale); }
  registryVersion += 1;
  for (const listener of listeners) listener();
}

const subscribe = (listener: () => void) => { listeners.add(listener); return () => { listeners.delete(listener); }; };
const version = () => registryVersion;

/** The customer's own wording of shipped texts (S1.19c, CR-127): per language the web and server texts that replace the shipped ones. */
export interface TextWording { web: Readonly<Record<string, string>>; server: Readonly<Record<string, string>> }
const WORDING: Record<Locale, { web: Catalogue; server: Catalogue }> = { en: { web: {}, server: {} }, ur: { web: {}, server: {} } };
// The shipped text of each reworded key (undefined when the catalogue did not have it yet), so a reset restores it.
const SHIPPED: Record<Locale, { web: Record<string, string | undefined>; server: Record<string, string | undefined> }> = { en: { web: {}, server: {} }, ur: { web: {}, server: {} } };
const without = (from: Catalogue, keys: Catalogue): Catalogue => Object.fromEntries(Object.entries(from).filter(([key]) => !(key in keys)));

function syncOverrides(locale: Locale): void {
  for (const [kind, target] of [['web', WEB[locale]], ['server', SERVER[locale]]] as const) {
    const wanted = WORDING[locale][kind];
    const kept = SHIPPED[locale][kind];
    for (const key of Object.keys(kept)) {
      if (key in wanted) continue;
      if (kept[key] === undefined) Reflect.deleteProperty(target, key); else target[key] = kept[key];
      Reflect.deleteProperty(kept, key);
    }
    for (const [key, text] of Object.entries(wanted)) {
      if (target[key] === text) continue;
      kept[key] = target[key];
      target[key] = text;
    }
  }
}

/** Puts the customer's wording over the shipped catalogues of a language; a key no longer in it returns to the shipped text. */
export function applyTextOverrides(locale: Locale, wording: TextWording): void {
  WORDING[locale] = { web: { ...wording.web }, server: { ...wording.server } };
  syncOverrides(locale);
  registryVersion += 1;
  for (const listener of listeners) listener();
}

/**
 * The business modules' server texts (S1.20c: HR answers), loaded as their own chunk as soon as the application starts, so
 * module growth never weighs on the shell's script budget (spec 13 FR-UX-PRF-01, R-213). Mounted roots pick them up at once;
 * a module answer can only come after the person acts, by which time they are here. `serverTextsReady` resolves once loaded.
 */
export const serverTextsReady: Promise<void> = import('./generated/modules.en.json')
  .then((moduleEn) => {
    Object.assign(SERVER.en, moduleEn.default);
    syncOverrides('en');
    registryVersion += 1;
    for (const listener of listeners) listener();
  });

const loaded = new Set<UiLocale>(['en', 'pseudo']);
const loading = new Map<Locale, Promise<void>>();

/** True once the texts of the language are in memory (English and the pseudo-locale always are). */
export const isLocaleLoaded = (locale: UiLocale): boolean => loaded.has(locale);

/**
 * Loads the texts of a language that is not part of the shell (Urdu): web texts, platform server texts and the business
 * modules' server texts, one lazy chunk each. Safe to call again; resolves at once when the language is in memory. A
 * language switch awaits it before the screen changes, and `I18nRoot` draws nothing until the start-up language is here,
 * so a key is never shown instead of a text.
 */
export function loadLocale(locale: UiLocale): Promise<void> {
  if (locale === 'en' || locale === 'pseudo') return Promise.resolve();
  const existing = loading.get(locale);
  if (existing) return existing;
  const started = Promise.all([import('../messages/ur.json'), import('./generated/server.ur.json'), import('./generated/modules.ur.json')])
    .then(([web, server, modules]) => {
      // Texts registered earlier by lazy screens (registerMessages) stay; the product's own texts are the base.
      WEB.ur = { ...strip(web.default), ...without(WEB.ur, WORDING.ur.web) };
      SERVER.ur = { ...server.default, ...modules.default, ...without(SERVER.ur, WORDING.ur.server) };
      syncOverrides('ur');
      loaded.add(locale);
      registryVersion += 1;
      for (const listener of listeners) listener();
    });
  loading.set(locale, started);
  started.catch(() => loading.delete(locale));
  return started;
}

export function webMessages(locale: UiLocale, overrides: Readonly<Record<string, string>> = NO_OVERRIDES): Catalogue {
  const base = locale === 'pseudo' ? pseudoCatalogue(WEB.en) : WEB[locale];
  return withOverrides(base, locale === 'pseudo' ? NO_OVERRIDES : overrides);
}

/** Label overrides of the customer and company (cfg.labels, slice S1.12c Build item 15) for the current language: key → text. */
export type LabelOverrides = Readonly<Record<string, string>>;
const NO_OVERRIDES: LabelOverrides = Object.freeze({});

/**
 * The web catalogue with the customer's label overrides (FR-KRN-ORG-08, FR-KRN-MET-22): an override replaces a web text
 * that has no placeholders (menu names, titles, field labels), written as plain ICU text (quotes and braces escaped); a
 * text with placeholders keeps the product's wording, so an override can never break a message.
 */
export function withOverrides(base: Catalogue, overrides: LabelOverrides): Catalogue {
  const keys = Object.keys(overrides);
  if (keys.length === 0) return base;
  const merged = { ...base };
  for (const key of keys) {
    const current = base[key];
    const text = overrides[key];
    if (current === undefined || text === undefined || /[{}]/.test(current.replace(/'[^']*'/g, ''))) continue;
    merged[key] = icuLiteral(text);
  }
  return merged;
}

/** Plain text as an ICU message: apostrophes doubled, braces, # and the like quoted. */
export function icuLiteral(text: string): string {
  return text.replace(/'/g, "''").replace(/[{}#<>|]+/g, (special) => `'${special}'`);
}

/** A server text in the language, English when the Urdu catalogue lacks it, else null. */
export function serverText(key: string, locale: UiLocale, values?: Record<string, string | number>): string | null {
  const base = locale === 'pseudo' ? SERVER.en[key] : (SERVER[locale][key] ?? SERVER.en[key]);
  if (base === undefined) return null;
  const text = values ? base.replace(/\{(\w+)\}/g, (all, name: string) => (name in values ? String(values[name]) : all)) : base;
  return locale === 'pseudo' ? pseudoText(text) : text;
}

interface LocaleSettings {
  locale: UiLocale;
  timeZone: string;
  numbers: NumberPreferences;
  /** The customer's label overrides for this language (empty signed out and in the pseudo-locale). */
  overrides: LabelOverrides;
}

const LocaleContext = createContext<LocaleSettings>({ locale: 'en', timeZone: 'Asia/Karachi', numbers: DEFAULT_NUMBERS, overrides: NO_OVERRIDES });

/** The Intl locale tag for react-intl and React Aria (Pakistan; Western digits unless chosen otherwise, Q6). */
export function localeTag(locale: UiLocale, numbers: NumberPreferences = DEFAULT_NUMBERS): string {
  const base = locale === 'ur' ? 'ur-PK' : locale === 'pseudo' ? 'en-XA' : 'en-PK';
  return `${base}-u-nu-${numbers.digits === 'western' ? 'latn' : 'arabext'}`;
}

/**
 * The texts of everything inside. A text that does not exist is an error and stops the page in development and in every test, so it is found there. At a customer (`forgiving`, only the production build) the page
 * goes on and shows the key of that one text (R-3444); any other fault of a text stays an error.
 */
export function I18nRoot({ locale, timeZone = 'Asia/Karachi', numbers = DEFAULT_NUMBERS, overrides = NO_OVERRIDES, forgiving = false, children }: { locale: UiLocale; timeZone?: string; numbers?: NumberPreferences; overrides?: LabelOverrides; forgiving?: boolean; children: ReactNode }) {
  const effective = locale === 'pseudo' ? NO_OVERRIDES : overrides;
  const settings = useMemo(() => ({ locale, timeZone, numbers, overrides: effective }), [locale, timeZone, numbers, effective]);
  const registered = useSyncExternalStore(subscribe, version, version);
  // eslint-disable-next-line react-hooks/exhaustive-deps
  const messages = useMemo(() => webMessages(locale, effective), [locale, effective, registered]);
  if (!isLocaleLoaded(locale)) { void loadLocale(locale); return null; }
  return (
    <LocaleContext.Provider value={settings}>
      <IntlProvider locale={localeTag(locale, numbers)} messages={messages} defaultLocale="en-PK" timeZone={timeZone}
        onError={(e) => { if (e.code !== 'MISSING_TRANSLATION' || (locale !== 'pseudo' && !forgiving)) throw e; }}>
        {children}
      </IntlProvider>
    </LocaleContext.Provider>
  );
}

/** A part of the page whose dates show the Hijri date too (a person's own pages, G14). */
export function HijriDates({ hijri, children }: { hijri: HijriPrefs | null; children: ReactNode }) {
  const settings = useContext(LocaleContext);
  const value = useMemo(() => ({ ...settings, numbers: { ...settings.numbers, hijri } }), [settings, hijri]);
  return <LocaleContext.Provider value={value}>{children}</LocaleContext.Provider>;
}

export function useLocaleSettings(): LocaleSettings & { direction: 'ltr' | 'rtl'; tag: string } {
  const settings = useContext(LocaleContext);
  return { ...settings, direction: directionOf(settings.locale), tag: localeTag(settings.locale, settings.numbers) };
}

type TextValues = Record<string, string | number | Date>;

/** A value the server left out stands in a sentence as a dash, never as the word "undefined" or as "NaN people" (R-3252). */
function sentence(format: (values?: TextValues) => string, values?: TextValues): string {
  const missing = values && Object.keys(values).filter((name) => (values[name] ?? null) === null);
  if (!missing?.length) return format(values);
  return format({ ...values, ...Object.fromEntries(missing.map((name) => [name, LEFT_OUT])) }).replaceAll('NaN', LEFT_OUT);
}

/** `t(key, values)` for web texts and `server(key)` for server keys, in the current language. */
export function useText() {
  const intl = useIntl();
  const { locale } = useContext(LocaleContext);
  return useMemo(() => ({
    t: (key: MessageKey, values?: TextValues) => sentence((v) => intl.formatMessage({ id: key }, v), values),
    /** Whether there is such a web text (asking `t` for one that does not exist throws, but in the production build). */
    has: (key: string) => key in intl.messages,
    server: (key: string, values?: Record<string, string | number>) => serverText(key, locale, values),
  }), [intl, locale]);
}
