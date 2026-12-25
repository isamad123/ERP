// The summary before something is published (S1.74d2; FR-ADM-NAV-04, FR-ADM-NAV-07, R-2082).
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import { VersionChangesPanel } from './configure-changes';
import type { VersionChangeSummary } from '../../api/configure-changes';
import { json, shell, show as render } from './access-test-support';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function show(answer: VersionChangeSummary | null, kind: 'route' | 'template' | 'policy' = 'policy') {
  const asked: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    asked.push(url);
    return answer ? json(answer) : json({ title: 'errors.unexpected' }, 500);
  }));
  render('/', '/', <VersionChangesPanel kind={kind} versionId="v2" />, shell([]));
  return asked;
}

describe('FR-ADM-NAV-07 the summary before something is published', () => {
  it('lists where, what is in force and what is new', async () => {
    const asked = show({ against: 1, changes: [{ path: 'days', before: '20', after: '25' }, { path: 'line 3', before: null, after: 'Dear' }], more: true });
    const table = await screen.findByRole('table', { name: 'What this changes' });
    expect(within(table).getAllByRole('row').map((r) => r.textContent)).toEqual(['WhereIn forceNew', 'days2025', 'Line 3(nothing)Dear']);
    expect(screen.getByText('There are more changes than are listed here.')).toBeTruthy();
    expect(asked).toEqual(['/api/hrm/policy-versions/v2/changes']);
  });

  it('says that a first version is all new, and that an equal one changes nothing', async () => {
    show({ against: null, changes: [{ path: 'days', before: null, after: '20' }], more: false }, 'route');
    expect(await screen.findByText('This is the first version, so everything in it is new.')).toBeTruthy();
    expect(screen.queryByRole('table')).toBeNull();
    cleanup();
    show({ against: 4, changes: [], more: false }, 'template');
    expect(await screen.findByText(/the content is the same as in version 4/)).toBeTruthy();
  });

  it('does not stop the person when it cannot be loaded', async () => {
    show(null);
    expect(await screen.findByText(/The summary could not be loaded/)).toBeTruthy();
  });
});
