// Location notices (slice S1.64c on S1.64b; FR-HRM-ATT-43, PRV-06): the versions with their state and acknowledgements in both languages; a draft in English and Urdu;
// publishing after a confirmation that everyone is asked again; a refusal in the server's words; a reader cannot draft or publish; empty and denied states.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import LocationNoticesScreen from './location-notices';
import { COMPANY, json, notice, posts, problem, sent, serve, shell, show } from './location-test-kit';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const MANAGE = ['hrm.location_notices.read', 'hrm.location_notices.manage'];

describe('Location notices', () => {
  it('FR_HRM_ATT_43 drafts a version in English and Urdu', async () => {
    serve((method) => (method === 'POST' ? json({ companyId: COMPANY, versionNo: 2, status: 'draft' }, 201) : json({ companyId: COMPANY, versions: [notice()] })));
    show(<LocationNoticesScreen />, shell(MANAGE), '/time/location-notices');
    expect(await screen.findByText('How we use your location')).toBeTruthy();
    expect(screen.getByText('12 acknowledgements')).toBeTruthy();
    expect(screen.getByText('In force')).toBeTruthy();
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'New version' }));
    const dialog = await screen.findByRole('dialog', { name: 'New version' });
    await user.type(within(dialog).getByRole('textbox', { name: /Title in English/ }), 'Location at punches');
    await user.type(within(dialog).getByRole('textbox', { name: /Text in English/ }), 'We check your position at each phone punch.');
    await user.type(within(dialog).getByRole('textbox', { name: /Title in Urdu/ }), 'پنچ پر مقام');
    await user.type(within(dialog).getByRole('textbox', { name: /Text in Urdu/ }), 'ہر پنچ پر مقام دیکھا جاتا ہے۔');
    await user.click(within(dialog).getByRole('button', { name: 'Save draft' }));
    expect(await screen.findByText('The draft was saved.')).toBeTruthy();
    expect(posts()[0]!.body).toEqual({
      companyId: COMPANY,
      texts: [{ language: 'en', title: 'Location at punches', body: 'We check your position at each phone punch.' }, { language: 'ur', title: 'پنچ پر مقام', body: 'ہر پنچ پر مقام دیکھا جاتا ہے۔' }],
    });
  });

  it('FR_HRM_PRV_06 publishes a draft after the confirmation that everyone is asked again, and shows a refusal in words', async () => {
    serve((method) => (method === 'POST' ? problem('errors.hrm.location_notice.no_draft', 409) : json({ companyId: COMPANY, versions: [notice({ versionNo: 2, status: 'draft', publishedAt: null, acknowledgements: 0 }), notice({ status: 'published' })] })));
    show(<LocationNoticesScreen />, shell(MANAGE), '/time/location-notices');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: 'Publish' }));
    const dialog = await screen.findByRole('alertdialog', { name: 'Publish version 2?' });
    expect(within(dialog).getByText(/will be asked to read and acknowledge this notice again/)).toBeTruthy();
    await user.click(within(dialog).getByRole('button', { name: 'Publish' }));
    expect(await within(dialog).findByText('There is no draft notice to publish.')).toBeTruthy();
    expect(posts()[0]!.body).toEqual({ companyId: COMPANY, versionNo: 2 });
    expect(screen.queryByRole('button', { name: 'New version' })).toBeNull(); // a draft already waits
  });

  it('FR_HRM_PRV_06 CR_247 says since when the notice in force is out of date, what changed and what to do about it', async () => {
    const outdated = { since: '2027-03-09T06:00:00Z', purposeChanged: true, retentionChanged: false };
    serve(() => json({ companyId: COMPANY, outdated, versions: [notice()] }));
    show(<LocationNoticesScreen />, shell(MANAGE), '/time/location-notices');
    expect(await screen.findByText(/The published notice is out of date since/)).toBeTruthy();
    expect(screen.getByText(/The purpose register now says something else/)).toBeTruthy();
    expect(screen.queryByText(/now kept for another time/)).toBeNull();
    expect(screen.getByText(/Write a new version and publish it/)).toBeTruthy();
    cleanup();
    serve(() => json({ companyId: COMPANY, outdated: { ...outdated, purposeChanged: false, retentionChanged: true }, versions: [notice({ versionNo: 2, status: 'draft', publishedAt: null, acknowledgements: 0 }), notice()] }));
    show(<LocationNoticesScreen />, shell(MANAGE), '/time/location-notices');
    expect(await screen.findByText(/now kept for another time/)).toBeTruthy();
    expect(screen.getByText(/Check that the draft says so, then publish it/)).toBeTruthy();
    cleanup();
    serve(() => json({ companyId: COMPANY, outdated: null, versions: [notice()] }));
    show(<LocationNoticesScreen />, shell(MANAGE), '/time/location-notices');
    expect(await screen.findByText('How we use your location')).toBeTruthy();
    expect(screen.queryByText(/out of date/)).toBeNull();
  });

  it('FR_HRM_ATT_43 lets a reader only read, and shows the empty and denied states', async () => {
    serve(() => json({ companyId: COMPANY, versions: [] }));
    show(<LocationNoticesScreen />, shell(['hrm.location_notices.read']), '/time/location-notices');
    expect(await screen.findByText('No notice yet')).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'New version' })).toBeNull();
    cleanup();

    serve(() => json({}));
    show(<LocationNoticesScreen />, shell([]), '/time/location-notices');
    expect(screen.getByText('You do not have access to the location notices.')).toBeTruthy();
    expect(sent).toHaveLength(0);
  });
});
