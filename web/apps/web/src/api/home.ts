// The home page set-up per role (slice S1.91, FR-HRM-SSP-06): the signed-in person's own arrangement and the administrator's set-ups.
import { requestJson } from './client';

export interface HomeTile { id: string; shown: boolean }
export interface HomeWelcome { en: string; ur: string }
export interface HomeRole { id: string; code: string; name: Record<string, string> }
/** It only arranges: a tile or link shows only when the person may use it. */
export interface MyHomeLayout { role: HomeRole; tiles: HomeTile[]; links: string[]; welcome: HomeWelcome | null }

export interface HomeLayoutItem {
  roleId: string;
  position: number;
  tiles: HomeTile[];
  cards: HomeTile[];
  links: string[];
  welcome: HomeWelcome | null;
  language: string | null;
  rowVersion: number;
}

export interface HomeSetup { layouts: HomeLayoutItem[]; roles: HomeRole[]; mayChange: boolean }

export interface HomeLayoutWrite {
  tiles: HomeTile[];
  cards: HomeTile[];
  links: string[];
  welcome: HomeWelcome | null;
  language: string | null;
  rowVersion?: number;
}

export const homeApi = {
  mine: () => requestJson<{ layout: MyHomeLayout | null }>('GET', '/api/kernel/home'),
  setup: () => requestJson<HomeSetup>('GET', '/api/cfg/home-setup'),
  save: (roleId: string, body: HomeLayoutWrite) => requestJson<HomeSetup>('PUT', `/api/cfg/home-setup/${roleId}`, { body }),
  order: (roles: { roleId: string; rowVersion: number }[]) => requestJson<HomeSetup>('PUT', '/api/cfg/home-setup/order', { body: { roles } }),
  remove: (roleId: string, rowVersion: number) => requestJson<HomeSetup>('DELETE', `/api/cfg/home-setup/${roleId}?rowVersion=${rowVersion}`),
};
