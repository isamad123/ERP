// Writing the help articles (slice S1.96, FR-HRM-ERL-08; R-2921, R-2922): new, a new version in one language, publish, retire. The text of an article comes from people:
// it is shown only through the allow-list view, in the direction of the text itself.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, Dialog, EmptyState, ErrorPanel, ScrollRegion, SelectField, Skeleton, StatusChip, TextAreaField, TextField, useToast, type Status } from '@erp/ui';
import { useText, type MessageKey } from '@erp/i18n';
import { helpdeskApi, type Article, type ArticleRow } from '../../api/helpdesk';
import { useShell } from '../../shell/context';
import { RichTextView } from '../recruitment/rich-text';
import { HELPDESK_KEY, useHelpdeskFormat, useHelpdeskRefusal } from './helpdesk-parts';

const TONE: Record<string, Status> = { draft: 'draft', published: 'approved', retired: 'inactive' };

/** Text typed without any tag becomes paragraphs; text with tags is sent as typed, the server keeps its allow-list (R-2921). */
export function articleHtml(text: string): string {
  const clean = text.trim();
  if (/<[a-z/]/i.test(clean)) return clean;
  const escape = (s: string) => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
  return clean.split(/\n\s*\n/).map((p) => `<p>${escape(p.trim()).replace(/\n/g, '<br>')}</p>`).join('');
}

export default function Articles({ company }: { company: string }) {
  const { t } = useText();
  const f = useHelpdeskFormat();
  const refusal = useHelpdeskRefusal();
  const { writable } = useShell();
  const toast = useToast();
  const client = useQueryClient();
  const [writing, setWriting] = useState<ArticleRow | 'new' | null>(null);
  const [reading, setReading] = useState<ArticleRow | null>(null);
  const list = useQuery({ queryKey: [...HELPDESK_KEY, 'managed', company], queryFn: ({ signal }) => helpdeskApi.managedArticles(company, signal), enabled: !!company });
  const act = useMutation({
    mutationFn: (v: { id: string; what: 'publish' | 'retire' }) => (v.what === 'publish' ? helpdeskApi.publishArticle(v.id) : helpdeskApi.retireArticle(v.id)),
    onSuccess: async (_, v) => { toast.success(t(v.what === 'publish' ? 'hd.art.published' : 'hd.art.retired')); await client.invalidateQueries({ queryKey: HELPDESK_KEY }); },
    onError: (e) => toast.error(refusal(e)),
  });
  const title = (a: ArticleRow) => f.name(a.titles) || a.code;
  const caption = t('hd.tab.articles');
  return (
    <section className="erp-stack" aria-label={caption}>
      <div><Button variant="primary" isDisabled={!writable || !company} onPress={() => setWriting('new')}>{t('hd.art.new')}</Button></div>
      {list.isPending && !!company && <Skeleton lines={4} />}
      {list.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(list.error)} />}
      {list.data && (list.data.length === 0 ? <EmptyState title={t('hd.art.empty')} /> : (
        <ScrollRegion label={caption}>
          <table className="erp-table">
            <caption className="erp-visually-hidden">{caption}</caption>
            <thead><tr><th scope="col">{t('hd.art.title')}</th><th scope="col">{t('hd.col.status')}</th><th scope="col">{t('hd.art.version')}</th><th scope="col"><span className="erp-visually-hidden">{t('hd.art.actions')}</span></th></tr></thead>
            <tbody>{list.data.map((a) => (
              <tr key={a.id}>
                <th scope="row"><bdi>{title(a)}</bdi></th><td><StatusChip status={TONE[a.status] ?? 'inactive'} label={t(`hd.art.status.${a.status}` as MessageKey)} /></td><td className="erp-num">{a.versionNo}</td>
                <td>
                  <Button variant="quiet" aria-label={t('hd.art.readNamed', { name: title(a) })} onPress={() => setReading(a)}>{t('hd.art.read')}</Button>
                  <Button variant="quiet" isDisabled={!writable} aria-label={t('hd.art.versionNamed', { name: title(a) })} onPress={() => setWriting(a)}>{t('hd.art.newVersion')}</Button>
                  <Button variant="quiet" isDisabled={!writable} aria-label={t('hd.art.publishNamed', { name: title(a) })} onPress={() => act.mutate({ id: a.id, what: 'publish' })}>{t('hd.art.publish')}</Button>
                  {a.status !== 'retired' && <Button variant="quiet" isDisabled={!writable} aria-label={t('hd.art.retireNamed', { name: title(a) })} onPress={() => act.mutate({ id: a.id, what: 'retire' })}>{t('hd.setup.retire')}</Button>}
                </td>
              </tr>))}</tbody>
          </table>
        </ScrollRegion>))}
      {writing && <ArticleDialog company={company} article={writing === 'new' ? null : writing} onClose={() => setWriting(null)} />}
      {reading && <Preview company={company} article={reading} onClose={() => setReading(null)} />}
    </section>
  );
}

/** The article of the company chosen on the page, which need not be the reader's own (R-2928). */
function useArticle(company: string, code: string | null, language: string | undefined) {
  return useQuery({ queryKey: [...HELPDESK_KEY, 'article', company, code, language ?? ''], queryFn: ({ signal }) => helpdeskApi.article(code ?? '', language, signal, company), enabled: code !== null });
}

function Preview({ company, article, onClose }: { company: string; article: ArticleRow; onClose: () => void }) {
  const { t } = useText();
  const refusal = useHelpdeskRefusal();
  const [language, setLanguage] = useState<string | undefined>(undefined);
  const q = useArticle(company, article.code, language);
  return (
    <Dialog title={q.data?.title ?? article.code} isOpen onOpenChange={(o) => { if (!o) onClose(); }} actions={(close) => <Button variant="quiet" onPress={close}>{t('hd.close')}</Button>}>
      {q.isPending && <Skeleton lines={4} />}
      {q.isError && <ErrorPanel title={t('hd.loadError')} message={refusal(q.error)} />}
      {q.data && (<>
        {q.data.languages.length > 1 && <SelectField label={t('hd.art.language')} options={q.data.languages.map((l) => ({ id: l, label: t(`hd.art.lang.${l}` as MessageKey) }))} value={q.data.language} onChange={setLanguage} />}
        <div dir="auto"><RichTextView html={q.data.body} /></div>
      </>)}
    </Dialog>
  );
}

function ArticleDialog({ company, article, onClose }: { company: string; article: ArticleRow | null; onClose: () => void }) {
  const { t } = useText();
  const refusal = useHelpdeskRefusal();
  const client = useQueryClient();
  const [language, setLanguage] = useState('en');
  const current = useArticle(company, article?.code ?? null, language);
  const has = current.data?.language === language ? (current.data as Article) : null;
  const [typed, setTyped] = useState<{ title?: string; body?: string; keywords?: string }>({});
  const [code, setCode] = useState('');
  const title = typed.title ?? has?.title ?? '';
  const body = typed.body ?? has?.body ?? '';
  const keywords = typed.keywords ?? (has as (Article & { keywords?: string | null }) | null)?.keywords ?? '';
  const save = useMutation({
    mutationFn: () => {
      const values = { language, title: title.trim(), body: articleHtml(body), ...(keywords.trim() ? { keywords: keywords.trim() } : {}) };
      return article ? helpdeskApi.newVersion(article.id, values) : helpdeskApi.createArticle({ companyId: company, code: code.trim(), ...values });
    },
    onSuccess: async () => { await client.invalidateQueries({ queryKey: HELPDESK_KEY }); onClose(); },
  });
  const loading = article !== null && current.isPending;
  const ready = !loading && (article !== null || code.trim() !== '') && title.trim() !== '' && body.trim() !== '';
  return (
    <Dialog title={t(article ? 'hd.art.newVersion' : 'hd.art.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={(close) => (<><Button variant="quiet" onPress={close}>{t('hd.cancel')}</Button>
        <Button variant="primary" isPending={save.isPending} isDisabled={!ready} onPress={() => save.mutate()}>{t('hd.save')}</Button></>)}>
      {save.isError && <Banner tone="danger" title={refusal(save.error)}>{null}</Banner>}
      {current.isError && <Banner tone="warning" title={refusal(current.error)}>{null}</Banner>}
      {!article && <TextField label={t('hd.setup.code')} help={t('hd.art.codeHelp')} isRequired value={code} onChange={setCode} maxLength={60} />}
      <SelectField label={t('hd.art.language')} options={['en', 'ur'].map((l) => ({ id: l, label: t(`hd.art.lang.${l}` as MessageKey) }))} value={language} onChange={(l) => { setLanguage(l); setTyped({}); }} />
      {loading ? <Skeleton lines={4} /> : (<>
        <TextField label={t('hd.art.title')} isRequired value={title} onChange={(v) => setTyped({ ...typed, title: v })} maxLength={200} />
        <TextAreaField label={t('hd.art.body')} help={t('hd.art.bodyHelp')} isRequired value={body} onChange={(v) => setTyped({ ...typed, body: v })} maxLength={100000} />
        <TextField label={t('hd.art.keywords')} value={keywords} onChange={(v) => setTyped({ ...typed, keywords: v })} maxLength={500} />
      </>)}
    </Dialog>
  );
}
