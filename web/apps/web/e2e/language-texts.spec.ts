// The customer's own wording end to end (slice S1.19c Build item 13; FR-KRN-LOC-07, FR-ADM-LOC-01, NFR-11, NFR-12): real API host, real access engine
// and real PostgreSQL. An administrator opens the "Our wording" tab of the Languages screen, rewords the menu entry in English and in Urdu, and the
// menu shows the new wording after the shell asks again, in English (left to right) and in Urdu (right to left); a reworded text that loses a
// placeholder is refused in the server's words; resetting returns the product's text; a person who may only read cannot change anything.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, menu, noProblems, person, shot } from './support';

test.describe.configure({ mode: 'serial' });

const ADMIN = ['cfg.setting_values.read', 'cfg.text_overrides.read', 'cfg.text_overrides.update'];
const KEY = 'nav.languages';

async function openWording(page: Page) {
  await page.goto('/settings/languages');
  await page.getByRole('tab', { name: /Our wording|ہماری لفظیات/ }).click();
  await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0);
}

test('FR-KRN-LOC-07 an administrator rewords a menu text in English and Urdu and the menu shows it, then resets it', async ({ browser }) => {
  const admin = await person(browser, { permissions: ADMIN, displayName: 'Ayesha Admin' });
  const page = admin.page;
  await page.reload();
  await expect(menu(page).getByRole('link', { name: 'Languages' })).toBeVisible();
  await openWording(page);
  await page.getByRole('textbox', { name: 'Search by key or text' }).fill(KEY);
  const table = page.getByRole('table', { name: 'Our wording', exact: true });
  await expect(table.getByText(KEY)).toBeVisible();
  await page.getByRole('button', { name: `Edit the wording of ${KEY}` }).click();
  const form = page.getByRole('form', { name: 'Wording of a text' });
  await form.getByRole('textbox', { name: 'English wording' }).fill('Tongues');
  await form.getByRole('textbox', { name: 'Urdu wording' }).fill('بولیاں');
  await accessible(page, 'language-texts drawer');
  await shot(page, 'language-texts-en-drawer');
  await form.getByRole('button', { name: 'Save wording' }).click();
  await expect(page.getByText('The wording is saved.')).toBeVisible();
  await expect(table.getByText('Reworded', { exact: true })).toBeVisible();
  await expect(table.getByText('Tongues')).toBeVisible();
  await expect(table.getByText('بولیاں')).toBeVisible();
  await expect(page.getByRole('table', { name: 'Your wording', exact: true })).toBeVisible();

  // The shell asks again at once on this tab (the save invalidates it): the menu shows the new wording.
  await expect(menu(page).getByRole('link', { name: 'Tongues' })).toBeVisible();
  await shot(page, 'language-texts-en-reworded');
  noProblems(page);

  // In Urdu, right to left, the menu shows the Urdu wording.
  const second = await person(browser, { permissions: ADMIN, displayName: 'Nadia Urdu' });
  const ur = second.context;
  const urdu = second.page;
  await display(ur, { language: 'ur' });
  await urdu.reload();
  await expect(urdu.getByRole('link', { name: 'بولیاں' })).toBeVisible();
  expect(await urdu.evaluate(() => document.documentElement.dir)).toBe('rtl');
  await openWording(urdu);
  await expect(urdu.getByRole('table', { name: 'ہماری لفظیات', exact: true })).toBeVisible();
  for (const width of [360, 768, 1280] as const) {
    await urdu.setViewportSize({ width, height: 900 });
    const overflow = await urdu.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(overflow, `language texts ur ${width}`).toBeLessThanOrEqual(0);
  }
  await accessible(urdu, 'language-texts ur');
  await shot(urdu, 'language-texts-ur-1280');
  noProblems(urdu);
  await ur.close();

  // A reworded text that loses a placeholder is refused; reset returns the product's text in both languages.
  await page.getByRole('textbox', { name: 'Search by key or text' }).fill('test.greet');
  await page.getByRole('button', { name: 'Edit the wording of test.greet' }).click();
  const greet = page.getByRole('form', { name: 'Wording of a text' });
  await greet.getByRole('textbox', { name: 'English wording' }).fill('Hello');
  await greet.getByRole('button', { name: 'Save wording' }).click();
  await expect(greet.getByText(/does not keep the placeholders/)).toBeVisible();
  await expect(greet.getByText(/missing \{name\}/)).toBeVisible();
  await page.getByRole('button', { name: 'Close' }).click();
  await expect(page.getByRole('form', { name: 'Wording of a text' })).toHaveCount(0);

  await page.getByRole('textbox', { name: 'Search by key or text' }).fill(KEY);
  await page.getByRole('button', { name: `Edit the wording of ${KEY}` }).click();
  await page.getByRole('form', { name: 'Wording of a text' }).getByRole('button', { name: "Return to the product's text" }).click();
  await expect(page.getByText("The product's text is back.")).toBeVisible();
  await expect(menu(page).getByRole('link', { name: 'Languages' })).toBeVisible();
  await admin.context.close();
});

test('FR-KRN-LOC-07 a person who may only read sees the wording and cannot change it', async ({ browser }) => {
  const reader = await person(browser, { permissions: ['cfg.setting_values.read', 'cfg.text_overrides.read'], displayName: 'Omar Reader' });
  await reader.page.reload();
  await openWording(reader.page);
  await expect(reader.page.getByText('You can see the wording but not change it.')).toBeVisible();
  await expect(reader.page.getByLabel('Sheet to import')).toHaveCount(0);
  await reader.page.getByRole('textbox', { name: 'Search by key or text' }).fill(KEY);
  await reader.page.getByRole('button', { name: `View the wording of ${KEY}` }).click();
  await expect(reader.page.getByRole('button', { name: 'Save wording' })).toHaveCount(0);
  await reader.context.close();

  const nobody = await person(browser, { permissions: ['cfg.setting_values.read'], displayName: 'Nadia None' });
  await nobody.page.reload();
  await nobody.page.goto('/settings/languages');
  await expect(nobody.page.getByRole('tab', { name: 'Our wording' })).toHaveCount(0);
  await nobody.context.close();
});
