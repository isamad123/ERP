// The installation's own part of the licence page (S1.74d3; FR-KRN-ENT-08, FR-ADM-PLT-12): a new licence file on premises, a refusal in plain words, and nothing of it where the provider hosts.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import LicenceScreen from './licence';
import { json, shell, show } from './access-test-support';

const LICENCE = { edition: 'business', version: 3, deployment: 'on_prem', modules: ['hrm'], features: [], packs: [], addons: [], limits: [], effectiveFrom: '2026-01-01', expiresAt: '2026-12-31', maintenanceExpiresAt: null, supportTier: null, state: 'read_only', nextState: null, nextStateOn: null, scheduledFrom: null, onPremises: true };
const uploads: FormData[] = [];
function serve(deployment: string, answer: () => Response) {
  uploads.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (init?.method === 'POST') { uploads.push(init.body as FormData); return answer(); }
    return json(url.includes('usage') ? [] : { ...LICENCE, deployment, onPremises: deployment !== 'saas' });
  }));
}
const open = (permissions = ['cfg.licence.read', 'cfg.licence.upload', 'cfg.diagnostics.export'], writable = false) => show('/', '/', <LicenceScreen />, shell(permissions, writable));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-KRN-ENT-08 a new licence file', () => {
  it('is sent as it is, also under a read-only licence, and the new version is named', async () => {
    serve('on_prem', () => json({ version: 4, status: 'active', effectiveFrom: '2026-12-26', modulesInstalled: ['payroll'] }));
    open();
    const user = userEvent.setup();
    const file = new File(['signed'], 'licence.json');
    await user.upload(await screen.findByLabelText('Licence file from your provider'), file);
    await user.click(screen.getByRole('button', { name: 'Use this licence' }));
    expect(await screen.findByText(/Licence version 4 is in place/)).toBeTruthy();
    expect((uploads[0]!.get('file') as File).name).toBe('licence.json');
  });

  it('says why a file is refused', async () => {
    serve('on_prem', () => json({ title: 'errors.licence.upload_in_copy' }, 409));
    open();
    const user = userEvent.setup();
    await user.upload(await screen.findByLabelText('Licence file from your provider'), new File(['x'], 'l.json'));
    await user.click(screen.getByRole('button', { name: 'Use this licence' }));
    expect((await screen.findByText(/copy/i, { selector: '.erp-banner *' })).textContent).not.toContain('errors.');
  });

  it('M2: shows the server\'s details of a refused file, and L1: says when a licence for later starts', async () => {
    serve('on_prem', () => json({ title: 'errors.licence.upload_refused', detail: "The entitlement is issued to 'other', not to 'acme'." }, 400));
    open();
    const user = userEvent.setup();
    await user.upload(await screen.findByLabelText('Licence file from your provider'), new File(['x'], 'l.json'));
    await user.click(screen.getByRole('button', { name: 'Use this licence' }));
    expect((await screen.findByText(/issued to 'other'/)).getAttribute('dir')).toBe('ltr');
    cleanup();
    serve('on_prem', () => json({ version: 5, status: 'scheduled', effectiveFrom: '2027-02-01', modulesInstalled: [] }));
    open();
    await user.upload(await screen.findByLabelText('Licence file from your provider'), new File(['x'], 'l.json'));
    await user.click(screen.getByRole('button', { name: 'Use this licence' }));
    expect(await screen.findByText(/Licence version 5 is stored and starts on/)).toBeTruthy();
  });

  it('M1: is offered on premises also when no licence can be read', async () => {
    serve('-', () => json({}));
    open();
    expect(await screen.findByLabelText('Licence file from your provider')).toBeTruthy();
  });

  it('is offered on premises only, and the diagnostic file only to whoever may export it', async () => {
    serve('saas', () => json({}));
    open();
    expect(await screen.findByText(/contact your provider/)).toBeTruthy();
    expect(screen.queryByLabelText('Licence file from your provider')).toBeNull();
    cleanup();
    serve('on_prem', () => json({}));
    open(['cfg.licence.read', 'cfg.licence.upload']);
    await screen.findByLabelText('Licence file from your provider');
    expect(screen.queryByRole('button', { name: 'Download the diagnostic file' })).toBeNull();
  });
});
