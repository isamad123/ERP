// The camera writes each picture to the app's cache; the app reads it once into memory and deletes the file at once (S1.70b, S1.76b).
import { File } from 'expo-file-system';

/** Deletes the picture file the camera wrote to the cache (the bytes are already in memory). */
export function dropCacheFile(uri: string): void {
  try {
    new File(uri).delete();
  } catch {
    /* already gone; the system clears the cache anyway */
  }
}
