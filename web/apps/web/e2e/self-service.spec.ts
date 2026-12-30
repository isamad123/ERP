// The self-service pages end to end (slice S1.95; FR-KRN-WFL-07, FR-ADM-USR-10, FR-KRN-IAM-01, -02, -04, FR-KRN-NTF-04, FR-HRM-EMP-09, FR-HRM-REC-15): real API host over HTTPS, real access engine with the shipped roles,
// real workflow engine and PostgreSQL. An approver asks and the requester answers, for a document that has no page of its own; a person changes the password, sets up and removes a second step, ends another session and
// chooses quiet hours, and nothing secret stays in the browser; HR enters and renews a contract; an employee applies for an internal job and withdraws. Answers of the server that get lost on the way (R-3000, R-3001) and a privacy
// notice that changes under an open form (R-3002) are part of each. Each page at 360 pixels and right to left in Urdu.
import { expect, test, type Page } from '@playwright/test';
import { accessible, display, field, fitsWidth, menu, menuEntries, NEW_PASSWORD, noProblems, openPage, freshContext, landHome, PASSWORD, person, server, shot } from './support';

/** The page at a phone's width in both languages: it fits, reads right to left in Urdu and has no serious accessibility finding. */
async function onAPhone(page: Page, name: string, ready: () => Promise<void>) {
  const size = page.viewportSize()!;
  await page.setViewportSize({ width: 360, height: 780 });
  await fitsWidth(page);
  await shot(page, `${name}-en-360`);
  await display(page.context(), { language: 'ur' });
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('dir', 'rtl');
  await ready();
  await fitsWidth(page);
  await accessible(page, `${name} ur`);
  await shot(page, `${name}-ur-360`);
  await display(page.context(), { language: 'en' });
  await page.setViewportSize(size);
  await page.reload();
  await expect(page.locator('html')).toHaveAttribute('dir', 'ltr');
}

/** The next call is carried out by the server and its answer never reaches the page (R-3001). */
const loseAnswer = (page: Page, address: string) => page.evaluate((part) => {
  const real = window.fetch;
  window.fetch = async (input, init) => {
    if (typeof input !== 'string' || !input.endsWith(part) || (init?.method ?? 'GET') === 'GET') return real(input, init);
    window.fetch = real;
    await real(input, init);
    throw new TypeError('Failed to fetch');
  };
}, address);

/** R-2906: the browser keeps the display choice of the test and nothing else. */
async function nothingStored(page: Page) {
  expect(await page.evaluate(() => [Object.keys(localStorage).filter((k) => !k.startsWith('erp.')), Object.values({ ...localStorage, ...sessionStorage }).join(' ')])).toEqual([[], expect.not.stringMatching(new RegExp(`${PASSWORD}|${NEW_PASSWORD}`))]);
}

test('FR_KRN_WFL_07 an approver asks, the requester answers on their own page whatever the document is', async ({ browser }) => {
  const asker = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Rida Requester' });
  const boss = await person(browser, { permissions: ['wf.workflow_tasks.read', 'wf.workflow_tasks.update'], baselineRole: 'approver', displayName: 'Bano Boss' });
  await server.route(boss.username);
  const { instanceId, taskIds } = await server.request(asker.username, '4100');
  await boss.page.goto(`/approvals/tasks/${taskIds[0]}`);
  await boss.page.getByRole('button', { name: 'Ask for information' }).click();
  const ask = boss.page.getByRole('dialog');
  await ask.getByRole('textbox').fill('Which trip was this?');
  await ask.getByRole('button', { name: 'Ask for information' }).click();
  await expect(ask).toHaveCount(0);

  const page = asker.page;
  // The notice itself, with this link, is made by the consumer (NotificationConsumerTests, S195); here it is what the person opens.
  await server.notify(asker.username, [{ eventCode: 'workflow.info_requested', title: 'More information is needed on your request', body: 'An approver asked a question.', link: `/sent-requests/${instanceId}`, group: 'my_requests' }]);
  await page.goto('/notifications');
  await page.locator('main').getByRole('button', { name: /More information is needed/ }).click();
  const card = page.getByRole('region', { name: 'A question waits for your answer' });
  await expect(card.getByText('Which trip was this?')).toBeVisible();
  await expect(card.getByText(/Asked by .Bano Boss/)).toBeVisible();
  await accessible(page, 'question en');
  await shot(page, 'self-question-en-1280');
  await onAPhone(page, 'self-question', () => expect(page.getByRole('button', { name: 'جواب بھیجیں' })).toBeVisible());

  // The list says so too, from the menu.
  await menu(page).getByRole('link', { name: 'Sent for approval' }).click();
  const row = page.getByRole('list', { name: 'Sent for approval' }).getByRole('listitem').first();
  await expect(row.getByText('Question for you')).toBeVisible();
  await accessible(page, 'sent requests en');
  await row.getByRole('link').click();
  await card.getByRole('textbox', { name: /^Your answer/ }).fill('The visit to Multan');
  // No connection at all: neither the answer nor the reading after it goes through, and what was typed stays (R-3000).
  await page.route('**/api/wf/**', (route) => route.abort('failed'));
  await card.getByRole('button', { name: 'Send the answer' }).click();
  await expect(card.getByRole('alert')).toHaveText(/not known whether this was done/);
  await expect(page.getByText(/could not be read again/)).toBeVisible();
  await expect(card.getByRole('textbox', { name: /^Your answer/ })).toHaveValue('The visit to Multan');
  await accessible(page, 'question without a connection en');
  await shot(page, 'self-question-offline-en-1280');
  await page.unroute('**/api/wf/**');
  // Now the answer arrives and only the reply is lost: the page finds it in the history.
  await loseAnswer(page, '/answer');
  await card.getByRole('button', { name: 'Send the answer' }).click();
  await expect(page.getByText('Your answer was sent.')).toBeVisible();
  await expect(card).toHaveCount(0);
  await expect(page.getByRole('listitem').filter({ hasText: 'The visit to Multan' })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'History' })).toBeFocused();

  // The approver reads the answer and may decide or ask again; somebody else's request is not shown to the approver as theirs.
  await boss.page.reload();
  await expect(boss.page.getByText('The visit to Multan')).toBeVisible();
  await expect(boss.page.getByRole('button', { name: 'Ask for information' })).toBeVisible();
  await boss.page.goto(`/sent-requests/${instanceId}`);
  await expect(boss.page.getByRole('heading', { name: 'This request is not one of yours' })).toBeVisible();
  noProblems(page);
  noProblems(boss.page);
});

test('FR_ADM_USR_10 FR_KRN_IAM_01 FR_KRN_IAM_02 FR_KRN_IAM_04 FR_KRN_NTF_04 my account: password, second step, sessions, sign-ins and notifications', async ({ browser }) => {
  test.setTimeout(180_000);
  const me = await person(browser, { displayName: 'Asma Account' });
  const page = me.page;
  // The same person in a second browser.
  const other = await openPage(await freshContext(browser));
  const signIn = async (password: string) => {
    await other.goto('/sign-in');
    await field(other, 'Username or e-mail address').fill(me.username);
    await field(other, 'Password').fill(password);
    await other.getByRole('button', { name: 'Sign in' }).click();
    await landHome(other);
  };
  await signIn(PASSWORD);

  expect(await menuEntries(page)).not.toContain('My account');
  await page.getByRole('button', { name: /^Account menu of / }).click();
  await page.getByRole('link', { name: 'My account' }).click();
  await expect(page.getByRole('heading', { name: 'My account', level: 1 })).toBeVisible();
  await expect(page.getByText('You sign in with your password alone.')).toBeVisible();
  await accessible(page, 'account en');
  await shot(page, 'self-account-en-1280');

  // End the other session: it is signed out at its next step.
  await page.getByRole('tab', { name: 'Where I am signed in' }).click();
  const places = page.getByRole('list', { name: 'Signed in now' });
  await expect(places.getByRole('listitem')).toHaveCount(2);
  await expect(places.getByText('This one')).toHaveCount(1);
  await accessible(page, 'account places en');
  await places.getByRole('button', { name: /^End the session/ }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'End' }).click();
  await expect(places.getByRole('listitem')).toHaveCount(1);
  await expect.poll(async () => (await server.facts(me.username)).liveSessions).toBe(1);
  await onAPhone(page, 'self-places', () => expect(page.getByRole('list', { name: 'اس وقت سائن اِن' }).getByRole('listitem')).toHaveCount(1));

  // A second step: proof, key, code, the recovery codes once.
  await page.goto('/account');
  await page.getByRole('button', { name: 'Add a second step' }).click();
  const dialog = page.getByRole('dialog', { name: 'Add a second step' });
  await field(page, 'Name of the phone or app').fill('Test phone');
  await dialog.getByLabel(/^Current password/).fill(PASSWORD);
  await page.keyboard.press('Enter'); // R-3006
  await expect(dialog.getByRole('img', { name: 'QR code for your authenticator app' })).toBeVisible();
  await accessible(page, 'second step en');
  const secret = (await dialog.locator('code').innerText()).replace(/\s/g, '');
  await field(page, 'Code shown in the app').fill(await server.totp(secret));
  await dialog.getByRole('button', { name: 'Finish set-up' }).click();
  const codes = page.getByRole('alertdialog', { name: 'Save your recovery codes' });
  const first = await codes.getByRole('listitem').first().innerText();
  await page.keyboard.press('Escape');
  await expect(codes).toBeVisible();
  await accessible(page, 'recovery codes en');
  await codes.getByRole('button', { name: 'I have saved these codes' }).click();
  await expect(codes).toHaveCount(0);
  const html = await page.content();
  expect([html.includes(first), html.includes(secret), html.includes(PASSWORD)]).toEqual([false, false, false]);
  await expect(page.getByRole('list', { name: 'Second steps' }).getByText('Test phone')).toBeVisible();

  // Removing the last one says what follows; a wrong password is refused in the server's words and is not kept.
  await page.getByRole('button', { name: 'Remove Test phone' }).click();
  const removal = page.getByRole('dialog', { name: 'Remove Test phone?' });
  await expect(removal.getByText(/This is your last second step/)).toBeVisible();
  await removal.getByLabel(/^Current password/).fill('Wrong-Password-1');
  await removal.getByRole('button', { name: 'Remove' }).click();
  await expect(removal.getByText(/Enter your current password or the current code/)).toBeVisible();
  await expect(removal.getByLabel(/^Current password/)).toHaveValue('');
  await removal.getByLabel(/^Current password/).fill(PASSWORD);
  await removal.getByRole('button', { name: 'Remove' }).click();
  await expect(removal).toHaveCount(0);
  await expect(page.getByText('You sign in with your password alone.')).toBeVisible();

  // Set up once more, and the answer to the last step is lost: the page says that the step is in use and offers new recovery codes at once (R-3001).
  await page.getByRole('button', { name: 'Add a second step' }).click();
  await dialog.getByLabel(/^Current password/).fill(PASSWORD);
  await page.keyboard.press('Enter');
  const again = (await dialog.locator('code').innerText()).replace(/\s/g, '');
  await field(page, 'Code shown in the app').fill(await server.totp(again));
  await loseAnswer(page, '/confirm');
  await page.keyboard.press('Enter');
  const making = page.getByRole('dialog', { name: 'Make new recovery codes?' });
  await expect(making.getByText(/in use, but its recovery codes did not reach this page/)).toBeVisible();
  await accessible(page, 'recovery codes lost en');
  await shot(page, 'self-codes-lost-en-1280');
  await making.getByRole('button', { name: 'Cancel' }).click();
  await page.getByRole('button', { name: 'Make new codes' }).click(); // still said on the page
  await making.getByLabel(/^Current password/).fill(PASSWORD);
  await page.keyboard.press('Enter');
  await codes.getByRole('button', { name: 'I have saved these codes' }).click();
  await expect(page.getByText(/did not reach this page/)).toHaveCount(0);
  await page.getByRole('button', { name: /^Remove / }).click();
  await page.getByRole('dialog').getByLabel(/^Current password/).fill(PASSWORD);
  await page.keyboard.press('Enter');
  await expect(page.getByText('You sign in with your password alone.')).toBeVisible();

  // The password: the server's rules at their field, then changed; the old one no longer signs in.
  await signIn(PASSWORD);
  await field(page, 'Current password').fill(PASSWORD);
  await field(page, 'New password').fill('short');
  await field(page, 'Repeat the new password').fill('short');
  await page.getByRole('button', { name: 'Change the password' }).click();
  await expect(page.getByText(/The password is too short/)).toBeVisible();
  await field(page, 'New password').fill(NEW_PASSWORD);
  await field(page, 'Repeat the new password').fill(NEW_PASSWORD);
  await page.getByRole('button', { name: 'Change the password' }).click();
  await expect(page.getByText('Your password was changed. Everywhere else you are signed out within five minutes.')).toBeVisible();
  for (const label of ['Current password', 'New password', 'Repeat the new password']) await expect(field(page, label)).toHaveValue('');
  await expect.poll(async () => (await server.facts(me.username)).liveSessions).toBe(1);
  await nothingStored(page);
  await other.goto('/sign-in');
  await expect(field(other, 'Password')).toBeVisible();
  await signIn(NEW_PASSWORD);

  // Changed once more, and the answer is lost: the page says that nobody knows, keeps nothing that was typed, and the new password is in force.
  const third = `${NEW_PASSWORD}-again`;
  await field(page, 'Current password').fill(NEW_PASSWORD);
  await field(page, 'New password').fill(third);
  await field(page, 'Repeat the new password').fill(third);
  await loseAnswer(page, '/api/iam/me/password');
  await page.getByRole('button', { name: 'Change the password' }).click();
  await expect(page.getByText(/not known whether your password was changed\. Try the new password/)).toBeVisible();
  for (const label of ['Current password', 'New password', 'Repeat the new password']) await expect(field(page, label)).toHaveValue('');
  await shot(page, 'self-password-unknown-en-1280');
  await other.goto('/sign-in');
  await signIn(third);
  await onAPhone(page, 'self-account', () => expect(page.getByRole('button', { name: 'پاس ورڈ تبدیل کریں' })).toBeVisible());

  // Sign-ins, and what comes by e-mail.
  await page.getByRole('tab', { name: 'My sign-ins' }).click();
  await expect(page.getByRole('table', { name: 'My sign-ins' }).getByText('Signed in').first()).toBeVisible();
  await accessible(page, 'sign-ins en');
  await page.goto('/notifications');
  await page.getByRole('link', { name: 'Notification settings' }).click();
  await page.getByText('By e-mail: Documents').click();
  await page.getByText('Hold e-mails and phone alerts back during quiet hours').click();
  await page.getByRole('textbox', { name: 'From' }).fill('21:30');
  await page.getByRole('textbox', { name: 'To' }).fill('21:30');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText(/Quiet hours need a start and an end time/)).toBeVisible();
  await page.getByRole('textbox', { name: 'To' }).fill('6:15');
  await page.getByRole('button', { name: 'Save' }).click();
  await expect(page.getByText('Your choices were saved.')).toBeVisible();
  await page.reload();
  await expect(page.getByRole('switch', { name: 'By e-mail: Documents' })).not.toBeChecked();
  await expect(page.getByRole('textbox', { name: 'To' })).toHaveValue('06:15');
  await accessible(page, 'notification choices en');
  await shot(page, 'self-notifications-en-1280');
  noProblems(page);
});

test('FR_HRM_EMP_09 FR_XM_05 a contract is entered for an employee and renewed, and an overlap is refused at its field', async ({ browser }) => {
  const seed = await server.salarySeed();
  const hr = await person(browser, { permissions: ['org.companies.read'], baselineRole: 'hr_admin', displayName: 'Hadia HR' });
  const page = hr.page;
  await page.goto(`/people/employees/${seed.employment}?hired`); // the address the hire leads to (R-2904)
  await expect(page.getByText('No contract is entered for this employee yet.')).toBeVisible();
  await page.getByRole('button', { name: 'Enter the contract' }).click();
  const form = page.getByRole('dialog', { name: 'Enter a contract' });
  const year = Number(seed.today.slice(0, 4));
  const last = form.getByRole('group', { name: /^Last day/ });
  const setLast = async (day: string, month: string, y: number) => {
    await last.getByRole('spinbutton', { name: /day/ }).first().fill(day);
    await last.getByRole('spinbutton', { name: /month/ }).fill(month);
    await last.getByRole('spinbutton', { name: /year/ }).fill(String(y));
  };
  await setLast('31', '12', year + 1);
  await form.getByRole('button', { name: 'Add a point' }).click();
  await form.getByRole('textbox', { name: 'Point' }).fill('Working hours');
  await form.getByRole('textbox', { name: 'What was agreed' }).fill('40 a week');
  await accessible(page, 'contract form en');
  // The contract is saved and the answer is lost: the form stays with what was typed and says that the contract is in the list (R-3001).
  await loseAnswer(page, '/contracts');
  await form.getByRole('button', { name: 'Save the contract' }).click();
  await expect(form.getByRole('alert')).toHaveText(/with this first day is in the list now/);
  await expect(form.getByRole('textbox', { name: 'What was agreed' })).toHaveValue('40 a week');
  await form.getByRole('button', { name: 'Cancel' }).click();
  await expect(page.getByText('No contract is entered for this employee yet.')).toHaveCount(0);

  await page.goto(`/people/employees/${seed.employment}?tab=contracts`); // where the reminder leads
  const table = page.getByRole('table', { name: 'Contracts' });
  await expect(table.getByText('40 a week')).toBeVisible();
  await page.getByRole('button', { name: 'Enter a contract' }).click();
  await form.getByRole('group', { name: /^First day/ }).getByRole('spinbutton', { name: /day/ }).first().fill('1');
  await form.getByRole('group', { name: /^First day/ }).getByRole('spinbutton', { name: /month/ }).fill('6');
  await form.getByRole('group', { name: /^First day/ }).getByRole('spinbutton', { name: /year/ }).fill(String(year + 1));
  await form.getByRole('button', { name: 'Save the contract' }).click();
  await expect(form.getByText('Another contract of this employment covers these dates.')).toBeVisible();
  await form.getByRole('button', { name: 'Cancel' }).click();

  await page.getByRole('button', { name: /^Renew the contract/ }).click();
  const renewal = page.getByRole('dialog', { name: /^Renew the contract/ });
  await expect(renewal.getByRole('textbox', { name: 'What was agreed' })).toHaveValue('40 a week');
  await renewal.getByRole('button', { name: 'Save the contract' }).click();
  await expect(page.getByText(/^Contract .* was saved/)).toBeVisible();
  await expect(table.getByText('Renewed')).toBeVisible();
  await expect(table.getByText('No end')).toBeVisible();
  await accessible(page, 'contracts en');
  await shot(page, 'self-contracts-en-1280');
  await onAPhone(page, 'self-contracts', () => expect(page.getByRole('button', { name: 'معاہدہ درج کریں' })).toBeVisible());
  noProblems(page);
});

test('FR_HRM_REC_15 an employee applies for an internal job on the web and withdraws', async ({ browser }) => {
  const staff = await person(browser, { permissions: [], baselineRole: 'employee', displayName: 'Imran Internal' });
  await server.privacySeed(staff.username);
  const job = await server.internalJob(staff.username);
  try {
    const page = staff.page;
    await page.goto('/');
    await menu(page).getByRole('link', { name: 'Internal jobs' }).click();
    await accessible(page, 'internal jobs en');
    await page.getByRole('link', { name: job.title }).click();
    await expect(page.getByRole('heading', { name: job.title, level: 1 })).toBeVisible();
    await expect(page.getByText('We are hiring.')).toBeVisible();
    await onAPhone(page, 'self-job', () => expect(page.getByRole('button', { name: 'میری درخواست بھیجیں' })).toBeVisible());
    await page.getByRole('button', { name: 'Send my application' }).click();
    await expect(page.getByText('This question needs an answer.')).toBeVisible();
    await page.getByText('Yes', { exact: true }).click();
    // The person reads what they agree to; when HR publishes another notice meanwhile, nothing is sent and the tick is asked for again beside the new text (R-3002).
    await expect(page.getByText(/TEST notice/)).toBeVisible();
    const tick = page.getByRole('checkbox', { name: /I have read the privacy notice/ });
    await page.getByText(/I have read the privacy notice/).click();
    await expect(tick).toBeChecked();
    await server.setting('hrm.rec.privacy_notice_version', '"test-notice-2"');
    await server.setting('hrm.rec.privacy_notice_en', '"We keep your application for ten years."');
    await page.getByRole('button', { name: 'Send my application' }).click();
    await expect(page.getByRole('alert')).toHaveText(/The privacy notice has changed, so your application was not sent/);
    await expect(page.getByText('We keep your application for ten years.')).toBeVisible();
    await expect(tick).not.toBeChecked();
    await expect(page.getByRole('radio', { name: 'Yes' })).toBeChecked();
    await page.getByText(/I have read the privacy notice/).click();
    await accessible(page, 'internal job en');
    await shot(page, 'self-job-en-1280');
    await page.getByRole('button', { name: 'Send my application' }).click();
    const mine = page.getByRole('list', { name: 'My applications' }).getByRole('listitem').filter({ hasText: job.title });
    await expect(mine.getByText('Being considered')).toBeVisible();
    await mine.getByRole('button', { name: /^Withdraw the application/ }).click();
    await page.getByRole('dialog').getByRole('button', { name: 'Withdraw' }).click();
    await expect(mine.getByText('Withdrawn', { exact: true })).toBeVisible();
    await accessible(page, 'my applications en');
    noProblems(page);
  } finally {
    for (const key of ['version', 'en', 'ur']) await server.clearSetting(`hrm.rec.privacy_notice_${key}`);
  }
});
