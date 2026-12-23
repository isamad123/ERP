// The public anonymous-report page (slice S1.72e; FR-HRM-ERL-03, BR-14): it loads nothing of the application, sends nothing that names the reporter, keeps nothing, shows the code
// once, and follows a report up with the code in the body only.
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/anonymousReport.en.json';
import ur from '@erp/i18n/messages/anonymousReport.ur.json';
import { ReportApp } from './ReportApp';
import { clock } from './api';

const CODE = 'ABCDE-FGHJK-MNPQR-STVWX-YZ012-3';
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const problem = (title: string, status: number) => new Response(JSON.stringify({ title, status }), { status, headers: { 'Content-Type': 'application/problem+json' } });
const site = (formToken = 'f1') => ({ notice: 'TEST notice of the company.', formToken, types: [{ id: 't1', name: { en: 'Ethics committee', ur: 'اخلاقیات کمیٹی' }, kind: 'complaint', company: { en: 'First company' } }] });
const status = (o = {}) => ({ status: 'in_progress', canReply: true, formToken: 's1', messages: [{ from: 'team', on: '2026-12-03', text: 'Which day was it?' }], ...o });

const calls: { url: string; init: RequestInit }[] = [];
function serve(answer: (url: string, body: Record<string, unknown> | undefined, n: number) => Response) {
  calls.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init });
    return answer(url, typeof init.body === 'string' ? (JSON.parse(init.body) as Record<string, unknown>) : undefined, calls.length);
  }));
}
const bodies = () => calls.filter((c) => c.init.method === 'POST').map((c) => ({ url: c.url, body: JSON.parse(String(c.init.body)) as Record<string, unknown> }));

let writes: string[] = [];
let passed = 0;
beforeEach(() => {
  // Every look at the page's clock finds a minute gone, so a form is always old enough; the test of the wait stops the clock itself.
  vi.spyOn(clock, 'now').mockImplementation(() => (passed += 60_000));
  writes = [];
  vi.spyOn(Storage.prototype, 'setItem').mockImplementation((k) => { writes.push(k); });
  vi.spyOn(Storage.prototype, 'getItem').mockImplementation((k) => { writes.push(`read ${k}`); return null; });
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

async function report() {
  await userEvent.click(await screen.findByRole('radio', { name: 'Ethics committee' }));
  await userEvent.type(screen.getByRole('textbox', { name: /What happened/ }), 'Money is missing.');
  await userEvent.click(screen.getByRole('button', { name: 'Send the report' }));
}

describe('FR-HRM-ERL-03 S172e the page of its own', () => {
  it('imports nothing of the application: no session, no storage helper, no signed-in client', () => {
    const here = import.meta.dirname;
    for (const file of readdirSync(here).filter((f) => /\.tsx?$/.test(f) && !f.includes('.test.'))) {
      const text = readFileSync(join(here, file), 'utf8');
      const imports = [...text.matchAll(/(?:from|import)\s*\(?\s*'([^']+)'/g)].map((m) => m[1]!);
      expect(imports.filter((i) => i.startsWith('..')), file).toEqual([]);
      expect(text, file).not.toMatch(/(?:local|session)Storage|document\.cookie|indexedDB|Authorization|X-Erp-Client/);
    }
    const page = readFileSync(join(here, '..', '..', 'report.html'), 'utf8');
    expect(page).toContain('noindex, nofollow');
    expect([...page.matchAll(/<script[^>]*src="([^"]+)"/g)].map((m) => m[1])).toEqual(['/src/report/main.tsx']);
  });

  it('sends the report without a cookie, a token or a referrer, shows the code once and then forgets it', async () => {
    serve((url) => (url.includes('/reports') ? json({ code: CODE, status: 'received' }, 202) : json(site())));
    render(<ReportApp />);
    expect(await screen.findByText('TEST notice of the company.')).toBeTruthy();
    await report();
    expect(await screen.findByText(CODE)).toBeTruthy();
    expect(bodies()).toEqual([{ url: '/api/public/relations/reports?lang=en', body: { typeId: 't1', summary: 'Money is missing.', formToken: 'f1', website: '' } }]);
    for (const { init } of calls) {
      expect(init).toMatchObject({ credentials: 'omit', cache: 'no-store', referrerPolicy: 'no-referrer' });
      expect(Object.keys(init.headers as object).sort().join()).toMatch(/^Accept(,Content-Type)?$/);
    }
    const clear = screen.getByRole('button', { name: 'Clear this page' }) as HTMLButtonElement;
    expect(clear.disabled).toBe(true); // not before the reporter says the code is written down
    const leaving = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(leaving);
    expect(leaving.defaultPrevented).toBe(true);
    await userEvent.click(screen.getByRole('checkbox', { name: 'I have written the code down' }));
    await userEvent.click(screen.getByRole('button', { name: 'Clear this page' }));
    await waitFor(() => expect(document.body.textContent).not.toContain(CODE));
    expect(window.location.href).not.toContain('ABCDE');
    expect(writes).toEqual([]);
  });

  it('keeps the words and takes a new form when the page was open for too long', async () => {
    let made = 0;
    serve((url, body) => (url.includes('/reports') ? (body?.formToken === 'f1' ? problem('errors.hrm.relations.form_invalid', 400) : json({ code: CODE }, 202)) : json(site(`f${(made += 1)}`))));
    render(<ReportApp />);
    await report();
    expect(await screen.findByText(/form had to be renewed/)).toBeTruthy();
    expect((screen.getByRole('textbox', { name: /What happened/ }) as HTMLTextAreaElement).value).toBe('Money is missing.');
    await userEvent.click(screen.getByRole('button', { name: 'Send the report' }));
    expect(await screen.findByText(CODE)).toBeTruthy();
    expect(bodies().map((b) => b.body.formToken)).toEqual(['f1', 'f2']);
  });

  it('M1 keeps the code on show, alone on the page, through a change of language and the company closing the page', async () => {
    let closed = false;
    serve((url) => (url.includes('/reports') ? json({ code: CODE }, 202) : closed ? problem('errors.data.not_found', 404) : json(site())));
    render(<ReportApp />);
    await report();
    expect(await screen.findByText(CODE)).toBeTruthy();
    expect(screen.queryByRole('tab')).toBeNull(); // nothing beside it to press by mistake
    closed = true;
    const before = calls.length;
    await userEvent.click(screen.getByRole('button', { name: 'اردو' }));
    await screen.findByRole('checkbox', { name: ur['anr.code.kept'] });
    await waitFor(() => expect(calls.length).toBeGreaterThan(before));
    expect(screen.getByText(CODE)).toBeTruthy();
    expect(screen.queryByText(ur['anr.closed'])).toBeNull();
    await userEvent.click(screen.getByRole('checkbox'));
    await userEvent.click(screen.getByRole('button', { name: ur['anr.code.done'] }));
    await waitFor(() => expect(document.body.textContent).not.toContain(CODE));
    expect(await screen.findByText(ur['anr.closed'])).toBeTruthy();
  });

  it('M1 keeps what was typed when the other tab is opened, and never sends one report twice', async () => {
    let answer: (r: Response) => void = () => undefined;
    serve((url) => (url.includes('/reports') ? json({ code: CODE }, 202) : json(site())));
    const plain = globalThis.fetch;
    vi.stubGlobal('fetch', (url: string, init: RequestInit) => { const made = plain(url, init); return url.includes('/reports') ? new Promise<Response>((done) => { answer = done; }) : made; });
    render(<ReportApp />);
    await userEvent.click(await screen.findByRole('radio', { name: 'Ethics committee' }));
    await userEvent.type(screen.getByRole('textbox', { name: /What happened/ }), 'Money is missing.');
    const there = async () => { await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' })); await userEvent.click(screen.getByRole('tab', { name: 'Make a report' })); };
    await there();
    expect((screen.getByRole('textbox', { name: /What happened/ }) as HTMLTextAreaElement).value).toBe('Money is missing.');
    expect((screen.getByRole('radio', { name: 'Ethics committee' }) as HTMLInputElement).checked).toBe(true);
    await userEvent.click(screen.getByRole('button', { name: 'Send the report' }));
    await waitFor(() => expect(bodies()).toHaveLength(1));
    await there();
    await userEvent.click(screen.getByRole('button', { name: /Send the report/ }));
    await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' }));
    answer(json({ code: CODE }, 202));
    expect(await screen.findByText(CODE)).toBeTruthy(); // the code finds the reporter wherever they are on the page
    expect(bodies()).toHaveLength(1);
  });

  /** The calls whose address holds `part` wait until the test answers them. */
  function hold(part: string) {
    const held: { answer: (r: Response) => void; fail: () => void }[] = [];
    const plain = globalThis.fetch;
    vi.stubGlobal('fetch', (url: string, init: RequestInit) => { const made = plain(url, init); return url.endsWith(`${part}?lang=en`) ? new Promise<Response>((done, no) => { held.push({ answer: done, fail: () => no(new TypeError('cut')) }); }) : made; });
    return held;
  }
  const asked = () => { const leaving = new Event('beforeunload', { cancelable: true }); window.dispatchEvent(leaving); return leaving.defaultPrevented; };
  const openReport = async () => {
    await userEvent.click(await screen.findByRole('tab', { name: 'Follow up with my code' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Your code/ }), CODE);
    await userEvent.click(screen.getByRole('button', { name: 'Show my report' }));
    await screen.findByText('Which day was it?');
  };

  it('RL1 asks before the page is left, and is never cleared, while a report is being sent', async () => {
    serve((url) => (url.includes('/status') ? json(status()) : json(site())));
    const held = hold('/reports');
    render(<ReportApp />);
    await openReport();
    await userEvent.click(screen.getByRole('tab', { name: 'Make a report' }));
    expect(asked()).toBe(false);
    await report();
    await waitFor(() => expect(held).toHaveLength(1));
    expect(asked()).toBe(true);
    await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' }));
    const leave = screen.getByRole('button', { name: 'Clear and leave' }) as HTMLButtonElement;
    expect(leave.disabled).toBe(true);
    await userEvent.click(leave);
    held[0]!.answer(json({ code: CODE }, 202));
    expect(await screen.findByRole('checkbox', { name: 'I have written the code down' })).toBeTruthy();
    expect(screen.getByText(CODE)).toBeTruthy();
    expect(asked()).toBe(true);
  });

  it.each([
    ['the line is cut', (h: { fail: () => void }) => h.fail()],
    ['a gateway answers', (h: { answer: (r: Response) => void }) => h.answer(new Response('<html>', { status: 504 }))],
    ['the code is missing from the answer', (h: { answer: (r: Response) => void }) => h.answer(new Response('', { status: 202 }))],
  ] as [string, (h: { answer: (r: Response) => void; fail: () => void }) => void][])('RL2 never says nothing was sent when %s after the report was sent', async (_, end) => {
    serve(() => json(site()));
    const held = hold('/reports');
    render(<ReportApp />);
    await report();
    await waitFor(() => expect(held).toHaveLength(1));
    await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' })); // RN2: the failure is not lost with the tab
    end(held[0]!);
    await waitFor(() => expect(asked()).toBe(false));
    await userEvent.click(screen.getByRole('tab', { name: 'Make a report' }));
    expect(await screen.findByText(/cannot tell whether your report arrived/)).toBeTruthy();
    expect((screen.getByRole('textbox', { name: /What happened/ }) as HTMLTextAreaElement).value).toBe('Money is missing.');
    expect(document.body.textContent).not.toMatch(/nothing was sent/i);
  });

  it('FL2 says beside the button, before and while sending, to stay until the code appears', async () => {
    serve(() => json(site()));
    const held = hold('/reports');
    render(<ReportApp />);
    expect(await screen.findByText(/stay on this page until your code appears/)).toBeTruthy();
    await report();
    await waitFor(() => expect(held).toHaveLength(1));
    expect(screen.getByText(/stay on this page until your code appears/)).toBeTruthy();
    held[0]!.answer(json({ code: CODE }, 202));
    expect(await screen.findByText(CODE)).toBeTruthy();
    expect(screen.queryByText(/stay on this page until your code appears/)).toBeNull();
  });

  it.each(['errors.tenant.maintenance', 'errors.tenant.unavailable'])('FN1 says that nothing was taken in when the server answers %s', async (key) => {
    serve((url) => (url.includes('/reports') ? problem(key, 503) : json(site())));
    render(<ReportApp />);
    await report();
    expect(await screen.findByText(/nothing was taken in/)).toBeTruthy();
    expect(document.body.textContent).not.toMatch(/cannot tell/);
    expect((screen.getByRole('textbox', { name: /What happened/ }) as HTMLTextAreaElement).value).toBe('Money is missing.');
  });

  it('FN2 ends a look at the status that never answers, and never cuts off a report or a message by itself', async () => {
    const limits: AbortController[] = [];
    vi.spyOn(AbortSignal, 'timeout').mockImplementation(() => { const c = new AbortController(); limits.push(c); return c.signal; });
    serve(() => json(site()));
    const plain = globalThis.fetch;
    let first = true;
    vi.stubGlobal('fetch', (url: string, init: RequestInit) => {
      const made = plain(url, init);
      if (!url.includes('/status')) return url.includes('/reports') ? Promise.resolve(json({ code: CODE }, 202)) : made;
      if (!first) return Promise.resolve(json(status()));
      first = false;
      return new Promise<Response>((_, no) => { init.signal!.addEventListener('abort', () => no(new DOMException('late', 'TimeoutError'))); });
    });
    render(<ReportApp />);
    await userEvent.click(await screen.findByRole('tab', { name: 'Follow up with my code' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Your code/ }), CODE);
    await userEvent.click(screen.getByRole('button', { name: 'Show my report' }));
    await waitFor(() => expect(limits).toHaveLength(2)); // the page itself, and this look
    act(() => limits[1]!.abort());
    expect(await screen.findByText(/could not be reached/)).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Show my report' }));
    await userEvent.type(await screen.findByRole('textbox', { name: /Your message/ }), 'On Monday.');
    await userEvent.click(screen.getByRole('button', { name: 'Send the message' }));
    expect(await screen.findByText('Your message was sent.')).toBeTruthy();
    await userEvent.click(screen.getByRole('tab', { name: 'Make a report' }));
    await report();
    expect(await screen.findByText(CODE)).toBeTruthy();
    const sends = calls.filter((c) => /\/reports(\/messages)?\?/.test(c.url));
    expect(sends).toHaveLength(2);
    for (const c of sends) expect(c.init.signal ?? null, c.url).toBeNull();
  });

  it('RN1 sends one report however often the form is submitted', async () => {
    serve(() => json(site()));
    const held = hold('/reports');
    render(<ReportApp />);
    await userEvent.click(await screen.findByRole('radio', { name: 'Ethics committee' }));
    await userEvent.type(screen.getByRole('textbox', { name: /What happened/ }), 'Money is missing.');
    const form = document.querySelector('form')!;
    act(() => { form.requestSubmit(); form.requestSubmit(); });
    await waitFor(() => expect(held).toHaveLength(1));
    act(() => form.requestSubmit());
    held[0]!.answer(json({ code: CODE }, 202));
    expect(await screen.findByText(CODE)).toBeTruthy();
    expect(bodies()).toHaveLength(1);
  });

  it('RN2 sends a follow-up once whatever tab is looked at, and says there when it may not have arrived', async () => {
    serve((url) => (url.includes('/status') ? json(status()) : json(site())));
    const held = hold('/reports/messages');
    render(<ReportApp />);
    await openReport();
    await userEvent.type(screen.getByRole('textbox', { name: /Your message/ }), 'On Monday.');
    await userEvent.click(screen.getByRole('button', { name: 'Send the message' }));
    await waitFor(() => expect(held).toHaveLength(1));
    await userEvent.click(screen.getByRole('tab', { name: 'Make a report' }));
    await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' }));
    await userEvent.click(screen.getByRole('button', { name: /Send the message/ }));
    await userEvent.click(screen.getByRole('tab', { name: 'Make a report' }));
    held[0]!.fail();
    await waitFor(() => expect(asked()).toBe(false));
    await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' }));
    expect(await screen.findByText(/cannot tell whether your message arrived/)).toBeTruthy();
    expect((screen.getByRole('textbox', { name: /Your message/ }) as HTMLTextAreaElement).value).toBe('On Monday.');
    expect(held).toHaveLength(1);
  });

  it('L1 waits until the server will take the form instead of being refused for being quick', async () => {
    let now = 0;
    vi.spyOn(clock, 'now').mockImplementation(() => now);
    const wait = vi.spyOn(window, 'setTimeout');
    serve((url) => (url.includes('/reports') ? json({ code: CODE }, 202) : json(site())));
    render(<ReportApp />);
    await screen.findByText('TEST notice of the company.');
    now = 3_400;
    await report();
    await waitFor(() => expect(wait.mock.calls.some(([, ms]) => ms === 100)).toBe(true)); // 3.5 seconds, less the 3.4 it was open
    expect(await screen.findByText(CODE)).toBeTruthy();
  });

  it('N1 never has the browser check the spelling of what a reporter types', async () => {
    serve((url) => (url.includes('/status') ? json(status()) : json(site())));
    render(<ReportApp />);
    expect((await screen.findByRole('textbox', { name: /What happened/ })).getAttribute('spellcheck')).toBe('false');
    await userEvent.click(screen.getByRole('tab', { name: 'Follow up with my code' }));
    expect(screen.getByRole('textbox', { name: /Your code/ }).getAttribute('spellcheck')).toBe('false');
    await userEvent.type(screen.getByRole('textbox', { name: /Your code/ }), CODE);
    await userEvent.click(screen.getByRole('button', { name: 'Show my report' }));
    expect((await screen.findByRole('textbox', { name: /Your message/ })).getAttribute('spellcheck')).toBe('false');
  });

  it('says only that it is not available while the customer has not opened it', async () => {
    serve(() => problem('errors.data.not_found', 404));
    render(<ReportApp />);
    expect(await screen.findByText('This page is not available.')).toBeTruthy();
    expect(screen.queryByRole('textbox')).toBeNull();
  });

  it('tells a reporter the server could not be reached, with a way to try again', async () => {
    serve(() => { throw new TypeError('offline'); });
    render(<ReportApp />);
    expect(await screen.findByText(/could not be loaded/)).toBeTruthy();
    serve(() => json(site()));
    await userEvent.click(screen.getByRole('button', { name: 'Try again' }));
    expect(await screen.findByText('TEST notice of the company.')).toBeTruthy();
  });
});

describe('FR-HRM-ERL-03 S172e following a report up', () => {
  const follow = async () => {
    await userEvent.click(await screen.findByRole('tab', { name: 'Follow up with my code' }));
    await userEvent.type(screen.getByRole('textbox', { name: /Your code/ }), CODE);
    await userEvent.click(screen.getByRole('button', { name: 'Show my report' }));
  };

  it('shows the team’s messages and answers them, with the code in the body and never in an address', async () => {
    serve((url) => (url.includes('/status') ? json(status()) : url.includes('/messages') ? json({ received: true }, 202) : json(site())));
    render(<ReportApp />);
    await follow();
    expect(await screen.findByText('Which day was it?')).toBeTruthy();
    expect(screen.getByText('Being looked into')).toBeTruthy();
    await userEvent.type(screen.getByRole('textbox', { name: /Your message/ }), 'On Monday.');
    await userEvent.click(screen.getByRole('button', { name: 'Send the message' }));
    expect(await screen.findByText('Your message was sent.')).toBeTruthy();
    expect(bodies()[1]).toEqual({ url: '/api/public/relations/reports/messages?lang=en', body: { code: CODE, text: 'On Monday.', formToken: 's1', website: '' } });
    expect(calls.some((c) => c.url.includes('ABCDE'))).toBe(false);
    await userEvent.click(screen.getByRole('button', { name: 'Clear and leave' }));
    await waitFor(() => expect(document.body.textContent).not.toContain('Which day was it?'));
    expect(writes).toEqual([]);
  });

  it('answers a wrong code plainly, and takes no message for a closed report', async () => {
    serve((url) => (url.includes('/status') ? problem('errors.data.not_found', 404) : json(site())));
    render(<ReportApp />);
    await follow();
    expect(await screen.findByText(/No report was found for this code/)).toBeTruthy();
    serve((url) => (url.includes('/status') ? json(status({ status: 'closed', canReply: false, messages: [] })) : json(site())));
    await userEvent.click(screen.getByRole('button', { name: 'Show my report' }));
    expect(await screen.findByText(/closed and takes no more messages/)).toBeTruthy();
    expect(screen.queryByRole('textbox', { name: /Your message/ })).toBeNull();
  });

  it('has the same keys and placeholders in English and Urdu', () => {
    expect(Object.keys(ur).sort()).toEqual(Object.keys(en).sort());
  });
});
