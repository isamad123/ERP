// The in-app capture screen (slice S1.68c; FR-HRM-MOB-63, -71, OFF-13; R-1117): a full-screen camera with one button to take the picture and one to cancel. It is asked for by a controller
// (`askCapture`), shown by the host mounted once in the app, and answers with the picture's bytes. The camera permission is asked here, only when a person wants to take a picture, and a picture is
// taken only on their tap, after a line that says why the camera is asked for (S1.70b). The picture is made smaller until it fits the limit (`captureWithinLimit`); the file the camera
// writes to the app's cache is deleted as soon as it is read (S1.70b: a picture stays only where its caller keeps it, the encrypted store for task evidence).
import { useEffect, useRef, useState } from 'react';
import { Modal, StyleSheet, View } from 'react-native';
import { theme } from '@erp/mobile-theme';
import { CameraView, useCameraPermissions } from 'expo-camera';
import { File } from 'expo-file-system';
import type { CameraView as CameraViewType } from 'expo-camera';
import { captureWithinLimit, fromBase64 } from '@erp/mobile-api-client';
import type { PickResult } from './port';
import { Body, Button, useLook } from '../shell/ui';

interface Request {
  limitBytes: number;
  done: (result: PickResult) => void;
}

let pending: Request | null = null;
let taken = 0;
const listeners = new Set<() => void>();

/** Asks the host to show the camera; resolves when the person took a picture or cancelled. Only one capture at a time. */
export function askCapture(limitBytes: number): Promise<PickResult> {
  return new Promise((resolve) => {
    if (pending) {
      resolve({ kind: 'failed' });
      return;
    }
    pending = { limitBytes, done: (r) => { pending = null; for (const l of listeners) l(); resolve(r); } };
    for (const l of listeners) l();
  });
}

/** Deletes the picture file the camera wrote to the cache (the bytes are already in memory). */
export function dropCacheFile(uri: string): void {
  try {
    new File(uri).delete();
  } catch {
    /* already gone; the system clears the cache anyway */
  }
}

/** One picture as base64 text; the file the camera wrote for it is deleted at once (R-2310). */
export async function takePicture(camera: CameraViewType | null, options: { quality: number; skipProcessing?: boolean }): Promise<string | null> {
  const photo = await camera?.takePictureAsync({ base64: true, shutterSound: false, ...options });
  if (photo) dropCacheFile(photo.uri);
  return photo?.base64 ?? null;
}

export function CaptureHost() {
  const { t } = useLook();
  const [, force] = useState(0);
  const camera = useRef<CameraViewType>(null);
  const [permission, requestPermission] = useCameraPermissions();
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    const l = () => force((n) => n + 1);
    listeners.add(l);
    return () => { listeners.delete(l); };
  }, []);
  const request = pending;
  if (!request) return null;
  const mayAsk = permission !== null && !permission.granted && permission.canAskAgain;
  const cancel = () => request.done({ kind: 'cancelled' });
  const take = async () => {
    setBusy(true);
    try {
      const result = await captureWithinLimit(async (quality) => {
        const photo = await camera.current?.takePictureAsync({ base64: true, quality, shutterSound: false });
        const bytes = photo?.base64 ? fromBase64(photo.base64) : null;
        if (photo?.uri) dropCacheFile(photo.uri);
        if (!photo || !bytes) throw new Error('no picture');
        return { uri: photo.uri, bytes };
      }, request.limitBytes);
      request.done(result.ok ? { kind: 'file', file: { name: `photo-${(taken += 1)}.jpg`, contentType: 'image/jpeg', bytes: result.capture.bytes } } : { kind: 'too_large' });
    } catch {
      request.done({ kind: 'failed' });
    } finally {
      setBusy(false);
    }
  };
  return (
    <Modal visible animationType="slide" onRequestClose={cancel}>
      <View style={styles.full}>
        {permission?.granted ? <CameraView ref={camera} style={styles.camera} facing="back" /> : <View style={styles.camera}><Body>{t(mayAsk ? 'fl.camera.why' : 'fl.camera.denied')}</Body></View>}
        <View style={styles.bar}>
          {permission?.granted ? <Button label={t('fl.camera.take')} busy={busy} onPress={() => { void take(); }} /> : null}
          {mayAsk ? <Button label={t('fl.camera.allow')} onPress={() => { void requestPermission(); }} /> : null}
          <Button label={t('fl.camera.cancel')} secondary onPress={cancel} />
        </View>
      </View>
    </Modal>
  );
}

const styles = StyleSheet.create({
  full: { flex: 1 },
  camera: { flex: 1, justifyContent: 'center', padding: theme.scale.space4 },
  bar: { padding: theme.scale.space4, gap: theme.scale.space3 },
});
