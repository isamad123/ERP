// The in-app viewer of a document or letter (slice S1.68c Build item 16; FR-HRM-MOB-70, -71, MSEC-10; R-1117, R-1118): a picture is shown as it is, a PDF is drawn page by page by the phone's own
// PDF renderer (the app's native module). A file of a sensitive class holds the secure-window flag while it is open, so there is no screenshot and the task switcher shows nothing. The file is in
// memory only; leaving the screen drops it. Nothing is handed to another app from here (that is the person's choice in the screen, and the company's setting).
import { useEffect, useState } from 'react';
import { Image, StyleSheet, View, useWindowDimensions } from 'react-native';
import { toBase64 } from '@erp/mobile-api-client';
import type { FileKind } from '@erp/mobile-api-client';
import { theme } from '@erp/mobile-theme';
import { renderPdfPage } from '../../modules/erp-security/src';
import { Body, Button, Row, useLook } from '../shell/ui';
import { holdSecureWindow } from './secure';

export function FileViewer({ bytes, kind, secure }: { bytes: Uint8Array; kind: FileKind; secure: boolean }) {
  const { t } = useLook();
  const { width } = useWindowDimensions();
  const [page, setPage] = useState(0);
  const [shown, setShown] = useState<{ png: string; pageCount: number } | 'unavailable' | null>(null);
  useEffect(() => {
    if (!secure) return undefined;
    return holdSecureWindow();
  }, [secure]);
  useEffect(() => {
    let live = true;
    if (kind !== 'pdf') return undefined;
    setShown(null);
    void renderPdfPage(toBase64(bytes), page, Math.round(Math.max(320, width - 32) * 2)).then((r) => { if (live) setShown(r ?? 'unavailable'); });
    return () => { live = false; };
  }, [bytes, kind, page, width]);
  if (kind === 'jpeg' || kind === 'png') {
    return <Image accessibilityLabel={t('fl.viewer.picture')} resizeMode="contain" style={styles.picture} source={{ uri: `data:image/${kind};base64,${toBase64(bytes)}` }} />;
  }
  if (kind !== 'pdf') return <Body>{t('fl.viewer.unsupported')}</Body>;
  if (shown === null) return <Body muted>{t('fl.viewer.loading')}</Body>;
  if (shown === 'unavailable') return <Body>{t('fl.viewer.unavailable')}</Body>;
  return (
    <View style={styles.gap}>
      <Image accessibilityLabel={t('fl.viewer.page', { page: page + 1, count: shown.pageCount })} resizeMode="contain" style={styles.page} source={{ uri: `data:image/png;base64,${shown.png}` }} />
      <Row>
        <Button label={t('fl.viewer.previous')} secondary onPress={() => setPage((p) => Math.max(0, p - 1))} />
        <Body>{t('fl.viewer.page', { page: page + 1, count: shown.pageCount })}</Body>
        <Button label={t('fl.viewer.next')} secondary onPress={() => setPage((p) => Math.min(shown.pageCount - 1, p + 1))} />
      </Row>
    </View>
  );
}

const styles = StyleSheet.create({
  picture: { width: '100%', aspectRatio: 1 },
  page: { width: '100%', aspectRatio: 0.72 },
  gap: { gap: theme.scale.space3 },
});
