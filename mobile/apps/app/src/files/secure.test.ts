// The secure-window flag (S1.68c; MSEC-10, MSEC-14; review S1.76b L4): the session's hold and the screens' holds are one count.
const mockCalls: boolean[] = [];
jest.mock('../../modules/erp-security/src', () => ({ setSecureWindow: async (on: boolean) => { mockCalls.push(on); return true; } }));

import { holdSecureWindow, secureForSession } from './secure';

describe('the secure window', () => {
  beforeEach(() => { mockCalls.length = 0; });

  it('MSEC-14: closing a pay, benefits, grievance or document screen leaves the protection of the signed-in session on', async () => {
    expect(await secureForSession(true)).toBe(true);
    const pay = holdSecureWindow();
    const letter = holdSecureWindow();
    pay();
    pay(); // giving it back twice counts once
    letter();
    expect(mockCalls).toEqual([true]); // on once, and never off while the session lasts
    await secureForSession(false);
    expect(mockCalls).toEqual([true, false]);
  });

  it('MSEC-10: a sensitive screen holds it also without a session, until the last one closes', () => {
    const one = holdSecureWindow();
    const two = holdSecureWindow();
    one();
    expect(mockCalls).toEqual([true]);
    two();
    expect(mockCalls).toEqual([true, false]);
  });
});
