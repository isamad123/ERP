// The executive indicators' names and definitions on the phone are the server catalogue's own words (slice S1.69d, FR-HRM-WSP-31): a drift fails here, never on a phone.
import { spawnSync } from 'node:child_process';
import { join } from 'node:path';

describe('executive texts', () => {
  it('WSP-31: the phone texts of the indicators equal the server catalogue (node scripts/exec-texts.mjs --check)', () => {
    const script = join(__dirname, '..', '..', '..', '..', 'scripts', 'exec-texts.mjs');
    const run = spawnSync(process.execPath, [script, '--check'], { encoding: 'utf8' });
    expect(run.stderr).toBe('');
    expect(run.status).toBe(0);
  });
});
