// The notes of a case (slice S1.72e; FR-HRM-ERL-01, -02, FR-XM-05): the tamper-evident chain in order, each entry with its author, time, facts, files and documents. Entries are
// only ever added: a mistake is corrected by an addendum that names it. A writing member adds notes, replies received and hearings; an owner also issues notices, makes documents
// from the type's templates and, on an anonymous report, writes to the reporter. An anonymous entry shows its day only: the time is not kept, on purpose.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { Download } from 'lucide-react';
import { Banner, Button, EmptyState, ErrorPanel, RadioGroupField, SelectField, Skeleton, TextAreaField, TextField, useToast } from '@erp/ui';
import { useLocaleSettings, useText, type MessageKey } from '@erp/i18n';
import { CASE_FILES, NOTE_FILES, caseFilesApi, casesApi, type CaseFile, type CaseNote, type RecordAnswer } from '../../api/cases';
import { IsoDateField } from '../hr/employee-pickers';
import { zonedToIso } from '../zoned-time';
import { WORKING, useCase } from './case-context';
import { documentable, readNote, templatesOf } from './cases-model';
import { ActionDialog, CASES_KEY, CONFIDENTIAL, FileChoice, MAX_TEXT, saveFile, useCaseFormat, useCaseRefusal } from './cases-parts';

const REPORTER_TEXT = 5_000;
type Adding = { kind: 'note' | 'notice' | 'reply' | 'hearing' | 'reporter' } | { kind: 'addendum'; to: CaseNote };

export function NotesTab() {
  const { t } = useText();
  const f = useCaseFormat();
  const refusal = useCaseRefusal();
  const { c, purpose, owner, writer, writable } = useCase();
  const [adding, setAdding] = useState<Adding | null>(null);
  const notes = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, purpose, 'notes'], queryFn: ({ signal }) => casesApi.notes(c.id, purpose, signal), ...CONFIDENTIAL });
  const files = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, 'files'], queryFn: ({ signal }) => caseFilesApi.list(CASE_FILES, c.id, signal), ...CONFIDENTIAL });
  const working = WORKING.includes(c.status);
  const button = (kind: 'note' | 'notice' | 'reply' | 'hearing' | 'reporter', primary = false) => (
    <Button variant={primary ? 'primary' : 'secondary'} isDisabled={!writable} onPress={() => setAdding({ kind })}>{t(`cas.note.add.${kind}` as MessageKey)}</Button>);
  const close = () => setAdding(null);
  return (
    <section className="erp-stack" aria-label={t('cas.page.notes')}>
      {writer && working && (
        <div className="erp-case-row">
          {button('note', true)}
          {c.source === 'anonymous' && button('reporter')}
          {owner && c.parties.length > 0 && button('notice')}
          {c.parties.length > 0 && button('reply')}
          {button('hearing')}
        </div>)}
      {writer && !working && c.purgedAt === null && <p className="erp-muted">{t('cas.note.onlyAddenda')}</p>}
      {notes.isPending && <Skeleton lines={5} />}
      {notes.isError && <ErrorPanel title={t('cas.loadError')} message={refusal(notes.error)} action={<Button onPress={() => { void notes.refetch(); }}>{t('common.retry')}</Button>} />}
      {notes.data?.length === 0 && <EmptyState title={t('cas.note.none')} />}
      {notes.data && notes.data.length > 0 && (
        <ol className="erp-case-list" aria-label={t('cas.page.notes')}>
          {notes.data.map((n) => <NoteCard key={n.id} note={n} all={notes.data} files={files.data ?? []} {...(writer && writable ? { onCorrect: () => setAdding({ kind: 'addendum', to: n }) } : {})} />)}
        </ol>)}
      {adding && (adding.kind === 'note' || adding.kind === 'addendum') && <AddNote files={files.data ?? []} {...(adding.kind === 'addendum' ? { corrects: adding.to } : {})} onClose={close} />}
      {adding?.kind === 'reporter' && <WriteToReporter onClose={close} />}
      {adding && (adding.kind === 'notice' || adding.kind === 'reply' || adding.kind === 'hearing') && <AddRecord kind={adding.kind} files={files.data ?? []} onClose={close} />}
      <p className="erp-visually-hidden" role="status">{notes.data ? t('cas.note.count', { count: f.count(notes.data.length) }) : ''}</p>
    </section>
  );
}

function NoteCard({ note, all, files, onCorrect }: { note: CaseNote; all: CaseNote[]; files: CaseFile[]; onCorrect?: () => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const { c, nameOf } = useCase();
  const view = readNote(note.kind, note.text);
  const outcome = (code: string | undefined) => (code ? f.name(c.outcomes.find((o) => o.code === code)?.name, code) : '');
  const corrected = note.correctsNoteId ? all.find((n) => n.id === note.correctsNoteId) : undefined;
  const fromReporter = note.kind === 'reply' && view.from === 'reporter';
  const facts: [string, string][] = [];
  if (view.to) facts.push([t('cas.note.to'), t(`cas.party.${view.to}` as MessageKey)]);
  if (view.from) facts.push([t('cas.note.from'), t(`cas.party.${view.from}` as MessageKey)]);
  if (view.replyDueAt) facts.push([t('cas.note.replyBy'), f.lastDay(view.replyDueAt)]);
  if (view.heldAt) facts.push([t('cas.note.heldAt'), f.when(view.heldAt)]);
  if (view.place) facts.push([t('cas.note.place'), view.place]);
  if (view.result) facts.push([t('cas.note.result'), t(`cas.result.${view.result}` as MessageKey)]);
  if (view.outcome) facts.push([t('cas.outcome'), outcome(view.outcome)]);
  if (view.against) facts.push([t('cas.note.against'), outcome(view.against)]);
  if (view.deciders && view.deciders.length > 0) facts.push([t('cas.note.deciders'), view.deciders.map((d) => nameOf(d)).join(', ')]);
  if (view.legalHold) facts.push([t('cas.hold'), t(`cas.hold.step.${view.legalHold}` as MessageKey)]);
  if (view.action) facts.push([t(`cas.action.${view.action.action}` as MessageKey), t(`cas.action.status.${view.action.status}` as MessageKey)]);
  return (
    <li className="erp-card erp-case-card">
      <div className="erp-case-row">
        <strong>{t('cas.note.no', { no: f.count(note.seq) })} · {t(`cas.note.kind.${note.kind}` as MessageKey)}</strong>
        <span className="erp-muted"><bdi>{fromReporter ? t('cas.party.reporter') : nameOf(note.authorUserId)}</bdi> · {fromReporter ? f.entered(note.capturedAt) : f.when(note.capturedAt)}</span>
      </div>
      {corrected && <p className="erp-muted">{t('cas.note.corrects', { no: f.count(corrected.seq) })}</p>}
      {facts.length > 0 && <dl className="erp-case-facts">{facts.map(([k, v]) => <div key={k}><dt>{k}</dt><dd><bdi>{v}</bdi></dd></div>)}</dl>}
      {note.purged ? <p className="erp-muted">{t('cas.note.purged')}</p> : view.text && <p className="erp-case-text"><bdi>{view.text}</bdi></p>}
      {note.fileIds.length > 0 && (
        <ul className="erp-case-row" aria-label={t('cas.page.files')} style={{ listStyle: 'none', margin: 0, padding: 0 }}>
          {note.fileIds.map((id) => <li key={id}><DownloadButton id={id} name={files.find((x) => x.id === id)?.fileName ?? t('cas.files.file')} /></li>)}
        </ul>)}
      <div className="erp-case-row">
        {documentable(note.kind, view, note.purged) && <NoteDocuments note={note} />}
        {onCorrect && !note.purged && <Button variant="quiet" onPress={onCorrect}>{t('cas.note.correct')} <span className="erp-visually-hidden">{t('cas.note.no', { no: f.count(note.seq) })}</span></Button>}
      </div>
    </li>
  );
}

export function DownloadButton({ id, name }: { id: string; name: string }) {
  const { t } = useText();
  const refusal = useCaseRefusal();
  const toast = useToast();
  const [busy, setBusy] = useState(false);
  const run = async () => {
    setBusy(true);
    try { saveFile(await caseFilesApi.content(id), name); } catch (e) { toast.error(refusal(e)); } finally { setBusy(false); }
  };
  return <Button variant="quiet" icon={<Download size={16} aria-hidden="true" />} isPending={busy} onPress={() => { void run(); }}>{t('cas.files.download')} <bdi>{name}</bdi></Button>;
}

/** The documents made from one note, read only when asked for, and (for an owner) making one from the type's templates. */
function NoteDocuments({ note }: { note: CaseNote }) {
  const { t } = useText();
  const refusal = useCaseRefusal();
  const { c, owner, writable } = useCase();
  const [shown, setShown] = useState(false);
  const [making, setMaking] = useState(false);
  const list = useQuery({ queryKey: [...CASES_KEY, 'case', c.id, 'documents', note.id], queryFn: ({ signal }) => caseFilesApi.list(NOTE_FILES, note.id, signal), enabled: shown, ...CONFIDENTIAL });
  const templates = templatesOf(c.templates);
  return (<>
    <Button variant="quiet" aria-expanded={shown} onPress={() => setShown(!shown)}>{t('cas.doc.show')} <span className="erp-visually-hidden">{t('cas.note.no', { no: String(note.seq) })}</span></Button>
    {owner && templates.length > 0 && <Button variant="quiet" isDisabled={!writable} onPress={() => setMaking(true)}>{t('cas.doc.make')} <span className="erp-visually-hidden">{t('cas.note.no', { no: String(note.seq) })}</span></Button>}
    {shown && list.isPending && <Skeleton lines={1} />}
    {shown && list.isError && <span role="alert">{refusal(list.error)}</span>}
    {shown && list.data?.length === 0 && <span className="erp-muted">{t('cas.doc.none')}</span>}
    {shown && list.data?.map((d) => <DownloadButton key={d.id} id={d.id} name={d.fileName} />)}
    {making && <MakeDocument noteId={note.id} templates={templates} onMade={() => setShown(true)} onClose={() => setMaking(false)} />}
  </>);
}

function TemplateFields({ templates, template, setTemplate, language, setLanguage, optional }: { templates: string[]; template: string; setTemplate: (v: string) => void; language: string; setLanguage: (v: string) => void; optional?: boolean }) {
  const { t } = useText();
  return (<>
    <SelectField label={t('cas.doc.template')} isRequired={!optional} options={[...(optional ? [{ id: '', label: t('cas.doc.noTemplate') }] : []), ...templates.map((c) => ({ id: c, label: c }))]} value={template} onChange={setTemplate} />
    {template !== '' && <RadioGroupField label={t('cas.doc.language')} isRequired options={[{ id: 'en', label: t('language.en') }, { id: 'ur', label: t('language.ur') }]} value={language} onChange={setLanguage} />}
  </>);
}

function MakeDocument({ noteId, templates, onMade, onClose }: { noteId: string; templates: string[]; onMade: () => void; onClose: () => void }) {
  const { t } = useText();
  const { c } = useCase();
  const [template, setTemplate] = useState(templates.length === 1 ? templates[0] ?? '' : '');
  const [language, setLanguage] = useState('en');
  return (
    <ActionDialog title={t('cas.doc.make')} submit={t('cas.doc.make')} isDisabled={template === ''} done={t('cas.doc.made')} onDone={onMade} onClose={onClose} send={() => casesApi.makeDocument(c.id, noteId, { template, language })}>
      <p>{t('cas.doc.body')}</p>
      <TemplateFields templates={templates} template={template} setTemplate={setTemplate} language={language} setLanguage={setLanguage} />
    </ActionDialog>
  );
}

function AddNote({ files, corrects, onClose }: { files: CaseFile[]; corrects?: CaseNote; onClose: () => void }) {
  const { t } = useText();
  const f = useCaseFormat();
  const { c } = useCase();
  const [text, setText] = useState('');
  const [chosen, setChosen] = useState<string[]>([]);
  return (
    <ActionDialog title={corrects ? t('cas.note.correct') : t('cas.note.add.note')} submit={t('cas.note.save')} isDisabled={text.trim() === ''} done={t('cas.note.saved')} onClose={onClose}
      send={() => casesApi.addNote(c.id, { kind: corrects ? 'addendum' : 'note', text: text.trim(), fileIds: chosen, ...(corrects ? { correctsNoteId: corrects.id } : {}) })}>
      <p>{corrects ? t('cas.note.addendum.body', { no: f.count(corrects.seq) }) : t('cas.note.body')}</p>
      <TextAreaField label={t('cas.note.text')} isRequired value={text} onChange={setText} maxLength={MAX_TEXT} />
      <FileChoice files={files} chosen={chosen} onChange={setChosen} />
    </ActionDialog>
  );
}

function WriteToReporter({ onClose }: { onClose: () => void }) {
  const { t } = useText();
  const { c } = useCase();
  const [text, setText] = useState('');
  return (
    <ActionDialog title={t('cas.note.add.reporter')} submit={t('cas.reporter.send')} isDisabled={text.trim() === ''} done={t('cas.reporter.sent')} onClose={onClose} send={() => casesApi.reporterMessage(c.id, text.trim())}>
      <Banner tone="info">{t('cas.reporter.body')}</Banner>
      <TextAreaField label={t('cas.reporter.text')} isRequired value={text} onChange={setText} maxLength={REPORTER_TEXT} />
    </ActionDialog>
  );
}

function AddRecord({ kind, files, onClose }: { kind: 'notice' | 'reply' | 'hearing'; files: CaseFile[]; onClose: () => void }) {
  const { t, server } = useText();
  const { timeZone } = useLocaleSettings();
  const toast = useToast();
  const { c } = useCase();
  const [party, setParty] = useState(c.parties.length === 1 ? c.parties[0]?.role ?? '' : '');
  const [text, setText] = useState('');
  const [date, setDate] = useState('');
  const [time, setTime] = useState('');
  const [place, setPlace] = useState('');
  const [chosen, setChosen] = useState<string[]>([]);
  const [template, setTemplate] = useState('');
  const [language, setLanguage] = useState('en');
  const heldAt = kind === 'hearing' ? zonedToIso(date, time, timeZone) : null;
  const templates = kind === 'reply' ? [] : templatesOf(c.templates);
  const ready = text.trim() !== '' && (kind === 'hearing' ? heldAt !== null : party !== '');
  // The note is in the chain even when its document could not be made: the person is told both, and may make the document again from the note.
  const told = (a: RecordAnswer) => { if (a.documentError) toast.warning(t('cas.doc.failed', { reason: server(a.documentError) ?? t('cas.error.generic') })); };
  return (
    <ActionDialog title={t(`cas.note.add.${kind}` as MessageKey)} submit={t('cas.note.save')} isDisabled={!ready} done={t('cas.note.saved')} onDone={told} onClose={onClose}
      send={() => casesApi.addRecord(c.id, {
        kind, text: text.trim(), fileIds: chosen, ...(kind === 'notice' ? { to: party } : {}), ...(kind === 'reply' ? { from: party } : {}),
        ...(heldAt ? { heldAt } : {}), ...(kind === 'hearing' && place.trim() ? { place: place.trim() } : {}), ...(template ? { template, language } : {}),
      })}>
      <p>{t(`cas.record.body.${kind}` as MessageKey)}</p>
      {kind !== 'hearing' && <SelectField label={t(kind === 'notice' ? 'cas.note.to' : 'cas.note.from')} isRequired options={c.parties.map((p) => ({ id: p.role, label: t(`cas.party.${p.role}` as MessageKey) }))} value={party} onChange={(v) => setParty(v as typeof party)} />}
      {kind === 'hearing' && (
        <div className="erp-case-grid">
          <IsoDateField label={t('cas.record.date')} isRequired value={date} onChange={setDate} />
          <TextField label={t('cas.record.time')} isRequired isCode inputMode="numeric" help={t('cas.record.time.help')} value={time} onChange={setTime} maxLength={5} />
          <TextField label={t('cas.note.place')} value={place} onChange={setPlace} maxLength={2000} />
        </div>)}
      <TextAreaField label={t('cas.note.text')} isRequired value={text} onChange={setText} maxLength={MAX_TEXT} />
      <FileChoice files={files} chosen={chosen} onChange={setChosen} />
      {templates.length > 0 && <TemplateFields optional templates={templates} template={template} setTemplate={setTemplate} language={language} setLanguage={setLanguage} />}
    </ActionDialog>
  );
}
