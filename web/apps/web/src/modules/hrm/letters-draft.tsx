// Making a letter and its own words (slices S1.24b and G9; FR-HRM-DOC-04, -08, R-3301, R-3306): the dialog says before the draft is made whether the letter will state the salary, and HR's own sentences are typed with the draft
// or changed while it is one. The words of a letter are read when the dialog opens and kept in memory only while it is on show; every such read of a salary letter is logged by the server.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Banner, Button, Dialog, ErrorPanel, SelectField, Skeleton, TextAreaField, TextField } from '@erp/ui';
import { useLocaleSettings, useText } from '@erp/i18n';
import { lettersApi, type LetterDetail, type LetterEntry, type LetterTypeRow } from '../../api/letters';
import { policiesApi } from '../../api/policies';
import { keepOr, Meanwhile, useAnswerWords } from '../../app/answer';
import { useShell } from '../../shell/context';
import { LetterDialog, LETTERS_KEY, typeName, useLanguages, useLetterChange } from './letters';

export { default as NewLetterType } from './letters-type-new'; // one file for the dialogs of the page

function Words({ needed, ...field }: { value: string; onChange: (value: string) => void; needed: boolean | undefined }) {
  const { t } = useText();
  return <TextAreaField label={t('letters.text')} help={`${needed ? `${t('letters.text.needed')} ` : ''}${t('letters.text.help')}`} maxLength={4000} {...field} />;
}

/** Drafts a letter for one employee, found by employee number in the chosen company. */
export function DraftDialog({ types, onClose }: { types: LetterTypeRow[]; onClose: () => void }) {
  const { t } = useText();
  const { locale } = useLocaleSettings();
  const { can, me, activeCompany } = useShell();
  const change = useLetterChange();
  const lang = locale === 'ur' ? 'ur' : 'en';
  const [company, setCompany] = useState<string>(activeCompany?.id ?? me.companies[0]?.id ?? '');
  const [number, setNumber] = useState('');
  const [code, setCode] = useState('');
  const [language, setLanguage] = useState('en');
  const [text, setText] = useState('');
  const people = useQuery({ queryKey: ['hrm', 'policy-employments', company], queryFn: () => policiesApi.employments(company), enabled: !!company });
  const found = (people.data ?? []).find((e) => e.employeeNo.toLowerCase() === number.trim().toLowerCase());
  const unknown = people.data && number.trim() !== '' && !found;
  const type = types.find((x) => x.code === code);
  const pay = can('hrm.pay.compensation.read', company);
  const refused = type?.salary === 'required' && !pay;
  const options = me.companies.map((c) => ({ id: c.id, label: c.name.en ?? c.code }));
  return (
    <LetterDialog title={t('letters.draft.title')} action={t('letters.draft.create')} change={change} ready={!!found && !!type && !refused} onClose={onClose}
      send={() => lettersApi.draft({ employmentId: found?.id ?? '', letterType: code, language, ...(text.trim() ? { text } : {}) })}
      done={(made) => type?.salary === 'optional' && pay && !made.containsSalary ? t('letters.drafted.noSalary', { type: typeName(type, lang) }) : t('letters.drafted') /* the right alone does not say whether this very person's salary is open and recorded */}>
      {options.length > 1 && <SelectField label={t('letters.draft.company')} options={options} value={company} onChange={setCompany} />}
      <TextField label={t('letters.draft.number')} isRequired value={number} onChange={setNumber} error={unknown ? t('letters.draft.unknown', { number: number.trim() }) : null} />
      <SelectField label={t('letters.draft.type')} isRequired options={types.filter((x) => x.isActive).map((x) => ({ id: x.code, label: typeName(x, lang) }))} value={code} onChange={setCode} />
      {type && type.salary !== 'none' && <Banner tone={refused ? 'warning' : 'info'}>{t(refused ? 'letters.draft.salary.refused' : pay ? 'letters.draft.salary.with' : 'letters.draft.salary.without')}</Banner>}
      <SelectField label={t('letters.draft.language')} options={useLanguages()} value={language} onChange={setLanguage} />
      <Words value={text} onChange={setText} needed={type?.needsText} />
    </LetterDialog>
  );
}

const wordsOf = (d: LetterDetail) => (typeof d.data.letter?.text === 'string' ? d.data.letter.text : '');

/** The own words of a draft. */
export function WordsDialog({ entry, needed, onClose }: { entry: LetterEntry; needed: boolean; onClose: () => void }) {
  const { t } = useText();
  const words = useAnswerWords(t('letters.error.generic'));
  const query = useQuery({ queryKey: [...LETTERS_KEY, 'words', entry.id], queryFn: ({ signal }) => lettersApi.get(entry.id, signal), gcTime: 0, staleTime: Infinity, retry: false });
  if (query.data) return <WordsForm detail={query.data} needed={needed} onClose={onClose} />;
  return (
    <Dialog title={t('letters.text.change')} isOpen onOpenChange={(open) => { if (!open) onClose(); }} actions={() => <Button variant="quiet" onPress={onClose}>{t('common.close')}</Button>}>
      {query.isError ? <ErrorPanel title={t('letters.loadError')} message={words(query.error)} /> : <Skeleton />}
    </Dialog>
  );
}

function WordsForm({ detail, needed, onClose }: { detail: LetterDetail; needed: boolean; onClose: () => void }) {
  const { t } = useText();
  const change = useLetterChange();
  const [was] = useState(() => wordsOf(detail));
  const [text, setText] = useState(was);
  const now = wordsOf(detail);
  return (
    <LetterDialog title={t('letters.text.change')} action={t('letters.text.save')} change={change} ready onClose={onClose}
      send={() => lettersApi.changeText(detail.letter.id, keepOr(was, text, now), detail.letter.rowVersion)} done={() => t('letters.text.saved')}>
      <p><bdi>{detail.letter.employeeNo}</bdi>{detail.letter.employeeName ? <> <bdi>{detail.letter.employeeName}</bdi></> : null}</p>
      <Meanwhile values={[[t('letters.text'), was, text, now]]} />
      <Words value={text} onChange={setText} needed={needed} />
    </LetterDialog>
  );
}
