// The page of a locked licence (S1.74d3, review H2; FR-KRN-TEN-09): who may make the copy of all data gets there from here, for a locked system shows no menu.
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router';
import { I18nRoot } from '@erp/i18n';
import { LockedPage } from './errors';

const open = (canCopy: boolean) => render(<MemoryRouter><I18nRoot locale="en"><LockedPage canReadLicence={false} canExport={false} canCopy={canCopy} /></I18nRoot></MemoryRouter>);
afterEach(cleanup);

describe('FR-KRN-TEN-09 the way out of a locked licence', () => {
  it('leads to the copy of all company data only for who may make one', () => {
    open(true);
    expect(screen.getByRole('link', { name: 'Copy of all company data' }).getAttribute('href')).toBe('/admin/portable-export');
    cleanup();
    open(false);
    expect(screen.queryByRole('link')).toBeNull();
  });
});
