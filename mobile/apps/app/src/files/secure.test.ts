// The secure window with a count (S1.68c; MSEC-10) and the session's own wish under it (S1.81e, R-2274).
import { holdSecureWindow, secureHolders, secureSession } from './secure';

jest.mock('../../modules/erp-security/src', () => ({ setSecureWindow: jest.fn(async () => true) }));
// eslint-disable-next-line @typescript-eslint/no-require-imports -- the mocked module is read back to see the flag
const { setSecureWindow } = require('../../modules/erp-security/src') as { setSecureWindow: jest.Mock };
const flag = () => setSecureWindow.mock.calls.at(-1)?.[0] as boolean;

it('R-2274, FR-HRM-MSEC-10: a screen that gives the flag back does not switch it off for the rest of a signed-in app; after the session it goes', async () => {
  await secureSession(true);
  const [pay, trail] = [holdSecureWindow(), holdSecureWindow()];
  pay();
  trail();
  trail();
  expect([secureHolders(), flag()]).toEqual([0, true]);
  const open = holdSecureWindow();
  await secureSession(false); // signed out while the screen is still there
  expect(flag()).toBe(true);
  open();
  expect(flag()).toBe(false);
});
