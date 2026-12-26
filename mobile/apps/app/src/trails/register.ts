// Registers the work-time trail with the shell (slice S1.81e): its screen, its bar on every screen, and what it does around a synchronisation. The screen loads when first opened.
import { createElement } from 'react';
import { AppState, Linking, PermissionsAndroid, Platform } from 'react-native';
import { offers } from '@erp/mobile-api-client';
import { translate } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import { trailNative } from '../../modules/erp-trail/src';
import type { TrailNative } from '../../modules/erp-trail/src';
import type { LocationPort } from '../attendance/location';
import { StoreKeys } from '../auth/controller';
import { secureKeyStore } from '../auth/platform';
import type { SecureKeyStore } from '../auth/ports';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { TrailBar } from './bar';
import { TrailsController } from './controller';
import type { TrailsScreen as TrailsScreenType } from './screens';

/** Recording and the pause work without a connection; the notice, the answer and the day need one. */
export const trailsOfflineFeatures: readonly OfflineFeature[] = [{ code: 'trails', label: 'nav.trails', feature: 'hrm.field_trails', mode: 'queue' }];

export function registerTrails(runtime: ShellRuntime, deps: { location: LocationPort; language: () => string; native?: TrailNative | null; secure?: SecureKeyStore }): TrailsController {
  const language = () => (deps.language() === 'ur' ? 'ur' : 'en');
  const say = (key: MessageKey) => translate(language(), key);
  const native = deps.native === undefined ? trailNative : deps.native;
  const secure = deps.secure ?? secureKeyStore;
  const controller = new TrailsController({
    secure,
    owner: () => secure.get(StoreKeys.owner),
    api: () => runtime.client,
    outbox: () => runtime.outboxOrNull,
    store: () => runtime.keyValues,
    native,
    language,
    words: () => ({ channel: say('nav.trails'), title: say('nav.trails'), on: say('tr.note.on'), quiet: say('tr.note.quiet') }),
    offered: () => offers(runtime.policyView, 'hrm.field_trails'),
    async allow(settings) {
      const shown = PermissionsAndroid.PERMISSIONS.POST_NOTIFICATIONS;
      if (Number(Platform.Version) >= 33 && shown) await PermissionsAndroid.request(shown);
      if ((await deps.location.permission()) !== 'granted') await deps.location.request();
      const now = native?.status();
      if (settings && now && !(now.visible && now.precise)) void Linking.openSettings();
    },
  });
  runtime.screens.register('trails', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { TrailsScreen } = require('./screens') as { TrailsScreen: typeof TrailsScreenType };
    return createElement(TrailsScreen, { controller, timeZone: () => runtime.state.timeZone });
  });
  AppState.addEventListener('change', (state) => {
    if (state === 'active') void controller.back();
  });
  runtime.onForget(() => controller.forget());
  runtime.companions.push({
    before: () => controller.before(),
    after: () => controller.after(),
    over: () => controller.over(),
    waiting: () => controller.waiting(),
    bar: () => createElement(TrailBar, { controller, onOpen: () => runtime.open('erpmobile://trails') }),
  });
  return controller;
}
