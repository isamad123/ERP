// Leave restrictions (S1.73b; FR-HRM-LVE-09; CR-230, D26): a last day before the first day is said in words, with nothing sent.
import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import LeaveRestrictionsScreen from './leave-restrictions';
import { COMPANY, json, sent, serve, shell, show } from './leave-test-kit';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

it('FR-HRM-LVE-09 CR-230 a restriction that ends before it begins is refused by name of the dates before anything is sent', async () => {
  const row = { id: 'x1', companyId: COMPANY, code: 'STOCK', nameI18n: { en: 'Stock taking' }, kind: 'blackout', fromDate: '2026-12-10', toDate: '2026-12-05', appliesRule: { conditions: [] }, leaveTypes: [], maxPeople: null, reason: 'Stock taking', isActive: true, rowVersion: 1 };
  serve(() => json({ items: [row] }));
  show(<LeaveRestrictionsScreen />, shell(['hrm.leave_restrictions.read', 'hrm.leave_restrictions.update']));
  await userEvent.click(await screen.findByRole('button', { name: /^(Change|Edit).*STOCK/ }));
  await userEvent.click(await screen.findByRole('button', { name: 'Save' }));
  expect(await screen.findByText('The end date is before the start date.')).toBeTruthy();
  expect(sent.some((c) => c.method !== 'GET')).toBe(false);
});
