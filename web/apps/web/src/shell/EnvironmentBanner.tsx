// The environment banner and the production confirmation (slice S1.63b Build item 9; FR-ADM-NAV-05): every page says whether it is production, a UAT copy or a
// sandbox (from the server's answer, never from the address), with a colour of its own; a vendor person reading under a support grant sees until when; and,
// when the customer switched `cfg.confirm_production_edits` on, a change in production is sent only after "Save in production".
import { useEffect, useRef, useState } from 'react';
import { Button, Dialog } from '@erp/ui';
import { formatDate, formatDateTime, useLocaleSettings, useText } from '@erp/i18n';
import { setWriteConfirmation } from '../api/client';
import { useShell } from './context';

export function EnvironmentBanner() {
  const { me } = useShell();
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const env = me.environment ?? { type: 'production', copiedAt: null, expiresAt: null, confirmEdits: false };
  const language = locale === 'ur' ? 'ur' : 'en';
  const date = (at: string | null) => (at ? formatDate(at, language, me.timeZone, numbers) : '');
  return (
    <div className="erp-env-banner" data-env={env.type} role="region" aria-label={t('env.region')}>
      <strong>{env.type === 'production' ? t('env.production') : env.type === 'uat' ? t('env.uat') : t('env.sandbox')}</strong>
      {env.type !== 'production' && env.copiedAt && <span>{t('env.copiedAt', { date: date(env.copiedAt) })}</span>}
      {env.type === 'sandbox' && env.expiresAt && <span>{t('env.expires', { date: date(env.expiresAt) })}</span>}
      {me.support && (
        <span data-support>
          <strong>{t('support.session.title')}</strong>{' '}
          {t('support.session.body', { name: me.support.vendorName, time: formatDateTime(me.support.expiresAt, language, me.timeZone, numbers) })}
        </span>
      )}
      {env.type === 'production' && env.confirmEdits && <ProductionConfirmation />}
    </div>
  );
}

/** While mounted, every change asks first; the answer resolves the request that waits for it. */
function ProductionConfirmation() {
  const { t } = useText();
  const [open, setOpen] = useState(false);
  const pending = useRef<((yes: boolean) => void) | null>(null);
  useEffect(() => {
    setWriteConfirmation(() => new Promise<boolean>((resolve) => {
      pending.current?.(false);
      pending.current = resolve;
      setOpen(true);
    }));
    return () => setWriteConfirmation(null);
  }, []);
  const answer = (yes: boolean) => {
    pending.current?.(yes);
    pending.current = null;
    setOpen(false);
  };
  return (
    <Dialog role="alertdialog" title={t('env.confirm.title')} isOpen={open} onOpenChange={(o) => { if (!o) answer(false); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={() => answer(false)}>{t('env.confirm.cancel')}</Button>
          <Button variant="primary" onPress={() => answer(true)}>{t('env.confirm.save')}</Button>
        </>
      )}>
      <p>{t('env.confirm.body')}</p>
    </Dialog>
  );
}
