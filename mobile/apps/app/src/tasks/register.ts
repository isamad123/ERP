// Registers the field tasks function with the shell (slice S1.70a and S1.70b; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell).
// The screens are loaded when first opened (R-1119, R-1444: the bundle's start-up work stays where it was). S1.70b adds the phone's camera, file chooser and foreground location, and the
// outbox preparer that uploads a task action's files just before the action is sent.
import { createElement } from 'react';
import { ApiError, EvidenceShelf, evidencePreparer } from '@erp/mobile-api-client';
import type { Clock, EvidenceUpload } from '@erp/mobile-api-client';
import type { LocationPort } from '../attendance/location';
import type { FilePort } from '../files/port';
import type { ProofController } from '../files/proof';
import { makeUploader } from '../files/uploader';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { TasksController } from './controller';
import type { TasksScreen as TasksScreenType } from './screens';

/**
 * What works without a connection (MD-08, OFF-01; the server's `Access/mobile-commands.json` is the authority, S1.67a): the list and the tasks last read are shown from the phone's copy; acknowledging,
 * starting, progress, checkpoints, submitting, "cannot be performed" and the answer to a returned task are captured on the phone and sent later, with their photographs, documents and signature
 * (S1.70b) and the position of the events that take one; the history, a refreshed list, the task map and the handover tasks need the server. Hold, resume, review, assignment and cancellation are never
 * phone actions.
 */
export const tasksOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'tasks.list', label: 'tf.matrix.list', feature: 'hrm.tasks', mode: 'read_only' },
  { code: 'tasks.acknowledge', label: 'tf.matrix.acknowledge', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.start', label: 'tf.matrix.start', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.progress', label: 'tf.matrix.progress', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.checkpoint', label: 'tf.matrix.checkpoint', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.evidence', label: 'tf.matrix.evidence', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.submit', label: 'tf.matrix.submit', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.cannot_perform', label: 'tf.matrix.cannot_perform', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.rework', label: 'tf.matrix.rework', feature: 'hrm.tasks', mode: 'queue' },
  { code: 'tasks.history', label: 'tf.matrix.history', feature: 'hrm.tasks', mode: 'online_only' },
  { code: 'tasks.map', label: 'tf.matrix.map', feature: 'hrm.tasks', mode: 'online_only' },
  { code: 'tasks.handover', label: 'tf.matrix.handover', feature: 'hrm.tasks', mode: 'online_only' },
];

export interface TasksPhone {
  clock: Clock;
  location?: LocationPort;
  files?: FilePort;
  language?: () => string;
  newRef?: () => string;
  /** The supporting-files block of S1.68c, for the evidence of a handover or clearance task (sent at once, owner type `hrm.checklist_items`). */
  proof?: ProofController;
}

/** The upload of one evidence file: the session's chunked, resumable uploader (the server's piece size from the policy answer), its progress shown on the Sync status screen (OFF-13). */
function evidenceUpload(runtime: ShellRuntime): EvidenceUpload {
  return async (name, request, recorded) => {
    const uploader = makeUploader(runtime.client, runtime.keyValues, runtime.rawPolicyAnswer);
    // The policy answer did not name its piece size yet: only this item (and its task's later ones) wait, not the whole queue (review S1.70b L4).
    if (!uploader) throw new ApiError(503, 'errors.client.upload_not_ready');
    try {
      const done = await uploader.run(name, request, (sent, total) => runtime.uploads.progress(name, sent, total), recorded);
      runtime.uploads.done(name);
      return done.fileId;
    } catch (error) {
      runtime.uploads.failed(name, error instanceof ApiError ? error.code : 'errors.client.offline');
      throw error;
    }
  };
}

export function registerTasks(runtime: ShellRuntime, deps: TasksPhone): TasksController {
  const controller = new TasksController({
    api: () => runtime.client,
    outbox: () => runtime.outboxOrNull,
    store: () => runtime.keyValues,
    clock: deps.clock,
    timeZone: () => runtime.state.timeZone,
    changed: () => runtime.actionsChanged(),
    location: deps.location,
    files: deps.files,
    language: deps.language,
    newRef: deps.newRef,
  });
  const upload = evidenceUpload(runtime);
  runtime.registerPreparer('hrm.task.', (item) => {
    const store = runtime.keyValues;
    if (!store) throw new ApiError(503, 'errors.client.store_locked'); // only this task's items wait
    return evidencePreparer(new EvidenceShelf(store), upload)(item);
  });
  // `tasks` is the tab; a link to one task (`/tasks/<id>`, `erpmobile://tasks/<id>`) opens that task.
  runtime.screens.register('tasks', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened (R-1444)
    const { TasksScreen } = require('./screens') as { TasksScreen: typeof TasksScreenType };
    return createElement(TasksScreen, { controller, proof: deps.proof ?? null, taskId: id, timeZone: () => runtime.state.timeZone, key: id ?? 'none' });
  });
  runtime.onForget(() => controller.forget());
  return controller;
}
