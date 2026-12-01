// Parts shared by the separation screens (slice S1.25b): the refusal text of a failed call, the date shown in the reader's formats, the page buttons of a list and the exit catalogue.
import { useQuery } from '@tanstack/react-query';
import { Button } from '@erp/ui';
import { formatDate, useLocaleSettings, useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { separationsApi } from '../../api/separations';
import './separations-messages';

/** The words of a refusal: the server's text of its key, else a generic one (the server texts are localised there, never copied here). */
export function useRefusal(): (error: unknown) => string {
  const { t, server } = useText();
  return (error) => {
    if (error instanceof ApiProblem) return error.status === 0 ? t('sep.error.network') : server(error.key) ?? t('sep.error.generic');
    return t('sep.error.generic');
  };
}

/** The refusal's words for a banner: its title when it names no field, else the first message of a field the form does not show (a field the form shows has its own message). */
export function useGeneral(): (problem: ApiProblem | null, shown: readonly string[]) => string | null {
  const refusal = useRefusal();
  const { server } = useText();
  return (problem, shown) => {
    if (!problem) return null;
    const hidden = Object.entries(problem.fieldErrors).filter(([name]) => !shown.includes(name));
    if (Object.keys(problem.fieldErrors).length === 0) return refusal(problem);
    const first = hidden[0]?.[1][0];
    return first ? server(first) ?? refusal(problem) : null;
  };
}

/** A calendar date (`2026-12-03`) in the person's formats. */
export function useDay(): (date: string | null | undefined) => React.ReactNode {
  const { locale, timeZone, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  return (date) => (date ? <bdi>{formatDate(`${date}T12:00:00Z`, lang, timeZone, numbers)}</bdi> : null);
}

/** The reader's language as the two the product writes. */
export function useLang(): 'en' | 'ur' {
  return useLocaleSettings().locale === 'ur' ? 'ur' : 'en';
}

/** The exit kinds and the exit reasons for the forms (cached; the same for everybody who may read it). */
export function useCatalogue(enabled = true) {
  return useQuery({ queryKey: ['hrm', 'separation-catalogue'], queryFn: ({ signal }) => separationsApi.catalogue(signal), enabled, staleTime: 60_000 });
}

export function Pager({ page, pages, onChange }: { page: number; pages: number; onChange: (page: number) => void }) {
  const { t } = useText();
  if (pages <= 1) return null;
  return (
    <div className="erp-row erp-wrap">
      <Button variant="quiet" isDisabled={page <= 1} onPress={() => onChange(page - 1)}>{t('sep.page.previous')}</Button>
      <span>{t('sep.page.of', { page, pages })}</span>
      <Button variant="quiet" isDisabled={page >= pages} onPress={() => onChange(page + 1)}>{t('sep.page.next')}</Button>
    </div>
  );
}
