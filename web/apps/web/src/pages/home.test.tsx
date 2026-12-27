// The home page with a role's set-up (slice S1.91; FR-HRM-SSP-06, -11): tiles in the set-up's order with hidden ones left out, the welcome text as
// text, quick links only to pages the person may open, and the plain home without a set-up.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { I18nRoot } from '@erp/i18n';
import { json, shell } from '../modules/admin/access-test-support';
import { ShellValueProvider } from '../shell/context';
import { arrange } from './home-arrange';
import { HomePage } from './home';

const PERSON = ['wf.workflow_tasks.read', 'ntf.in_app_items.read'];

function serve(layout: unknown) {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const path = url.split('?')[0];
    if (path === '/api/kernel/home') return json({ layout });
    if (path === '/api/wf/inbox/counts') return json({ total: 2, changeApprovals: 0 });
    if (path === '/api/ntf/centre/unread-count') return json({ unread: 3 });
    if (path === '/api/kernel/menu') {
      return json({ screens: [
        { id: 'approvals', path: '/approvals/*', labelKey: 'nav.approvals', icon: 'ClipboardCheck', group: 'approvals', permission: 'wf.workflow_tasks.read' },
        { id: 'users', path: '/admin/users/*', labelKey: 'nav.users', icon: 'Users', group: 'administration', permission: 'iam.users.read' },
      ] });
    }
    return json({ unread: 3 });
  }));
}

function show(permissions = PERSON) {
  render(
    <MemoryRouter>
      <I18nRoot locale="en">
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <ShellValueProvider value={shell(permissions)}><HomePage /></ShellValueProvider>
        </QueryClientProvider>
      </I18nRoot>
    </MemoryRouter>,
  );
}

const headings = () => screen.getAllByRole('heading', { level: 2 }).map((h) => h.textContent);

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('S1.91 home page set-up', () => {
  it('FR-HRM-SSP-06: without a set-up the home is the plain one', async () => {
    serve(null);
    show();
    await waitFor(() => expect(headings()).toHaveLength(2));
    expect(headings()[0]).toMatch(/approv/i);
    expect(screen.queryByRole('navigation', { name: 'Quick links' })).toBeNull();
  });

  it('FR-HRM-SSP-11: orders and hides tiles, shows the welcome as text and links only to pages the person may open', async () => {
    serve({
      role: { id: 'r1', code: 'r', name: { en: 'R' } }, links: ['users', 'approvals', 'gone'],
      tiles: [{ id: 'unread', shown: true }, { id: 'approvals', shown: false }],
      welcome: { en: '<b>Hello</b> team', ur: 'سلام' },
    });
    show();
    expect(await screen.findByText('<b>Hello</b> team')).toBeTruthy();
    await waitFor(() => expect(headings()).toHaveLength(1));
    expect(headings()[0]).toMatch(/unread|notification/i);
    const links = await screen.findByRole('navigation', { name: 'Quick links' });
    expect([...links.querySelectorAll('a')].map((a) => a.getAttribute('href'))).toEqual(['/approvals']);
  });

  it('FR-HRM-SSP-11: with the waiting tiles hidden it does not say that nothing is waiting', async () => {
    serve({ role: { id: 'r1', code: 'r', name: { en: 'R' } }, links: [], tiles: [{ id: 'approvals', shown: false }, { id: 'unread', shown: false }], welcome: { en: 'Hi', ur: 'سلام' } });
    show();
    expect(await screen.findByText('Hi')).toBeTruthy();
    expect(screen.queryByText('Nothing is waiting for you.')).toBeNull();
  });

  it('FR-HRM-SSP-06: a tile the set-up does not name follows the named ones', () => {
    const items = [{ id: 'a' }, { id: 'b' }, { id: 'new' }];
    expect(arrange(items, [{ id: 'b', shown: true }, { id: 'a', shown: true }]).map((x) => x.id)).toEqual(['b', 'a', 'new']);
    expect(arrange(items, [{ id: 'a', shown: false }]).map((x) => x.id)).toEqual(['b', 'new']);
    expect(arrange(items, undefined).map((x) => x.id)).toEqual(['a', 'b', 'new']);
  });
});
