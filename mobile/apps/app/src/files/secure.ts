// The secure-window flag with a count (slice S1.68c; MSEC-10, R-1117): every screen that needs "no screenshots, blank in the task switcher" asks for it and gives it back, and the flag
// goes off only when the last one has. Sensitive documents ask here; the payroll screens of S1.68d use the same call.
import { setSecureWindow } from '../../modules/erp-security/src';

let holders = 0;
/** The session's own wish: the app hides everything from sign-in to sign-out, so the last screen to give the flag back must not switch it off for the rest (S1.81e, R-2274). */
let always = false;

export function secureSession(on: boolean): Promise<boolean> {
  always = on;
  return setSecureWindow(on || holders > 0);
}

/** Turns the flag on for one holder; returns the function that gives it back (safe to call twice). */
export function holdSecureWindow(): () => void {
  holders += 1;
  if (holders === 1) void setSecureWindow(true);
  let released = false;
  return () => {
    if (released) return;
    released = true;
    holders -= 1;
    if (holders === 0) void setSecureWindow(always);
  };
}

/** For tests: how many screens hold the flag now. */
export function secureHolders(): number {
  return holders;
}
