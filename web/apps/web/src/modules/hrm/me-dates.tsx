// The person's own switch for Hijri dates, on My profile (G14, R-3696; FR-HRM-SSP-08, ruling R-379). The ordinary date is always shown.
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { CheckboxField, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { meApi } from '../../api/me';
import { useShell } from '../../shell/context';
import { useRefusal } from './me-parts';
import { DATE_DISPLAY_KEY, useDateDisplay } from './portal-dates';
import './me-messages';

export function HijriChoice() {
  const { t } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const refusal = useRefusal();
  const client = useQueryClient();
  const display = useDateDisplay();
  const save = useMutation({
    mutationFn: (on: boolean) => meApi.setHijriDates(on),
    onSuccess: async () => { toast.success(t('me.hijri.saved')); await client.invalidateQueries({ queryKey: DATE_DISPLAY_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  if (!can('iam.self.manage') || !display.data) return null;
  return <CheckboxField label={t('me.hijri.label')} help={t('me.hijri.help')} isSelected={display.data.hijri} isDisabled={!writable || save.isPending} onChange={(on) => save.mutate(on)} />;
}
