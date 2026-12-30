// The vendor console's customers, requests and lifecycle end to end (slice S1.17b, Acceptance; FR-ADM-PLT-01, -03, -11; rulings Q7, Q8, Q10): the customer list with filters and
// a saved view, a customer's page, suspend and resume asked for by a provisioning person and approved by a platform admin (nobody approves their own request), and an
// entitlement change drafted by a licensing person, shown as a difference and approved by another person. Accessibility, keyboard, three widths, English and Urdu, screenshots.
// The provisioning wizard and applying a signed entitlement are covered by the integration tests (they create databases and need the issuer's signature).
import { expect, test, type Browser, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { accessible, advance, display, field, fitsWidth, noProblems, openPage, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const consoleUrl = process.env.E2E_CONSOLE_URL ?? 'https://console.localhost';
const PASSWORD = 'Vendor-Console-2026!';
type Person = { email: string; secret: string };
const people: Record<'admin' | 'provisioning' | 'licensing', Person> = { admin: { email: '', secret: '' }, provisioning: { email: '', secret: '' }, licensing: { email: '', secret: '' } };
let customer = { code: '', name: '' };

async function freshConsole(browser: Browser, width = 1280, language: 'en' | 'ur' = 'en'): Promise<{ context: BrowserContext; page: Page }> {
  const context = await browser.newContext({ viewport: { width, height: 900 }, baseURL: consoleUrl });
  await display(context, { language });
  return { context, page: await openPage(context) };
}

async function codeFor(page: Page, secret: string): Promise<string> {
  await advance([page], 31_000);
  return server.totp(secret);
}

async function activate(browser: Browser, role: string, name: string, into: Person): Promise<void> {
  const invited = await server.platformInvite(role, name);
  into.email = invited.email;
  const { context, page } = await freshConsole(browser);
  await page.goto(invited.link);
  await expect(page.getByTestId('activation-secret')).toBeVisible();
  into.secret = (await page.getByTestId('activation-secret').innerText()).trim();
  await field(page, 'New password').fill(PASSWORD);
  await field(page, 'Repeat the new password').fill(PASSWORD);
  await field(page, 'Code from the authenticator app').fill(await codeFor(page, into.secret));
  await page.getByRole('button', { name: 'Activate and sign in' }).click();
  await expect(page.getByRole('heading', { name: 'Platform console', level: 1 })).toBeVisible();
  await context.close();
}

async function signIn(browser: Browser, person: Person, width = 1280, language: 'en' | 'ur' = 'en'): Promise<{ context: BrowserContext; page: Page }> {
  const { context, page } = await freshConsole(browser, width, language);
  await page.goto('/sign-in');
  await field(page, language === 'ur' ? 'ای میل' : 'E-mail').fill(person.email);
  await field(page, language === 'ur' ? 'پاس ورڈ' : 'Password').fill(PASSWORD);
  await page.getByRole('button', { name: language === 'ur' ? 'آگے' : 'Continue' }).click();
  await field(page, language === 'ur' ? 'آتھنٹیکیٹر کوڈ' : 'Authenticator code').fill(await codeFor(page, person.secret));
  await page.getByRole('button', { name: language === 'ur' ? 'سائن اِن' : 'Sign in' }).click();
  await expect(page.getByRole('heading', { name: language === 'ur' ? 'پلیٹ فارم کنسول' : 'Platform console', level: 1 })).toBeVisible();
  return { context, page };
}

/** A field of a dialog by its visible label (a required field's label ends with the "*" marker). */
function inside(scope: Locator, label: string): Locator {
  return scope.getByLabel(new RegExp(`^${label.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*\\*?$`));
}

const menu = (page: Page, name: string) => page.getByRole('navigation', { name: 'Platform console' }).getByRole('link', { name });

test('FR-ADM-PLT-10 a platform admin, a provisioning person and a licensing person are activated', async ({ browser }) => {
  customer = await server.customer();
  await activate(browser, 'platform_admin', 'Ayesha Admin', people.admin);
  await activate(browser, 'provisioning', 'Bilal Provisioning', people.provisioning);
  await activate(browser, 'licensing', 'Chaudhry Licensing', people.licensing);
});

test('FR-ADM-PLT-01 the customer list shows the customer with its columns, filters it, keeps a saved view and exports', async ({ browser }) => {
  const { context, page } = await signIn(browser, people.provisioning);
  await menu(page, 'Customers').click();
  await expect(page.getByRole('heading', { name: 'Customers', level: 1 })).toBeVisible();
  const region = page.getByRole('region', { name: 'Customers' });
  const row = region.getByRole('row', { name: new RegExp(customer.name) });
  await expect(row).toContainText('Active');
  await expect(row).toContainText(customer.code);
  await accessible(page, 'console-customers');
  await shot(page, 'console-customers-en-1280');

  // Filters: a search that matches nothing, then the customer by code; the status filter; a saved view comes back by name.
  await field(page, 'Search by name or code').fill('no-such-customer');
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(page.getByText('No customer matches these filters.')).toBeVisible();
  await field(page, 'Search by name or code').fill(customer.code);
  await page.getByRole('button', { name: 'Apply filters' }).click();
  await expect(region.getByRole('row', { name: new RegExp(customer.name) })).toBeVisible();
  await page.getByRole('button', { name: 'Save this view' }).click();
  const save = page.getByRole('dialog', { name: 'Save this view' });
  await inside(save, 'Name of the view').fill('The test customer');
  await save.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('The view is saved.')).toBeVisible();
  await page.getByRole('button', { name: 'Clear' }).click();
  await page.getByRole('button', { name: /Saved views$/ }).click();
  await page.getByRole('option', { name: 'The test customer' }).click();
  await expect(field(page, 'Search by name or code')).toHaveValue(customer.code);

  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Export CSV' }).click();
  expect((await download).suggestedFilename()).toBe('customers.csv');
  noProblems(page);
  await context.close();
});

test('FR-ADM-PLT-11 a provisioning person asks to suspend, cannot decide it, a platform admin approves, and resume works the same way', async ({ browser }) => {
  const asker = await signIn(browser, people.provisioning);
  await menu(asker.page, 'Customers').click();
  await asker.page.getByRole('link', { name: customer.name }).click();
  await expect(asker.page.getByRole('heading', { name: customer.name, level: 1 })).toBeVisible();
  await accessible(asker.page, 'console-customer');
  await shot(asker.page, 'console-customer-en-1280');
  await expect(asker.page.getByRole('button', { name: 'Put on legal hold' })).toHaveCount(0); // legal hold is a platform admin's
  await asker.page.getByRole('button', { name: 'Ask to suspend' }).click();
  const ask = asker.page.getByRole('dialog', { name: `Ask to suspend ${customer.name}` });
  await inside(ask, 'Reason').fill('Invoice 1042 unpaid for 60 days');
  await ask.getByRole('button', { name: 'Send' }).click();
  await expect(asker.page.getByText('The request is sent.')).toBeVisible();
  await expect(asker.page.getByText(/A request is open for this customer/)).toBeVisible();
  await menu(asker.page, 'Requests').click();
  const waiting = asker.page.getByRole('row', { name: /Suspend a customer/ });
  await expect(waiting).toContainText('Waiting');
  await expect(waiting.getByRole('button', { name: 'Approve' })).toHaveCount(0);
  await expect(waiting).toContainText('Another person decides.');
  await accessible(asker.page, 'console-requests');
  await asker.context.close();

  const approver = await signIn(browser, people.admin);
  await menu(approver.page, 'Requests').click();
  const decide = approver.page.getByRole('row', { name: /Suspend a customer/ });
  await decide.getByRole('button', { name: 'Approve' }).click();
  const dialog = approver.page.getByRole('dialog', { name: 'Approve this request' });
  await inside(dialog, 'Note (optional)').fill('Agreed with finance');
  await dialog.getByRole('button', { name: 'Approve' }).click();
  await expect(approver.page.getByText('The request is approved.')).toBeVisible();
  await menu(approver.page, 'Customers').click();
  await expect(approver.page.getByRole('row', { name: new RegExp(customer.name) })).toContainText('Suspended');
  await approver.context.close();

  const again = await signIn(browser, people.provisioning);
  await again.page.goto(`/customers/${customer.code}`);
  await again.page.getByRole('button', { name: 'Ask to resume' }).click();
  const resume = again.page.getByRole('dialog', { name: `Ask to resume ${customer.name}` });
  await inside(resume, 'Reason').fill('Invoice paid');
  await resume.getByRole('button', { name: 'Send' }).click();
  await again.context.close();
  const finish = await signIn(browser, people.admin);
  await menu(finish.page, 'Requests').click();
  await finish.page.getByRole('row', { name: /Resume a customer/ }).getByRole('button', { name: 'Approve' }).click();
  await finish.page.getByRole('dialog', { name: 'Approve this request' }).getByRole('button', { name: 'Approve' }).click();
  await menu(finish.page, 'Customers').click();
  await expect(finish.page.getByRole('row', { name: new RegExp(customer.name) })).toContainText('Active');
  // Legal hold is the admin's: asked here with a reason, no second person needed.
  await finish.page.goto(`/customers/${customer.code}`);
  await finish.page.getByRole('button', { name: 'Put on legal hold' }).click();
  const hold = finish.page.getByRole('dialog', { name: `Put ${customer.name} on legal hold` });
  await inside(hold, 'Reason').fill('Court order 7');
  await hold.getByRole('button', { name: 'Send' }).click();
  await expect(finish.page.getByRole('button', { name: 'Release legal hold' })).toBeVisible();
  noProblems(finish.page);
  await finish.context.close();
});

test('FR-ADM-PLT-03 a licensing person drafts an entitlement change, sees the difference, cannot approve it; another person does and it waits for the signed file', async ({ browser }) => {
  const asker = await signIn(browser, people.licensing);
  await asker.page.goto(`/customers/${customer.code}`);
  await asker.page.getByRole('tab', { name: 'Entitlements' }).click();
  await expect(asker.page.getByRole('heading', { name: /Entitlement in force/ })).toBeVisible();
  await asker.page.getByRole('button', { name: 'Change the entitlement' }).click();
  const dialog = asker.page.getByRole('dialog', { name: 'Change the entitlement' });
  const effective = new Date(await server.now() + 31 * 86_400_000).toISOString().slice(0, 10);
  await inside(dialog, 'Effective from (yyyy-mm-dd)').fill(effective);
  await inside(dialog, 'Limits').fill('users.named=40');
  await inside(dialog, 'Reason').fill('Customer bought more seats');
  await dialog.getByRole('button', { name: 'Show the difference' }).click();
  await expect(dialog.getByRole('rowheader', { name: 'limits.users.named' })).toBeVisible();
  await accessible(asker.page, 'console-entitlement-change');
  await shot(asker.page, 'console-entitlement-change-en-1280');
  await dialog.getByRole('button', { name: 'Ask for approval' }).click();
  await expect(asker.page.getByText('The change is asked for.')).toBeVisible();
  await menu(asker.page, 'Requests').click();
  const waiting = asker.page.getByRole('row', { name: /Entitlement change/ });
  await expect(waiting).toContainText('Waiting');
  await expect(waiting.getByRole('button', { name: 'Approve' })).toHaveCount(0);
  await asker.context.close();

  const approver = await signIn(browser, people.admin);
  await menu(approver.page, 'Requests').click();
  const row = approver.page.getByRole('row', { name: /Entitlement change/ });
  await row.getByRole('button', { name: 'Approve' }).click();
  const decide = approver.page.getByRole('dialog', { name: 'Approve this request' });
  await expect(decide.getByRole('region', { name: 'The payload the issuer signs' })).toContainText('"users.named": 40');
  await decide.getByRole('button', { name: 'Approve' }).click();
  await expect(approver.page.getByText('The request is approved.')).toBeVisible();
  await expect(row).toContainText('Approved');
  await expect(row).toContainText("Waiting for the issuer's signed file.");
  await approver.context.close();

  // The licensing person can now send the signed file; it is not applied here (the issuer's private key is not part of the browser tests).
  const finish = await signIn(browser, people.licensing);
  await menu(finish.page, 'Requests').click();
  await finish.page.getByRole('row', { name: /Entitlement change/ }).getByRole('button', { name: 'Apply the signed file' }).click();
  const apply = finish.page.getByRole('dialog', { name: 'Apply the signed entitlement' });
  await expect(apply.getByRole('button', { name: 'Choose the file' })).toBeVisible();
  await expect(apply.getByRole('button', { name: 'Apply the signed file' })).toBeDisabled();
  await accessible(finish.page, 'console-requests-apply');
  await apply.getByRole('button', { name: 'Cancel' }).click();
  noProblems(finish.page);
  await finish.context.close();
});

test('FR-ADM-PLT-01 Q9 the customer pages fit three widths and work in Urdu right to left', async ({ browser }) => {
  for (const width of [1280, 768, 375]) {
    const language = width === 768 ? 'ur' : 'en';
    const { context, page } = await signIn(browser, people.admin, width, language);
    await page.goto('/customers');
    await expect(page.getByRole('heading', { name: language === 'ur' ? 'گاہک' : 'Customers', level: 1 })).toBeVisible();
    if (language === 'ur') await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
    await expect(page.getByRole('region', { name: language === 'ur' ? 'گاہک' : 'Customers' })).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `console-customers-${width}`);
    await shot(page, `console-customers-${language}-${width}`);
    await page.goto(`/customers/${customer.code}`);
    await expect(page.getByRole('heading', { name: customer.name, level: 1 })).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `console-customer-${width}`);
    await page.goto('/requests');
    await expect(page.getByRole('heading', { name: language === 'ur' ? 'درخواستیں' : 'Requests', level: 1 })).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `console-requests-${width}`);
    await shot(page, `console-requests-${language}-${width}`);
    noProblems(page);
    await context.close();
  }
});

// Slice S1.63a (FR-ADM-PLT-05, FR-KRN-TEN-11): the fleet dashboard shows the release and every customer database with its module versions; a provisioning person
// may plan a release, and the plan dialog refuses a missing failure limit and parallelism (no defaults, R-671); a reader sees no plan button. Three widths, Urdu.
test('FR-ADM-PLT-05 the fleet dashboard shows the release and the customers with their versions, and the plan needs a failure limit and a parallelism', async ({ browser }) => {
  const { context, page } = await signIn(browser, people.provisioning);
  await menu(page, 'Fleet').click();
  await expect(page.getByRole('heading', { name: 'Fleet releases', level: 1 })).toBeVisible();
  await expect(page.getByText('This release')).toBeVisible();
  await page.getByRole('tab', { name: 'Customers and versions' }).click();
  await expect(page.getByRole('region', { name: 'Customers and versions' }).getByText(customer.code, { exact: true })).toBeVisible();
  await accessible(page, 'console-fleet-databases');
  await page.getByRole('button', { name: 'Plan a release' }).click();
  const dialog = page.getByRole('dialog', { name: 'Plan a release' });
  await expect(dialog.getByRole('button', { name: 'Plan', exact: true })).toBeDisabled();
  await inside(dialog, 'Failure limit (percent)').fill('101');
  await inside(dialog, 'Customers at once').fill('2');
  await expect(dialog.getByRole('button', { name: 'Plan', exact: true })).toBeDisabled();
  await inside(dialog, 'Failure limit (percent)').fill('12.5');
  await expect(dialog.getByRole('button', { name: 'Plan', exact: true })).toBeEnabled();
  await accessible(page, 'console-fleet-plan');
  await shot(page, 'console-fleet-plan-en-1280');
  await dialog.getByRole('button', { name: 'Cancel' }).click();
  noProblems(page);
  await context.close();

  for (const width of [1280, 768, 375]) {
    const language = width === 768 ? 'ur' : 'en';
    const admin = await signIn(browser, people.admin, width, language);
    await admin.page.goto('/fleet');
    await expect(admin.page.getByRole('heading', { name: language === 'ur' ? 'فلیٹ ریلیز' : 'Fleet releases', level: 1 })).toBeVisible();
    await expect(admin.page.getByRole('button', { name: language === 'ur' ? 'ریلیز کی منصوبہ بندی کریں' : 'Plan a release' })).toHaveCount(0); // an admin approves, a provisioning person plans
    if (language === 'ur') await expect(admin.page.locator('html')).toHaveAttribute('dir', 'rtl');
    await fitsWidth(admin.page);
    await accessible(admin.page, `console-fleet-${width}`);
    // S1.74d3 (FR-ADM-PLT-04, -06, -08): issued licences, the pack catalogue and capacity.
    await admin.page.goto('/estate');
    for (const tab of ['Licences', 'Packs', 'Capacity']) {
      await admin.page.getByRole('tab').nth(['Licences', 'Packs', 'Capacity'].indexOf(tab)).click();
      await expect(admin.page.locator('main .erp-skeleton')).toHaveCount(0);
      await fitsWidth(admin.page);
      await accessible(admin.page, `console-estate-${tab}-${width}`);
      if (width < 1024) await expect.poll(() => admin.page.locator('main table td:not([data-column])').filter({ hasText: /\S/ }).count()).toBe(0); // a value in a card names its column
      await shot(admin.page, `console-estate-${tab.toLowerCase()}-${width}`);
    }
    await shot(admin.page, `console-fleet-${language}-${width}`);
    noProblems(admin.page);
    await admin.context.close();
  }
});

// G19 (FR-ADM-PLT-11, FR-KRN-TEN-10, FR-KRN-TEN-06): closing a customer who leaves is asked for by one person and approved by another, and the page says what still stands in the way of a deletion.
// The deletion itself needs real databases, files and a waiting time: OffboardingTests.
test('FR-ADM-PLT-11 G19 a customer who leaves is closed by two people, the page names what stands in the way of a deletion, and two people open them again', async ({ browser }) => {
  const asker = await signIn(browser, people.provisioning);
  await asker.page.goto(`/customers/${customer.code}`);
  await asker.page.getByRole('tab', { name: 'Leaving' }).click();
  await asker.page.getByRole('button', { name: 'Ask to close the customer' }).click();
  const ask = asker.page.getByRole('dialog', { name: 'Ask to close the customer' });
  await inside(ask, 'Reason').fill('Contract ended');
  await inside(ask, 'Contact at the customer').fill('Amina Shah');
  await inside(ask, 'E-mail of the contact').fill('amina@customer.test');
  await accessible(asker.page, 'console-leaving-close');
  await shot(asker.page, 'console-leaving-close');
  await ask.getByRole('button', { name: 'Send' }).click();
  await expect(asker.page.getByText(/Waiting for a second person/)).toBeVisible();
  await asker.context.close();

  const approver = await signIn(browser, people.admin);
  await menu(approver.page, 'Requests').click();
  await approver.page.getByRole('row', { name: /Close a customer who leaves/ }).getByRole('button', { name: 'Approve' }).click();
  const dialog = approver.page.getByRole('dialog', { name: 'Approve this request' });
  await expect(dialog.getByText('Contact: Amina Shah, amina@customer.test')).toBeVisible();
  await accessible(approver.page, 'console-leaving-approve');
  await dialog.getByRole('button', { name: 'Approve' }).click();
  await expect(approver.page.getByText('The request is approved.')).toBeVisible();
  noProblems(approver.page);
  await approver.context.close();

  for (const width of [1280, 768, 375]) {
    const urdu = width === 768;
    const { context, page } = await signIn(browser, people.provisioning, width, urdu ? 'ur' : 'en');
    await page.goto(`/customers/${customer.code}`);
    await page.getByRole('tab', { name: urdu ? 'رخصتی' : 'Leaving' }).click();
    await expect(page.getByRole('heading', { name: urdu ? 'حذف کی درخواست سے پہلے' : 'Before the deletion can be asked for' })).toBeVisible();
    await expect(page.getByText(urdu ? /کسی نے نہیں بتایا کہ مکمل نقل/ : /Nobody has said that the full copy was received/)).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `console-leaving-${width}`);
    await shot(page, `console-leaving-${urdu ? 'ur' : 'en'}-${width}`);
    await page.getByRole('tab', { name: urdu ? 'سرور' : 'Server' }).click();
    await expect(page.getByRole('heading', { name: urdu ? 'اب تک کی منتقلیاں' : 'Moves so far' })).toBeVisible();
    await fitsWidth(page);
    await accessible(page, `console-move-${width}`);
    noProblems(page);
    await context.close();
  }

  // The customer stays: asked for on the same tab, approved by the other person; the rest of the run works with this customer.
  const back = await signIn(browser, people.provisioning);
  await back.page.goto(`/customers/${customer.code}`);
  await back.page.getByRole('tab', { name: 'Leaving' }).click();
  await back.page.getByRole('button', { name: 'The customer stays: ask to open it again' }).click();
  const stay = back.page.getByRole('dialog', { name: 'The customer stays: ask to open it again' });
  await inside(stay, 'Reason').fill('They renewed');
  await stay.getByRole('button', { name: 'Send' }).click();
  await expect(back.page.getByText(/Waiting for a second person/)).toBeVisible();
  await back.context.close();
  const again = await signIn(browser, people.admin);
  await menu(again.page, 'Requests').click();
  await again.page.getByRole('row', { name: /Resume a customer/ }).getByRole('button', { name: 'Approve' }).click();
  await again.page.getByRole('dialog', { name: 'Approve this request' }).getByRole('button', { name: 'Approve' }).click();
  await expect(again.page.getByText('The request is approved.')).toBeVisible();
  await menu(again.page, 'Customers').click();
  await expect(again.page.getByRole('row', { name: new RegExp(customer.name) })).toContainText('Active');
  await again.context.close();
});
