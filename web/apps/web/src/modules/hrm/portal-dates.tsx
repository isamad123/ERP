// The Hijri date beside the ordinary one on the person's own pages (G14, R-3696; FR-HRM-SSP-08, ruling R-379). This small part wraps the screens of My space and is loaded with the
// screen declarations, so it imports no screen. The server gives the person's switch and the company's correction and calendar; until it answers only the ordinary date shows.
import { useQuery } from '@tanstack/react-query';
import type { ComponentType } from 'react';
import { HijriDates } from '@erp/i18n';
import { meApi } from '../../api/me';
import { useShell } from '../../shell/context';

export const DATE_DISPLAY_KEY = ['hrm', 'me', 'date-display'] as const;

export function useDateDisplay() {
  const { can } = useShell();
  return useQuery({ queryKey: DATE_DISPLAY_KEY, queryFn: ({ signal }) => meApi.dateDisplay(signal), enabled: can('hrm.employments.read'), retry: false, staleTime: 60_000 });
}

/** Wraps a screen of My space: its dates follow the person's switch. */
export function withOwnDates(Screen: ComponentType): ComponentType {
  return function OwnDates() {
    const display = useDateDisplay().data;
    return <HijriDates hijri={display?.hijri ? { offsetDays: display.offsetDays, method: display.method } : null}><Screen /></HijriDates>;
  };
}
