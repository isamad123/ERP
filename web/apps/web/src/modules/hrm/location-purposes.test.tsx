// Purpose register of location data (slice S1.64c; FR-HRM-PRV-08, -09, GHR-11; R-977): the rows with "to be written by counsel" where no legal basis is set, the suggested
// rows added on request, a change saved with its row version and a refusal shown at its field, the sub-processors, the DPIA download in a chosen language; a reader without
// the manage right changes nothing; empty, error and denied states.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import LocationPurposesScreen from './location-purposes';
import { json, posts, problem, purpose, sent, serve, shell, show } from './location-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const MANAGE = ['hrm.location_purposes.read', 'hrm.location_purposes.manage'];

describe('Location data purposes', () => {
  it('FR_HRM_PRV_08 adds the suggested rows and says the legal basis is for counsel', async () => {
    let added = false;
    serve((method, url) => {
      if (method === 'POST' && url.endsWith('/location-purposes/suggested')) { added = true; return json({ added: 8 }, 201); }
      if (url.startsWith('/api/hrm/attendance/location-purposes/register')) {
        return json(added ? { canManage: true, missingSuggestions: 0, items: [purpose()], subProcessors: ['Map tiles Ltd'] } : { canManage: true, missingSuggestions: 8, items: [], subProcessors: [] });
      }
      return json({});
    });
    show(<LocationPurposesScreen />, shell(MANAGE), '/time/location-purposes');
    expect(await screen.findByText('The register is empty')).toBeTruthy();
    expect(screen.getByText('The legal basis is for your counsel to write')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Add 8 suggested rows' }));
    expect(await screen.findByText('8 rows added.')).toBeTruthy();
    const table = await screen.findByRole('table', { name: 'Purpose register' });
    expect(within(table).getByText('To be written by counsel')).toBeTruthy();
    expect(within(table).getByText('To review')).toBeTruthy();
    expect(screen.getByText('Map tiles Ltd')).toBeTruthy();
    expect(posts()).toHaveLength(1);
  });

  it('FR_HRM_PRV_09 saves a change with its row version and shows a refusal at its field', async () => {
    serve((method) => {
      if (method === 'PUT') return problem('errors.validation', 400, { legalBasis: ['errors.hrm.location_purpose.basis_required'] });
      return json({ canManage: true, missingSuggestions: 0, items: [purpose()], subProcessors: [] });
    });
    show(<LocationPurposesScreen />, shell(MANAGE), '/time/location-purposes');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Change punch_position' }));
    const dialog = await screen.findByRole('dialog', { name: 'Change row punch_position' });
    await user.type(within(dialog).getByRole('textbox', { name: /Kept for/ }), '6');
    await user.type(within(dialog).getByRole('textbox', { name: /Who may see it/ }), 'hr_admin, auditor');
    await user.click(within(dialog).getByRole('button', { name: /Status/ }));
    await user.click(await screen.findByRole('option', { name: 'Reviewed' }));
    await user.click(within(dialog).getByRole('button', { name: 'Save' }));
    expect(await within(dialog).findByText('A row is marked reviewed only once its legal or policy basis is written.')).toBeTruthy();
    expect(posts()[0]).toMatchObject({ method: 'PUT', url: '/api/hrm/attendance/location-purposes/pp1', body: { retentionMonths: 6, accessRoles: ['hr_admin', 'auditor'], status: 'reviewed', legalBasis: null, rowVersion: 1 } });
  });

  it('FR_HRM_PRV_09 downloads the impact assessment in Urdu', async () => {
    const created = vi.fn(() => 'blob:dpia');
    const anchor = vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => undefined);
    Object.assign(URL, { createObjectURL: created, revokeObjectURL: () => undefined });
    serve((_method, url) => (url.includes('/dpia')
      ? new Response('%PDF', { status: 200, headers: { 'Content-Type': 'application/pdf', 'Content-Disposition': 'attachment; filename="location-dpia-ur.pdf"' } })
      : json({ canManage: false, missingSuggestions: 3, items: [purpose()], subProcessors: [] })));
    show(<LocationPurposesScreen />, shell(['hrm.location_purposes.read']), '/time/location-purposes');
    await screen.findByRole('table', { name: 'Purpose register' });
    expect(screen.queryByRole('button', { name: /suggested/ })).toBeNull();
    expect(screen.queryByRole('button', { name: /Change/ })).toBeNull();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: /Language/ }));
    await user.click(await screen.findByRole('option', { name: 'Urdu' }));
    await user.click(screen.getByRole('button', { name: 'Download the assessment' }));
    await vi.waitFor(() => expect(created).toHaveBeenCalled());
    expect(anchor).toHaveBeenCalled();
    expect(sent.find((c) => c.url.includes('/dpia'))!.url).toContain('language=ur');
    anchor.mockRestore();
  });

  it('FR_HRM_PRV_08 shows the error and denied states', async () => {
    serve(() => problem('errors.data.boom', 500));
    show(<LocationPurposesScreen />, shell(MANAGE), '/time/location-purposes');
    expect(await screen.findByText('The purpose register could not be loaded')).toBeTruthy();
    cleanup();

    serve(() => json({}));
    show(<LocationPurposesScreen />, shell([]), '/time/location-purposes');
    expect(screen.getByText('You do not have access to the purpose register.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});
