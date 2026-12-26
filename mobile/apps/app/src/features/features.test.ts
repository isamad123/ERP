// S1.78c item 8 (CR-171): the functions of a build. The store build carries every function reachable before the diet, registered through the same entry points in
// the same order; a private build names fewer and imports only those (the others are not in its bundle); the choice is refused where it would be wrong.
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { assetsOfflineFeatures } from '../assets/register';
import { attendanceOfflineFeatures } from '../attendance/register';
import { benefitsOfflineFeatures } from '../benefits/register';
import { casesOfflineFeatures } from '../cases/register';
import { directoryOfflineFeatures } from '../directory/register';
import { documentsOfflineFeatures } from '../documents/register';
import { exitOfflineFeatures } from '../exit/register';
import { jobsOfflineFeatures } from '../jobs/register';
import { learningOfflineFeatures } from '../learning/register';
import { leaveOfflineFeatures } from '../leave/register';
import { newsOfflineFeatures } from '../news/register';
import { payOfflineFeatures } from '../pay/register';
import { performanceOfflineFeatures } from '../performance/register';
import { profileOfflineFeatures } from '../profile/register';
import { requestsOfflineFeatures } from '../requests/register';
import { searchOfflineFeatures } from '../search/register';
import { tasksOfflineFeatures } from '../tasks/register';
import { trailsOfflineFeatures } from '../trails/register';
import { workspaceOfflineFeatures } from '../workspace/register';
import { SERVICES, ScreenRegistry, TABS } from '../shell/navigation';
import type { ShellRuntime } from '../shell/runtime';
import { FEATURES, LEFT_OUT, OFFLINE, TechnologyCheck } from './chosen.g';
import type { FeaturePorts } from './types';

const script = join(__dirname, '..', '..', '..', '..', 'scripts', 'features.mjs');

function registered(): string[] {
  const screens = new ScreenRegistry();
  const shell = { screens, registerPreparer: () => undefined, onForget: () => undefined, companions: [] } as unknown as ShellRuntime;
  const ports = { clock: { now: () => new Date(0) }, location: {}, files: {}, language: () => 'en', newId: () => 'id', proof: {} } as unknown as FeaturePorts;
  for (const feature of FEATURES) feature.register(shell, ports);
  return [...TABS, ...SERVICES].map((d) => d.code).concat(['leave.decision', 'documents.letters']).filter((code) => screens.has(code));
}

function generate(env: Partial<Record<'ERP_DISTRIBUTION' | 'ERP_FEATURES' | 'ERP_TECHNOLOGY_CHECK' | 'ERP_WITHOUT_TRAILS', string>>): { status: number | null; text: string; error: string } {
  const out = join(mkdtempSync(join(tmpdir(), 'features-')), 'chosen.g.ts');
  const childEnv: Record<string, string> = { PATH: process.env.PATH ?? '' };
  for (const [key, value] of Object.entries(env)) if (value !== undefined) childEnv[key] = value;
  const run = spawnSync(process.execPath, [script, '--out', out], { env: childEnv as unknown as NodeJS.ProcessEnv, encoding: 'utf8' });
  let text = '';
  try { text = readFileSync(out, 'utf8'); } catch { /* refused: nothing written */ }
  return { status: run.status, text, error: run.stderr };
}

describe('S1.78c functions of a build (CR-171)', () => {
  it('the store build carries all nineteen functions and every screen (S1.71c adds assets, exit and own grievances, S1.81e the work-time trail)', () => {
    expect(FEATURES.map((f) => f.code)).toEqual(['attendance', 'leave', 'tasks', 'profile', 'documents', 'pay', 'learning', 'performance', 'jobs', 'benefits', 'requests', 'announcements', 'directory', 'search', 'workspace', 'assets', 'exit', 'cases', 'trails']);
    expect(LEFT_OUT).toEqual([]);
    expect(registered()).toEqual(['attendance', 'tasks', 'leave', 'profile', 'payslips', 'documents', 'requests', 'learning', 'performance', 'announcements', 'directory', 'search', 'jobs', 'benefits', 'tax', 'assets', 'exit', 'cases', 'trails', 'leave.decision', 'documents.letters']);
  });

  it('R-1802: the functions that remember an accepted location notice (attendance, field tasks) register how they forget it when another person takes the phone (S1.81e: the trail too)', () => {
    const forgets = (code: string): number => {
      let n = 0;
      const shell = { screens: new ScreenRegistry(), registerPreparer: () => undefined, onForget: () => { n += 1; }, companions: [] } as unknown as ShellRuntime;
      FEATURES.find((f) => f.code === code)?.register(shell, { clock: { now: () => new Date(0) }, location: {}, files: {}, language: () => 'en', newId: () => 'id', proof: {} } as unknown as FeaturePorts);
      return n;
    };
    expect([forgets('attendance'), forgets('tasks'), forgets('trails')]).toEqual([1, 1, 1]);
  });

  it('the offline matrix is the same list in the same order as before', () => {
    expect(OFFLINE).toEqual([
      ...attendanceOfflineFeatures, ...tasksOfflineFeatures, ...leaveOfflineFeatures, ...profileOfflineFeatures, ...documentsOfflineFeatures,
      ...payOfflineFeatures, ...learningOfflineFeatures, ...performanceOfflineFeatures, ...jobsOfflineFeatures, ...benefitsOfflineFeatures,
      ...requestsOfflineFeatures, ...newsOfflineFeatures, ...directoryOfflineFeatures, ...searchOfflineFeatures, ...workspaceOfflineFeatures,
      ...assetsOfflineFeatures, ...exitOfflineFeatures, ...casesOfflineFeatures, ...trailsOfflineFeatures,
    ]);
  });

  it('a private build that names fewer functions imports only those; the others are named as left out', () => {
    const { status, text } = generate({ ERP_DISTRIBUTION: 'private', ERP_FEATURES: 'leave, attendance,profile' });
    expect(status).toBe(0);
    expect(text).toContain("import { feature as attendance } from './attendance';");
    expect(text).toContain("import { feature as leave } from './leave';");
    expect(text).toContain("import { feature as profile } from './profile';");
    for (const code of ['tasks', 'documents', 'pay', 'learning', 'performance', 'jobs', 'benefits', 'requests', 'announcements', 'directory', 'search', 'workspace', 'assets', 'exit', 'cases', 'trails']) expect(text).not.toContain(`from './${code}'`);
    expect(text).toContain('export const FEATURES: readonly AppFeature[] = [attendance, leave, profile];');
    expect(text).toContain('export const LEFT_OUT: readonly string[] = ["tasks", "documents", "pay", "learning", "performance", "jobs", "benefits", "requests", "announcements", "directory", "search", "workspace", "assets", "exit", "cases", "trails"];');
  });

  it('without a list, or in the store build, every function is carried', () => {
    const envs: Partial<Record<'ERP_DISTRIBUTION', string>>[] = [{}, { ERP_DISTRIBUTION: 'store' }, { ERP_DISTRIBUTION: 'private' }];
    for (const env of envs) {
      const { status, text } = generate(env);
      expect(status).toBe(0);
      expect(text).toContain('export const LEFT_OUT: readonly string[] = [];');
    }
  });

  it('FR-HRM-MSEC-16 (S1.76b, R-2310): a released app does not hold the technology check; only the package of the device workflow does', () => {
    expect(TechnologyCheck).toBeNull();
    const released: Partial<Record<'ERP_DISTRIBUTION' | 'ERP_FEATURES' | 'ERP_TECHNOLOGY_CHECK', string>>[] = [{}, { ERP_DISTRIBUTION: 'private' }, { ERP_DISTRIBUTION: 'private', ERP_FEATURES: 'leave' }, { ERP_TECHNOLOGY_CHECK: '0' }];
    for (const env of released) {
      const { text } = generate(env);
      expect(text).toContain('export const TechnologyCheck: TechnologyCheckScreen | null = null;');
      expect(text).not.toContain('SpikeScreen');
    }
    const { text } = generate({ ERP_TECHNOLOGY_CHECK: '1' });
    expect(text).toContain("import { SpikeScreen } from '../SpikeScreen';");
    expect(text).toContain('| null = SpikeScreen;');
  });

  it('S1.81e, CR-199 section 5 item 10: either distribution can be built without the trail, and its service and permissions follow the same choice', () => {
    // eslint-disable-next-line @typescript-eslint/no-require-imports -- the config plugin is plain JavaScript
    const { withoutTrails } = require('../../plugins/erp-trail.js') as { withoutTrails: (env: object) => boolean };
    for (const [env, without] of [
      [{}, false], [{ ERP_WITHOUT_TRAILS: '1' }, true], [{ ERP_DISTRIBUTION: 'private' }, false], [{ ERP_DISTRIBUTION: 'private', ERP_FEATURES: 'leave, trails' }, false],
      [{ ERP_DISTRIBUTION: 'private', ERP_FEATURES: 'leave' }, true], [{ ERP_DISTRIBUTION: 'private', ERP_FEATURES: 'leave,trails', ERP_WITHOUT_TRAILS: '1' }, true],
    ] as const) {
      expect(withoutTrails(env)).toBe(without);
      const { status, text } = generate(env);
      expect([status, text.includes("from './trails'")]).toEqual([0, !without]);
    }
  });

  it('a list in a store build, an unknown function or an empty list is refused and nothing is written', () => {
    expect(generate({ ERP_FEATURES: 'leave' })).toMatchObject({ status: 1, text: '' });
    expect(generate({ ERP_FEATURES: 'leave' }).error).toContain('only for ERP_DISTRIBUTION=private');
    expect(generate({ ERP_DISTRIBUTION: 'private', ERP_FEATURES: 'leave,payroll' }).error).toContain('unknown functions: payroll');
    expect(generate({ ERP_DISTRIBUTION: 'private', ERP_FEATURES: ' , ' })).toMatchObject({ status: 1, text: '' });
  });
});
