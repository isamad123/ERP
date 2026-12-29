// What the person is told by e-mail and by phone alert, and when (slice S1.95 item 4, part G12; FR-KRN-NTF-04, FR-HRM-NTF-04; R-2909, R-3640): two switches per group of the notification catalogue and the quiet hours. Messages in the application always come.
import { useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, SwitchField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { notificationChoices, type Preferences } from '../../api/self';
import { useShell } from '../../shell/context';
import { Loaded, useSelfAnswer } from './self-parts';

const KEY = ['ntf', 'preferences'] as const;
const key = (p: { eventGroup: string; channel: string }) => `${p.channel}:${p.eventGroup}`;
const TIME = /^([01]?\d|2[0-3]):[0-5]\d$/;
const full = (time: string) => time.trim().padStart(5, '0');

export default function NotificationChoices() {
  // Nothing is kept once the page is left, so the switches always start from what the server says now; what the person changed stays while they are on the page (R-3000).
  const query = useQuery({ queryKey: KEY, queryFn: ({ signal }) => notificationChoices.read(signal), gcTime: 0 });
  return <Loaded query={query}>{(data) => <Choices saved={data} />}</Loaded>;
}

function Choices({ saved }: { saved: Preferences }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can, writable } = useShell();
  const { refusal, unclear } = useSelfAnswer();
  const toast = useToast();
  const client = useQueryClient();
  const choosable = saved.preferences.filter((p) => p.channel === 'email' || p.channel === 'push');
  const [on, setOn] = useState(() => new Map(choosable.map((p) => [key(p), p.enabled])));
  const [quiet, setQuiet] = useState(saved.quietHours);
  const [wrong, setWrong] = useState<{ from?: string; to?: string }>({});
  const [failed, setFailed] = useState<string | null>(null);
  const [pending, setPending] = useState(false);
  const may = writable && can('ntf.preferences.update');
  const name = (group: string) => saved.groupNames?.[group]?.[locale === 'ur' ? 'ur' : 'en'] ?? group;
  const groups = [...new Set(choosable.map((p) => p.eventGroup))];
  const save = async () => {
    const bad = quiet.enabled ? { ...(TIME.test(quiet.from.trim()) ? {} : { from: t('self.ntf.time.wrong') }), ...(TIME.test(quiet.to.trim()) ? {} : { to: t('self.ntf.time.wrong') }) } : {};
    setWrong(bad);
    setFailed(null);
    if (Object.keys(bad).length > 0) return;
    setPending(true);
    try {
      const changed = choosable.filter((p) => on.get(key(p)) !== p.enabled).map((p) => ({ eventGroup: p.eventGroup, channel: p.channel, enabled: on.get(key(p)) === true }));
      // Hours that are switched off and half typed are not sent; the ones saved before stay.
      const hours = quiet.enabled ? { enabled: true, from: full(quiet.from), to: full(quiet.to) } : { ...saved.quietHours, enabled: false };
      const now = await notificationChoices.save({ preferences: changed, quietHours: hours });
      client.setQueryData(KEY, now);
      setQuiet(now.quietHours);
      toast.success(t('self.ntf.saved'));
    } catch (e) {
      setFailed(refusal(e, t('self.unsure')));
      if (unclear(e)) await client.invalidateQueries({ queryKey: KEY });
    } finally {
      setPending(false);
    }
  };
  return (
    <section className="erp-card erp-self-card erp-stack" aria-labelledby="self-notifications">
      <h2 id="self-notifications">{t('self.acc.tab.notifications')}</h2>
      <p className="erp-muted">{t('self.ntf.help')}</p>
      {groups.map((group) => (
        <div key={group} className="erp-stack">
          {choosable.filter((p) => p.eventGroup === group).map((p) => (
            <SwitchField key={p.channel} label={t(p.channel === 'push' ? 'self.ntf.push' : 'self.ntf.group', { group: name(group) })} isSelected={on.get(key(p)) === true} isDisabled={!may} onChange={(v) => setOn(new Map(on).set(key(p), v))} />
          ))}
          {choosable.some((p) => p.eventGroup === group && p.mandatory) && <span className="erp-help">{t('self.ntf.mandatory')}</span>}
        </div>
      ))}
      <h3>{t('self.ntf.quiet')}</h3>
      <p className="erp-muted">{t('self.ntf.quiet.help')}</p>
      <SwitchField label={t('self.ntf.quiet.on')} isSelected={quiet.enabled} isDisabled={!may} onChange={(enabled) => setQuiet({ ...quiet, enabled })} />
      {quiet.enabled && (
        <div className="erp-row erp-wrap">
          <TextField label={t('self.ntf.from')} help={t('self.ntf.time')} isCode inputMode="numeric" maxLength={5} value={quiet.from} isDisabled={!may} error={wrong.from ?? null} onChange={(from) => setQuiet({ ...quiet, from })} />
          <TextField label={t('self.ntf.to')} help={t('self.ntf.time')} isCode inputMode="numeric" maxLength={5} value={quiet.to} isDisabled={!may} error={wrong.to ?? null} onChange={(to) => setQuiet({ ...quiet, to })} />
        </div>
      )}
      {failed && <Banner tone="danger">{failed}</Banner>}
      {may && <div><Button variant="primary" isPending={pending} onPress={() => { void save(); }}>{t('self.ntf.save')}</Button></div>}
    </section>
  );
}
