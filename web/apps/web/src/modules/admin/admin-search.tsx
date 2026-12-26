// Search over the administration (slice S1.74d2, FR-ADM-NAV-01): settings, people, roles, fields, approval routes, templates, jobs, pages and help, opened directly. It asks the ordinary lists, so a person finds only
// what they may read; a list they may not read is not asked. There is no index of its own (the search service is Later).
import { useDeferredValue, useEffect, useRef, useState } from 'react';
import { useQueries, useQuery } from '@tanstack/react-query';
import { Dialog, Link, TextField } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { access } from '../../api/access';
import { customFieldsApi } from '../../api/config';
import { opsApi } from '../../api/ops';
import { routesApi } from '../../api/routes';
import { settingsApi } from '../../api/settings';
import { templatesApi } from '../../api/templates';
import { users } from '../../api/users';
import { nameOf, type Names } from '../../api/workflow';
import { hrefOf, menuFor, type ScreenDeclaration } from '../../navigation/screens';
import { useShell } from '../../shell/context';
import { findHelp } from './admin-help';
import './admin-help-messages';
import './admin-search.css';

type Kind = 'page' | 'setting' | 'user' | 'role' | 'field' | 'route' | 'template' | 'job' | 'help';
interface Hit { kind: Kind; name: string; href: string; words: string }
const MOST = 6;

const words = (...names: (Names | string | null | undefined)[]) => names.map((n) => (typeof n === 'string' ? n : Object.values(n ?? {}).join(' '))).join(' ').toLowerCase();

export default function AdminSearch({ screens, onClose }: { screens: readonly ScreenDeclaration[]; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can, facts } = useShell();
  const [text, setText] = useState('');
  const box = useRef<HTMLDivElement>(null);
  useEffect(() => { box.current?.querySelector('input')?.focus(); }, []); // the person asked to search
  const wanted = useDeferredValue(text.trim().toLowerCase());
  const ready = wanted.length >= 2;
  const e = encodeURIComponent;
  const hit = (kind: Kind, names: Names, code: string, href: string, more = ''): Hit => ({ kind, name: nameOf(names, locale) || code, href, words: words(names, code, more) });
  const lists: [string, () => Promise<Hit[]>][] = [
    ['cfg.setting_values.read', async () => (await settingsApi.list({})).map((s) => hit('setting', s.name ?? s.description, s.key, `/settings?key=${e(s.key)}`, words(s.description)))],
    ['iam.roles.read', async () => (await access.roles()).map((r) => hit('role', r.nameI18n, r.code, `/admin/roles/${r.id}`))],
    ['cfg.custom_field_defs.read', async () => (await Promise.all((await customFieldsApi.entities()).items.map(async (x) => (await customFieldsApi.list(x.entityType)).items))).flat()
      .map((f) => hit('field', f.label, f.fieldKey, `/settings/custom-fields?entity=${e(f.entityType)}`))],
    ['wf.workflow_definitions.read', async () => (await routesApi.list()).map((r) => hit('route', r.name, r.code, `/settings/approval-routes?route=${r.id}`))],
    ['doc.templates.read', async () => (await templatesApi.list()).map((r) => hit('template', r.nameI18n, r.code, `/settings/document-templates?template=${r.id}`))],
    ['job.runs.read', async () => (await opsApi.definitions()).map((j) => hit('job', j.name, j.code, '/admin/jobs', words(j.description)))],
  ];
  // The lists are short and are read once, when the first two letters are typed; people are many, so the server searches them.
  const asked = useQueries({ queries: lists.map(([permission, queryFn]) => ({ queryKey: ['adm', 'search', permission, locale], queryFn, enabled: ready && can(permission), staleTime: 60_000, retry: false })) });
  const people = useQuery({ queryKey: ['adm', 'search', 'people', wanted], queryFn: ({ signal }) => users.list({ search: wanted, limit: MOST }, signal), enabled: ready && can('iam.users.read'), retry: false });
  const parts = wanted.split(/\s+/);
  const matching = (list: Hit[]) => list.filter((h) => parts.every((p) => h.words.includes(p)));
  const pages = menuFor(screens, facts).flatMap((s) => s.entries).map((s): Hit => ({ kind: 'page', name: t(s.labelKey), href: hrefOf(s), words: t(s.labelKey).toLowerCase() }));
  const found: Hit[] = !ready ? [] : [
    ...matching(pages), ...asked.flatMap((q) => matching(q.data ?? [])),
    ...(people.data?.items ?? []).map((u): Hit => ({ kind: 'user', name: u.displayName, href: `/admin/users/${u.id}`, words: '' })),
    ...findHelp(wanted).map((topic): Hit => ({ kind: 'help', name: t(`adh.${topic}.title`), href: `/admin/help#${topic}`, words: '' })),
  ];
  const kinds = [...new Set(found.map((h) => h.kind))];
  const busy = [...asked, people].some((q) => q.isFetching);
  return (
    <Dialog title={t('ads.title')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}>
      <div className="erp-stack" ref={box}>
        <TextField label={t('ads.label')} help={t('ads.help')} value={text} onChange={setText} />
        <div role="status">{ready && !busy && found.length === 0 && t('ads.none')}{ready && [...asked, people].some((q) => q.isError) && <> {t('ads.failed')}</>}</div>
        {kinds.map((kind) => (
          <section key={kind} aria-labelledby={`ads-${kind}`}>
            <h3 id={`ads-${kind}`} className="erp-label">{t(`ads.kind.${kind}` as MessageKey)}</h3>
            <ul className="erp-search-hits">{found.filter((h) => h.kind === kind).slice(0, MOST).map((h) => <li key={h.href + h.name}><Link href={h.href} onPress={onClose}><bdi>{h.name}</bdi></Link></li>)}</ul>
          </section>
        ))}
      </div>
    </Dialog>
  );
}
