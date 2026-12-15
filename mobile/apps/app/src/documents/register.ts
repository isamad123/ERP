// Registers the documents function with the shell (slice S1.68c; S1.65c's contract). The screens are loaded when first opened (R-1119).
import { createElement } from 'react';
import type { FilePort } from '../files/port';
import { ProofController } from '../files/proof';
import { makeUploader } from '../files/uploader';
import type { OfflineFeature } from '../shell/offlineMatrix';
import type { ShellRuntime } from '../shell/runtime';
import { DocumentsController } from './controller';
import type { DocumentsScreen as DocumentsScreenType } from './screens';
import type { Clock } from '@erp/mobile-api-client';

/**
 * What works without a connection (MD-08, MOB-72, OFF-01): the files the person marked "keep on this device" (only where the company allows it, only non-sensitive types) open without a
 * connection; the lists, a sensitive file, handing a document in and asking for a letter need the server.
 */
export const documentsOfflineFeatures: readonly OfflineFeature[] = [
  { code: 'documents.kept', label: 'dc.matrix.kept', feature: 'hrm.core', mode: 'read_only' },
  { code: 'documents.list', label: 'dc.matrix.list', feature: 'hrm.core', mode: 'online_only' },
  { code: 'documents.handin', label: 'dc.matrix.handin', feature: 'hrm.core', mode: 'online_only' },
  { code: 'documents.letters', label: 'dc.matrix.letters', feature: 'hrm.core', mode: 'online_only' },
];

/** The proof controller is shared with the leave and attendance screens: one place that picks, checks and uploads a file. */
export function makeProof(runtime: ShellRuntime, files: FilePort): ProofController {
  return new ProofController({ api: () => runtime.client, files, uploader: () => makeUploader(runtime.client, runtime.keyValues, runtime.rawPolicyAnswer) });
}

export function registerDocuments(runtime: ShellRuntime, deps: { clock: Clock; files: FilePort; language: () => string; proof: ProofController }): DocumentsController {
  const controller = new DocumentsController({ api: () => runtime.client, store: () => runtime.keyValues, clock: deps.clock, files: deps.files, language: deps.language });
  runtime.screens.register('documents', (id) => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { DocumentsScreen } = require('./screens') as { DocumentsScreen: typeof DocumentsScreenType };
    return createElement(DocumentsScreen, { controller, proof: deps.proof, initial: id });
  });
  runtime.screens.register('documents.letters', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- loaded when first opened
    const { DocumentsScreen } = require('./screens') as { DocumentsScreen: typeof DocumentsScreenType };
    return createElement(DocumentsScreen, { controller, proof: deps.proof, initial: 'letters' });
  });
  return controller;
}
