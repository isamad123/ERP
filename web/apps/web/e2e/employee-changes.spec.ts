// The employee timeline, changes, corrections, as-of view and the part-b screens of S1.21 end to end (FR-HRM-EMP-03, -11, -17, -18, GHR-04, FR-XM-05, NFR-12, NFR-13): real API host, real access engine, real PostgreSQL.
// HR hires a person, records an acting charge with a future date (the impact check is shown first), corrects the date backward (a correction replaces the earlier event, nothing is edited), records a change
// with a past date (the impact must be confirmed), sends a promotion for approval (it waits), and sees the as-of view and the timeline with old and new values. The timeline, the duplicate queue and the import entry open in
// English and Urdu at three widths with no sideways scroll, right to left in Urdu, no serious axe finding. Dates come from the server's test clock in Asia/Karachi, never the real date.
import { expect, test, type Browser, type Locator, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const HR = [
  'hrm.employments.read', 'hrm.employments.create', 'hrm.employments.transfer', 'hrm.employments.link_user', 'hrm.persons.read', 'hrm.persons.create', 'hrm.persons.update', 'hrm.person_identifiers.read', 'hrm.person_identifiers.create',
  'hrm.person_contacts.read', 'hrm.person_contacts.create', 'hrm.person_addresses.read', 'hrm.person_relations.read', 'hrm.person_qualifications.read', 'hrm.employment_assignments.read', 'hrm.employment_events.read',
  'hrm.employment_events.create', 'hrm.contracts.read', 'hrm.probation_records.read', 'hrm.employee_bank_accounts.read', 'org.companies.read', 'org.org_units.read', 'org.branches.read', 'ref.banks.read', 'cfg.saved_views.share',
  'hrm.person_duplicate_cases.read', 'hrm.person_duplicate_cases.update', 'hrm.persons.merge', 'itg.imports.manage', 'iam.users.read', 'hrm.positions.read',
];
const digits = () => String(Math.floor(1_000_000 + Math.random() * 8_999_999));
const CNIC = `35202-${digits()}-5`;

/** A date relative to the server's test clock, as the company (Asia/Karachi) counts days. */
async function day(offset: number): Promise<string> {
  const now = await server.now();
  return new Date(now + offset * 86_400_000).toLocaleDateString('en-CA', { timeZone: 'Asia/Karachi' });
}

async function choose(page: Page | Locator, label: string, option: string | RegExp): Promise<void> {
  await page.getByRole('button', { name: new RegExp(`\\s${label}\\s*\\*?$`) }).first().click();
  const root = 'goto' in page ? page : page.page(); // the options open in a popover outside the dialog
  await root.getByRole('option', { name: option }).first().click();
}

async function typeDate(page: Page, scope: Locator, iso: string): Promise<void> {
  const [y, m, d] = iso.split('-') as [string, string, string];
  for (const [segment, text] of [['month', m], ['day', d], ['year', y]] as const) {
    await scope.getByRole('spinbutton', { name: new RegExp(`^${segment},`, 'i') }).first().click();
    await page.keyboard.type(text);
  }
}

const next = (page: Page) => page.getByRole('button', { name: 'Next', exact: true }).click();
const step = (page: Page, name: string) => page.getByRole('region', { name });

let hr: Awaited<ReturnType<typeof person>>;
let profileUrl = '';

test('FR-HRM-EMP-07 HR hires the person whose changes follow', async ({ browser }) => {
  hr = await person(browser, { permissions: HR, displayName: 'Hira Changing' });
  const prefix = `EC${Math.random().toString(36).slice(2, 5).toUpperCase()}`;
  await server.orgStructure(prefix);
  await server.branches(prefix, 2);
  const page = hr.page;
  await page.goto('/people/employees/new');
  await field(page, 'First name').fill('Mariam');
  await field(page, 'Last name').fill('Changer');
  await choose(page, 'Gender', /Female/);
  await typeDate(page, page.getByRole('group', { name: /Date of birth/ }), '1991-03-09');
  await next(page);
  await choose(page, 'Kind of number', /CNIC/);
  await field(page, 'Number').fill(CNIC);
  await next(page);
  await field(page, 'Mobile number').fill('0300 7654321');
  await next(page);
  await expect(step(page, 'Employment')).toBeVisible();
  await choose(page, 'Company', /./);
  await choose(page, 'Employee type', /Permanent/);
  await typeDate(page, page.getByRole('group', { name: /Joining date/ }), await day(-60));
  await choose(page, 'Unit', /./);
  await choose(page, 'Branch', /./);
  await field(page, 'Title').fill('Analyst');
  await next(page);
  await next(page);
  await page.getByRole('button', { name: 'Hire', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Mariam Changer', level: 1 })).toBeVisible();
  profileUrl = page.url();
});

test('FR-HRM-EMP-03 GHR-04 an acting charge with a future date shows its effect first and is marked as taking effect later', async () => {
  const page = hr.page;
  await page.goto(profileUrl);
  await page.getByRole('tab', { name: 'Timeline' }).click();
  await expect(page.getByRole('list', { name: 'Timeline' }).getByRole('listitem')).toHaveCount(1);
  await page.getByRole('button', { name: 'Change', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Change this employment' });
  await choose(dialog, 'Kind of change', /Acting/);
  await choose(dialog, 'Reason', /./);
  await typeDate(page, dialog.getByRole('group', { name: /Effective date/ }), await day(30));
  await dialog.getByLabel(/^Title/).fill('Acting Lead');
  await dialog.getByRole('button', { name: 'Check the effect' }).click();
  await expect(dialog.getByText(/will take effect on its date|takes effect on its date/)).toBeVisible();
  await dialog.getByRole('button', { name: 'Save the change' }).click();
  await expect(page.getByText('The change was saved.').first()).toBeVisible();
  const items = page.getByRole('list', { name: 'Timeline' }).getByRole('listitem');
  await expect(items).toHaveCount(2);
  await expect(items.first().getByText('Takes effect later')).toBeVisible();
  await expect(items.first().getByText('Acting Lead')).toBeVisible();
  await expect(items.first().getByText('Analyst')).toBeVisible(); // the value before, struck through
  await shot(page, 'employee-changes-timeline-future-event');
});

test('FR-XM-05 the date is corrected backward by a correction: the earlier event stays, marked as replaced', async () => {
  const page = hr.page;
  const items = page.getByRole('list', { name: 'Timeline' }).getByRole('listitem');
  await items.first().getByRole('button', { name: 'Correct' }).click();
  const dialog = page.getByRole('dialog', { name: 'Correct an earlier change' });
  await expect(dialog.getByLabel(/^Title/)).toHaveValue('Acting Lead'); // the original's values
  await choose(dialog, 'Reason', /./);
  await typeDate(page, dialog.getByRole('group', { name: /Effective date/ }), await day(10));
  await dialog.getByRole('button', { name: 'Check the effect' }).click();
  await dialog.getByRole('button', { name: 'Save the change' }).click();
  await expect(page.getByText('The change was saved.').first()).toBeVisible();
  await expect(items).toHaveCount(3);
  await expect(page.getByText('Replaced by a correction')).toBeVisible();
  await expect(page.getByText('Corrects an earlier event')).toBeVisible();
});

test('GHR-04 a change dated in the past shows its effect and cannot be saved until it is confirmed', async () => {
  const page = hr.page;
  await page.getByRole('button', { name: 'Change', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Change this employment' });
  await choose(dialog, 'Kind of change', /Acting/);
  await choose(dialog, 'Reason', /./);
  await typeDate(page, dialog.getByRole('group', { name: /Effective date/ }), await day(-10));
  await dialog.getByLabel(/^Title/).fill('Acting Analyst');
  await dialog.getByRole('button', { name: 'Check the effect' }).click();
  await expect(dialog.getByText(/This date is in the past/)).toBeVisible();
  await shot(page, 'employee-changes-impact-of-a-past-date');
  const save = dialog.getByRole('button', { name: 'Save the change' });
  await expect(save).toBeDisabled();
  await dialog.getByText(/I have read the effect/).click();
  await expect(save).toBeEnabled();
  await save.click();
  await expect(page.getByText('The change was saved.').first()).toBeVisible();
});

test('FR-XM-32 a promotion is sent for approval and waits on the timeline', async () => {
  const page = hr.page;
  await page.getByRole('button', { name: 'Change', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Change this employment' });
  await choose(dialog, 'Kind of change', /Promotion/);
  await choose(dialog, 'Reason', /./);
  await typeDate(page, dialog.getByRole('group', { name: /Effective date/ }), await day(40));
  await dialog.getByLabel(/^Title/).fill('Senior Analyst');
  await dialog.getByRole('button', { name: 'Check the effect' }).click();
  await expect(dialog.getByText('This change will be sent for approval first.')).toBeVisible();
  await dialog.getByRole('button', { name: 'Save the change' }).click();
  await expect(page.getByText('The change was sent for approval.').first()).toBeVisible();
  await expect(page.getByText('Waiting for approval')).toBeVisible();
  await shot(page, 'employee-changes-promotion-waiting');
});

test('FR-HRM-EMP-11 the as-of date redraws the profile as it will be, and the timeline filter asks the server', async () => {
  const page = hr.page;
  await expect(page.getByRole('heading', { name: 'Mariam Changer', level: 1 })).toBeVisible();
  await typeDate(page, page.getByRole('group', { name: /Show the record as of/ }), await day(20));
  await expect(page.getByText(/Showing the record as it will be on/)).toBeVisible();
  await expect(page.getByLabel('Key facts').getByText('Acting Lead')).toBeVisible(); // the corrected acting charge, in force 10 days from now
  await page.getByRole('button', { name: 'Back to today' }).click();
  await expect(page.getByLabel('Key facts').getByText('Acting Analyst')).toBeVisible();
  await choose(page, 'Show events of kind', /Hire/);
  await expect(page.getByRole('list', { name: 'Timeline' }).getByRole('listitem')).toHaveCount(1);
});

test('FR-HRM-EMP-17 the employment can be linked to a sign-in user from the profile', async ({ browser }) => {
  const other = await person(browser, { permissions: ['hrm.employments.read'], displayName: 'Linda Linked' });
  const page = hr.page;
  await page.goto(profileUrl);
  await page.getByRole('tab', { name: 'Employment' }).click();
  await page.getByRole('button', { name: 'Link', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Link a user to this employee' });
  await dialog.getByRole('combobox', { name: /User/ }).fill('Linda');
  await page.getByRole('option', { name: /Linda Linked/ }).click();
  await dialog.getByRole('button', { name: 'Link', exact: true }).click();
  await expect(page.getByText('The user was linked.').first()).toBeVisible();
  await expect(page.getByText('Linda Linked')).toBeVisible();
  await other.context.close();
});

const WIDTHS = [360, 768, 1280] as const;
async function screens(browser: Browser): Promise<void> {
  const open = [
    { path: profileUrl.replace(/^https?:\/\/[^/]+/, ''), name: 'profile', ready: 'main [role="tablist"]', tab: 'Timeline' },
    { path: '/people/duplicates', name: 'duplicates', ready: 'main h1' },
    { path: '/people/import', name: 'import', ready: 'main h1' },
  ];
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await page.goto('/sign-in');
      await page.locator('input[name="username"]').fill(hr.username);
      await page.locator('input[name="password"]').fill(PASSWORD);
      await page.locator('button[type="submit"]').click();
      await expect(page.locator('.erp-shell main h1')).toBeVisible();
      for (const width of WIDTHS) {
        await page.setViewportSize({ width, height: 900 });
        for (const target of open) {
          await page.goto(target.path);
          await expect(page.locator(target.ready).first()).toBeVisible();
          if (target.tab) await page.getByRole('tab', { name: language === 'ur' ? 'تاریخی ترتیب' : target.tab }).click();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page);
          if (width === 1280) {
            await accessible(page, `employee changes ${target.name} ${language} ${scheme}`);
            await shot(page, `employee-changes-${target.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
}

test('FR-HRM-EMP-11 NFR-12 NFR-13 the part-b screens open in English and Urdu at three widths with nothing to scroll sideways', async ({ browser }) => {
  test.setTimeout(300_000);
  await screens(browser);
});
