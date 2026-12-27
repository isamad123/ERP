// The home page set-up per role (slice S1.91, FR-HRM-SSP-06, -11; R-2740 to R-2746): which tiles and phone cards a role sees first, its quick links,
// welcome text and starting language, and the order of roles that decides for a person with several. It only arranges: it gives no access. The
// server checks every change; phone card codes are the app's, tile ids are those the modules registered.
import { useState, type ReactNode } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ArrowDown, ArrowUp, Plus, Trash2 } from 'lucide-react';
import { Button, CheckboxField, Dialog, EmptyState, ErrorPanel, IconButton, PageHeader, SelectField, Skeleton, TextAreaField, useToast } from '@erp/ui';
import { registerMessages, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import en from '@erp/i18n/messages/homeSetup.en.json';
import ur from '@erp/i18n/messages/homeSetup.ur.json';
import { useDocumentTitle } from '@erp/engine';
import { ApiProblem } from '../../api/client';
import { homeApi, type HomeLayoutItem, type HomeLayoutWrite, type HomeRole, type HomeSetup, type HomeTile } from '../../api/home';
import { useShell } from '../../shell/context';
import { useServedScreens } from '../../shell/screens-query';
import { homeWidgets } from '../home-widgets';

registerMessages({ en, ur });

/** The phone's cards in its own order (mobile/apps/app/src/shell/widgets.ts `builtInWidgets`). */
export const PHONE_CARDS = ['check_in', 'quick_actions', 'waiting', 'leave_balance', 'notifications', 'payslip_notice', 'pending_sync', 'last_synced'] as const;
/** A person must always see what has not been sent yet, so no set-up hides this card. */
const ALWAYS_SHOWN = 'pending_sync';
const MAX_LINKS = 8;
const setupKey = ['cfg', 'home-setup'] as const;

/** The tiles the web can draw: the two of the home page itself and those the modules registered. */
export const knownTiles = () => ['approvals', 'unread', ...homeWidgets().map((w) => w.id)];

const roleName = (role: HomeRole, locale: string) => role.name[locale] ?? role.name.en ?? role.code;

function moved<T>(list: readonly T[], index: number, by: -1 | 1): T[] {
  const next = [...list];
  const [item] = next.splice(index, 1);
  next.splice(index + by, 0, item as T);
  return next;
}

export default function HomeSetupScreen() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can, writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  useDocumentTitle(t('home.setup.page.title'));
  const setup = useQuery({ queryKey: setupKey, queryFn: homeApi.setup, refetchOnMount: 'always' });
  const [editing, setEditing] = useState<string | null>(null);
  const [removing, setRemoving] = useState<HomeLayoutItem | null>(null);
  const [adding, setAdding] = useState<string | null>(null);
  const holds = writable && can('cfg.home_layouts.update');
  const mayChange = holds && setup.data?.mayChange === true;
  const problem = setup.error instanceof ApiProblem ? setup.error : null;

  const done = (next: HomeSetup, message: MessageKey | null) => {
    client.setQueryData(setupKey, next);
    void client.invalidateQueries({ queryKey: ['kernel', 'home'] });
    if (message) toast.success(t(message));
  };
  const failed = (error: unknown) => {
    void client.invalidateQueries({ queryKey: setupKey });
    toast.error(error instanceof ApiProblem ? t(error.key as MessageKey) : t('home.setup.page.loadError'));
  };

  const data = setup.data;
  const byId = new Map((data?.roles ?? []).map((r) => [r.id, r]));
  const layouts = data?.layouts ?? [];
  const free = (data?.roles ?? []).filter((r) => !layouts.some((l) => l.roleId === r.id));
  const editRole = editing ? byId.get(editing) : undefined;

  return (
    <div className="erp-page">
      <PageHeader title={t('home.setup.page.title')} description={t('home.setup.page.description')} />
      {setup.isPending && <Skeleton lines={4} />}
      {setup.isError && (
        <ErrorPanel message={problem?.status === 403 ? t('home.setup.page.denied') : t('home.setup.page.loadError')} reference={problem?.reference ?? null}
          action={<Button variant="primary" onPress={() => { void setup.refetch(); }}>{t('common.retry')}</Button>} />
      )}
      {data && (
        <div className="erp-stack">
          <p className="erp-muted">{t('home.setup.page.rule')}</p>
          {holds && !data.mayChange && <p>{t('home.setup.page.allCompanies')}</p>}
          {layouts.length === 0 && <EmptyState title={t('home.setup.page.none')}>{t('home.setup.page.none.body')}</EmptyState>}
          {layouts.length > 0 && (
            <ol className="erp-stack">
              {layouts.map((layout, i) => {
                const role = byId.get(layout.roleId);
                const name = role ? roleName(role, locale) : layout.roleId;
                const move = (by: -1 | 1) => { void homeApi.order(moved(layouts, i, by).map(({ roleId, rowVersion }) => ({ roleId, rowVersion }))).then((s) => done(s, null)).catch(failed); };
                return (
                  <li key={layout.roleId} className="erp-row erp-wrap">
                    <bdi>{name}</bdi>
                    {mayChange && <IconButton label={t('home.setup.up', { name })} icon={<ArrowUp size={18} aria-hidden="true" />} isDisabled={i === 0} onPress={() => move(-1)} />}
                    {mayChange && <IconButton label={t('home.setup.down', { name })} icon={<ArrowDown size={18} aria-hidden="true" />} isDisabled={i === layouts.length - 1} onPress={() => move(1)} />}
                    {mayChange && <Button variant="secondary" onPress={() => setEditing(layout.roleId)}>{t('home.setup.edit')}</Button>}
                    {mayChange && <Button variant="quiet" onPress={() => setRemoving(layout)}>{t('home.setup.remove')}</Button>}
                  </li>
                );
              })}
            </ol>
          )}
          {mayChange && free.length > 0 && (
            <div className="erp-row erp-wrap">
              <SelectField label={t('home.setup.role')} value={adding} onChange={setAdding} options={free.map((r) => ({ id: r.id, label: roleName(r, locale), detail: r.code }))} />
              <Button variant="primary" icon={<Plus size={18} aria-hidden="true" />} isDisabled={!adding} onPress={() => { setEditing(adding); setAdding(null); }}>{t('home.setup.add')}</Button>
            </div>
          )}
        </div>
      )}
      {editing && editRole && (
        <Editor role={editRole} existing={layouts.find((l) => l.roleId === editing)} onClose={() => setEditing(null)}
          onSaved={(s) => { done(s, 'home.setup.saved'); setEditing(null); }} />
      )}
      {removing && (
        <Dialog isOpen role="alertdialog" title={t('home.setup.remove.title', { role: byId.get(removing.roleId) ? roleName(byId.get(removing.roleId) as HomeRole, locale) : '' })}
          actions={() => (
            <>
              <Button variant="secondary" onPress={() => setRemoving(null)}>{t('home.setup.cancel')}</Button>
              <Button variant="danger" onPress={() => { void homeApi.remove(removing.roleId, removing.rowVersion).then((s) => done(s, 'home.setup.removed')).catch(failed).finally(() => setRemoving(null)); }}>{t('home.setup.remove')}</Button>
            </>
          )}>
          <p>{t('home.setup.remove.effect')}</p>
        </Dialog>
      )}
    </div>
  );
}

/** Saved ids first in their order, then every known one the set-up does not name (shown). An unknown saved id (a module not loaded) is kept. */
export function mergedTiles(saved: readonly HomeTile[], known: readonly string[]): HomeTile[] {
  return [...saved, ...known.filter((id) => !saved.some((t) => t.id === id)).map((id) => ({ id, shown: true }))];
}

function Editor({ role, existing, onClose, onSaved }: { role: HomeRole; existing: HomeLayoutItem | undefined; onClose: () => void; onSaved: (s: HomeSetup) => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { me } = useShell();
  const client = useQueryClient();
  const languages = (['en', 'ur'] as const).filter((l) => (me.languages?.enabled ?? ['en', 'ur']).includes(l));
  const screens = useServedScreens(true);
  const known = knownTiles();
  const [tiles, setTiles] = useState(() => mergedTiles(existing?.tiles ?? [], known));
  const [cards, setCards] = useState(() => mergedTiles(existing?.cards ?? [], PHONE_CARDS));
  const [links, setLinks] = useState<string[]>(() => [...(existing?.links ?? [])]);
  const [welcomeEn, setWelcomeEn] = useState(existing?.welcome?.en ?? '');
  const [welcomeUr, setWelcomeUr] = useState(existing?.welcome?.ur ?? '');
  const [language, setLanguage] = useState(() => languages.find((l) => l === existing?.language) ?? 'none');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const pages = (screens.data ?? []).filter((s) => s.group && s.id !== 'home' && !s.path.includes(':'));
  const pageName = (id: string) => { const s = pages.find((x) => x.id === id); return s ? t(s.labelKey) : id; };
  const text = (key: string) => t(key as MessageKey);

  const save = async () => {
    setBusy(true);
    setError(null);
    // A phone order equal to the app's own is no order: the app then keeps adding new cards where the product puts them.
    const changed = cards.some((c, i) => c.id !== PHONE_CARDS[i] || !c.shown) ? cards : [];
    const body: HomeLayoutWrite = {
      tiles, cards: changed, links, language: language === 'none' ? null : language,
      welcome: welcomeEn.trim() || welcomeUr.trim() ? { en: welcomeEn, ur: welcomeUr } : null,
      ...(existing ? { rowVersion: existing.rowVersion } : {}),
    };
    try {
      onSaved(await homeApi.save(role.id, body));
    } catch (problem) {
      // Somebody else changed it: read the current version, keep what was typed, so the next save works (R-2833).
      if (problem instanceof ApiProblem && problem.status === 409) await client.refetchQueries({ queryKey: setupKey });
      setError(problem instanceof ApiProblem ? t(problem.key as MessageKey) : t('home.setup.page.loadError'));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog isOpen drawer title={t('home.setup.edit.title', { role: roleName(role, locale) })} onOpenChange={(open) => { if (!open) onClose(); }}
      actions={() => (
        <>
          <Button variant="secondary" onPress={onClose}>{t('home.setup.cancel')}</Button>
          <Button variant="primary" isDisabled={busy} onPress={() => { void save(); }}>{t('home.setup.save')}</Button>
        </>
      )}>
      {error && <ErrorPanel message={error} />}
      <TextAreaField label={t('home.setup.welcome.en')} help={t('home.setup.welcome.help')} maxLength={500} value={welcomeEn} onChange={setWelcomeEn} />
      <TextAreaField label={t('home.setup.welcome.ur')} maxLength={500} value={welcomeUr} onChange={setWelcomeUr} />
      <SelectField label={t('home.setup.language')} help={t('home.setup.language.help')} value={language} onChange={setLanguage}
        options={[{ id: 'none', label: t('home.setup.language.none') }, ...languages.map((l) => ({ id: l, label: t(`users.language.${l}`) }))]} />
      <Ordered legend={t('home.setup.tiles')} help={t('home.setup.tiles.help')} ids={tiles.map((x) => x.id)} name={(id) => text(`home.tile.${id}`)}
        onMove={(i, by) => setTiles((l) => moved(l, i, by))}
        render={(id, label) => (known.includes(id)
          ? <CheckboxField label={label} isSelected={tiles.find((x) => x.id === id)?.shown !== false} onChange={(shown) => setTiles((l) => l.map((x) => (x.id === id ? { id, shown } : x)))} />
          : <span>{label}</span>)} />
      <Ordered legend={t('home.setup.quick')} help={t('home.setup.quick.help')} ids={links} name={pageName} onMove={(i, by) => setLinks((l) => moved(l, i, by))}
        remove={(id) => setLinks((l) => l.filter((x) => x !== id))} />
      {links.length < MAX_LINKS && (
        <SelectField label={t('home.setup.quick.add')} value={null} onChange={(id) => setLinks((l) => (l.includes(id) ? l : [...l, id]))}
          options={pages.filter((s) => !links.includes(s.id)).map((s) => ({ id: s.id, label: t(s.labelKey) }))} />
      )}
      <Ordered legend={t('home.setup.cards')} help={t('home.setup.cards.help')} ids={cards.map((x) => x.id)} name={(id) => text(`home.card.${id}`)} onMove={(i, by) => setCards((l) => moved(l, i, by))}
        render={(id, label) => (id === ALWAYS_SHOWN ? <span>{label}</span>
          : <CheckboxField label={label} isSelected={cards.find((x) => x.id === id)?.shown !== false} onChange={(shown) => setCards((l) => l.map((x) => (x.id === id ? { id, shown } : x)))} />)} />
    </Dialog>
  );
}

function Ordered({ legend, help, ids, name, onMove, remove, render }: {
  legend: string; help: string; ids: readonly string[]; name: (id: string) => string; onMove: (index: number, by: -1 | 1) => void;
  remove?: (id: string) => void; render?: (id: string, label: string) => ReactNode;
}) {
  const { t } = useText();
  return (
    <fieldset className="erp-stack">
      <legend>{legend}</legend>
      <p className="erp-small erp-muted">{help}</p>
      <ol className="erp-stack erp-home-order">
        {ids.map((id, i) => {
          const label = name(id);
          return (
            <li key={id} className="erp-row erp-wrap">
              {render ? render(id, label) : <span>{label}</span>}
              <IconButton label={t('home.setup.up', { name: label })} icon={<ArrowUp size={18} aria-hidden="true" />} isDisabled={i === 0} onPress={() => onMove(i, -1)} />
              <IconButton label={t('home.setup.down', { name: label })} icon={<ArrowDown size={18} aria-hidden="true" />} isDisabled={i === ids.length - 1} onPress={() => onMove(i, 1)} />
              {remove && <IconButton label={t('home.setup.remove.item', { name: label })} icon={<Trash2 size={18} aria-hidden="true" />} onPress={() => remove(id)} />}
            </li>
          );
        })}
      </ol>
    </fieldset>
  );
}
