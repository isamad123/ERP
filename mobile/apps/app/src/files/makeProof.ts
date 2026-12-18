// The proof kit shared by attendance, leave, tasks and documents (S1.68c; moved here from documents/register.ts by S1.78c so that a private build that leaves documents
// out still has it): one place that picks, checks and uploads a file.
import type { ShellRuntime } from '../shell/runtime';
import type { FilePort } from './port';
import { ProofController } from './proof';
import { makeUploader } from './uploader';

export function makeProof(runtime: ShellRuntime, files: FilePort): ProofController {
  return new ProofController({ api: () => runtime.client, files, uploader: () => makeUploader(runtime.client, runtime.keyValues, runtime.rawPolicyAnswer) });
}
