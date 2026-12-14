// The background task of the stack spike (S1.65a item 1, MD-01). expo-background-task registers only a task that TaskManager already knows, so the
// task is defined when the bundle loads (index.ts), also when Android starts the app in the background to run it. It does no work: the spike only
// proves that the phone accepts and keeps the registration (R-869 device run).
import * as BackgroundTask from 'expo-background-task';
import * as TaskManager from 'expo-task-manager';

export const SPIKE_TASK = 'spike-sync';

export function defineSpikeTask(): void {
  if (!TaskManager.isTaskDefined(SPIKE_TASK)) {
    TaskManager.defineTask(SPIKE_TASK, async () => BackgroundTask.BackgroundTaskResult.Success);
  }
}
