// The setup QR code read from a photo (S1.65b item 6) still works after the library diet of S1.78c (CR-171, R-1415: jsqr without its Shift_JIS table).
// The fixture is a version 3 QR code in byte mode, 296 px, saved as a JPEG of quality 85, as the camera's small capture is.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { encode } from 'jpeg-js';
import { parseSetupQr } from '@erp/mobile-api-client';
import { readQrFromJpeg } from './qr';

const fixture = readFileSync(join(__dirname, 'fixtures', 'setup-qr.jpg')).toString('base64');

describe('setup QR from a photo (S1.65b; S1.78c R-1415)', () => {
  it('reads the documented setup code from a JPEG photo', () => {
    const text = readQrFromJpeg(fixture);
    expect(text).toBe('erp-setup:1;host=erp.example.test');
    expect(parseSetupQr(text)).toEqual(expect.objectContaining({ host: 'erp.example.test' }));
  });

  it('a photo with no code, or bytes that are not a JPEG, give nothing', () => {
    const white = encode({ data: Buffer.alloc(64 * 64 * 4, 255), width: 64, height: 64 }, 85).data.toString('base64');
    expect(readQrFromJpeg(white)).toBeNull();
    expect(readQrFromJpeg(Buffer.from('not a picture').toString('base64'))).toBeNull();
  });
});
