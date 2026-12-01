// The vendor platform console end to end (slice S1.17a, Acceptance; FR-ADM-PLT-10; rulings Q1 to Q4, Q9): a platform administrator
// activates from the one-time link (authenticator and password together), manages platform users, reads the platform audit, signs
// out and in again with the authenticator; the console answers only on its own host. Accessibility, keyboard, three widths, English
// and Urdu, screenshots. The scenarios build on each other and run in order.
import { expect, test, type Browser, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { accessible, advance, display, field, fitsWidth, noProblems, openPage, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const consoleUrl = process.env.E2E_CONSOLE_URL ?? 'https://console.localhost';
const PASSWORD = 'Vendor-Console-2026!';
const admin = { email: '', secret: '' };

async function freshConsole(browser: Browser, width = 1280, language: 'en' | 'ur' = 'en'): Promise<{ context: BrowserContext; page: Page }> {
  const context = await browser.newContext({ viewport: { width, height: 900 }, baseURL: consoleUrl });
  await display(context, { language });
  return { context, page: await openPage(context) };
}

/** A field of a dialog by its visible label (a required field's label ends with the "*" marker). */
function inside(scope: Locator, label: string): Locator {
  return scope.getByLabel(new RegExp(`^${label}\\s*\\*?$`));
}

async function codeFor(page: Page, secret: string): Promise<string> {
  await advance([page], 31_000); // a new step: a code is used once
  return server.totp(secret);
}

test('FR-ADM-PLT-10 a platform admin activates from the link, sets up the authenticator and lands in the console', async ({ browser }) => {
  const invited = await server.platformInvite('platform_admin', 'Ayesha Vendor');
  admin.email = invited.email;
  const { context, page } = await freshConsole(browser);
  await page.goto(invited.link);
  await expect(page.getByRole('heading', { name: 'Activate your platform account' })).toBeVisible();
  await expect(page).toHaveURL(/\/activate$/); // the token leaves the address bar at once
  await expect(page.getByTestId('activation-secret')).toBeVisible();
  admin.secret = (await page.getByTestId('activation-secret').innerText()).trim();
  await accessible(page, 'console-activate');
  await shot(page, 'console-activate-en-1280');

  await field(page, 'New password').fill(PASSWORD);
  await field(page, 'Repeat the new password').fill(PASSWORD);
  await field(page, 'Code from the authenticator app').fill(await codeFor(page, admin.secret));
  await page.getByRole('button', { name: 'Activate and sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Platform console', level: 1 })).toBeVisible();
  await expect(page.getByText('Your role: Platform administrator')).toBeVisible();
  await accessible(page, 'console-home');
  noProblems(page);
  await context.close();
});

test('FR-ADM-PLT-10 sign-in needs the password and the authenticator; a wrong password says nothing more', async ({ browser }) => {
  const { context, page } = await freshConsole(browser);
  await page.goto('/sign-in');
  await expect(page.getByRole('heading', { name: 'Sign in to the platform console' })).toBeVisible();
  await accessible(page, 'console-sign-in');
  await shot(page, 'console-sign-in-en-1280');
  await field(page, 'E-mail').fill(admin.email);
  await field(page, 'Password').fill('Not-the-password-1');
  await page.getByRole('button', { name: 'Continue' }).click();
  await expect(page.getByText(/The e-mail, password or code is not right/)).toBeVisible();

  // Keyboard only: the fields and the button in order.
  await field(page, 'E-mail').fill(admin.email);
  await field(page, 'Password').focus();
  await page.keyboard.type(PASSWORD);
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { name: 'Enter your authenticator code' })).toBeVisible();
  await field(page, 'Authenticator code').fill(await codeFor(page, admin.secret));
  await page.keyboard.press('Enter');
  await expect(page.getByRole('heading', { name: 'Platform console', level: 1 })).toBeVisible();
  noProblems(page);
  await context.close();
});

test('FR-ADM-PLT-10 the admin adds a provisioning person (the link is e-mailed, never shown), a licensing person waits for a second admin, and the audit shows it', async ({ browser }) => {
  const { context, page } = await freshConsole(browser);
  await page.goto('/sign-in');
  await field(page, 'E-mail').fill(admin.email);
  await field(page, 'Password').fill(PASSWORD);
  await page.getByRole('button', { name: 'Continue' }).click();
  await field(page, 'Authenticator code').fill(await codeFor(page, admin.secret));
  await page.getByRole('button', { name: 'Sign in' }).click();
  await page.getByRole('navigation', { name: 'Platform console' }).getByRole('link', { name: 'Platform users' }).click();
  await expect(page.getByRole('heading', { name: 'Platform users', level: 1 })).toBeVisible();
  await expect(page.getByRole('region', { name: 'Platform users' })).toBeVisible();

  const email = `lic-${Math.random().toString(36).slice(2, 10)}@vendor.test`;
  await page.getByRole('button', { name: 'Add platform user' }).click();
  const add = page.getByRole('dialog', { name: 'Add platform user' });
  await inside(add, 'E-mail').fill(email);
  await inside(add, 'Name').fill('Bilal Provisioning');
  await add.getByRole('button', { name: /Role$/ }).click();
  await page.getByRole('option', { name: 'Provisioning' }).click();
  await add.getByRole('button', { name: 'Add' }).click();
  // S1.17b (S1.17a review finding 4): no link is ever shown. The browser tests have no mail relay, so the console says the e-mail could not be sent.
  await expect(page.getByText(/the e-mail could not be sent/)).toBeVisible();
  await expect(page.getByTestId('activation-link')).toHaveCount(0);

  const row = page.getByRole('row', { name: /Bilal Provisioning/ });
  await expect(row).toContainText('Provisioning');
  await expect(row).toContainText('Not yet');
  await row.getByRole('button', { name: 'Actions for Bilal Provisioning' }).click();
  await expect(page.getByRole('menuitem', { name: 'Send the link again' })).toBeVisible();
  await page.keyboard.press('Escape');

  // A licensing person is held for a second platform admin: no row is added, a request waits.
  await page.getByRole('button', { name: 'Add platform user' }).click();
  const held = page.getByRole('dialog', { name: 'Add platform user' });
  await inside(held, 'E-mail').fill(`held-${Math.random().toString(36).slice(2, 10)}@vendor.test`);
  await inside(held, 'Name').fill('Held Licensing');
  await held.getByRole('button', { name: /Role$/ }).click();
  await page.getByRole('option', { name: 'Licensing' }).click();
  await held.getByRole('button', { name: 'Add' }).click();
  await expect(page.getByText(/waits for a second platform administrator/)).toBeVisible();
  await expect(page.getByRole('row', { name: /Held Licensing/ })).toHaveCount(0);
  await row.getByRole('button', { name: 'Actions for Bilal Provisioning' }).click();
  await page.getByRole('menuitem', { name: 'Disable' }).click();
  const disable = page.getByRole('dialog', { name: 'Disable Bilal Provisioning' });
  await inside(disable, 'Reason').fill('Left the licensing team');
  await disable.getByRole('button', { name: 'Save' }).click();
  await expect(row).toContainText('Disabled');
  await accessible(page, 'console-users');
  await shot(page, 'console-users-en-1280');

  await page.getByRole('navigation', { name: 'Platform console' }).getByRole('link', { name: 'Platform audit' }).click();
  await expect(page.getByRole('heading', { name: 'Platform audit', level: 1 })).toBeVisible();
  const entries = page.getByRole('region', { name: 'Platform audit entries' });
  await expect(entries.getByRole('row').filter({ hasText: 'platform.users.status' }).first()).toBeVisible();
  await expect(entries.getByRole('row').filter({ hasText: 'platform.users.create' }).first()).toBeVisible();
  await field(page, 'Action starts with').fill('platform.sign_in');
  await page.getByRole('button', { name: 'Search' }).click();
  await expect(entries.getByRole('row').filter({ hasText: 'platform.users.create' })).toHaveCount(0);
  await expect(entries.getByRole('row').filter({ hasText: 'Failed' }).first()).toBeVisible(); // the wrong password of the earlier scenario
  await accessible(page, 'console-audit');
  await shot(page, 'console-audit-en-1280');
  noProblems(page);
  await context.close();
});

test('FR-ADM-PLT-10 Q9 the console fits three widths, works in Urdu right to left, and is refused on a customer host', async ({ browser, baseURL }) => {
  for (const width of [1280, 768, 375]) {
    const { context, page } = await freshConsole(browser, width, width === 768 ? 'ur' : 'en');
    await page.goto('/sign-in');
    await field(page, width === 768 ? 'ای میل' : 'E-mail').fill(admin.email);
    await field(page, width === 768 ? 'پاس ورڈ' : 'Password').fill(PASSWORD);
    await page.getByRole('button', { name: width === 768 ? 'آگے' : 'Continue' }).click();
    await field(page, width === 768 ? 'آتھنٹیکیٹر کوڈ' : 'Authenticator code').fill(await codeFor(page, admin.secret));
    await page.getByRole('button', { name: width === 768 ? 'سائن اِن' : 'Sign in' }).click();
    await expect(page.getByRole('heading', { name: width === 768 ? 'پلیٹ فارم کنسول' : 'Platform console', level: 1 })).toBeVisible();
    await page.goto('/users'); // a fresh page load: the session comes back from the HttpOnly cookie
    await expect(page.getByRole('heading', { name: width === 768 ? 'پلیٹ فارم صارفین' : 'Platform users', level: 1 })).toBeVisible();
    if (width === 768) await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
    await fitsWidth(page);
    await accessible(page, `console-users-${width}`);
    await shot(page, `console-users-${width === 768 ? 'ur' : 'en'}-${width}`);
    await page.goto('/audit');
    await expect(page.getByRole('region', { name: width === 768 ? 'پلیٹ فارم آڈٹ کے اندراجات' : 'Platform audit entries' })).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `console-audit-${width}`);
    await shot(page, `console-audit-${width === 768 ? 'ur' : 'en'}-${width}${width === 1280 ? '-reload' : ''}`);
    noProblems(page);
    await context.close();
  }

  // The customer's host (the suite's base address) knows nothing of the console: its pages are the customer's and its API is 404.
  const customer = await browser.newContext({ baseURL });
  const page = await openPage(customer);
  await page.goto('/sign-in');
  const status = await page.evaluate(async () => (await fetch('/api/platform/auth/sign-in', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' })).status);
  expect(status).toBe(404);
  await customer.close();
});
