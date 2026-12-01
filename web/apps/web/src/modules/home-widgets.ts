// The widget host of the home page (slice S1.26a Build item 5; FR-HRM-SSP-01): a module registers a small tile with the permission and licence feature it needs, and the home page shows the
// tiles the signed-in person may see. Widgets are loaded lazily, so a module's tile code is not part of the shell. Configurable widgets by role and customer are Release 1.1 (SSP-06, SSP-11).
import type { ComponentType, LazyExoticComponent } from 'react';

export interface HomeWidget {
  id: string;
  /** The permission the person needs; none means everyone. */
  permission?: string;
  /** The component draws one `<li className="erp-tile">`. */
  component: LazyExoticComponent<ComponentType>;
}

const widgets: HomeWidget[] = [];

/** Adds a widget once (a second registration of the same id is ignored). */
export function registerHomeWidget(widget: HomeWidget): void {
  if (!widgets.some((w) => w.id === widget.id)) widgets.push(widget);
}

export const homeWidgets = (): readonly HomeWidget[] => widgets;
