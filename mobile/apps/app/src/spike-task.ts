// The background task of the stack spike (S1.65a item 1, MD-01). expo-background-task registers only a task that TaskManager already knows, so the
// check screen defines it before it registers it (S1.76b: no longer when the bundle loads, a released app has no such task). It does no work: the spike only
// proves that the phone accepts and keeps the registration (R-869 device run).
import * as BackgroundTask from 'expo-background-task';
import * as TaskManager from 'expo-task-manager';

export const SPIKE_TASK = 'spike-sync';

export function defineSpikeTask(): void {
  if (!TaskManager.isTaskDefined(SPIKE_TASK)) {
    TaskManager.defineTask(SPIKE_TASK, async () => BackgroundTask.BackgroundTaskResult.Success);
  }
}
