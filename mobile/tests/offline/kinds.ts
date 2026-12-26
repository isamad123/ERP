// How each queued kind of the matrix is made (slice S1.76a Build item 1): the app's own request builders, the same ones its screens use. A row of matrix.json without a builder here fails the run.
import { readFileSync } from 'node:fs';
import { fromHere } from './texts.ts';
import type { Phone } from './phone.ts';
import type { Seen } from './proxy.ts';

/** The record an action is about, made by the test on the server (OfflineMatrixRig): a task in the right status, a work date without a correction, a category. */
export interface Subject {
  id: string;
  companyId: string;
  checkpointId?: string;
  workDate?: string;
  category?: string;
  serviceKind?: string;
  blocker?: string;
  latitude?: number;
  longitude?: number;
  /** Punches of one person within a minute of each other are matched as doubles: each capture has its own time. */
  capturedAgoMinutes: number;
}

export interface Kind {
  /** The request the phone queues for the subject. */
  build(phone: Phone, s: Subject): Promise<any>;
  /** The requests a fault can hit, by name, in the order the phone sends them; `command` is the queued action itself. */
  requests: Record<string, (r: Seen) => boolean>;
  /** Files the action must have brought to the server exactly once. */
  files: number;
}

const command = { command: (r: Seen) => r.key !== null && !r.path.startsWith('/api/sync/uploads') };
const simple = (build: Kind['build']): Kind => ({ build, requests: command, files: 0 });
const photo = readFileSync(fromHere('../../../tests/Erp.UnitTests/Tasks/Files/gps-photo.jpg'));

export const kinds: Record<string, Kind> = {
  'hrm.attendance.mobile_punch': simple(async ({ c }, s) => c.punchRequest({
    companyId: s.companyId, direction: 'in', location: { latitude: Number(s.latitude), longitude: Number(s.longitude), accuracyM: 8, mock: false }, offline: true,
  })),
  'hrm.attendance.regularization': simple(async ({ c }, s) => c.regularizationRequest({ workDate: s.workDate, inTime: '09:00', outTime: '17:00', reason: 'Forgot my phone' })),
  'hrm.service.request': simple(async ({ c }, s) => c.serviceCommand(s.serviceKind, `A new card, please (${s.id})`, 'en')),
  'hrm.helpdesk.ticket': simple(async ({ c }, s) => c.ticketCommand(s.category, `Payslip question ${s.id}`, 'The allowance is missing.')),
  'hrm.task.acknowledge': simple(async ({ c }, s) => c.acknowledgeRequest(s.id)),
  'hrm.task.start': simple(async ({ c }, s) => c.startRequest(s.id)),
  'hrm.task.progress': simple(async ({ c }, s) => c.progressRequest(s.id, { comment: 'Half of the floors', workMinutes: 25 })),
  'hrm.task.checkpoint': simple(async ({ c }, s) => c.checkpointRequest(s.id, s.checkpointId, 'Door open')),
  'hrm.task.submit': simple(async ({ c }, s) => c.submitRequest(s.id, { summary: 'All done', workMinutes: 60 })),
  'hrm.task.cannot_perform': simple(async ({ c }, s) => c.cannotPerformRequest(s.id, s.blocker, 'The gate is locked')),
  'hrm.task.rework': simple(async ({ c }, s) => c.reworkRequest(s.id, 'Doing it again')),
  // One point of an hour ago, as the phone's service hands it over (S1.81e).
  'hrm.trail.points': simple(async ({ c, clock }, s) => c.trailBatch([{
    session: s.id, at: clock.now().getTime() - 3_600_000, latitude: Number(s.latitude), longitude: Number(s.longitude), accuracyM: 8, mock: false,
  }]).request),
  'sync.upload.open': {
    async build(phone, s) {
      const ref = `photo-${s.id}`;
      const bytes = new Uint8Array(photo.length + phone.body.chunkBytes + 10); // three pieces with the picture itself in the first (what follows its end is dropped by the server)
      bytes.set(photo);
      await phone.shelf.add({ ref, ownerType: 'hrm.tasks', ownerId: s.id, kind: 'photo', name: 'meter.jpg', contentType: 'image/jpeg', takenAt: phone.clock.now().toISOString(), checkpointId: null }, bytes);
      return phone.c.progressRequest(s.id, { comment: 'With a photograph' }, { evidence: [ref] });
    },
    requests: {
      open: (r) => r.method === 'POST' && r.path === '/api/sync/uploads',
      piece: (r) => r.method === 'PUT' && r.path.includes('/chunks/'),
      complete: (r) => r.method === 'POST' && r.path.endsWith('/complete'),
      ...command,
    },
    files: 1,
  },
};
