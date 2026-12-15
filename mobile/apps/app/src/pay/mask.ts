// When the pay screens hide amounts (slice S1.68d; FR-HRM-MOB-81, MSEC-10; R-1215). Pure, so it is tested without a phone: amounts hide whenever the app leaves the foreground, and after the
// company's idle seconds without a touch when it set them (`hrm.mobile.payroll_idle_mask_seconds`, 0 = not set). A tap shows them again; nothing else does.

export class AmountMask {
  private hidden = false;
  private lastTouch: number;

  constructor(private idleSeconds: number, now: number) {
    this.lastTouch = now;
  }

  get masked(): boolean {
    return this.hidden;
  }

  /** The company's value from the summary (it can arrive after the screen opened). */
  setIdleSeconds(seconds: number): void {
    this.idleSeconds = Math.max(0, seconds);
  }

  /** A touch on the screen: the idle time starts again (the amounts stay as they are). */
  touch(now: number): void {
    this.lastTouch = now;
  }

  /** The person asked to see the amounts again. */
  show(now: number): void {
    this.hidden = false;
    this.lastTouch = now;
  }

  /** The app went to the background (or the phone locked): amounts hide at once. */
  background(): void {
    this.hidden = true;
  }

  /** A clock tick: hides the amounts once the idle seconds passed without a touch. Returns whether this tick hid them. */
  tick(now: number): boolean {
    if (this.hidden || this.idleSeconds <= 0) return false;
    if (now - this.lastTouch >= this.idleSeconds * 1000) {
      this.hidden = true;
      return true;
    }
    return false;
  }
}
