// Registers the field tasks function with the shell (slice S1.70a; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell).
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { TasksController } from './controller';
import { TasksScreen } from './screens';

/**
 * What works without a connection (MD-08, OFF-01; the server's `Access/mobile-commands.json` is the authority, S1.67a): the list and the tasks last read are shown from the phone's copy; acknowledging,
 * starting, progress, checkpoints, submitting, "cannot be performed" and the answer to a returned task are captured on the phone and sent later; the history, a refreshed list and the handover
 * tasks need the server. Hold, resume, review, assignment and cancellation are never phone actions.
 */
export const tasksOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'tasks.list', label: 'tf.matrix.list', feature: 'hrm.tasks', mode: 'read_only' },
  { code: 'tasks.acknowledge', label: 'tf.matrix.acknowledge', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.start', label: 'tf.matrix.start', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.progress', label: 'tf.matrix.progress', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.checkpoint', label: 'tf.matrix.checkpoint', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.submit', label: 'tf.matrix.submit', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.cannot_perform', label: 'tf.matrix.cannot_perform', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.rework', label: 'tf.matrix.rework', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.history', label: 'tf.matrix.history', feature: 'hrm.tasks', mode: 'online_only' },
  { code: 'tasks.handover', label: 'tf.matrix.handover', feature: 'hrm.tasks', mode: 'online_only' },
];

export function registerTasks(runtime: ShellRuntime, deps: { clock: Clock }): TasksController {
  const controller = new TasksController({
    api: () => runtime.client,
    outbox: () => runtime.outboxOrNull,
    store: () => runtime.keyValues,
    clock: deps.clock,
    timeZone: () => runtime.state.timeZone,
    changed: () => runtime.actionsChanged(),
  });
  // `tasks` is the tab; a link to one task (`/tasks/<id>`, `erpmobile://tasks/<id>`) opens that task.
  runtime.screens.register('tasks', (id) => createElement(TasksScreen, { controller, taskId: id, timeZone: () => runtime.state.timeZone, key: id ?? 'none' }));
  return controller;
}
