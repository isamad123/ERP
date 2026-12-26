// The connector manager (S1.74d2, FR-ADM-INT-03): groups with and without a connector, no secret on the page, the check and its log, and who may ask for one.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import ConnectorsScreen from './connectors';
import { json, shell, show } from './access-test-support';

const event = (outcome: string, errorKey: string | null = null) => ({ code: 'sftp', connectorId: 's1', at: '2026-12-25T10:00:00Z', outcome, errorKey, requestedByName: 'Sana' });
const GROUPS = [
  { code: 'banks', nameKey: 'connectors.group.banks', connectors: [] },
  { code: 'biometric_devices', nameKey: 'connectors.group.biometric_devices', connectors: [{ code: 'biometric_device', nameKey: 'connectors.biometric_device.name', setBy: 'screen', managePath: '/attendance/devices', canCheck: true, fields: [], instances: [] }] },
  { code: 'file_exchange', nameKey: 'connectors.group.file_exchange', connectors: [{ code: 'sftp', nameKey: 'connectors.sftp.name', setBy: 'operator', managePath: null, canCheck: true,
    fields: [{ name: 'host', labelKey: 'connectors.field.host', type: 'text', required: true }, { name: 'credential', labelKey: 'connectors.field.credential', type: 'secret', required: true }],
    instances: [{ id: 's1', name: 'Bank server', status: 'active', values: { host: 'sftp.bank.example' }, secretStored: true, lastRunAt: null, lastCheck: event('failed', 'errors.connector.unreachable') }] }] },
];

function serve(answer: () => Response = () => json({}, 202)) {
  const sent: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if ((init?.method ?? 'GET') !== 'GET') { sent.push(url); return answer(); }
    return json(url.includes('/events') ? [event('ok'), event('failed', 'errors.connector.unreachable')] : GROUPS);
  }));
  return sent;
}
const open = (permissions: string[]) => show('/admin/connectors', '/admin/connectors', <ConnectorsScreen />, shell(permissions));

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-ADM-INT-03 the connector manager', () => {
  it('lists every group, says when the product ships nothing for it, and shows only whether a secret is stored', async () => {
    serve();
    open(['itg.connectors.read']);
    const banks = await screen.findByRole('region', { name: 'Banks' });
    expect(within(banks).getByText('The product ships no connector of this kind yet.')).toBeTruthy();
    expect(screen.getByRole('link', { name: 'Set up on its own page' }).getAttribute('href')).toBe('/attendance/devices');
    const server = screen.getByRole('region', { name: 'Bank server' });
    expect(within(server).getByText('sftp.bank.example')).toBeTruthy();
    expect(within(server).getByText('Stored')).toBeTruthy();
    expect(within(server).getByText(/did not answer or refused the sign-in/)).toBeTruthy();
    expect(within(server).queryByRole('button', { name: /^Check Bank server/ })).toBeNull(); // reading is not checking
  });

  it('asks for a check of this server, opens the log, and says when one is under way', async () => {
    let answer = json({}, 202);
    const sent = serve(() => answer);
    open(['itg.connectors.read', 'itg.connectors.check']);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Check Bank server now' }));
    await waitFor(() => expect(sent).toEqual(['/api/itg/connector-catalogue/sftp/check?connectorId=s1']));
    answer = json({ title: 'errors.connector.check_waiting' }, 409);
    await user.click(screen.getByRole('button', { name: 'Check Bank server now' }));
    expect(await screen.findByText('A check of this connector is already under way.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Checks of Bank server' }));
    expect(within(await screen.findByRole('dialog')).getAllByRole('listitem')).toHaveLength(2);
  });
});
