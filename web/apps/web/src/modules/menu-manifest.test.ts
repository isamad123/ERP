// Slice S1.78b (web menu as data): the server's menu manifests and the web's components and menu texts stay in step.
import { describe, expect, it } from 'vitest';
import en from '@erp/i18n/messages/en.json';
import menuEn from '@erp/i18n/messages/menu.en.json';
import menuUr from '@erp/i18n/messages/menu.ur.json';
import kernelMenu from '../../../../../src/Platform/Erp.Kernel.Infrastructure/Access/menu.json';
import hrmMenu from '../../../../../src/Modules/Hrm/Erp.Hrm.Infrastructure/Access/menu.json';
import type { MenuEntry } from '../navigation/menu';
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
