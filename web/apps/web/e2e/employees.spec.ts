// The employee screens of S1.21a end to end (FR-HRM-EMP-01 to -07, -18, FR-ADM-UXA-05, GHR-02, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. HR hires a person through the six steps, leaves in the
// middle, signs in again and finds the unfinished hire at the same step (another person does not see it); the hire deletes the draft; a CNIC already on file is refused with the person named; the profile shows the
// identity number masked and "Show" reveals it. The list, the unfinished hires, the hire form and the profile open in English and Urdu (light and dark) at three widths: no sideways scroll, right to left in Urdu,
// no serious axe finding.
import { expect, test, type Browser, type Locator, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.employments.read', 'hrm.employments.create', 'hrm.persons.read', 'hrm.persons.create', 'hrm.persons.update', 'hrm.person_identifiers.read', 'hrm.person_identifiers.create', 'hrm.person_identifiers.reveal',
  'hrm.person_contacts.read', 'hrm.person_contacts.create', 'hrm.person_addresses.read', 'hrm.person_relations.read', 'hrm.person_qualifications.read', 'hrm.employment_assignments.read', 'hrm.employment_events.read',
  'hrm.contracts.read', 'hrm.probation_records.read', 'hrm.employee_bank_accounts.read', 'org.companies.read', 'org.org_units.read', 'org.branches.read', 'ref.banks.read', 'cfg.saved_views.share',
];
const digits = () => String(Math.floor(1_000_000 + Math.random() * 8_999_999));
const CNIC = `35202-${digits()}-3`;
const LAST4 = CNIC.replace(/\D/g, '').slice(-4);

async function signIn(page: Page, username: string): Promise<void> {
  await page.goto('/sign-in');
  await page.locator('input[name="username"]').fill(username);
  await page.locator('input[name="password"]').fill(PASSWORD);
  await page.locator('button[type="submit"]').click();
  await expect(page.locator('.erp-shell main h1')).toBeVisible();
}

/** A choice in a select: its button is named by the value shown and then the label. */
async function choose(page: Page, label: string, option: string | RegExp): Promise<void> {
  await page.getByRole('button', { name: new RegExp(`\\s${label}\\s*\\*?$`) }).first().click();
  await page.getByRole('option', { name: option }).first().click();
}

async function typeDate(page: Page, scope: Locator, iso: string): Promise<void> {
  const [y, m, d] = iso.split('-') as [string, string, string];
  for (const [segment, text] of [['month', m], ['day', d], ['year', y]] as const) {
    await scope.getByRole('spinbutton', { name: new RegExp(`^${segment}`, 'i') }).first().click();
    await page.keyboard.type(text);
  }
}

const next = (page: Page) => page.getByRole('button', { name: 'Next', exact: true }).click();
const step = (page: Page, name: string) => page.getByRole('region', { name });

async function personAndIdentifier(page: Page, first: string, last: string, cnic: string): Promise<void> {
  await field(page, 'First name').fill(first);
  await field(page, 'Last name').fill(last);
  await choose(page, 'Gender', /Female/);
  await typeDate(page, page.getByRole('group', { name: /Date of birth/ }), '1992-05-17');
  await next(page);
  await expect(step(page, 'Identity number')).toBeVisible();
  await choose(page, 'Kind of number', /CNIC/);
  await field(page, 'Number').fill(cnic);
  await next(page);
  await expect(step(page, 'Contacts and address')).toBeVisible();
  await field(page, 'Mobile number').fill('0300 1234567');
  await next(page);
  await expect(step(page, 'Employment')).toBeVisible();
}

async function employment(page: Page): Promise<void> {
  await choose(page, 'Company', /./);
  await choose(page, 'Employee type', /Permanent/);
  await typeDate(page, page.getByRole('group', { name: /Joining date/ }), '2026-12-01');
  await choose(page, 'Unit', /./);
  await choose(page, 'Branch', /./);
  await field(page, 'Title').fill('Analyst');
}

let hr: Awaited<ReturnType<typeof person>>;
let colleague: Awaited<ReturnType<typeof person>>;
let profileUrl = '';

test('FR-ADM-UXA-05 a hire left in the middle is offered again at the same step after signing in; another person does not see it', async ({ browser }) => {
  hr = await person(browser, { permissions: HR, displayName: 'Hira Hiring' });
  colleague = await person(browser, { permissions: ['hrm.employments.read', 'hrm.employments.create', 'org.companies.read'], displayName: 'Colleen Other' });
  const prefix = `EM${Math.random().toString(36).slice(2, 5).toUpperCase()}`;
  await server.orgStructure(prefix); // units and branches of the first company to hire into
  await server.branches(prefix, 2);
  const page = hr.page;
  await page.goto('/people/employees/new');
  await expect(step(page, 'Person')).toBeVisible();
  await personAndIdentifier(page, 'Zainab', 'Tester', CNIC);
  const saved = page.waitForResponse((r) => r.url().includes('/api/cfg/drafts') && r.request().method() === 'PUT' && (r.request().postData() ?? '').includes('Analyst'), { timeout: 20_000 });
  await employment(page);
  await saved; // the draft holds the last entry (it is saved a few seconds after the last change)
  await hr.context.close(); // the browser is closed in the middle of the hire

  const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
  await display(context, { language: 'en' });
  const again = await openPage(context);
  await signIn(again, hr.username);
  await again.goto('/people/employees');
  await expect(again.getByText('You have 1 unfinished hire.')).toBeVisible();
  await again.goto('/people/unfinished-hires');
  const row = again.getByRole('row', { name: /Zainab Tester/ });
  await expect(row.getByRole('cell', { name: 'Employment' })).toBeVisible();
  await row.getByRole('button', { name: 'Continue' }).click();
  await expect(step(again, 'Employment')).toBeVisible();
  await expect(field(again, 'Title')).toHaveValue('Analyst');
  hr = { ...hr, page: again, context };

  const other = colleague.page;
  await other.goto('/people/unfinished-hires');
  await expect(other.getByText('No unfinished hires')).toBeVisible();
});

test('FR-HRM-EMP-02 FR-HRM-EMP-07 the hire is made from the review, the draft is gone, and the profile opens', async () => {
  const page = hr.page;
  await next(page); // employment -> bank
  await expect(step(page, 'Bank account')).toBeVisible();
  await next(page);
  await expect(step(page, 'Review')).toBeVisible();
  await expect(page.getByText('Zainab Tester')).toBeVisible();
  await expect(page.getByText(`*****${LAST4}`)).toBeVisible(); // the number is only ever shown by its last four characters
  await page.getByRole('button', { name: 'Hire', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Zainab Tester', level: 1 })).toBeVisible();
  profileUrl = page.url();
  await page.goto('/people/unfinished-hires');
  await expect(page.getByText('No unfinished hires')).toBeVisible();
});

test('GHR-02 FR-HRM-EMP-05 the identity number is masked and "Show" reveals it, then it is hidden again', async () => {
  const page = hr.page;
  await page.goto(profileUrl);
  await expect(page.getByRole('heading', { name: 'Zainab Tester', level: 1 })).toBeVisible();
  await page.getByRole('tab', { name: 'Identity numbers' }).click();
  await expect(page.getByText(`*****${LAST4}`)).toBeVisible();
  await page.getByRole('button', { name: /^Show/ }).click();
  await expect(page.getByText(CNIC)).toBeVisible();
  await page.getByRole('tab', { name: 'Personal' }).click();
  await page.getByRole('tab', { name: 'Identity numbers' }).click();
  await expect(page.getByText(CNIC)).toHaveCount(0);
});

test('FR-HRM-EMP-18 a CNIC already on file is refused and the person it belongs to is named', async () => {
  const page = hr.page;
  await page.goto('/people/employees/new');
  await personAndIdentifier(page, 'Other', 'Person', CNIC);
  await employment(page);
  await next(page);
  await next(page);
  await page.getByRole('button', { name: 'Hire', exact: true }).click();
  await expect(page.getByText(/already/i).first()).toBeVisible();
  await expect(page.getByText('Zainab Tester').first()).toBeVisible();
  await page.getByRole('button', { name: 'Go to the identity number' }).click();
  await expect(step(page, 'Identity number')).toBeVisible();
  // the half-made hire is an unfinished hire like any other: remove it
  await page.goto('/people/unfinished-hires');
  await page.getByRole('row', { name: /Other Person/ }).getByRole('button', { name: 'Delete' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Delete' }).click();
  await expect(page.getByText('No unfinished hires')).toBeVisible();
});

const WIDTHS = [360, 768, 1280] as const;
async function screens(browser: Browser): Promise<void> {
  const screensToOpen = [
    { path: '/people/employees', name: 'list', ready: 'main table' },
    { path: '/people/unfinished-hires', name: 'unfinished', ready: 'main h1' },
    { path: '/people/employees/new', name: 'hire', ready: 'main ol' },
    { path: profileUrl.replace(/^https?:\/\/[^/]+/, ''), name: 'profile', ready: 'main [role="tablist"]' },
  ];
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await signIn(page, hr.username);
      for (const width of WIDTHS) {
        await page.setViewportSize({ width, height: 900 });
        for (const target of screensToOpen) {
          await page.goto(target.path);
          await expect(page.locator(target.ready).first()).toBeVisible();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch(async (e: Error) => {
            const wide = await page.evaluate(() => [...document.querySelectorAll('main *')].filter((el) => el.getBoundingClientRect().right > window.innerWidth + 1 && !el.closest('.erp-scroll-region')).slice(0, 8).map((el) => `${el.tagName}.${String((el as HTMLElement).className).slice(0, 40)}:${Math.round(el.getBoundingClientRect().width)}`));
            throw new Error(`${target.name} ${language} ${scheme} ${width}: ${e.message} ${wide.join(' | ')}`);
          });
          if (width === 1280) {
            await accessible(page, `employees ${target.name} ${language} ${scheme}`);
            await shot(page, `employees-${target.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
}

test('FR-HRM-EMP-01 NFR-12 NFR-13 the employee screens open in English and Urdu at three widths with nothing to scroll sideways', async ({ browser }) => {
  test.setTimeout(240_000);
  await screens(browser);
});
