// Internal jobs for employees (slice S1.95 item 5; FR-HRM-REC-15; R-2910): the list, one job, the application with every kind of question, refusals at their question and those about something not on the page, no privacy
// notice, the own applications and withdrawing, closed jobs, rights, Urdu.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import axe from 'axe-core';
import { loadLocale } from '@erp/i18n';
import type { JobDetail } from '../../api/self';
import { json, posts, problem, serve, shell, showRouted } from '../hrm/expense-test-kit';
import InternalJobsScreen from './self-jobs';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

const row = { id: 'j1', title: 'Senior buyer', location: { en: 'Lahore', ur: 'لاہور' }, department: { en: 'Buying' }, employmentType: 'permanent', language: 'en', publishedAt: '2026-12-01T06:00:00Z', closesAt: '2026-12-31T06:00:00Z', applied: false, applicationId: null };
const q = (id: string, kind: string, required: boolean, en: string) => ({ id, kind, required, text: { en, ur: `${en} (ur)` }, options: kind === 'choice' ? [{ code: 'day', label: { en: 'Day shift' } }] : null });
const job = (extra: Partial<JobDetail> = {}): JobDetail => ({ ...row, description: '<p>Buys <strong>steel</strong></p><script>alert(1)</script>', noticeVersion: 'v3', questions: [q('q1', 'text', true, 'Why you?'), q('q2', 'number', false, 'Years'), q('q3', 'yes_no', true, 'Can travel?'), q('q4', 'choice', false, 'Shift')], ...extra });
const mine = { items: [{ id: 'a1', postingId: 'j1', postingTitle: 'Senior buyer', status: 'active', submittedAt: '2026-12-20T06:00:00Z', withdrawnAt: null }, { id: 'a2', postingId: 'j2', postingTitle: 'Clerk', status: 'rejected', submittedAt: '2026-11-20T06:00:00Z', withdrawnAt: null }] };
const RIGHTS = ['hrm.internal_jobs.read', 'hrm.internal_jobs.apply'];
const open = (path = '/me/internal-jobs', rights = RIGHTS, locale: 'en' | 'ur' = 'en', writable = true) => showRouted('/me/internal-jobs/*', <InternalJobsScreen />, shell(rights, writable), path, locale);
const answer = (detail = job(), apply?: () => Response) => serve((method, url) => (method === 'POST' ? apply?.() ?? json({ id: 'a1' }, 201) : json(url.includes('/internal-applications') ? mine : url.includes('/internal-jobs/') ? detail : { total: 1, page: 1, pageSize: 25, items: [row] })));
async function accessible() {
  const found = (await axe.run(document.querySelector('.erp-page') ?? document.body, { rules: { 'color-contrast': { enabled: false }, region: { enabled: false } } })).violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(found.map((v) => `${v.id}: ${v.nodes[0]?.html ?? ''}`)).toEqual([]);
}

describe('FR-HRM-REC-15 internal jobs on the web', () => {
  it('lists the open jobs and opens one, its description as text and never as a script', async () => {
    answer();
    const router = open();
    const list = await screen.findByRole('list', { name: 'Open jobs' });
    expect(list.textContent).toMatch(/Buying.*Lahore.*permanent.*Apply until/);
    await accessible();
    router.navigate('/me/internal-jobs/j1');
    expect(await screen.findByRole('heading', { level: 1, name: 'Senior buyer' })).toBeTruthy();
    expect(screen.getByText('steel').tagName).toBe('STRONG');
    expect(document.body.textContent).not.toContain('alert(1)');
    await accessible();
  });

  it('checks what can be checked here, sends the answers as they are with the consent, and shows the application', async () => {
    answer();
    const router = open('/me/internal-jobs/j1');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Send my application' }));
    expect(screen.getAllByText('This question needs an answer.')).toHaveLength(2);
    expect(screen.getByText('You must agree to apply.')).toBeTruthy();
    await user.type(screen.getByRole('textbox', { name: /Why you/ }), ' I know steel ');
    await user.type(screen.getByRole('textbox', { name: /Years/ }), '1,5');
    await user.click(screen.getByRole('radio', { name: 'No' }));
    await user.click(screen.getByRole('checkbox', { name: /privacy notice .v3/ }));
    await user.click(screen.getByRole('button', { name: 'Send my application' }));
    expect(screen.getByText('Write a number, with a point for decimals.')).toBeTruthy(); // the server would read 1,5 as fifteen
    expect(posts()).toHaveLength(0);
    await user.clear(screen.getByRole('textbox', { name: /Years/ }));
    await user.type(screen.getByRole('textbox', { name: /Years/ }), '1.5');
    await user.click(screen.getByRole('button', { name: 'Send my application' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]).toMatchObject({ url: '/api/hrm/me/internal-jobs/j1/apply', body: { noticeVersion: 'v3', consent: true, answers: [{ questionId: 'q1', value: 'I know steel' }, { questionId: 'q2', value: '1.5' }, { questionId: 'q3', value: false }] } });
    expect(await screen.findByRole('list', { name: 'My applications' })).toBeTruthy();
    expect(router.state.location.search).toBe('?tab=mine');
  });

  it('puts a refusal at its question, says one about something that is not on the page above the button, and keeps the answers', async () => {
    const refusals = [problem('errors.data.invalid_request', 400, { 'answers.q1': ['errors.hrm.recruitment.invalid_value'] }), problem('errors.data.invalid_request', 400, { 'answers.q9': ['errors.hrm.internal.file_question'] }), problem('errors.hrm.internal.no_email', 409)];
    answer(job({ questions: [q('q1', 'text', true, 'Why you?')] }), () => refusals.shift()!);
    open('/me/internal-jobs/j1');
    const user = userEvent.setup();
    const why = await screen.findByRole('textbox', { name: /Why you/ }) as HTMLTextAreaElement;
    await user.type(why, 'Steel');
    await user.click(screen.getByRole('checkbox'));
    const send = screen.getByRole('button', { name: 'Send my application' });
    await user.click(send);
    await waitFor(() => expect(why.getAttribute('aria-invalid')).toBe('true'));
    expect(screen.queryByRole('alert')).toBeNull();
    await user.click(send);
    expect((await screen.findByRole('alert')).textContent).toMatch(/file/i);
    expect(why.getAttribute('aria-invalid')).not.toBe('true');
    await user.click(send);
    await waitFor(() => expect(screen.getByRole('alert').textContent).toMatch(/e-mail/i));
    expect(why.value).toBe('Steel');
  });

  it('has no form without a privacy notice, after an application, without the right or under a read-only licence', async () => {
    const cases: [JobDetail, string[], boolean, RegExp][] = [[job({ noticeVersion: null }), RIGHTS, true, /has not published its privacy notice/], [job({ applied: true, applicationId: 'a1' }), RIGHTS, true, /You applied for this job/],
      [job(), ['hrm.internal_jobs.read'], true, /steel/], [job(), RIGHTS, false, /steel/]];
    for (const [detail, rights, writable, says] of cases) {
      answer(detail);
      open('/me/internal-jobs/j1', rights, 'en', writable);
      expect(await screen.findByText(says)).toBeTruthy();
      expect(screen.queryByRole('button', { name: 'Send my application' })).toBeNull();
      cleanup();
    }
  });

  it('withdraws an application after a question, and only one that is still considered', async () => {
    answer();
    open('/me/internal-jobs?tab=mine');
    const list = await screen.findByRole('list', { name: 'My applications' });
    expect(within(list).getAllByRole('button')).toHaveLength(1);
    expect(within(list).getByText('Not this time')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(within(list).getByRole('button', { name: 'Withdraw the application: Senior buyer' }));
    const dialog = screen.getByRole('dialog', { name: 'Withdraw this application?' });
    expect(posts()).toHaveLength(0);
    await user.click(within(dialog).getByRole('button', { name: 'Withdraw' }));
    expect(await screen.findByText('Your application was withdrawn.')).toBeTruthy();
    expect(posts()[0]?.url).toBe('/api/hrm/me/internal-applications/a1/withdraw');
  });

  it('is empty, closed, refused and failing in words, and reads in Urdu', async () => {
    serve(() => json({ total: 0, page: 1, pageSize: 25, items: [] }));
    open();
    expect(await screen.findByText('No open jobs')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.data.not_found', 404));
    open('/me/internal-jobs/j9');
    expect(await screen.findByRole('heading', { name: 'This job is not open' })).toBeTruthy();
    cleanup();
    open('/me/internal-jobs', []);
    expect(await screen.findByText('You may not see internal jobs.')).toBeTruthy();
    cleanup();
    serve(() => problem('errors.access.forbidden', 500));
    open();
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
    cleanup();
    await loadLocale('ur');
    answer();
    open('/me/internal-jobs/j1', RIGHTS, 'ur');
    expect(await screen.findByRole('button', { name: 'میری درخواست بھیجیں' })).toBeTruthy();
    expect(screen.getByRole('textbox', { name: /Why you\? \(ur\)/ })).toBeTruthy();
  });
});
