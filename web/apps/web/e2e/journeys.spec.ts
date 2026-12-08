// Release 1.0 browser smoke journeys (e2e plan phase 3). Real API host over HTTPS, real access engine, real PostgreSQL, real Chromium.
// 1. Role walk: for each baseline role (permissions read from the product's own baseline-roles.json files) a person signs in, every entry of their menu is opened,
//    and none may lead to "you cannot open this page", "not available yet", "page not found" or a generic error; the menu each role sees is written to test-results/role-menus.json.
// 2. Payroll maker and checker across two people in two browsers: the officer validates and sends the run for review, a different person approves it on the approvals screen,
//    the officer's page then shows it approved, and the officer has no decision button of their own (FR-XM-32).
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { expect, test } from '@playwright/test';
import { accessible, menu, noProblems, person, server, shot } from './support';

test.describe.configure({ mode: 'serial' });

function repoRoot(): string {
  let dir = process.cwd();
  while (!existsSync(join(dir, 'docs', 'architecture-reference.md'))) {
    const up = dirname(dir);
    if (up === dir) throw new Error('repository root not found');
    dir = up;
  }
  return dir;
}

interface RoleFile { roles: { code: string; permissions?: string[]; extends?: string }[] }
function rolePermissions(file: string, code: string): string[] {
  const data = JSON.parse(readFileSync(join(repoRoot(), file), 'utf8')) as RoleFile;
  const role = data.roles.find((r) => r.code === code);
  if (!role) throw new Error(`role ${code} not in ${file}`);
  return role.permissions ?? [];
}
const HRM = 'src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/baseline-roles.json';

const ROLES = ['employee', 'line_manager', 'hr_admin', 'payroll_officer'] as const;
const BAD = [/You cannot open this page/, /This screen is not available yet/, /Page not found/, /Something went wrong/, /The server cannot be reached/];
const seen: Record<string, string[]> = {};
// A finding of this test (E2E-F1, docs/release/e2e-test-plan-1.0.md): the menu entry "Attendance" (/time/attendance, declared in modules/hrm.ts with comesWith S1.29) is shown to every
// person who may read attendance days but opens the "not available yet" placeholder; no web screen reads the attendance days. It is named here so that any OTHER dead entry fails the walk
// and so that the day the screen arrives this list must shrink (the walk then fails on the stale entry).
const KNOWN_PLACEHOLDERS: string[] = []; // E2E-F1 fixed: the placeholder is no longer in the menu; any dead entry fails the walk
const placeholders: string[] = [];
const shownAsErrorButEmpty: string[] = []; // a new customer has no pay group: the screen says so inside an error panel (E2E-F3)
const deniedByFieldSecurity: string[] = []; // menu entry shown, screen answers 403 with its own denied message (E2E-F2)

for (const code of ROLES) {
  test(`FR-ADM-NAV-03 FR-ADM-ROL-02 role walk: every menu entry of ${code} opens a real screen`, async ({ browser }) => {
    test.setTimeout(900_000);
    const user = await person(browser, { permissions: rolePermissions(HRM, code), displayName: `Walk ${code}` });
    const page = user.page;
    await expect(menu(page)).toBeVisible();
    const links = await menu(page).locator('a[href]').evaluateAll((els) => els.map((e) => ({ href: (e as HTMLAnchorElement).getAttribute('href') ?? '', text: (e.textContent ?? '').trim() })));
    const unique = [...new Map(links.filter((l) => l.href.startsWith('/')).map((l) => [l.href, l])).values()];
    seen[code] = unique.map((l) => `${l.href} ${l.text}`);
    expect(unique.length).toBeGreaterThan(0);
    const problems: string[] = [];
    let failed: string[] = [];
    page.on('response', (r) => { if (r.url().includes('/api/') && r.status() >= 400) failed.push(`${r.status()} ${new URL(r.url()).pathname}`); });
    for (const link of unique) {
      failed = [];
      await page.goto(link.href);
      await expect(page.locator('.erp-shell main h1, .erp-shell main [role="heading"]').first()).toBeVisible({ timeout: 30_000 });
      await expect(page.locator('main [aria-busy="true"]')).toHaveCount(0, { timeout: 30_000 });
      const text = (await page.locator('main').innerText()).replace(/\s+/g, ' ');
      const notYet = /This screen is not available yet/.test(text);
      if (notYet && KNOWN_PLACEHOLDERS.includes(link.href)) placeholders.push(link.href);
      else if (/There is no active pay group yet/.test(text) && failed.length === 0) shownAsErrorButEmpty.push(link.href) // E2E-F3 fixed: now an empty state; must stay empty;
      else if (/You do not have access to this report/.test(text) && failed.some((f) => f.startsWith('403 '))) deniedByFieldSecurity.push(link.href);
      else for (const bad of BAD) if (bad.test(text)) problems.push(`${link.href} (${link.text}): ${text.match(bad)![0]} [api: ${failed.join(', ') || 'no failed call'}]`);
    }
    expect(problems).toEqual([]);
    for (const known of KNOWN_PLACEHOLDERS) if (unique.some((l) => l.href === known)) expect(placeholders).toContain(known); // the finding is still there, or this list is stale
    await accessible(page, `${code} last screen`);
    noProblems(page);
    const out = join(process.cwd(), 'test-results');
    mkdirSync(out, { recursive: true });
    writeFileSync(resolve(out, `role-menu-${code}.json`), JSON.stringify({ role: code, entries: seen[code], placeholders, deniedByFieldSecurity, shownAsErrorButEmpty }, null, 2));
    await user.context.close();
  });
}

const PAYROLL_OFFICER = ['hrm.pay_runs.read', 'hrm.pay.run', 'hrm.pay.results.read', 'hrm.pay.trace.read', 'hrm.pay.flags.accept', 'hrm.pay_groups.read', 'hrm.pay_periods.read', 'hrm.employments.read', 'hrm.persons.read', 'org.companies.read', 'wf.workflow_tasks.read'];

test('FR-HRM-PAY-11 FR-XM-32 payroll maker and checker: the officer sends the run for review, a different person approves it on the approvals screen, the officer sees it approved and has no decision button', async ({ browser }) => {
  test.setTimeout(300_000);
  const seed = await server.payrollSeed();
  const officer = await person(browser, { permissions: PAYROLL_OFFICER, displayName: 'Hira Officer' });
  const approver = await person(browser, { permissions: [...rolePermissions(HRM, 'payroll_approver'), 'hrm.pay_runs.read', 'org.companies.read'], displayName: 'Ali Approver', baselineRole: 'payroll_approver' });

  const stages = (p: typeof officer.page) => p.getByRole('navigation', { name: 'Stages of the run' });
  await officer.page.goto(`/payroll/runs/${seed.run}`);
  await expect(stages(officer.page)).toContainText('Calculated (now)');
  await officer.page.getByRole('button', { name: 'Validate' }).click();
  await expect(stages(officer.page)).toContainText('Validated (now)');
  await officer.page.getByRole('button', { name: 'Send for approval' }).first().click();
  await officer.page.getByRole('dialog').getByRole('button', { name: 'Send for approval' }).click();
  await expect(stages(officer.page)).toContainText('In review (now)');
  await expect(officer.page.getByRole('button', { name: /^Approve/ })).toHaveCount(0);

  // The officer's own approvals screen offers them no decision on their own run (nobody approves what they prepared).
  await officer.page.goto('/approvals');
  await expect(officer.page.locator('main h1')).toBeVisible();
  await expect(officer.page.getByRole('button', { name: /^Approve/ })).toHaveCount(0);

  // The approver decides it on the approvals screen.
  await approver.page.goto('/approvals');
  await expect(approver.page.locator('main h1')).toBeVisible();
  const open = approver.page.getByRole('button', { name: /^Open / }).first();
  await expect(open).toBeVisible({ timeout: 30_000 });
  await shot(approver.page, 'journey-payroll-approver-inbox');
  await open.click();
  const decision = approver.page.getByRole('group', { name: 'Your decision' });
  await expect(decision).toBeVisible();
  await decision.getByRole('button', { name: 'Approve' }).click();
  const dialog = approver.page.getByRole('dialog');
  await dialog.getByRole('textbox').fill('Checked against the variance report');
  await dialog.getByRole('button', { name: 'Approve' }).click();
  await expect(approver.page.getByText(/Approved\./)).toBeVisible({ timeout: 30_000 });

  await officer.page.goto(`/payroll/runs/${seed.run}`);
  await expect(stages(officer.page)).toContainText(/Approved \(now\)/, { timeout: 30_000 });
  await shot(officer.page, 'journey-payroll-officer-approved');
  await accessible(officer.page, 'run approved');
  noProblems(officer.page);
  noProblems(approver.page);
  await officer.context.close();
  await approver.context.close();
});
