// The administrator's home page set-up (slice S1.91; FR-HRM-SSP-06, -11): the order of roles, the editor's save body, removal, and the states.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { json, shell, show } from './access-test-support';
import HomeSetupScreen, { mergedTiles } from './home-setup';

const ADMIN = ['cfg.home_layouts.read', 'cfg.home_layouts.update'];
const roles = [{ id: 'r1', code: 'staff', name: { en: 'Staff' } }, { id: 'r2', code: 'boss', name: { en: 'Manager' } }];
const layout = (roleId: string, position: number) => ({ roleId, position, tiles: [], cards: [], links: [], welcome: null, language: null, rowVersion: 1 });

interface Sent { method: string; url: string; body: unknown }

function serve(sent: Sent[], layouts = [layout('r1', 1), layout('r2', 2)], status = 200, mayChange = true) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const path = url.split('?')[0] ?? url;
    const method = init?.method ?? 'GET';
    if (path === '/api/kernel/menu') return json({ screens: [{ id: 'approvals', path: '/approvals/*', labelKey: 'nav.approvals', icon: 'ClipboardCheck', group: 'approvals' }] });
    if (method !== 'GET') sent.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : null });
    return status === 200 ? json({ layouts, roles, mayChange }) : json({ title: 'errors.access.forbidden' }, status);
  }));
}

const open = (permissions = ADMIN) => show('/settings/home', '/settings/home', <HomeSetupScreen />, shell(permissions));

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('S1.91 home page set-up screen', () => {
  it('FR-HRM-SSP-11: moves a role up and removes a set-up', async () => {
    const sent: Sent[] = [];
    serve(sent);
    open();
    await userEvent.click(await screen.findByRole('button', { name: 'Move Manager up' }));
    await waitFor(() => expect(sent[0]).toEqual({ method: 'PUT', url: '/api/cfg/home-setup/order', body: { roles: [{ roleId: 'r2', rowVersion: 1 }, { roleId: 'r1', rowVersion: 1 }] } }));
    await userEvent.click(screen.getAllByRole('button', { name: 'Remove' })[0]!);
    await userEvent.click(within(await screen.findByRole('alertdialog')).getByRole('button', { name: 'Remove' }));
    await waitFor(() => expect(sent[1]?.url).toBe('/api/cfg/home-setup/r1?rowVersion=1'));
  });

  it('FR-HRM-SSP-06: saves the welcome text, the hidden tile and the row version', async () => {
    const sent: Sent[] = [];
    serve(sent);
    open();
    await userEvent.click((await screen.findAllByRole('button', { name: 'Change' }))[0]!);
    const dialog = await screen.findByRole('dialog');
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Welcome text (English)' }), 'Hi');
    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Welcome text (Urdu)' }), 'سلام');
    await userEvent.click(within(dialog).getByRole('checkbox', { name: 'Unread notifications' }));
    await userEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(sent).toHaveLength(1));
    const body = sent[0]!.body as { welcome: unknown; rowVersion: number; tiles: { id: string; shown: boolean }[]; cards: string[] };
    expect(body.welcome).toEqual({ en: 'Hi', ur: 'سلام' });
    expect(body.rowVersion).toBe(1);
    expect(body.tiles.find((t) => t.id === 'unread')?.shown).toBe(false);
    expect(body.cards).toEqual([]); // the app's own order is not stored
  });

  it('offers no change without the permission, and says when it may not be read', async () => {
    serve([]);
    open(['cfg.home_layouts.read']);
    expect(await screen.findByText('Manager')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
    cleanup();
    serve([], [], 403);
    open();
    expect(await screen.findByText('You are not allowed to see the home page set-up.')).toBeTruthy();
  });

  it('FR-HRM-SSP-06: without the right for all companies it says why nothing can be changed', async () => {
    serve([], undefined, 200, false);
    open();
    expect(await screen.findByText(/all companies/)).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Change' })).toBeNull();
  });

  it('FR-HRM-SSP-06: keeps a saved tile the web does not know and adds new ones at the end', () => {
    expect(mergedTiles([{ id: 'x', shown: false }], ['approvals', 'x']).map((t) => t.id)).toEqual(['x', 'approvals']);
  });
});
