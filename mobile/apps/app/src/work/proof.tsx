// The fresh proof a phone gives before the person's pay opens (step-up, S1.61a; FR-HRM-MOB-81, MSEC-09): one form for the pay, benefits and tax screens and, since S1.76b (R-2318), for a letter
// that states the salary; since S1.74d (R-2684) for the amounts of an approval request, which only says why in words of its own. The password goes to the server once and is kept nowhere; the words come from the catalogue of the screen that asks.
import { useState } from 'react';
import { ApiError, OfflineError } from '@erp/mobile-api-client';
import type { ApiClient } from '@erp/mobile-api-client';
import { Body, Button, Card, colours, useLook, TextInput } from '../shell/ui';
import { refusalCode } from '../leave/controller';
import { styles } from './ui';

export type ProofOutcome = { kind: 'ok' } | { kind: 'failed' } | { kind: 'offline' } | { kind: 'busy' } | { kind: 'refused'; code: string };

/** Sends the proof once to the step-up endpoint. A wrong password is `failed`. */
export async function prove(api: ApiClient | null, proof: { password?: string; code?: string }): Promise<ProofOutcome> {
  if (!api) return { kind: 'offline' };
  try {
    await api.stepUp(proof);
    return { kind: 'ok' };
  } catch (error) {
    if (error instanceof OfflineError) return { kind: 'offline' };
    return error instanceof ApiError && error.status === 400 ? { kind: 'failed' } : { kind: 'refused', code: refusalCode(error) };
  }
}

export function ProofForm({ words, why, send, onProved, reason }: { words: 'py' | 'bn'; why?: string; send: (proof: { password: string }) => Promise<ProofOutcome>; onProved: () => void; reason: (code: string) => string }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  const [password, setPassword] = useState('');
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const confirm = async () => {
    setBusy(true);
    try {
      const out = await send({ password });
      setPassword('');
      if (out.kind === 'ok') onProved();
      else if (out.kind === 'failed') setMessage(t(`${words}.proof.failed`));
      else if (out.kind === 'offline') setMessage(t(`${words}.needs_connection`));
      else if (out.kind === 'refused') setMessage(reason(out.code));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t(`${words}.proof.title`)}>
      <Body>{why ?? t(`${words}.proof.why`)}</Body>
      <TextInput accessibilityLabel={t(`${words}.proof.password`)} placeholder={t(`${words}.proof.password`)} value={password} onChangeText={setPassword} secureTextEntry autoCapitalize="none" autoCorrect={false}
        style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />
      <Button label={t(`${words}.proof.confirm`)} busy={busy} onPress={() => void confirm()} />
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}
