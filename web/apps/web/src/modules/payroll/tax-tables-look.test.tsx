// What a table version asks to be looked at (gap part G24, R-3857, R-3858), fed with the real answers of the server that TableCorrectionTests compares (R-3441).
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { serverTextsReady } from '@erp/i18n';
import CALCULATED from '../../../../../../tests/WebAnswers/tax-table-calculated.json';
import TABLES from '../../../../../../tests/WebAnswers/tax-tables.json';
import WARNED from '../../../../../../tests/WebAnswers/tax-table-warnings.json';
import { json, posts, serve, shell, show } from '../hrm/leave-test-kit';
import TaxScreen from './tax';

beforeAll(async () => { await serverTextsReady; });
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-HRM-PAY-17 FR-HRM-PAY-21 a table that looks unusual', () => {
  const newer = TABLES.items[1]!;
  const open = async (answers: (() => Response)[]) => {
    serve((m, u) => (m === 'POST' ? (answers.shift() ?? (() => json({ status: 'pending', requestId: 'req-1' }, 202)))() : u.includes('/api/hrm/pay/tax/tables') ? json(TABLES) : json({})));
    show(<TaxScreen />, shell(['hrm.statutory_tables.read', 'hrm.statutory_tables.create']));
    const table = await screen.findByRole('table', { name: `Versions of ${newer.code}` });
    await userEvent.click(within(table).getByRole('button', { name: /^Correct / }));
    const dialog = await screen.findByRole('dialog', { name: /^Correct / });
    await userEvent.type(within(dialog).getByRole('textbox', { name: /Reason/ }), 'Typed wrong');
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    return dialog;
  };

  it('G24 FR-HRM-PAY-17 names what to look at, sends it only after "Save anyway", and asks again once a row was changed', async () => {
    const dialog = await open([() => json(WARNED, 409), () => json(WARNED, 409)]);
    expect((await within(dialog).findByText(/no row for the amounts/)).textContent).toContain('600000 – 700000');
    expect(within(dialog).getByText(/rate above 100% in row/).textContent).toContain('500%');
    expect(posts()[0]?.body).not.toHaveProperty('acceptWarnings');

    await userEvent.type(within(dialog).getByRole('textbox', { name: 'Rate, row 2' }), '1');
    expect(within(dialog).queryByText(/no row for the amounts/)).toBeNull();
    await userEvent.click(within(dialog).getByRole('button', { name: 'Send for approval' }));
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]?.body).not.toHaveProperty('acceptWarnings');

    await userEvent.click(await within(dialog).findByRole('button', { name: 'Save anyway' }));
    await waitFor(() => expect(posts()).toHaveLength(3));
    expect(posts()[2]?.body).toMatchObject({ acceptWarnings: true, reason: 'Typed wrong' });
    expect(await screen.findByText(/request req-1/)).toBeTruthy();
  });

  it('G24 FR-HRM-PAY-21 a month that is calculated already: says why and the first day that is possible', async () => {
    const dialog = await open([() => json(CALCULATED, 409)]);
    const said = await within(dialog).findByText(/already been calculated for a month this version would reach/);
    expect(said.textContent).toMatch(/The first possible day is .*\d{4}/);
    expect(within(dialog).queryByRole('button', { name: 'Save anyway' })).toBeNull();
  });
});
