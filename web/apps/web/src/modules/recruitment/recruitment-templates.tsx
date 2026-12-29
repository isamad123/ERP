// The texts job adverts and offers start from, written by HR (G15, CR-245, R-3533, B50; FR-HRM-REC-02, -10). They belong to the whole customer, so the page is only for whoever may change them for all
// companies (the server decides). A template is switched off, never removed: an advert or an offer made from it stays as it is.
import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Banner, Button, CheckboxField, Dialog, EmptyState, ErrorPanel, SelectField, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { isolate, useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { recruitmentApi, type TextTemplate } from '../../api/recruitment';
import { nameOf } from '../hr/employee-pickers';
import { AdvertText } from './recruitment-posting';
import { useRefusal } from './recruitment-request';
import { htmlToText, textToHtml } from './recruitment-text';
import './recruitment-messages';

const KEY = ['hrm', 'recruitment', 'templates'];

export default function TextTemplates() {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const list = useQuery({ queryKey: KEY, queryFn: ({ signal }) => recruitmentApi.templates(signal), retry: false });
  const [open, setOpen] = useState<TextTemplate | 'new' | null>(null);
  if (list.isPending) return <Skeleton lines={4} />;
  if (list.isError) {
    const denied = list.error instanceof ApiProblem && list.error.status === 403;
    return <ErrorPanel message={t(denied ? 'rec.tpl.denied' : 'rec.error')} action={denied ? undefined : <Button onPress={() => { void list.refetch(); }}>{t('rec.retry')}</Button>} />;
  }

  return (
    <div className="erp-stack">
      <p className="erp-muted">{t('rec.tpl.hint')}</p>
      <div><Button variant="primary" onPress={() => setOpen('new')}>{t('rec.tpl.new')}</Button></div>
      {(['posting', 'offer'] as const).map((kind) => {
        const rows = list.data.items.filter((x) => x.kind === kind);
        return (
          <section key={kind} aria-labelledby={`tpl-${kind}`}>
            <h3 id={`tpl-${kind}`}>{t(`rec.tpl.kind.${kind}`)}</h3>
            {rows.length === 0 ? <EmptyState title={t('rec.tpl.empty')} /> : (
              <ul className="erp-board-cards">{rows.map((x) => {
                const name = nameOf(x.name, locale, x.code);
                return (
                  <li key={x.id} className="erp-board-card"><strong>{name}</strong>{x.isActive ? '' : ` · ${t('rec.tpl.off')}`}
                    <div className="erp-muted">{[x.textEn && t('language.en'), x.textUr && t('language.ur')].filter(Boolean).join(' · ')}</div>
                    <Button variant="quiet" aria-label={t('rec.tpl.changeNamed', { name: isolate(name) })} onPress={() => setOpen(x)}>{t('rec.tpl.change')}</Button></li>
                );
              })}</ul>
            )}
          </section>
        );
      })}
      {open && <TemplateForm template={open === 'new' ? null : open} words={list.data.offerWords} onClose={() => setOpen(null)} />}
    </div>
  );
}

function TemplateForm({ template, words, onClose }: { template: TextTemplate | null; words: string[]; onClose: () => void }) {
  const { t } = useText();
  const refusal = useRefusal();
  const toast = useToast();
  const client = useQueryClient();
  const [kind, setKind] = useState<TextTemplate['kind']>(template?.kind ?? 'posting');
  const advert = kind === 'posting';
  const shown = (html: string) => (advert ? htmlToText(html) : html);
  const [code, setCode] = useState('');
  const [v, setV] = useState(() => ({ nameEn: template?.name.en ?? '', nameUr: template?.name.ur ?? '', en: shown(template?.textEn ?? ''), ur: shown(template?.textUr ?? ''), isActive: template?.isActive ?? true }));
  const set = (k: keyof typeof v) => (x: string | boolean) => setV((s) => ({ ...s, [k]: x }));
  // A text nobody changed goes back exactly as it was read, with whatever formatting this page cannot show.
  const text = (typed: string, was: string) => (!advert ? typed : template && typed === htmlToText(was) ? was : textToHtml(typed));
  const save = useMutation({
    mutationFn: () => {
      const body = { kind, name: v.nameUr.trim() ? { en: v.nameEn.trim(), ur: v.nameUr.trim() } : { en: v.nameEn.trim() } as Record<string, string>, textEn: text(v.en, template?.textEn ?? ''), textUr: text(v.ur, template?.textUr ?? ''), isActive: v.isActive };
      return template ? recruitmentApi.updateTemplate(template.id, { ...body, rowVersion: template.rowVersion }) : recruitmentApi.createTemplate({ ...body, code: code.trim() });
    },
    onSuccess: async () => { toast.success(t('rec.saved')); await client.invalidateQueries({ queryKey: ['hrm', 'recruitment'] }); onClose(); },
  });
  return (
    <Dialog title={t(template ? 'rec.tpl.change' : 'rec.tpl.new')} isOpen onOpenChange={(o) => { if (!o) onClose(); }} drawer
      actions={() => <Button variant="primary" isPending={save.isPending} isDisabled={!v.nameEn.trim() || (!template && !code.trim()) || (!v.en.trim() && !v.ur.trim())} onPress={() => save.mutate()}>{t('rec.save')}</Button>}>
      <div className="erp-stack">
        {!template && <SelectField label={t('rec.tpl.kind')} options={(['posting', 'offer'] as const).map((k) => ({ id: k, label: t(`rec.tpl.kind.${k}`) }))} value={kind} onChange={(k) => setKind(k as TextTemplate['kind'])} />}
        {!template && <TextField label={t('rec.tpl.code')} help={t('rec.tpl.codeHelp')} isRequired value={code} onChange={setCode} maxLength={40} />}
        <TextField label={t('rec.tpl.nameEn')} isRequired value={v.nameEn} onChange={set('nameEn')} maxLength={200} />
        <TextField label={t('rec.tpl.nameUr')} value={v.nameUr} onChange={set('nameUr')} maxLength={200} />
        {!advert && (
          <section className="erp-careers-notice" aria-labelledby="tpl-words"><h4 id="tpl-words">{t('rec.tpl.words')}</h4>
            <dl>{words.map((w) => <div key={w}><dt><code dir="ltr">{`{${w}}`}</code></dt><dd>{t(`rec.tpl.word.${w}` as MessageKey)}</dd></div>)}</dl></section>
        )}
        {advert ? <><AdvertText label={t('rec.tpl.textEn')} value={v.en} onChange={set('en')} /><AdvertText label={t('rec.tpl.textUr')} value={v.ur} onChange={set('ur')} /></>
          : <div className="erp-stack erp-recruit-text"><TextAreaField label={t('rec.tpl.textEn')} value={v.en} onChange={set('en')} maxLength={20000} /><TextAreaField label={t('rec.tpl.textUr')} value={v.ur} onChange={set('ur')} maxLength={20000} /></div>}
        <CheckboxField label={t('rec.tpl.active')} isSelected={v.isActive} onChange={set('isActive')} />
        {save.isError && <Banner tone="danger">{refusal(save.error)}</Banner>}
      </div>
    </Dialog>
  );
}
