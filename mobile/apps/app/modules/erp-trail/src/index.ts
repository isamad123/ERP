// The app's trail service (slice S1.81e, CR-199 Part B2): a thin, typed view of the native module. When the native part is absent (unit tests, a build without trails) nothing records and
// nothing is held.
import { requireOptionalNativeModule } from 'expo';

export interface TrailStatus {
  /** The session the phone knows, running or ended; null when it holds none. */
  session: string | null;
  open: boolean;
  /** The foreground service runs (and shows its notification). */
  running: boolean;
  /** Why nothing is listened to at the moment: `pause`, `break`, `location_off`, `battery`, `app_stopped`; null while recording. */
  quiet: string | null;
  since: number | null;
  pauses: number;
  /** Points and gaps held, not yet taken over by the app. */
  held: number;
  /** The person can see the notification. */
  visible: boolean;
  permitted: boolean;
  /** Precise location is allowed, not only the approximate one. */
  precise: boolean;
}

/** A point (`latitude` …) or a gap (`kind`, `to`) of a session; the times are the phone's clock in milliseconds. */
export interface TrailRecord {
  session: string;
  at: number;
  latitude?: number;
  longitude?: number;
  accuracyM?: number;
  mock?: boolean;
  kind?: string;
  to?: number;
}

export interface TrailBegin {
  session: string;
  intervalMs: number;
  movementM: number;
  ceilingM: number;
  maxPoints: number;
  batteryFloor: number | null;
  pauseMs: number;
  pausesPerDay: number;
  remainingMs: number;
  agoMs: number;
  channel: string;
  title: string;
  on: string;
  quiet: string;
}

export interface TrailNative {
  status(): TrailStatus;
  begin(config: TrailBegin): Promise<void>;
  rest(kind: 'pause' | 'break' | null): Promise<boolean>;
  finish(): Promise<void>;
  first(count: number): Promise<(TrailRecord | null)[]>;
  drop(count: number): Promise<void>;
  erase(): Promise<void>;
  addListener(event: 'onTrail', listener: () => void): { remove(): void };
}

export const trailNative = requireOptionalNativeModule<TrailNative>('ErpTrail');
