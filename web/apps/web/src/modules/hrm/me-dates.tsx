// The Hijri date beside the ordinary one on the person's own pages (G14, R-3696; FR-HRM-SSP-08, ruling R-379): the person's own switch, on My profile. The ordinary date is always
// shown. The server gives the company's correction and calendar; until it answers, or when it does not, only the ordinary date shows.
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import type { ComponentType } from 'react';
import { CheckboxField, useToast } from '@erp/ui';
import { HijriDates, useText } from '@erp/i18n';
import { meApi } from '../../api/me';
import { useShell } from '../../shell/context';
import { useRefusal } from './me-parts';
import './me-messages';

const KEY = ['hrm', 'me', 'date-display'] as const;

function useDateDisplay() {
  const { can } = useShell();
  return useQuery({ queryKey: KEY, queryFn: ({ signal }) => meApi.dateDisplay(signal), enabled: can('hrm.employments.read'), retry: false, staleTime: 60_000 });
}

/** Wraps a screen of My space: its dates follow the person's switch. */
export function withOwnDates(Screen: ComponentType): ComponentType {
  return function OwnDates() {
    const display = useDateDisplay().data;
    return <HijriDates hijri={display?.hijri ? { offsetDays: display.offsetDays, method: display.method } : null}><Screen /></HijriDates>;
  };
}

export function HijriChoice() {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const display = useDateDisplay();
  const save = useMutation({
    mutationFn: (on: boolean) => meApi.setHijriDates(on),
    onSuccess: async () => { toast.success(t('me.hijri.saved')); await client.invalidateQueries({ queryKey: KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('iam.self.manage') || !display.data) return null;
  return <CheckboxField label={t('me.hijri.label')} help={t('me.hijri.help')} isSelected={display.data.hijri} isDisabled={!writable || save.isPending} onChange={(on) => save.mutate(on)} />;
}
