// The files of one HR request, helpdesk ticket or change of personal data (G14, R-3691 to R-3693; FR-HRM-WSP-20, FR-HRM-MOB-101). The list is asked for only when the person opens it; the
// server decides who reads and adds (the record's own people and whoever handles it), so a person without the right is shown the server's refusal.
import { useRef, useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Paperclip } from 'lucide-react';
import { Button, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { PROOF_ACCEPT, proofFilesApi, type ProofOwner } from '../../api/attendance-requests';
import { useShell } from '../../shell/context';
import { ProofList, UploadProgress, type ProofUploads } from './proof-files';
import { useRefusal } from './requests-forms';
import './requests-messages';

/** What a dialog shows after its request was made: the uploads, a retry, and `done` once everything arrived or the person closes. */
export function SentFiles({ uploads, done }: { uploads: ProofUploads; done: () => void }) {
  return <UploadProgress uploads={uploads} onRetry={() => { void uploads.retry().then((ok) => { if (ok) done(); }); }} onClose={done} />;
}

export function RecordFiles({ owner, ownerId, canAdd, name, note }: { owner: ProofOwner; ownerId: string; canAdd: boolean; name?: string; note?: string }) {
  const { t } = useText();
  const { writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const add = async (files: File[]) => {
    setBusy(true);
    try {
      for (const file of files) await proofFilesApi.upload(owner, ownerId, file);
      toast.success(t('req.files.added'));
    } catch (e) {
      toast.error(refusal(e));
    } finally {
      setBusy(false);
      await client.invalidateQueries({ queryKey: ['hrm', 'attendance-requests', 'proof', owner, ownerId] });
    }
  };
  return (
    <div className="erp-stack">
      <div><Button variant="quiet" aria-expanded={open} aria-label={name ? t('req.files.of', { name }) : undefined} onPress={() => setOpen((v) => !v)}>{t('req.files.title')}</Button></div>
      {open && (<div className="erp-stack">
        <ProofList owner={owner} ownerId={ownerId} canDelete={canAdd && writable} />
        {canAdd && (<>
          <input ref={input} type="file" multiple accept={PROOF_ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="record-files-input"
            onChange={(e) => { const files = Array.from(e.target.files ?? []); e.target.value = ''; if (files.length > 0) void add(files); }} />
          <div><Button variant="secondary" icon={<Paperclip size={16} aria-hidden="true" />} isPending={busy} isDisabled={!writable} onPress={() => input.current?.click()}>{t('req.files.add')}</Button></div>
          <span className="erp-help">{note ?? t('req.proof.help')}</span>
        </>)}
      </div>)}
    </div>
  );
}
