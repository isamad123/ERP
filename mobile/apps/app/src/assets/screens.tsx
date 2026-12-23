// The person's own assets (slice S1.71c, finding 9; FR-HRM-AST-06, MUX-05, MUX-08): what the company gave them, "I have received this", and "I want to give this back". HR takes the asset back.
import { useState } from 'react';
import { View } from 'react-native';
import { RETURN_NOTE_MAX } from '@erp/mobile-api-client';
import type { MyAsset } from '@erp/mobile-api-client';
import { formatDay } from '@erp/mobile-i18n';
import { Body, Button, Card, Chip, useLook } from '../shell/ui';
import type { Acted } from '../work/base';
import { actedText, word } from '../work/says';
import { Field, styles } from '../work/ui';
import { useLoaded } from '../work/useLoaded';
import type { AssetsController } from './controller';

export function AssetsScreen({ controller }: { controller: AssetsController }) {
  const { t } = useLook();
  const { value, reload } = useLoaded(() => controller.mine(), [controller]);
  if (value === null) return <Body muted>{t('as.loading')}</Body>;
  if (value.kind !== 'server') return <Card title={t('nav.assets')}><Body>{t(value.kind === 'offline' ? 'as.needs_connection' : 'as.reason.generic')}</Body><Button label={t('as.retry')} secondary onPress={reload} /></Card>;
  if (value.value.length === 0) return <Body muted>{t('as.none')}</Body>;
  return <View style={styles.gap}>{value.value.map((a) => <Asset key={a.id} controller={controller} asset={a} onChanged={reload} />)}</View>;
}

function Asset({ controller, asset, onChanged }: { controller: AssetsController; asset: MyAsset; onChanged: () => void }) {
  const { t, language } = useLook();
  const [asking, setAsking] = useState(false);
  const [note, setNote] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const run = async (action: () => Promise<Acted<void>>) => {
    setBusy(true);
    try {
      const out = await action();
      setMessage(actedText(t, 'as', out, 'as.needs_connection'));
      if (out.kind === 'done') onChanged();
    } finally {
      setBusy(false);
    }
  };
  const out = asset.status === 'issued';
  return (
    <Card title={`${asset.type[language] ?? asset.type.en ?? ''} · ${asset.tag}`}>
      <Chip label={word(t, 'as.status', asset.status)} tone={out ? 'info' : asset.status === 'lost' ? 'bad' : 'ok'} />
      {asset.issuedOn ? <Body muted>{t('as.issued', { day: formatDay(language, asset.issuedOn) })}</Body> : null}
      {out && asset.expectedReturnOn ? <Body>{t('as.return_by', { day: formatDay(language, asset.expectedReturnOn) })}</Body> : null}
      {asset.returnedOn ? <Body muted>{t('as.returned', { day: formatDay(language, asset.returnedOn) })}</Body> : null}
      {asset.acknowledgedAt ? <Body muted>{t('as.acknowledged', { day: formatDay(language, asset.acknowledgedAt.slice(0, 10)) })}</Body> : null}
      {out && !asset.acknowledgedAt ? <Button label={t('as.acknowledge')} busy={busy} onPress={() => void run(() => controller.acknowledge(asset.id))} /> : null}
      {out && asset.returnRequestedAt ? <Body>{t('as.asked', { day: formatDay(language, asset.returnRequestedAt.slice(0, 10)) })}</Body> : null}
      {out && !asset.returnRequestedAt && !asking ? <Button label={t('as.give_back')} secondary onPress={() => setAsking(true)} /> : null}
      {asking && !asset.returnRequestedAt ? (
        <>
          <Field label={t('as.note')} value={note} onChange={setNote} multiline maxLength={RETURN_NOTE_MAX} />
          <Button label={t('as.ask')} busy={busy} onPress={() => void run(() => controller.askReturn(asset.id, note))} />
        </>
      ) : null}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}
