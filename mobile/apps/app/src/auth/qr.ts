// Reads a setup QR code from a photo (slice S1.65b item 6; ADR-mobile-stack finding 4: the camera's barcode scanner is off because it brings Google ML
// Kit, R-813). The photo is a small JPEG taken by expo-camera; `jpeg-js` (BSD-3-Clause) turns it into pixels and `jsqr` (Apache-2.0) finds the code, both
// pure JavaScript. The text then goes through `parseSetupQr`: only the documented `erp-setup:1;…` form is accepted.
import decode from 'jpeg-js/lib/decoder';
import jsQR from 'jsqr';

/** The largest picture decoded (pixels): a bigger one is refused rather than freezing the app. */
export const MAX_PIXELS = 4_000_000;

export function readQrFromJpeg(base64: string): string | null {
  try {
    const bytes = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
    const image = decode(bytes, { useTArray: true, formatAsRGBA: true, maxResolutionInMP: MAX_PIXELS / 1_000_000, maxMemoryUsageInMB: 64 });
    if (image.width * image.height > MAX_PIXELS) {
      return null;
    }
    const found = jsQR(new Uint8ClampedArray(image.data.buffer, image.data.byteOffset, image.data.byteLength), image.width, image.height, { inversionAttempts: 'attemptBoth' });
    return found?.data ?? null;
  } catch {
    return null;
  }
}
