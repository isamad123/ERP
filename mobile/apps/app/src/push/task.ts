// The background task for a push that arrives while the app is closed (S1.65c). It is defined when the bundle loads (index.ts), like the spike's task, because Android starts
// the app in the background to run it. It only turns a data-only push into a local alert (title key and link); it reads no company data and calls no server.
import * as Notifications from 'expo-notifications';
import * as TaskManager from 'expo-task-manager';
import { readPush } from '@erp/mobile-api-client';
import { StoreKeys } from '../auth/controller';
import { secureKeyStore } from '../auth/platform';
import { loadTexts } from '../texts';
import { phoneCatalogues } from '../texts-phone';
import { PUSH_TASK, showPush } from './platform';

export function definePushTask(): void {
  if (!TaskManager.isTaskDefined(PUSH_TASK)) {
    TaskManager.defineTask(PUSH_TASK, async ({ data }: { data: unknown }) => {
      if (((await secureKeyStore.get(StoreKeys.owner).catch(() => null)) ?? '-') === '-') return; // nobody's phone: signed out, perhaps without the server hearing of it (R-1802)
      const payload = (data as { data?: unknown; dataString?: string } | null) ?? {};
      let body: unknown = payload.data;
      if (body === undefined && typeof payload.dataString === 'string') {
        try {
          body = JSON.parse(payload.dataString);
        } catch {
          body = null;
        }
      }
      // S1.78c: the texts are files; a closed app has read none yet, so the alert's language (or English) is read first
      const language = readPush(body).language === 'ur' ? 'ur' : 'en';
      await loadTexts(phoneCatalogues, language).catch(() => undefined);
      await showPush(body, 'en');
    });
    void Notifications.registerTaskAsync(PUSH_TASK).catch(() => undefined);
  }
}
