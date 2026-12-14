// The one implementation of the injected clock in the app (slice S1.65b). Every rule takes a `Clock`; only this file reads the phone's time.
import type { Clock } from '@erp/mobile-api-client';

// eslint-disable-next-line no-restricted-syntax -- the injected clock's implementation is the one place that reads the system time
export const systemClock: Clock = { now: () => new Date() };
