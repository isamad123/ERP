// The employee portal of S1.26a end to end (FR-HRM-SSP-01, -07, -12, FR-HRM-EMP-08, NFR-11, NFR-12): real API host, real access engine, real PostgreSQL. An employee (given the portal's permissions and
// an employment) opens "My profile", changes a phone number (applied at once and recorded), sees an address change would go to HR, asks for a service, and hands their approvals to a colleague for days
// they choose; the three pages open in English and Urdu (light and dark) at 360, 768 and 1280 pixels with no sideways scroll, right to left in Urdu, and no serious axe finding.
import { expect, test, type Locator, type Page } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const PORTAL = [
  'hrm.persons.read', 'hrm.employments.read', 'hrm.change_requests.read', 'hrm.change_requests.create', 'hrm.service_requests.read', 'hrm.service_requests.create', 'hrm.service_requests.cancel',
  'hrm.letter_requests.create', 'iam.delegations.read', 'iam.delegations.create', 'iam.delegations.update', 'org.companies.read',
];

async function typeDate(page: Page, scope: Locator, iso: string): Promise<void> {
  const [y, m, d] = iso.split('-') as [string, string, string];
  for (const [segment, text] of [['month', m], ['day', d], ['year', y]] as const) {
    await scope.getByRole('spinbutton', { name: new RegExp(`^${segment},`, 'i') }).first().click();
    await page.keyboard.type(text);
  }
}

async function choose(page: Page, label: string, option: string | RegExp): Promise<void> {
  await page.getByRole('button', { name: new RegExp(`${label}`) }).first().click();
  await page.getByRole('option', { name: option }).first().click();
}

let employee: Awaited<ReturnType<typeof person>>;
let colleague: Awaited<ReturnType<typeof person>>;

test('FR-HRM-SSP-01 an employee opens their profile and changes a phone number, which applies at once', async ({ browser }) => {
  colleague = await person(browser, { permissions: ['iam.delegations.read', 'iam.delegations.update', 'org.companies.read'], displayName: 'Colleague Cover' });
  employee = await person(browser, { permissions: PORTAL, displayName: 'Esha Employee' });
  await server.attendanceSeed(employee.username);
  const page = employee.page;
  await page.goto('/me/profile');
  await expect(page.getByRole('region', { name: 'Personal details' })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Contact details' })).toContainText('Nothing recorded');
  await page.getByRole('button', { name: 'Add a contact' }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByText('This change applies at once and is recorded.')).toBeVisible();
  await choose(page, 'Kind', 'Mobile');
  await dialog.getByRole('textbox', { name: /Number or address/ }).fill('03001234567');
  await accessible(page, 'portal change dialog');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('region', { name: 'Contact details' })).toContainText('03001234567');
  await expect(page.getByRole('region', { name: 'My change requests' })).toContainText('Applied');

  // An address change is told to go to HR before it is sent.
  await page.getByRole('button', { name: 'New address' }).click();
  await expect(page.getByRole('dialog').getByText('This change goes to HR and applies when they approve it.')).toBeVisible();
  await page.keyboard.press('Escape');
  noProblems(page);
});

test('FR-HRM-SSP-12 the employee asks HR for a letter and sees its status; FR-HRM-SSP-07 they hand their approvals to a colleague', async () => {
  const page = employee.page;
  await page.goto('/me/requests');
  await expect(page.getByText('No requests', { exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'New request' }).click();
  await choose(page, 'What do you need', 'Address proof');
  await page.getByRole('textbox', { name: /Note for HR/ }).fill('For my landlord');
  await page.getByRole('button', { name: 'Send request' }).click();
  const list = page.getByRole('region', { name: 'My service requests' });
  await expect(list).toContainText('Waiting');
  await expect(list).toContainText('For my landlord');
  await accessible(page, 'portal requests');
  await list.getByRole('button', { name: 'Cancel request' }).click();
  await expect(list).toContainText('Cancelled');

  await page.goto('/me/delegation');
  await expect(page.getByText('You have not handed your approvals to anyone.')).toBeVisible();
  await page.getByRole('button', { name: 'New delegation' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('combobox', { name: /Colleague who acts for you/ }).fill('Colleague');
  await page.getByRole('option', { name: /Colleague Cover/ }).click();
  const today = new Date(await server.now());
  const day = (offset: number) => new Date(today.getTime() + offset * 86_400_000).toISOString().slice(0, 10);
  await typeDate(page, dialog.getByRole('group', { name: /First day/ }), day(2));
  await typeDate(page, dialog.getByRole('group', { name: /Last day/ }), day(5));
  await dialog.getByRole('textbox', { name: 'Reason' }).fill('Annual leave');
  await dialog.getByRole('button', { name: 'Hand over approvals' }).click();
  const given = page.getByRole('region', { name: 'I handed over' });
  await expect(given).toContainText('Colleague Cover');
  await expect(given).toContainText('Planned');
  await accessible(page, 'portal delegation');
  await given.getByRole('button', { name: 'Revoke' }).click();
  await page.getByRole('dialog').getByRole('textbox', { name: /Reason/ }).fill('Plans changed');
  await page.getByRole('dialog').getByRole('button', { name: 'Revoke' }).click();
  await expect(given).toContainText('Revoked');
  noProblems(page);
  await colleague.context.close();
  await employee.context.close();
});

test('FR-HRM-SSP-08 the three portal pages open in English and Urdu at three widths with nothing to scroll sideways', async ({ browser }) => {
  const user = await person(browser, { permissions: PORTAL, displayName: 'Esha Employee Two' });
  await server.attendanceSeed(user.username);
  await user.context.close();
  const screens = [
    { path: '/me/profile', name: 'profile', ready: 'main section.erp-card' },
    { path: '/me/requests', name: 'requests', ready: 'main section.erp-card' },
    { path: '/me/delegation', name: 'delegation', ready: 'main h1' },
  ];
  for (const language of ['en', 'ur'] as const) {
    for (const scheme of ['light', 'dark'] as const) {
      const context = await browser.newContext({ colorScheme: scheme, viewport: { width: 1280, height: 900 } });
      await display(context, { language });
      const page = await openPage(context);
      await page.goto('/sign-in');
      await page.locator('input[name="username"]').fill(user.username);
      await page.locator('input[name="password"]').fill(PASSWORD);
      await page.locator('button[type="submit"]').click();
      await expect(page.locator('.erp-shell main h1')).toBeVisible();
      for (const width of [360, 768, 1280] as const) {
        await page.setViewportSize({ width, height: 900 });
        for (const screen of screens) {
          await page.goto(screen.path);
          await expect(page.locator(screen.ready).first()).toBeVisible();
          await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
          expect(await page.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
          await fitsWidth(page).catch((e: Error) => { throw new Error(`${screen.name} ${language} ${scheme} ${width}: ${e.message}`); });
          if (width === 1280) {
            await accessible(page, `portal ${screen.name} ${language} ${scheme}`);
            await shot(page, `portal-${screen.name}-${language}-${scheme}-${width}`);
          }
        }
      }

      noProblems(page);
      await context.close();
    }
  }
});

test('FR-HRM-SSP-01 a person without the rights sees the denied states', async ({ browser }) => {
  const nobody = await person(browser, { permissions: ['org.companies.read'], displayName: 'Nobody Portal' });
  for (const path of ['/me/profile', '/me/requests']) {
    await nobody.page.goto(path);
    await expect(nobody.page.getByRole('heading', { name: 'You cannot open this page' })).toBeVisible();
  }

  noProblems(nobody.page);
  await nobody.context.close();
});

test('FR-HRM-SSP-06 an administrator sets up the home page of a role; its people see it, in English and Urdu', async ({ browser }) => {
  const admin = await person(browser, { permissions: ['cfg.home_layouts.read', 'cfg.home_layouts.update'], displayName: 'Home Admin' });
  const page = admin.page;
  await page.goto('/settings/home');
  await expect(page.getByText('No role has a set-up yet')).toBeVisible();
  await choose(page, 'Role', /^Business user/i);
  await page.getByRole('button', { name: 'Set up a role' }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox', { name: 'Welcome text (English)' }).fill('Welcome to the team.\nAsk HR if you need help.');
  await dialog.getByRole('textbox', { name: 'Welcome text (Urdu)' }).fill('ٹیم میں خوش آمدید۔ مدد کے لیے ایچ آر سے پوچھیں۔');
  await choose(page, 'Add a page', 'Notifications');
  await accessible(page, 'home set-up editor');
  await shot(page, 'home-setup-editor');
  await dialog.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByRole('button', { name: 'Change' })).toBeVisible();
  await accessible(page, 'home set-up page');
  await shot(page, 'home-setup-page');

  const staff = await person(browser, { displayName: 'New Starter' });
  await expect(staff.page.getByText('Welcome to the team.')).toBeVisible();
  await expect(staff.page.getByRole('navigation', { name: 'Quick links' }).getByRole('link', { name: 'Notifications' })).toBeVisible();
  await accessible(staff.page, 'home with a role set-up');
  await shot(staff.page, 'home-with-setup');
  await staff.page.setViewportSize({ width: 360, height: 800 });
  await fitsWidth(staff.page);
  await display(staff.context, { language: 'ur' });
  await staff.page.reload();
  await expect(staff.page.getByText('ٹیم میں خوش آمدید۔', { exact: false })).toBeVisible();
  await fitsWidth(staff.page);
  await shot(staff.page, 'home-with-setup-ur-360');

  await page.getByRole('button', { name: 'Remove' }).click();
  await page.getByRole('alertdialog').getByRole('button', { name: 'Remove' }).click();
  await expect(page.getByText('No role has a set-up yet')).toBeVisible();
  noProblems(page);
  noProblems(staff.page);
  await staff.context.close();
  await admin.context.close();
});
