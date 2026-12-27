// The server's menu with the module components put to it (S1.78b), one query shared by the shell and the home page's quick links (S1.91).
import { useQuery } from '@tanstack/react-query';
import { kernel } from '../api/kernel';

export const menuKey = ['kernel', 'menu'] as const;

/** Both arrive beside /me, so the first screen waits for no extra round trip. */
export function useServedScreens(enabled: boolean) {
  return useQuery({
    queryKey: menuKey,
    queryFn: async () => {
      const [menu, modules] = await Promise.all([kernel.menu(), import('../modules/all')]);
      return modules.screensFrom(menu.screens);
    },
    enabled,
    refetchInterval: 5 * 60_000,
  });
}
