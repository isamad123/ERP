// Registers the profile function with the shell (slice S1.68c; S1.65c's contract: a slice registers its screens, its offline behaviour and its home card, never a new shell). The screens are
// loaded when first opened (R-1119: the bundle's start-up work stays where it was).
import { createElement } from 'react';
import type { Clock } from '@erp/mobile-api-client';
import type { FilePort } from '../files/port';
import { makeProof } from '../files/makeProof';
import { makeUploader } from '../files/uploader';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { ProfileController } from './controller';
import type { ProfileScreen as ProfileScreenType } from './screens';

/** What works without a connection (MD-08, OFF-01): a change draft is kept on the phone; the profile, the accounts, sending a change and the photo need the server. */
export const profileOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'profile.draft', label: 'pf.matrix.draft', feature: 'hrm.core', mode: 'full' },
  { code: 'profile.view', label: 'pf.matrix.view', feature: 'hrm.core', mode: 'online_only' },
  { code: 'profile.bank', label: 'pf.matrix.bank', feature: 'hrm.core', mode: 'online_only' },
  { code: 'profile.change', label: 'pf.matrix.change', feature: 'hrm.core', mode: 'online_only' },
  { code: 'profile.photo', label: 'pf.matrix.photo', feature: 'hrm.core', mode: 'online_only' },
];

export function registerProfile(runtime: ShellRuntime, deps: { clock: Clock; newId: () => string; files: FilePort }): ProfileController {
  const controller = new ProfileController({
    api: () => runtime.client,
    store: () => runtime.keyValues,
    clock: deps.clock,
    newId: deps.newId,
    files: deps.files,
    uploader: () => makeUploader(runtime.client, runtime.keyValues, runtime.rawPolicyAnswer),
  });
  const proof = makeProof(runtime, deps.files);
  runtime.screens.register('profile', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { ProfileScreen } = require('./screens') as { ProfileScreen: typeof ProfileScreenType };
    return createElement(ProfileScreen, { controller, proof });
  });
  return controller;
}
