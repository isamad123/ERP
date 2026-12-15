// What the app needs of the phone to pick or take a file (slice S1.68c Build items 15 and 16; FR-HRM-MOB-63, -71, -72, OFF-13; R-1117). The screens and controllers know only this port, so the tests
// give a fake and the app gives the system's file chooser and camera. The person chooses the file themself (no storage permission is asked), and a picture is taken only when they tap.

export interface PickedFile {
  name: string;
  contentType: string | null;
  bytes: Uint8Array;
}

export type PickResult =
  | { kind: 'file'; file: PickedFile }
  | { kind: 'cancelled' }
  /** The camera permission was refused (or the phone has no camera). */
  | { kind: 'denied' }
  /** The picture stays over the size limit at the lowest quality: the person is told it is too large, never a silent failure. */
  | { kind: 'too_large' }
  | { kind: 'failed' };

export interface FilePort {
  /** The system's file chooser for the given content types (`['application/pdf', 'image/*']`). */
  pick(types: string[], limitBytes: number): Promise<PickResult>;
  /** The camera. */
  capture(limitBytes: number): Promise<PickResult>;
  /** Hands a file to another app (the system's share sheet). Only called where the company's setting and the document's class allow it (`mayHandOn`); the copy made for it is deleted after. */
  share(file: PickedFile): Promise<'shared' | 'failed'>;
}
