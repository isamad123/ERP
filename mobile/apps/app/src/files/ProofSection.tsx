// The "supporting files" block of a record (slice S1.68c; R-1020, R-1072, R-1117): the files already on it and the two ways to add one (camera, file). It is shown only where the server's owner lets the
// person add (the caller decides with `canAdd`); the list is the owner's own. Texts are the catalogue's (`fl.*`), a refusal is shown in plain words and never as a code.
import { useCallback, useEffect, useState } from 'react';
import { StyleSheet, View } from 'react-native';
import { documentReasonCode } from '@erp/mobile-api-client';
import type { FileInfo } from '@erp/mobile-api-client';
import type { MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { hasMessage } from '@erp/mobile-i18n';
import { Body, Button, Card, Row, useLook } from '../shell/ui';
import type { ProofController, ProofOutcome } from './proof';

export function ProofSection({ proof, ownerType, ownerId, canAdd, sensitive = false, onAdded }: { proof: ProofController; ownerType: string; ownerId: string; canAdd: boolean; sensitive?: boolean; onAdded?: () => void }) {
  const { t } = useLook();
  const [files, setFiles] = useState<FileInfo[] | 'offline' | 'denied' | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const load = useCallback(async () => {
    const loaded = await proof.list(ownerType, ownerId);
    setFiles(loaded.kind === 'server' ? loaded.value : loaded.kind === 'offline' ? 'offline' : 'denied');
  }, [proof, ownerType, ownerId]);
  useEffect(() => { void load(); }, [load]);

  const say = (out: ProofOutcome): string | null => {
    switch (out.kind) {
      case 'added': return t('fl.added', { name: out.name });
      case 'cancelled': return null;
      case 'denied': return t('fl.camera.denied');
      case 'too_large': return t('fl.too_large');
      case 'offline': return t('fl.needs_connection');
      case 'refused': { const key = `dc.reason.${documentReasonCode(out.code)}`; return hasMessage(key) ? t(key as MessageKey) : t('dc.reason.generic'); }
      default: return t('dc.reason.generic');
    }
  };
  const add = async (source: 'camera' | 'file') => {
    setBusy(true);
    try {
      const out = await proof.add(source, ownerType, ownerId, sensitive);
      setMessage(say(out));
      if (out.kind === 'added') { await load(); onAdded?.(); }
    } finally {
      setBusy(false);
    }
  };
  return (
    <Card title={t('fl.title')}>
      {files === null ? <Body muted>{t('fl.loading')}</Body> : files === 'offline' ? <Body muted>{t('fl.needs_connection')}</Body> : files === 'denied' ? null : files.length === 0 ? <Body muted>{t('fl.none')}</Body>
        : files.map((f) => <Body key={f.id}>{f.fileName}</Body>)}
      {canAdd ? (
        <View style={styles.gap}>
          <Row>
            <Button label={t('fl.take_photo')} secondary busy={busy} onPress={() => void add('camera')} />
            <Button label={t('fl.choose_file')} secondary busy={busy} onPress={() => void add('file')} />
          </Row>
          <Body muted>{t('fl.limits')}</Body>
        </View>
      ) : null}
      {message ? <Body>{message}</Body> : null}
    </Card>
  );
}

const styles = StyleSheet.create({ gap: { gap: theme.scale.space2 } });
