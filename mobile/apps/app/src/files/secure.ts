// The secure-window flag with a count (slice S1.68c; MSEC-10, R-1117): every screen that needs "no screenshots, blank in the task switcher" asks for it and gives it back, and the flag
// goes off only when the last one has. Sensitive documents ask here; the payroll screens of S1.68d use the same call.
import { setSecureWindow } from '../../modules/erp-security/src';

let holders = 0;
let session = false;
let on = false;

function apply(): void {
  const wanted = session || holders > 0;
  if (wanted === on) return;
  on = wanted;
  void setSecureWindow(wanted);
}

/** The session's own hold (MSEC-14): on while the app shows company data or its lock screen. A sensitive screen that closes never takes it away (review S1.76b L4: it did). */
export function secureForSession(wanted: boolean): Promise<boolean> {
  session = wanted;
  on = session || holders > 0;
  return setSecureWindow(on); // told every time, as before: a window the system made anew has no flag
}

/** Turns the flag on for one holder; returns the function that gives it back (safe to call twice). */
export function holdSecureWindow(): () => void {
  holders += 1;
  apply();
  let released = false;
  return () => {
    if (released) return;
    released = true;
    holders -= 1;
    apply();
  };
}

/** For tests: how many screens hold the flag now. */
export function secureHolders(): number {
  return holders;
}
