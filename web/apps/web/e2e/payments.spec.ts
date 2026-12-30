// A bank batch after the bank answered for some of it (gap part G23; FR-HRM-PAY-25, FR-XM-32): real API host, real access engine, real PostgreSQL. The seed is a locked run whose file was sent: one
// payment made, one refused, one without an answer. In the browser: the refused one is not sent to the same account without a reason, a new list made by mistake is cancelled and what it was to pay is
// owed again, and somebody who did not make the batch confirms the last payment without a file of the bank. English and Urdu at 360 and 1280 pixels, no serious axe finding.
import { expect, test } from '@playwright/test';
import { accessible, display, fitsWidth, noProblems, openPage, PASSWORD, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

const RIGHTS = [
  'hrm.payment_batches.read', 'hrm.payment_lines.read', 'hrm.payment_batches.create', 'hrm.pay.payment_status.import', 'hrm.payment_lines.reissue', 'hrm.pay_runs.read', 'hrm.pay.results.read', 'hrm.employments.read',
  'org.companies.read',
];

test('G23 FR-HRM-PAY-25 FR-XM-32 a refused payment, a cancelled repayment and a payment confirmed without a file of the bank', async ({ browser }) => {
  const seed = await server.paymentsSeed();
  const user = await person(browser, { permissions: RIGHTS, displayName: 'Hira Payments' });
  const page = user.page;
  await page.goto(`/payroll/payments/failed?runId=${seed.run}`);
  await expect(page.getByRole('row').filter({ hasText: seed.numbers[1]! })).toContainText('Still the account the bank refused');
  await page.getByRole('link', { name: `Open batch ${seed.batchNo}` }).click();

  const again = page.getByRole('region', { name: 'Pay again' });
  await again.getByRole('button', { name: 'Pay failed lines again' }).click();
  await expect(again).toContainText('The bank refused this account, and it is still the same one.');
  await expect(again).toContainText(`Line 2: employee ${seed.numbers[1]}`);
  await expect(again.getByRole('button', { name: 'Pay again to the same account' })).toBeDisabled();
  await accessible(page, 'payment batch, same account');
  await shot(page, 'payments-same-account-en-light-1280');
  await again.getByRole('textbox', { name: 'Why the account is right after all' }).fill('The bank opened it again');
  await again.getByRole('button', { name: 'Pay again to the same account' }).click();
  await again.getByRole('link', { name: `Open the new batch ${seed.batchNo.slice(0, -1)}2` }).click();

  // The new list was a mistake: it is cancelled on its own, and the payment is owed again, from here.
  await expect(page.getByRole('heading', { level: 1 })).toContainText(`${seed.batchNo.slice(0, -1)}2`);
  await page.getByRole('button', { name: 'Cancel the batch' }).click();
  await page.getByRole('dialog').getByRole('textbox', { name: /Reason/ }).fill('Made by mistake');
  await page.getByRole('dialog').getByRole('button', { name: 'Cancel the batch' }).click();
  await expect(page.getByText('Cancelled: Made by mistake')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Pay failed lines again' })).toBeVisible();

  // The last payment of the first batch: seen on the statement, no file.
  await page.goto(`/payroll/payment-batches/${seed.batch}`);
  await expect(page.getByRole('row').filter({ hasText: seed.numbers[1]! })).toContainText(`${seed.batchNo.slice(0, -1)}2/0001`);
  await page.getByRole('button', { name: 'Confirm the payments' }).click();
  const dialog = page.getByRole('dialog', { name: 'Paid without a file from the bank' });
  await expect(dialog).toContainText('Payments waiting: 1');
  await expect(dialog.getByRole('button', { name: 'Confirm as paid' })).toBeDisabled();
  const [year, month, day] = seed.today.split('-') as [string, string, string];
  await dialog.getByRole('spinbutton', { name: /month/ }).click();
  await page.keyboard.type(month);
  await dialog.getByRole('spinbutton', { name: /day/ }).click();
  await page.keyboard.type(day);
  await dialog.getByRole('spinbutton', { name: /year/ }).click();
  await page.keyboard.type(year);
  await dialog.getByRole('textbox', { name: /Reference of the bank/ }).fill('Statement 14');
  await dialog.getByRole('textbox', { name: /How you know/ }).fill('Seen on the statement of the bank');
  await accessible(page, 'confirm payments dialog');
  await shot(page, 'payments-confirm-en-light-1280');
  await dialog.getByRole('button', { name: 'Confirm as paid' }).click();
  await expect(dialog).toHaveCount(0);
  const said = page.getByRole('region', { name: 'Paid without a file from the bank' });
  await expect(said).toContainText('Hira Payments. Payments confirmed: 1.');
  await expect(said).toContainText('Seen on the statement of the bank');
  await expect(page.getByRole('row').filter({ hasText: seed.numbers[2]! })).toContainText('Paid');
  await expect(page.getByRole('button', { name: 'Confirm the payments' })).toHaveCount(0);
  noProblems(page);
  await user.context.close();

  for (const language of ['en', 'ur'] as const) {
    const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
    await display(context, { language });
    const other = await openPage(context);
    await other.goto('/sign-in');
    await other.locator('input[name="username"]').fill(user.username);
    await other.locator('input[name="password"]').fill(PASSWORD);
    await other.locator('button[type="submit"]').click();
    await expect(other.locator('.erp-shell main h1')).toBeVisible();
    await other.goto(`/payroll/payment-batches/${seed.batch}`);
    for (const width of [360, 1280] as const) {
      await other.setViewportSize({ width, height: 900 });
      await expect(other.getByText('Statement 14').first()).toBeVisible();
      expect(await other.evaluate(() => document.documentElement.dir)).toBe(language === 'ur' ? 'rtl' : 'ltr');
      await fitsWidth(other);
      await accessible(other, `payment batch ${language} ${width}`);
      await shot(other, `payments-batch-${language}-light-${width}`);
    }

    noProblems(other);
    await context.close();
  }
});
