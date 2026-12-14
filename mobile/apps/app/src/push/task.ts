// The background task for a push that arrives while the app is closed (S1.65c). It is defined when the bundle loads (index.ts), like the spike's task, because Android starts
// the app in the background to run it. It only turns a data-only push into a local alert (title key and link); it reads no company data and calls no server.
import * as Notifications from 'expo-notifications';
import * as TaskManager from 'expo-task-manager';
import { PUSH_TASK, showPush } from './platform';

export function definePushTask(): void {
  if (!TaskManager.isTaskDefined(PUSH_TASK)) {
    TaskManager.defineTask(PUSH_TASK, async ({ data }: { data: unknown }) => {
      const payload = (data as { data?: unknown; dataString?: string } | null) ?? {};
      let body: unknown = payload.data;
      if (body === undefined && typeof payload.dataString === 'string') {
        try {
          body = JSON.parse(payload.dataString);
        } catch {
          body = null;
        }
      }
      await showPush(body, 'en');
    });
    void Notifications.registerTaskAsync(PUSH_TASK).catch(() => undefined);
  }
}
