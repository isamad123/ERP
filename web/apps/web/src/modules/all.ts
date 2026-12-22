// Everything the web adds to the server's menu (slice S1.78b): the module components, the icons and the menu texts, plus the home tiles
// and approval cards the modules register as they load. The shell loads this chunk beside the menu, so a new module or screen is added
// here (or in its module file) and never grows the shell.
import { registerMessages } from '@erp/i18n';
import menuEn from '@erp/i18n/messages/menu.en.json';
import menuUr from '@erp/i18n/messages/menu.ur.json';
import type { MenuEntry } from '../navigation/menu';
import type { ScreenDeclaration } from '../navigation/screens';
import { declareScreens, type ScreenComponents } from './declare';
import { hrmComponents } from './hrm';
import { kernelComponents } from './kernel';

registerMessages({ en: menuEn, ur: menuUr });

const components: ScreenComponents = { ...kernelComponents, ...hrmComponents };

export function screensFrom(entries: readonly MenuEntry[]): ScreenDeclaration[] {
  return declareScreens(entries, components);
}
