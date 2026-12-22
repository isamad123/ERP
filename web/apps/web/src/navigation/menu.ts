// A menu entry as the server serves it (slice S1.78b; GET /api/kernel/menu): each module declares its screens in its Access/menu.json,
// and the web puts its component and icon to them. A new module adds nothing to the shell.
export interface MenuEntry {
  id: string;
  /** Route pattern (react-router). */
  path: string;
  /** A key of the lazy menu catalogue (messages/menu.{en,ur}.json). */
  labelKey: string;
  /** A name of modules/menu-icons.ts. */
  icon: string;
  group?: string | null;
  permission?: string | null;
  orPermissions?: readonly string[] | null;
  feature?: string | null;
  allowedWhenLocked?: boolean | null;
  /** Only in the manifest (never served): the slice that builds a screen without a component, and the tables whose labels it shows. */
  comesWith?: string;
  tables?: string[];
}
