// The phone's file chooser and camera (slice S1.68c; R-1117). The chooser is the system's document picker: the person picks the file, so no storage permission is needed and the app never
// browses the phone's files. A picked file is copied to the cache by the picker, read once into memory, and the copy is deleted at once. The camera is the in-app capture screen (camera.tsx).
import * as DocumentPicker from 'expo-document-picker';
import { File, Paths } from 'expo-file-system';
import * as Crypto from 'expo-crypto';
import * as Sharing from 'expo-sharing';
import type { FilePort, PickResult } from './port';
import { askCapture } from './camera';

async function readAndDelete(uri: string): Promise<Uint8Array> {
  const file = new File(uri);
  try {
    return new Uint8Array(await file.arrayBuffer());
  } finally {
    try {
      file.delete();
    } catch {
      /* the cache is cleared by the system anyway */
    }
  }
}

export const phoneFiles: FilePort = {
  async pick(types, limitBytes): Promise<PickResult> {
    try {
      const result = await DocumentPicker.getDocumentAsync({ type: types, copyToCacheDirectory: true, multiple: false });
      const asset = result.canceled ? null : result.assets[0];
      if (!asset) return { kind: 'cancelled' };
      if (typeof asset.size === 'number' && asset.size > limitBytes) {
        try {
          new File(asset.uri).delete(); // the picker's copy goes at once (review S1.70b L6)
        } catch {
          /* the cache is cleared by the system anyway */
        }
        return { kind: 'too_large' };
      }
      const bytes = await readAndDelete(asset.uri);
      if (bytes.length > limitBytes) return { kind: 'too_large' };
      return { kind: 'file', file: { name: asset.name, contentType: asset.mimeType ?? null, bytes } };
    } catch {
      return { kind: 'failed' };
    }
  },
  capture: (limitBytes) => askCapture(limitBytes),
  async share(picked) {
    // A copy with a plain name in the cache, offered to the system's share sheet, and deleted after. The name never carries more than the file's own name.
    const copy = new File(Paths.cache, `share-${Crypto.randomUUID()}-${picked.name.replace(/[^A-Za-z0-9._-]/g, '_')}`);
    try {
      copy.create({ overwrite: true });
      copy.write(picked.bytes);
      await Sharing.shareAsync(copy.uri, picked.contentType ? { mimeType: picked.contentType } : undefined);
      return 'shared';
    } catch {
      return 'failed';
    } finally {
      try {
        copy.delete();
      } catch {
        /* the cache is cleared by the system anyway */
      }
    }
  },
};
