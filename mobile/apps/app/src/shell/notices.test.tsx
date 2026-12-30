// Part G12 (B79, B80; FR-HRM-NTF-09, FR-HRM-NTF-04, FR-HRM-NTF-07): the page of notices on the phone and the alert choices. The server is a fake transport; the real one is in the contract test.
import { act, fireEvent, render, screen } from '@testing-library/react-native';
import { ApiClient, fetchPushChoices } from '@erp/mobile-api-client';
import type { ClientEnvironment, HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { NoticesScreen } from './notices';
import { parseDeepLink, openLink, ScreenRegistry } from './navigation';
import { LookProvider } from './ui';

const encoder = new TextEncoder();
const json = (status: number, body: unknown): HttpResponse => ({ status, headers: {}, body: encoder.encode(JSON.stringify(body)) });
const notice = (id: string, extra: Record<string, unknown> = {}) => ({ id, title: `Title ${id}`, body: `Body ${id}`, link: '/me/payslips', createdAt: '2026-12-26T06:00:00Z', readAt: null, ...extra });

function rig(pages: Record<string, unknown>[][], offline = { on: false }) {
  const sent: HttpRequest[] = [];
  const env: ClientEnvironment = {
    transport: async (request) => {
      if (offline.on) throw new Error('network');
      sent.push(request);
      if (request.path.startsWith('/api/ntf/centre/preferences')) {
        return json(200, { preferences: [{ eventGroup: 'pay', channel: 'email', enabled: true, mandatory: false }, { eventGroup: 'pay', channel: 'push', enabled: false, mandatory: false }], groupNames: { pay: { en: 'Pay', ur: 'تنخواہ' } } });
      }
      if (request.method === 'GET') {
        const offset = Number(/offset=(\d+)/.exec(request.path)?.[1] ?? 0);
        const all = pages.flat();
        return json(200, { items: offset === 0 ? pages[0] : all.slice(offset), total: all.length, unread: all.filter((n) => !n.readAt).length });
      }
      return json(204, null);
    },
    clock: { now: () => new Date('2026-12-27T04:00:00Z') },
    tokens: { read: async () => ({ accessToken: 'a', refreshToken: 'r', sessionId: 's' }), write: async () => undefined, clear: async () => undefined },
    device: { installId: 'i', platform: 'android', appVersion: '1.1.0', osVersion: '14', model: 'T' },
    sha256: async () => 'x',
  };
  const api = new ApiClient(env);
  return { api, sent, of: () => api };
}

const show = async (ui: React.ReactElement) => await render(<LookProvider language="en" themeName="light" primary={null}>{ui}</LookProvider>);
const press = async (name: string) => { await act(async () => { await fireEvent.press(screen.getByRole('button', { name })); }); };

describe('the notices on the phone (part G12)', () => {
  it('FR-HRM-NTF-09 FR-HRM-NTF-07 lists, opens one, marks it read, opens its screen and shows older ones', async () => {
    const r = rig([[notice('n1')], [notice('n2', { readAt: '2026-12-26T07:00:00Z', link: null })]]);
    const opened: string[] = [];
    await show(<NoticesScreen api={r.of} open={(l) => opened.push(l)} id={null} />);
    expect(await screen.findByText('● Title n1')).toBeTruthy();
    expect(screen.queryByText('Body n1')).toBeNull();
    await press('Read');
    expect(screen.getByText('Body n1')).toBeTruthy();
    expect(r.sent.some((q) => q.method === 'POST' && q.path === '/api/ntf/centre/items/n1/read')).toBe(true);
    expect(screen.getByText('Title n1')).toBeTruthy();
    await press('Open');
    expect(opened).toEqual(['/me/payslips']);
    await press('Show older');
    expect(screen.getByText('Title n2')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Show older' })).toBeNull();
  });

  it('FR-HRM-NTF-09 marks all read, and a notice named by the link is open at once', async () => {
    const r = rig([[notice('n1'), notice('n3')]]);
    await show(<NoticesScreen api={r.of} open={() => undefined} id="n3" />);
    expect(await screen.findByText('Body n3')).toBeTruthy();
    await press('Mark all as read');
    expect(r.sent.some((q) => q.method === 'POST' && q.path === '/api/ntf/centre/items/read-all')).toBe(true);
  });

  it('FR-HRM-NTF-09 says there is no connection and tries again', async () => {
    const offline = { on: true };
    const r = rig([[notice('n1')]], offline);
    await show(<NoticesScreen api={r.of} open={() => undefined} id={null} />);
    expect(await screen.findByRole('button', { name: 'Try again' })).toBeTruthy();
    offline.on = false;
    await press('Try again');
    expect(screen.getByText('● Title n1')).toBeTruthy();
  });

  it('FR-HRM-NTF-04 reads the alert choices with the server\'s names', async () => {
    expect(await fetchPushChoices(rig([[]]).api)).toEqual([{ group: 'pay', names: { en: 'Pay', ur: 'تنخواہ' }, enabled: false, mandatory: false }]);
  });

  it('FR-HRM-NTF-07 the home card links open the page', () => {
    const registry = new ScreenRegistry();
    registry.register('home.notices', () => null);
    const link = parseDeepLink('erpmobile://home.notices/0192a000-0000-7000-8000-000000000001');
    expect(link).toEqual({ destination: 'home.notices', id: '0192a000-0000-7000-8000-000000000001' });
    expect(openLink({ features: new Set(['platform.base']), trustRequired: false, trustedFunctions: [] } as never, registry, link!).destination).toBe('home.notices');
  });
});
