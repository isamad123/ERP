// Platform users (slice S1.17a Build item 3; FR-ADM-PLT-10, ruling Q3): who may use the console, with one role each. A platform
// administrator adds a person (the activation link is shown once to hand over privately), changes a role, disables or enables,
// resets a lost sign-in. Each change asks for a reason, kept in the platform audit. The server decides every rule (nobody acts on
// themselves, the last administrator is kept) and the screen shows its answer.
import { useEffect, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Plus } from 'lucide-react';
import { ActionMenu, Banner, Button, CopyButton, Dialog, EmptyState, ErrorPanel, PageHeader, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast } from '@erp/ui';
import { formatDateTime, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { consoleApi, ConsoleProblem, ROLES, type ActivationLink, type PlatformUser, type UserAnswer } from './api';
import { useConsoleSession } from './ConsoleApp';
import { useProblem } from './sign-in';
import '../modules/admin/users.css';

const KEY = ['platform', 'users'] as const;

type Pending = { kind: 'role' | 'disable' | 'enable' | 'reset'; user: PlatformUser } | null;

export default function UsersPage() {
  const { t } = useText();
  const { me } = useConsoleSession();
  const { locale, numbers } = useLocaleSettings();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const client = useQueryClient();
  const toast = useToast();
  const problem = useProblem();
  useEffect(() => { document.title = `${t('pc.users.title')} – ${t('pc.product')}`; }, [t]);
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => consoleApi.users(signal), refetchOnMount: 'always' });
  const [adding, setAdding] = useState(false);
  const [pending, setPending] = useState<Pending>(null);
  const [link, setLink] = useState<{ name: string; link: ActivationLink } | null>(null);
  const done = (answer: UserAnswer) => {
    void client.invalidateQueries({ queryKey: KEY });
    toast.success(t('pc.users.saved'));
    if (answer.activationLink) setLink({ name: answer.user.displayName, link: answer.activationLink });
  };
  const roleName = (role: string) => t(`pc.role.${role}` as MessageKey);
  const rows = list.data ?? [];
  const failure = list.error instanceof ConsoleProblem ? list.error : null;
  return (
    <div className="erp-page erp-stack">
      <PageHeader title={t('pc.users.title')} description={t('pc.users.description')}
        actions={<Button variant="primary" icon={<Plus size={18} aria-hidden="true" />} onPress={() => setAdding(true)}>{t('pc.users.add')}</Button>} />
      {list.isPending ? <Skeleton lines={5} /> : list.isError ? (
        <ErrorPanel message={failure?.status === 403 ? t('pc.users.denied') : t('pc.users.loadError')}
          action={<Button variant="primary" onPress={() => { void list.refetch(); }}>{t('pc.audit.search')}</Button>} />
      ) : rows.length === 0 ? <EmptyState title={t('pc.users.empty')} /> : (
        <ScrollRegion label={t('pc.users.title')}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{t('pc.users.title')}</caption>
            <thead><tr>
              <th scope="col">{t('pc.users.col.name')}</th><th scope="col">{t('pc.users.col.email')}</th><th scope="col">{t('pc.users.col.role')}</th>
              <th scope="col">{t('pc.users.col.status')}</th><th scope="col">{t('pc.users.col.activated')}</th><th scope="col">{t('pc.users.col.lastSignIn')}</th>
              <th scope="col">{t('pc.users.col.actions')}</th>
            </tr></thead>
            <tbody>
              {rows.map((u) => {
                const self = u.id === me?.id;
                const actions = self ? [] : [
                  { id: 'role', label: t('pc.users.action.role') },
                  u.status === 'active' ? { id: 'disable', label: t('pc.users.action.disable') } : { id: 'enable', label: t('pc.users.action.enable') },
                  ...(u.status === 'active' ? [{ id: 'reset', label: t('pc.users.action.reset') }] : []),
                  ...(u.status === 'active' && !u.activated ? [{ id: 'link', label: t('pc.users.action.link') }] : []),
                ];
                return (
                  <tr key={u.id}>
                    <th scope="row"><bdi>{u.displayName}</bdi> {self && <span className="erp-muted">{t('pc.users.you')}</span>}</th>
                    <td><bdi>{u.email}</bdi></td>
                    <td>{roleName(u.role)}</td>
                    <td>{u.locked ? <StatusChip status="blocked" label={t('pc.users.status.locked')} />
                      : <StatusChip status={u.status === 'active' ? 'active' : 'inactive'} label={t(u.status === 'active' ? 'pc.users.status.active' : 'pc.users.status.disabled')} />}</td>
                    <td>{u.activated ? t('pc.users.yes') : t('pc.users.no')}</td>
                    <td>{u.lastSignInAt ? formatDateTime(u.lastSignInAt, lang, 'UTC', numbers) : t('pc.users.never')}</td>
                    <td>{actions.length > 0 && (
                      <ActionMenu label={t('pc.users.actions', { name: u.displayName })} actions={actions} onAction={(id) => {
                        if (id === 'link') {
                          void consoleApi.newLink(u.id).then(done, (e: unknown) => toast.error(problem(e)));
                        } else {
                          setPending({ kind: id as 'role' | 'disable' | 'enable' | 'reset', user: u });
                        }
                      }} />
                    )}</td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </ScrollRegion>
      )}
      {adding && <AddDialog onClose={() => setAdding(false)} onDone={(a) => { setAdding(false); done(a); }} />}
      {pending && <ChangeDialog pending={pending} onClose={() => setPending(null)} onDone={(a) => { setPending(null); done(a); }} />}
      {link && (
        <Dialog title={t('pc.users.linkTitle', { name: link.name })} isOpen onOpenChange={(open) => { if (!open) setLink(null); }}>
          <div className="erp-stack">
            <p>{t('pc.users.linkBody', { when: formatDateTime(link.link.expiresAt, lang, 'UTC', numbers) })}</p>
            <p className="erp-console-link"><bdi className="erp-code" data-testid="activation-link">{link.link.url}</bdi></p>
            <CopyButton text={link.link.url} label={t('pc.users.linkCopy')} />
          </div>
        </Dialog>
      )}
    </div>
  );
}

function AddDialog({ onClose, onDone }: { onClose: () => void; onDone: (answer: UserAnswer) => void }) {
  const { t } = useText();
  const problem = useProblem();
  const [email, setEmail] = useState('');
  const [name, setName] = useState('');
  const [role, setRole] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const save = async () => {
    setBusy(true);
    setError(null);
    try { onDone(await consoleApi.createUser({ email, displayName: name, role: role ?? '' })); } catch (e) { setError(problem(e)); } finally { setBusy(false); }
  };
  return (
    <Dialog title={t('pc.users.add')} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pc.users.form.cancel')}</Button>
        <Button variant="primary" isPending={busy} isDisabled={!email || !name || !role} onPress={() => { void save(); }}>{t('pc.users.form.create')}</Button>
      </>)}>
      <div className="erp-stack">
        {error && <Banner tone="danger">{error}</Banner>}
        <TextField label={t('pc.users.form.email')} type="email" value={email} onChange={setEmail} isRequired />
        <TextField label={t('pc.users.form.name')} value={name} onChange={setName} isRequired />
        <SelectField label={t('pc.users.form.role')} value={role} onChange={setRole} isRequired options={ROLES.map((r) => ({ id: r, label: t(`pc.role.${r}` as MessageKey) }))} />
      </div>
    </Dialog>
  );
}

function ChangeDialog({ pending, onClose, onDone }: { pending: NonNullable<Pending>; onClose: () => void; onDone: (answer: UserAnswer) => void }) {
  const { t } = useText();
  const problem = useProblem();
  const { kind, user } = pending;
  const [role, setRole] = useState<string | null>(user.role);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const title = t(kind === 'role' ? 'pc.users.roleTitle' : kind === 'disable' ? 'pc.users.disableTitle' : kind === 'enable' ? 'pc.users.enableTitle' : 'pc.users.resetTitle', { name: user.displayName });
  const save = async () => {
    setBusy(true);
    setError(null);
    try {
      onDone(await (kind === 'role' ? consoleApi.changeRole(user.id, role ?? '', reason)
        : kind === 'reset' ? consoleApi.resetSignIn(user.id, reason)
        : consoleApi.changeStatus(user.id, kind === 'disable' ? 'disabled' : 'active', reason)));
    } catch (e) {
      setError(problem(e));
    } finally {
      setBusy(false);
    }
  };
  return (
    <Dialog title={title} isOpen onOpenChange={(open) => { if (!open) onClose(); }}
      actions={(close) => (<>
        <Button variant="secondary" onPress={close}>{t('pc.users.form.cancel')}</Button>
        <Button variant={kind === 'disable' || kind === 'reset' ? 'danger' : 'primary'} isPending={busy} isDisabled={!reason.trim() || (kind === 'role' && !role)}
          onPress={() => { void save(); }}>{t('pc.users.form.save')}</Button>
      </>)}>
      <div className="erp-stack">
        {error && <Banner tone="danger">{error}</Banner>}
        {kind === 'disable' && <p>{t('pc.users.disableBody')}</p>}
        {kind === 'reset' && <p>{t('pc.users.resetBody')}</p>}
        {kind === 'role' && <SelectField label={t('pc.users.form.role')} value={role} onChange={setRole} isRequired options={ROLES.map((r) => ({ id: r, label: t(`pc.role.${r}` as MessageKey) }))} />}
        <TextAreaField label={t('pc.users.form.reason')} help={t('pc.users.form.reasonHelp')} value={reason} onChange={setReason} isRequired maxLength={500} />
      </div>
    </Dialog>
  );
}
