// S1.74d (R-2694): the parameter of a link that names what a page opens.
import { afterEach, describe, expect, it } from 'vitest';
import { linked } from './linked';

afterEach(() => window.history.replaceState(null, '', '/'));

describe('FR-HRM-NTF-07 a link names what the page opens', () => {
  it('reads an id or a code, and takes anything else for no value', () => {
    window.history.replaceState(null, '', '/recruitment?offer=0192a000-0000-7000-8000-000000000001&tab=bonds&bad=../x&long=' + 'a'.repeat(81));
    expect(linked('offer')).toBe('0192a000-0000-7000-8000-000000000001');
    expect(linked('tab')).toBe('bonds');
    for (const none of ['bad', 'long', 'requisition']) expect(linked(none)).toBeNull();
  });
});
