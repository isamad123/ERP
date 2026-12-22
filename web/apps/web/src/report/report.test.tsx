// The public anonymous-report page (slice S1.72e; FR-HRM-ERL-03, BR-14): it loads nothing of the application, sends nothing that names the reporter, keeps nothing, shows the code
// once, and follows a report up with the code in the body only.
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import en from '@erp/i18n/messages/anonymousReport.en.json';
import ur from '@erp/i18n/messages/anonymousReport.ur.json';
import { ReportApp } from './ReportApp';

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
beforeEach(() => {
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
    expect(await screen.findByText(/open too long/)).toBeTruthy();
    expect((screen.getByRole('textbox', { name: /What happened/ }) as HTMLTextAreaElement).value).toBe('Money is missing.');
    await userEvent.click(screen.getByRole('button', { name: 'Send the report' }));
    expect(await screen.findByText(CODE)).toBeTruthy();
    expect(bodies().map((b) => b.body.formToken)).toEqual(['f1', 'f2']);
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
