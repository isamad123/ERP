// Puts the components and icons of the web to the screen declarations of the server's menu manifests (slice S1.78b).
import type { ComponentType } from 'react';
import { FileText } from 'lucide-react';
import type { MessageKey } from '@erp/i18n';
import type { MenuEntry } from '../navigation/menu';
import type { MenuGroup, ScreenDeclaration } from '../navigation/screens';
import { MENU_ICONS } from './menu-icons';

export type ScreenComponents = Readonly<Record<string, ComponentType>>;

/** A declaration without a component opens "not available yet", so a screen the web does not know yet still shows in the menu. */
export function declareScreens(entries: readonly MenuEntry[], components: ScreenComponents): ScreenDeclaration[] {
  return entries.map((entry) => {
    const { labelKey, icon, group, permission, orPermissions, feature, allowedWhenLocked, comesWith, tables, ...rest } = entry;
    const component = components[entry.id];
    return {
      ...rest,
      labelKey: labelKey as MessageKey,
      icon: MENU_ICONS[icon] ?? FileText,
      ...(group ? { group: group as MenuGroup } : {}),
      ...(permission ? { permission } : {}),
      ...(orPermissions ? { orPermissions } : {}),
      ...(feature ? { feature } : {}),
      ...(typeof allowedWhenLocked === 'boolean' ? { allowedWhenLocked } : {}),
      ...(comesWith ? { comesWith } : {}),
      ...(tables ? { tables } : {}),
      ...(component ? { component } : {}),
    };
  });
}
