// What the pages of a customer who leaves and of a move share (slice G19): the form that asks for one step, and the words of a refusal.
import { useRef, useState, type ReactNode } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, useToast } from '@erp/ui';
import { formatDate, formatDateTime, formatInteger, useLocaleSettings, useText } from '@erp/i18n';
import { ConsoleProblem } from './api';
import { useProblem } from './sign-in';

export const DAY = /^\d{4}-\d{2}-\d{2}$/;

/** Days, moments (UTC, as everywhere in the console) and numbers in the reader's own way. */
export function useWords() {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return { t, day: (v: string) => formatDate(v, lang, 'UTC', numbers), moment: (v: string) => formatDateTime(v, lang, 'UTC', numbers), number: (v: number) => formatInteger(v, numbers) };
}

/**
 * One step asked for in a dialog. It is sent once, however often the button is pressed, and stays open until the answer is there. An answer that never came is "not known":
 * the page is read again and says how things stand, the form keeps what was typed and is not sent again before that.
 */
export function StepDialog({ title, effect, danger, ready, send, done, onClose, action, children }: {
  title: string; effect: string; danger?: boolean; ready: boolean; send: () => Promise<unknown>; done: string; onClose: () => void; action: string; children: ReactNode;
}) {
  const { t } = useText();
  const toast = useToast();
  const problem = useProblem();
  const client = useQueryClient();
  const sending = useRef(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const press = async () => {
    if (sending.current) return;
    sending.current = true;
    setBusy(true);
    setError(null);
    try {
      await send();
      toast.success(done);
      onClose();
      void client.invalidateQueries({ queryKey: ['platform'] });
    } catch (e) {
      const unclear = !(e instanceof ConsoleProblem) || e.status === 0 || e.status >= 500 && !e.key.startsWith('errors.platform.');
      setError(unclear ? t('leave.unsure') : problem(e));
      await client.invalidateQueries({ queryKey: ['platform'] });
    } finally {
      sending.current = false;
      setBusy(false);
    }
  };
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open && !busy) onClose(); }}
      actions={() => (<>
        <Button variant="secondary" isDisabled={busy} onPress={onClose}>{t('pcc.cancel')}</Button>
        <Button variant={danger ? 'danger' : 'primary'} isPending={busy} isDisabled={!ready} onPress={() => { void press(); }}>{action}</Button>
      </>)}>
      <div className="erp-stack">
        {error && <Banner tone="danger">{error}</Banner>}
        <p>{effect}</p>
        {children}
      </div>
    </Dialog>
  );
}
