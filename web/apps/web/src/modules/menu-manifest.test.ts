// Slice S1.78b (web menu as data): the server's menu manifests and the web's components and menu texts stay in step.
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/en.json';
import menuEn from '@erp/i18n/messages/menu.en.json';
import menuUr from '@erp/i18n/messages/menu.ur.json';
import kernelMenu from '../../../../../src/Platform/Erp.Kernel.Infrastructure/Access/menu.json';
import hrmMenu from '../../../../../src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/menu.json';
import workflow from '../../../../../src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/workflow.json';
import { matchPath } from 'react-router';
import type { MenuEntry } from '../navigation/menu';
import { MOVED } from '../navigation/ScreenRoutes';
import { hrmComponents } from './hrm';
import { kernelComponents } from './kernel';
import { MENU_ICONS } from './menu-icons';

const modules: [string, readonly MenuEntry[], object][] = [['kernel', kernelMenu.screens, kernelComponents], ['hrm', hrmMenu.screens, hrmComponents]];

describe.each(modules)('S1.78b the %s menu manifest', (_, screens, components) => {
  it('has a component for every screen not waiting for a later slice, and no component without a screen', () => {
    const built = screens.filter((s) => !s.comesWith).map((s) => s.id).sort();
    expect(Object.keys(components).sort()).toEqual(built);
  });

  it('names only known icons and menu texts in both languages, none of them in the shell catalogue', () => {
    for (const screen of screens) {
      expect(MENU_ICONS[screen.icon], `${screen.id}: icon ${screen.icon}`).toBeTruthy();
      expect((menuEn as Record<string, string>)[screen.labelKey], `${screen.id}: English ${screen.labelKey}`).toBeTruthy();
      expect((menuUr as Record<string, string>)[screen.labelKey], `${screen.id}: Urdu ${screen.labelKey}`).toBeTruthy();
      expect(Object.keys(en), `${screen.labelKey} must not ship in the shell`).not.toContain(screen.labelKey);
    }
  });
});

// S1.95 (R-2905, FR-HRM-NTF-07): notices and the approvals inbox open the link of the document, so it must be a page, or an old address that leads to one.
describe('S1.95 the links of the approval types', () => {
  const paths = [...kernelMenu.screens, ...hrmMenu.screens].map((s) => s.path);
  const page = (address: string) => paths.some((p) => matchPath(p, address));
  /** Known to have no page: an employment event is seen on the employee's page, whose address the server does not name here; the exception over the headcount is S1.96's. */
  const NONE = ['hrm.employment_event', 'hrm.strength_exception'];

  it('FR-HRM-NTF-07 lead to a page for every type, except the two named', () => {
    const lost = workflow.document_types.filter((type) => {
      const address = type.link.replace(/\{[a-z_]+\}/g, 'x').split('?')[0]!;
      const to = MOVED.find(([from]) => matchPath(from, address))?.[1];
      return !page(to ? to.replace(/:\w+\??/g, 'x') : address);
    });
    expect(lost.map((type) => type.code).sort()).toEqual(NONE);
  });

  it('sends every old address to a page', () => {
    for (const [from, to] of MOVED) expect(page(to.replace(/:\w+\??/g, 'x')), from).toBe(true);
    for (const [from] of MOVED) expect(page(from.replace(/:\w+\??/g, 'x')), `${from} has a page of its own now`).toBe(false);
  });
});
