// The box "Needs an authenticator app" of a user (G28, CR-243; product owner's answer R-3417): whether it is ticked, why, until when the app must be set up, and ticking or unticking it with a reason.
// Ticking is in force at once; unticking waits for a second administrator, and nobody unticks their own. The box follows the server's answer only: it never moves before that has come.
import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import { CheckboxField, useToast } from '@erp/ui';
import { formatDateTime, isolate, useLocaleSettings, useText } from '@erp/i18n';
import { useAnswerWords } from '../../app/answer';
import { users, type UserAccess, type UserRecord } from '../../api/users';
import { nameOf } from '../../api/workflow';
import { useShell } from '../../shell/context';
import { ReasonDialog, accessKey, listKey } from './users-parts';
import './users-authenticator-messages';

export function AuthenticatorBoxSection({ user, access }: { user: UserRecord; access: UserAccess }) {
  const { t } = useText();
  const { locale, timeZone, numbers } = useLocaleSettings();
  const { me, can, writable } = useShell();
  const [ask, setAsk] = useState<boolean | null>(null);
  const box = access.authenticator;
  const own = me.userId === user.id;
  const when = (iso: string | null) => (iso ? formatDateTime(iso, locale === 'ur' ? 'ur' : 'en', timeZone, numbers) : '');
  const withApp = access.mfaDevices.some((m) => m.status === 'active');
  const may = writable && !user.isSystem && user.status !== 'archived' && can('iam.users.reset_mfa') && !(own && box.required) && !(box.required && box.waiting);
  return (
    <section aria-label={t('users.box')} className="erp-stack">
      <CheckboxField label={t('users.box')} help={t('users.box.help')} isSelected={box.required} isDisabled={!may} onChange={setAsk} />
      {box.required ? (
        <>
          <p className="erp-muted">{t('users.box.why')}</p>
          <ul>
            {box.byHand && <li>{t('users.box.byHand', { when: when(box.decidedAt) })}</li>}
            {box.forEverybody && <li>{t('users.box.everybody')}</li>}
            {box.roles.map((r) => <li key={r.roleId}>{t('users.box.role', { role: isolate(nameOf(r.name, locale) || r.code) })}</li>)}
          </ul>
          {box.setUpBy && !withApp && <p>{t('users.box.setUpBy', { when: when(box.setUpBy) })}</p>}
          {box.waiting && <p role="status">{t('users.box.waiting')}</p>}
          {own && <p className="erp-muted">{t('users.box.own')}</p>}
        </>
      ) : (
        <>
          <p>{t(withApp ? 'users.box.offWithApp' : 'users.box.off')}</p>
          {box.unticked && <p className="erp-muted">{t('users.box.unticked', { when: when(box.decidedAt) })}</p>}
        </>
      )}
      {ask !== null && <BoxDialog user={user} tick={ask} onClose={() => setAsk(null)} />}
    </section>
  );
}

function BoxDialog({ user, tick, onClose }: { user: UserRecord; tick: boolean; onClose: () => void }) {
  const { t } = useText();
  const toast = useToast();
  const client = useQueryClient();
  const words = useAnswerWords(t('users.error.generic'));
  const name = isolate(user.displayName);
  const kind = tick ? 'tick' : 'untick';
  const reread = () => Promise.all([client.invalidateQueries({ queryKey: accessKey(user.id) }), client.invalidateQueries({ queryKey: listKey })]);
  return (
    <ReasonDialog isOpen title={t(`users.box.${kind}.title`, { name })} effect={t(`users.box.${kind}.effect`, { name })} confirmLabel={t(`users.box.${kind}`)} danger={!tick} problem={words} onClose={onClose}
      onConfirm={async (reason) => {
        try {
          const answer = await users.requireAuthenticator(user.id, tick, reason);
          if (answer.outcome === 'pending') toast.info(t('users.box.untick.pending', { name }));
          else toast.success(t(`users.box.${kind}.done`, { name }));
        } finally {
          await reread(); // also after a refusal or no answer at all: the page shows what stands, before a second press (R-2810)
        }
      }} />
  );
}
