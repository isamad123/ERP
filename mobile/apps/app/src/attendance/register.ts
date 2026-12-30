// Registers the attendance function with the shell (slice S1.68a; S1.65c's contract: a slice registers its screen, its offline behaviour and its home card, never a new shell).
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import type { ProofController } from '../files/proof';
import { AttendanceController } from './controller';
import type { LocationPort } from './location';
import { AttendanceScreen } from './screens';

/**
 * What works without a connection (MD-08, OFF-01): a punch and a correction are captured on the phone and sent later (the server decides when they arrive; mode A refuses an
 * offline punch unless its policy allows it, R-1018); the month is shown from the phone's copy; one day, the notice's acceptance and the person's own positions need a connection.
 */
export const attendanceOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'attendance.punch', label: 'att.matrix.punch', feature: 'hrm.core', mode: 'queue' },
  { code: 'attendance.correction', label: 'att.matrix.correction', feature: 'hrm.core', mode: 'queue' },
  { code: 'attendance.month', label: 'att.matrix.month', feature: 'hrm.core', mode: 'read_only' },
  { code: 'attendance.day', label: 'att.matrix.day', feature: 'hrm.core', mode: 'online_only' },
];

export function registerAttendance(runtime: ShellRuntime, deps: { location: LocationPort; clock: Clock; language: () => string; proof?: ProofController }): AttendanceController {
  const controller = new AttendanceController({
    api: () => runtime.client,
    outbox: () => runtime.outboxOrNull,
    store: () => runtime.keyValues,
    location: deps.location,
    clock: deps.clock,
    language: deps.language,
    seemsOffline: () => runtime.seemsOffline,
    changed: () => runtime.actionsChanged(),
  });
  const screen = (start: 'today' | 'shifts') => (of: string | null) => createElement(AttendanceScreen, { key: start + of, of, controller, timeZone: () => runtime.state.timeZone, sendsLater: () => runtime.policyView.maxOfflineHours !== null, proof: deps.proof, start });
  runtime.screens.register('attendance', screen('today'));
  runtime.screens.register('attendance.shifts', screen('shifts')); // the message about a published roster (G25)
  runtime.onForget(() => controller.forget());
  return controller;
}
