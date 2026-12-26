// What uses a role, a group, a custom field, an option list, a template or a policy (S1.74d2; FR-ADM-NAV-06, R-2192): shown in the
// dialog that retires it, and folded on its page for whoever is about to change it. It informs; the server decides what may be retired.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { formatInteger, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { Banner, Skeleton } from '@erp/ui';
import { usesOf, type UsedKind } from '../../api/configure-changes';
import { nameOf } from '../../api/workflow';
import './configure-changes-messages';

export function UsesPanel({ kind, id }: { kind: UsedKind; id: string }) {
  const { t } = useText();
  return <section className="erp-stack" aria-label={t('uses.title')}><h3 className="erp-h3">{t('uses.title')}</h3><Uses kind={kind} id={id} /></section>;
}

/** Folded, and asked for only when it is opened. */
export function UsesFold({ kind, id }: { kind: UsedKind; id: string }) {
  const { t } = useText();
  const [open, setOpen] = useState(false);
  return (
    <details className="erp-card erp-config-card" onToggle={(e) => setOpen(e.currentTarget.open)}>
      <summary>{t('uses.title')}</summary>
      {open && <Uses kind={kind} id={id} />}
    </details>
  );
}

function Uses({ kind, id }: { kind: UsedKind; id: string }) {
  const { t } = useText();
  const { locale, numbers } = useLocaleSettings();
  const uses = useQuery({ queryKey: ['uses', kind, id], queryFn: () => usesOf(kind, id), staleTime: 0, gcTime: 0 });
  if (uses.isPending) return <Skeleton />;
  if (uses.isError) return <Banner tone="warning">{t('uses.failed')}</Banner>;
  if (uses.data.length === 0) return <p>{t('uses.none')}</p>;
  return (
    <ul>
      {uses.data.map((u) => (
        <li key={u.usedBy}>
          {t(`uses.${u.usedBy}` as MessageKey, { count: u.count })}
          {u.names.length > 0 && <>: {u.names.map((n, i) => <span key={i}>{i > 0 && (locale === 'ur' ? '، ' : ', ')}<bdi>{nameOf(n, locale)}</bdi></span>)}
            {u.count > u.names.length && <> {t('uses.more', { count: formatInteger(u.count - u.names.length, numbers) })}</>}</>}
        </li>
      ))}
    </ul>
  );
}
