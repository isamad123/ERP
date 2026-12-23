// The announcement, poll and survey screens (slice S1.72f; FR-HRM-ERL-06, -07, NTF-13): what each person sees, what is sent, that a result is shown only as the server returns it,
// and that nothing typed into a survey or a poll is kept in browser storage.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router';
import { render } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { ToastProvider } from '@erp/ui';
import en from '@erp/i18n/messages/engagement.en.json';
import ur from '@erp/i18n/messages/engagement.ur.json';
import { ShellValueProvider, type ShellValue } from '../../shell/context';
import { COMPANY, json, problem, sent, serve, shell } from './leave-test-kit';
import { fromBody, momentDay, dayMoment, questionsOf, sheetBody, sheetReady, toBody } from './engagement-model';
import AnnouncementsScreen from './announcements';
import PollsScreen from './polls';
import SurveysScreen from './surveys';
import DirectoryScreen from './directory';

function at(path: string, pattern: string, element: React.ReactNode, value: ShellValue) {
  render(
    <MemoryRouter initialEntries={[path]}>
      <I18nRoot locale="en">
        <ToastProvider>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <ShellValueProvider value={value}><Routes><Route path={pattern} element={element} /></Routes></ShellValueProvider>
          </QueryClientProvider>
        </ToastProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

const announcement = { id: 'a1', title: 'Office closed', body: '<p>On Monday.</p>', critical: true, requiresAck: true, publishedAt: '2026-12-01T05:00:00Z', expiresAt: null, acknowledgedAt: null };
const survey = {
  id: 's1', companyId: COMPANY, kind: 'pulse', title: 'How is work', status: 'open', anonymous: true, opensOn: '2026-12-01', closesOn: '2026-12-31', openedAt: null, breakdownBy: 'unit', segmentRule: {}, rowVersion: 1,
  questions: [{ code: 'q1', text: 'Mood', type: 'rating' }, { code: 'q2', text: 'Anything else', type: 'text' }],
};
const poll = { id: 'p1', companyId: COMPANY, question: 'Lunch day?', status: 'open', multiple: false, anonymous: true, closesOn: '2026-12-31', openedAt: null, audienceRule: {}, rowVersion: 1, options: [{ code: 'o1', text: 'Friday' }, { code: 'o2', text: 'Monday' }] };

afterEach(() => { cleanup(); vi.unstubAllGlobals(); localStorage.clear(); sessionStorage.clear(); });

describe('FR-HRM-ERL-06 announcements', () => {
  it('shows what is addressed to me and records the acknowledgement', async () => {
    serve((method) => (method === 'GET' ? json([announcement]) : json({ announcementId: 'a1' })));
    at('/announcements', '/announcements', <AnnouncementsScreen />, shell(['hrm.announcements.read']));
    expect(await screen.findByRole('heading', { name: 'Office closed' })).toBeTruthy();
    expect(screen.getByText('On Monday.')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'I have read this' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/my/announcements/a1/acknowledge'))).toBe(true));
    expect(screen.queryByRole('tab', { name: 'Manage' })).toBeNull();
  });

  it('opens the announcement a notice links to and says so when it is not mine', async () => {
    serve(() => json([announcement]));
    at('/announcements/zz', '/announcements/:id', <AnnouncementsScreen />, shell(['hrm.announcements.read']));
    expect(await screen.findByText('This announcement is not available to you.')).toBeTruthy();
  });

  it('creates a draft with the text as paragraphs and publishes only after asking', async () => {
    const draft = { id: 'a2', companyId: COMPANY, title: 'New rule', body: '<p>x</p>', status: 'draft', requiresAck: false, critical: false, audienceRule: {}, publishAt: null, expiresAt: null, publishedAt: null, rowVersion: 1 };
    serve((method, url) => (method === 'GET' && url.includes('/engagement/announcements') ? json([draft]) : json(draft)));
    at('/announcements', '/announcements', <AnnouncementsScreen />, shell(['hrm.announcements.manage']));
    await userEvent.click(await screen.findByRole('button', { name: 'New announcement' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Title/ }), 'Fire drill');
    await userEvent.type(screen.getByRole('textbox', { name: /^Text/ }), 'First{Enter}{Enter}Second <b>');
    await userEvent.click(screen.getByRole('button', { name: 'Save' }));
    await vi.waitFor(() => expect(sent.some((c) => c.method === 'POST' && c.url.endsWith('/engagement/announcements'))).toBe(true));
    expect(sent.find((c) => c.method === 'POST')!.body).toMatchObject({ companyId: COMPANY, title: 'Fire drill', body: '<p>First</p><p>Second &lt;b&gt;</p>', audienceRule: {}, publishAt: null, expiresAt: null });
    await userEvent.click(await screen.findByRole('button', { name: 'Publish' }));
    expect(sent.some((c) => c.url.endsWith('/publish'))).toBe(false);
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Publish' }));
    await vi.waitFor(() => expect(sent.some((c) => c.url.endsWith('/announcements/a2/publish'))).toBe(true));
  });

  it('shows the denied state without a permission', async () => {
    serve(() => json([]));
    at('/announcements', '/announcements', <AnnouncementsScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});

describe('FR-HRM-ERL-06 polls', () => {
  it('votes once and keeps the vote out of browser storage', async () => {
    serve((method) => (method === 'GET' ? json([{ poll, voted: false }]) : json({ voted: true })));
    at('/polls', '/polls', <PollsScreen />, shell(['hrm.polls.vote']));
    expect(await screen.findByText(/Your vote is not kept with your name/)).toBeTruthy();
    await userEvent.click(screen.getByRole('radio', { name: 'Friday' }));
    await userEvent.click(screen.getByRole('button', { name: 'Vote' }));
    await vi.waitFor(() => expect(sent.find((c) => c.method === 'POST')?.body).toEqual({ choices: ['o1'] }));
    expect(localStorage.length + sessionStorage.length).toBe(0);
  });

  it('offers results of an anonymous poll only after it has closed', async () => {
    serve((_method, url) => {
      if (url.includes('/results')) return json({ pollId: 'p2', anonymous: true, shown: false, reason: 'below_minimum_group', asked: 12, responses: null, responseRate: null, options: [] });
      return json([poll, { ...poll, id: 'p2', question: 'Old one', status: 'closed' }]);
    });
    at('/polls', '/polls', <PollsScreen />, shell(['hrm.polls.manage']));
    await screen.findByText('Old one');
    expect(screen.getAllByRole('button', { name: 'Results' })).toHaveLength(1);
    await userEvent.click(screen.getByRole('button', { name: 'Results' }));
    expect(await screen.findByText(/fewer people answered than the minimum group size/)).toBeTruthy();
  });
});

describe('FR-HRM-ERL-07 surveys', () => {
  it('sends the answers, says thank you and keeps nothing', async () => {
    let done = false;
    serve((method) => {
      if (method === 'POST') { done = true; return json({ completed: true }); }
      return json([{ survey, completed: done }]);
    });
    at('/surveys/s1', '/surveys/:id', <SurveysScreen />, shell(['hrm.surveys.respond']));
    expect(await screen.findByText(/Your answers are kept without your name/)).toBeTruthy();
    const send = screen.getByRole('button', { name: 'Send answers' });
    expect(send.getAttribute('data-disabled') ?? send.getAttribute('disabled')).not.toBeNull();
    await userEvent.click(screen.getByRole('radio', { name: '4' }));
    await userEvent.type(screen.getByRole('textbox', { name: 'Anything else' }), 'Fine');
    await userEvent.click(send);
    expect(await screen.findByText(/Thank you|You have answered/)).toBeTruthy();
    expect(sent.find((c) => c.method === 'POST')!.body).toEqual({ answers: { q1: 4, q2: 'Fine' } });
    expect(localStorage.length + sessionStorage.length).toBe(0);
    expect(document.body.textContent).not.toContain('Fine');
  });

  it('shows results as the server returns them, including a split the server hides', async () => {
    serve((_method, url) => {
      if (url.includes('/results?by=unit')) return json({ surveyId: 's1', shown: true, reason: null, asked: 20, responses: 15, responseRate: '75.0', results: [], by: 'unit', breakdown: null, breakdownNote: 'small_groups_hidden' });
      if (url.includes('/results')) return json({ surveyId: 's1', shown: true, reason: null, asked: 20, responses: 15, responseRate: '75.0', by: null, breakdown: null, breakdownNote: null,
        results: [{ code: 'q1', text: 'Mood', type: 'rating', answered: 15, average: '3.80', distribution: [{ rating: 4, count: 15 }] }] });
      return json([{ survey: { ...survey, status: 'closed' }, asked: 20, completed: 15 }]);
    });
    at('/surveys', '/surveys', <SurveysScreen />, shell(['hrm.surveys.manage', 'hrm.surveys.results']));
    await userEvent.click(await screen.findByRole('button', { name: 'Results' }));
    expect(await screen.findByText(/15 of 20 answered/)).toBeTruthy();
    expect(screen.getByText(/average 3.80/)).toBeTruthy();
    await userEvent.click(screen.getByRole('checkbox', { name: 'Split by unit' }));
    expect(await screen.findByText(/a small group could be identified/)).toBeTruthy();
  });

  it('says the server\'s refusal when results are asked too early', async () => {
    serve((_method, url) => (url.includes('/results') ? problem('errors.hrm.engagement.not_closed') : json([{ survey: { ...survey, status: 'closed' }, asked: 1, completed: 1 }])));
    at('/surveys', '/surveys', <SurveysScreen />, shell(['hrm.surveys.manage', 'hrm.surveys.results']));
    await userEvent.click(await screen.findByRole('button', { name: 'Results' }));
    expect(await screen.findByText('This could not be loaded')).toBeTruthy();
  });
});

const colleague = { employmentId: 'e1', employeeNo: 'E-9', name: 'Amna Khan', nameLocal: null, title: 'Analyst', unit: { id: 'u1', code: 'FIN', name: { en: 'Finance' } }, location: null, workPhone: '+92 21 111', workEmail: 'amna@example.com' };

describe('R-1651 staff directory', () => {
  it('shows only name, title, unit and work contacts, and searches on the server from two characters', async () => {
    serve(() => json({ companyId: COMPANY, enabled: true, more: true, people: [colleague] }));
    at('/directory', '/directory', <DirectoryScreen />, shell(['hrm.directory.read']));
    expect(await screen.findByRole('rowheader', { name: 'Amna Khan' })).toBeTruthy();
    expect(screen.getByRole('link', { name: 'amna@example.com' })).toBeTruthy();
    expect(screen.getByText('Finance')).toBeTruthy();
    expect(document.body.textContent).not.toContain('E-9');
    expect(screen.getByText(/Only some people are listed/)).toBeTruthy();
    expect(sent.every((c) => c.url === '/api/hrm/directory')).toBe(true);
    await userEvent.type(screen.getByRole('textbox', { name: /Search by name or job title/ }), 'am');
    await vi.waitFor(() => expect(sent.some((c) => c.url === '/api/hrm/directory?search=am')).toBe(true));
    expect(sent.some((c) => c.url.endsWith('search=a'))).toBe(false);
    expect(localStorage.length + sessionStorage.length).toBe(0);
  });

  it('says in plain words that the company switched the directory off', async () => {
    serve(() => json({ companyId: COMPANY, enabled: false, more: false, people: [] }));
    at('/directory', '/directory', <DirectoryScreen />, shell(['hrm.directory.read']));
    expect(await screen.findByText('The staff directory is switched off for your company.')).toBeTruthy();
  });

  it('asks an account without an employment about its company', async () => {
    serve((_method, url) => json(url.includes('companyId=') ? { companyId: COMPANY, enabled: true, more: false, people: [colleague] } : { companyId: null, enabled: true, more: false, people: [] }));
    at('/directory', '/directory', <DirectoryScreen />, shell(['hrm.directory.read']));
    expect(await screen.findByRole('rowheader', { name: 'Amna Khan' })).toBeTruthy();
    expect(sent.some((c) => c.url === `/api/hrm/directory?companyId=${COMPANY}`)).toBe(true);
  });

  it('shows the denied state without the permission', async () => {
    serve(() => json({}));
    at('/directory', '/directory', <DirectoryScreen />, shell([]));
    expect(await screen.findByText('You do not have access to this page.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});

describe('S1.72f pure rules', () => {
  it('turns plain text into paragraphs and back', () => {
    const html = toBody('One\ntwo\n\n<three>');
    expect(html).toBe('<p>One<br>two</p><p>&lt;three&gt;</p>');
    expect(fromBody(html)).toEqual({ text: 'One\ntwo\n\n<three>', formatted: false });
    expect(fromBody('<ul><li>a</li></ul>').formatted).toBe(true);
  });

  it('keeps a chosen day in the person\'s time zone', () => {
    expect(dayMoment('2026-12-05', 'Asia/Karachi')).toBe('2026-12-04T19:00:00.000Z');
    expect(momentDay('2026-12-04T19:00:00.000Z', 'Asia/Karachi')).toBe('2026-12-05');
    expect(momentDay(dayMoment('2026-12-05', 'Asia/Karachi', true), 'Asia/Karachi', true)).toBe('2026-12-05');
  });

  it('gives questions their codes, requires rating and choice answers and leaves blank text out', () => {
    const questions = questionsOf([{ text: ' Mood ', type: 'rating', options: [] }, { text: 'Pick', type: 'choice', options: ['a', '', 'b'] }, { text: 'Why', type: 'text', options: [] }]);
    expect(questions).toEqual([{ code: 'q1', text: 'Mood', type: 'rating' }, { code: 'q2', text: 'Pick', type: 'choice', options: [{ code: 'o1', text: 'a' }, { code: 'o2', text: 'b' }] }, { code: 'q3', text: 'Why', type: 'text' }]);
    expect(sheetReady(questions, { q1: 3 })).toBe(false);
    expect(sheetReady(questions, { q1: 3, q2: 'o1' })).toBe(true);
    expect(sheetBody(questions, { q1: 3, q2: 'o1', q3: '  ' })).toEqual({ q1: 3, q2: 'o1' });
  });

  it('has the same keys and placeholders in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
    const holes = (s: string) => (s.match(/\{[a-z]+/g) ?? []).sort().join();
    for (const k of Object.keys(en) as Array<keyof typeof en>) expect(holes(ur[k])).toBe(holes(en[k]));
  });
});
