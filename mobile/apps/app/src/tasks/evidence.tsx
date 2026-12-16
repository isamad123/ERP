// The field task screens of part b (slice S1.70b Build items 7 to 12; FR-HRM-MOB-91 to -93, TFA-29, -31, -35, -37 to -43, OFF-05, OFF-13, MSEC-06, MSEC-10; R-1430 to R-1449): the photographs,
// documents and signature waiting for a task, the signature pad, the location notice, the words of a location verdict and the task map. They show what the controller and the server say;
// nothing is judged here. Screens that show evidence or positions hold the secure window (no screenshot, blank in the task switcher, R-1440). All text from the catalogues, English and
// Urdu; logical layout, except inside the signature pad and the map, which are pictures and keep left to right in both languages (a drawing is not text).
import { useEffect, useMemo, useRef, useState } from 'react';
import { Image, PanResponder, StyleSheet, TextInput, View } from 'react-native';
import { locationResultCode, plotTaskMap, toBase64 } from '@erp/mobile-api-client';
import type { MyTaskPoint, NoFix, NoticeView, Point, QueuedView, ShelfItem, TaskDetail } from '@erp/mobile-api-client';
import { formatDateTime, formatNumber, hasMessage } from '@erp/mobile-i18n';
import type { MessageKey } from '@erp/mobile-i18n';
import { theme } from '@erp/mobile-theme';
import { holdSecureWindow } from '../files/secure';
import { Body, Button, Card, Chip, Row, colours, touchTarget, useLook } from '../shell/ui';
import type { Translate } from '../shell/ui';
import { SIGNATURE_HEIGHT, SIGNATURE_WIDTH } from './controller';
import type { EvidenceOutcome, TasksController } from './controller';

// Sizes of the pictures, from the spacing tokens: a dot of ink, a point on the map, a thumbnail.
const INK = theme.scale.space1;
const DOT = theme.scale.space2 + theme.scale.space1 / 2;
const THUMB_W = theme.scale.space8 * 2.5;
const THUMB_H = theme.scale.space8 * 2;
/** The smallest distance, in the signature picture's pixels, between two kept points of a stroke. */
const MIN_STEP = 6;

const text = (t: Translate, key: string, fallback: MessageKey, values?: Record<string, string | number>): string => (hasMessage(key) ? t(key, values) : t(fallback, values));

/** Holds the secure window while the component is on screen (MSEC-10: evidence and positions are sensitive screens). */
function useSecureWindow(on = true): void {
  useEffect(() => (on ? holdSecureWindow() : undefined), [on]);
}

// ------------------------------------------------------------------ the words of a location verdict (item 9)
/** The location line of a queued or answered action: "captured on this device, not yet validated", or the server's verdict with the distance and whether it was marked. */
export function locationWords(t: Translate, language: Parameters<typeof formatNumber>[0], view: QueuedView['location'] | undefined): string[] {
  if (!view) return [];
  if (view.state === 'waiting') return [t(view.sent === 'position' ? 'tf.loc.waiting' : 'tf.loc.waiting_none')];
  if (view.state !== 'checked') return [];
  const code = locationResultCode(view.result);
  const lines = [text(t, `tf.loc.${code}`, 'tf.loc.other', { distance: formatNumber(language, Math.round(view.distanceM ?? 0)) })];
  if (view.flagged && code !== 'outside') lines.push(t('tf.loc.flagged'));
  return lines;
}

/** Why a step went without a position (said once, right after the step). */
export function noFixWords(t: Translate, noFix: NoFix | null | undefined): string | null {
  return noFix ? text(t, `tf.loc.no_fix.${noFix}`, 'tf.loc.no_fix.no_fix') : null;
}

// ------------------------------------------------------------------ the notice (item 9, TFA-35; the S1.68a texts)
export function NoticeCard({ controller, notice, onDone }: { controller: TasksController; notice: NoticeView; onDone: (accepted: boolean) => void }) {
  const { t } = useLook();
  const [message, setMessage] = useState<string | null>(null);
  if (!notice.notice) return null;
  return (
    <Card title={notice.notice.title} label={t('att.notice.label')}>
      <Body>{notice.notice.body}</Body>
      <Body muted>{t('att.notice.why')}</Body>
      {message ? <Body>{message}</Body> : null}
      <Button label={t('att.notice.accept')} onPress={() => void controller.acceptNotice(notice).then((r) => {
        if (r === 'acknowledged') onDone(true);
        else setMessage(t(r === 'offline' ? 'att.notice.needs_connection' : 'tf.reason.generic'));
      })} />
      <Button label={t('att.notice.later')} secondary onPress={() => onDone(false)} />
    </Card>
  );
}

// ------------------------------------------------------------------ the files waiting for a task (items 7, 8, 11)
function Thumb({ controller, item, index }: { controller: TasksController; item: ShelfItem; index: number }) {
  const { t } = useLook();
  const [bytes, setBytes] = useState<Uint8Array | null>(null);
  useEffect(() => {
    let live = true;
    if (item.kind !== 'document' && item.fileId === null) void controller.preview(item.ref).then((b) => { if (live) setBytes(b); });
    return () => { live = false; };
  }, [controller, item]);
  const label = item.kind === 'signature' ? t('tf.ev.signature_item') : item.kind === 'photo' ? t('tf.ev.photo_n', { n: index }) : t('tf.ev.document_n', { name: item.name });
  if (!bytes) return <Body>{label}</Body>;
  const type = item.contentType === 'image/png' ? 'png' : 'jpeg';
  return <Image accessibilityLabel={label} resizeMode="contain" style={item.kind === 'signature' ? styles.signatureThumb : styles.thumb} source={{ uri: `data:image/${type};base64,${toBase64(bytes)}` }} />;
}

/**
 * The photographs, documents and signature of a task on this phone: the drafts the next action carries (each with "take again" and "remove") and those already queued with an action.
 * `kinds` says what this form may add (a progress update or a checkpoint: photographs and documents; the submission: also the signature).
 */
export function EvidenceCard({ controller, task, checkpointId = null, withSignature, onChanged }: {
  controller: TasksController; task: TaskDetail; checkpointId?: string | null; withSignature: boolean; onChanged?: () => void;
}) {
  const { t } = useLook();
  useSecureWindow();
  const [state, setState] = useState<{ drafts: ShelfItem[]; queued: ShelfItem[] } | null>(null);
  const [onServer, setOnServer] = useState(0);
  const [message, setMessage] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [signing, setSigning] = useState(false);
  const [tick, setTick] = useState(0);
  useEffect(() => {
    let live = true;
    void controller.evidence(task.id).then((e) => { if (live) setState(e); });
    void controller.serverFiles(task.id).then((f) => { if (live) setOnServer(f.filter((x) => (x.documentType ?? '').startsWith('task_')).length); });
    return () => { live = false; };
  }, [controller, task.id, tick]);
  const changed = () => { setTick((n) => n + 1); onChanged?.(); };
  const say = (out: EvidenceOutcome) => {
    const key: Record<EvidenceOutcome['kind'], MessageKey | null> = {
      added: 'tf.ev.added', cancelled: null, denied: 'fl.camera.denied', too_large: 'fl.too_large', failed: 'tf.reason.generic', full: 'tf.ev.full', unavailable: 'tf.sent.unavailable',
    };
    const k = key[out.kind];
    setMessage(k ? t(k) : null);
    if (out.kind === 'added') changed();
  };
  const run = async (work: () => Promise<EvidenceOutcome>) => {
    setBusy(true);
    try {
      say(await work());
    } finally {
      setBusy(false);
    }
  };
  if (signing) {
    return <SignaturePad onCancel={() => setSigning(false)} onDone={(strokes) => void controller.saveSignature(task.id, strokes).then((out) => { setSigning(false); if (out.kind === 'cancelled') setMessage(t('tf.sig.empty')); else say(out); })} />;
  }
  const drafts = state?.drafts.filter((d) => withSignature || d.kind !== 'signature') ?? [];
  let photoNo = 0;
  return (
    <Card title={t('tf.ev.title')}>
      <Body muted>{t('tf.ev.note')}</Body>
      {onServer > 0 ? <Body muted>{t('tf.ev.on_server', { count: onServer })}</Body> : null}
      {drafts.map((d) => {
        if (d.kind === 'photo') photoNo += 1;
        const n = photoNo;
        return (
          <View key={d.ref} style={styles.item}>
            <Thumb controller={controller} item={d} index={n} />
            <Row>
              {d.kind === 'photo' ? <Button label={t('tf.ev.retake')} secondary busy={busy} onPress={() => void run(async () => {
                const out = await controller.takePhoto(task.id, d.checkpointId);
                if (out.kind === 'added') await controller.removeEvidence(task.id, d.ref); // the new picture replaces this one only once it exists
                return out;
              })} /> : null}
              <Button label={t('tf.ev.remove')} secondary onPress={() => void controller.removeEvidence(task.id, d.ref).then(changed)} />
            </Row>
          </View>
        );
      })}
      {(state?.queued ?? []).map((q) => (
        <View key={q.ref} style={styles.row}>
          <Body muted>{q.kind === 'signature' ? t('tf.ev.signature_item') : q.kind === 'photo' ? t('tf.evidence.photo') : t('tf.ev.document_n', { name: q.name })}</Body>
          <Chip label={t(q.fileId ? 'tf.ev.sent' : 'tf.ev.waiting')} tone={q.fileId ? 'ok' : 'wait'} />
        </View>
      ))}
      <Row>
        <Button label={t('tf.ev.photo')} secondary busy={busy} onPress={() => void run(() => controller.takePhoto(task.id, checkpointId))} />
        <Button label={t('tf.ev.document')} secondary busy={busy} onPress={() => void run(() => controller.pickDocument(task.id))} />
        {withSignature ? <Button label={t('tf.sig.collect')} secondary onPress={() => setSigning(true)} /> : null}
      </Row>
      {message ? <Body>{message}</Body> : null}
      {state === null ? <Body muted>{t('tf.loading')}</Body> : null}
    </Card>
  );
}

// ------------------------------------------------------------------ the signature pad (item 8)
/** The recipient signs with a finger; the strokes are kept in the picture's own pixels (600 × 240) and become a PNG with the typed name and the time (finding 5). */
export function SignaturePad({ onDone, onCancel }: { onDone: (strokes: Point[][]) => void; onCancel: () => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  useSecureWindow();
  const [strokes, setStrokes] = useState<Point[][]>([]);
  const width = useRef(1);
  const toPicture = (x: number, y: number): Point => {
    const scale = SIGNATURE_WIDTH / Math.max(1, width.current);
    return { x: Math.max(0, Math.min(SIGNATURE_WIDTH - 1, x * scale)), y: Math.max(0, Math.min(SIGNATURE_HEIGHT - 1, y * scale)) };
  };
  const responder = useMemo(() => PanResponder.create({
    onStartShouldSetPanResponder: () => true,
    onMoveShouldSetPanResponder: () => true,
    onPanResponderGrant: (e) => setStrokes((s) => [...s, [toPicture(e.nativeEvent.locationX, e.nativeEvent.locationY)]]),
    onPanResponderMove: (e) => setStrokes((s) => {
      const last = s[s.length - 1] ?? [];
      const point = toPicture(e.nativeEvent.locationX, e.nativeEvent.locationY);
      const previous = last[last.length - 1];
      // Points closer than the pen's own width add nothing to the picture: kept out, so the pad draws far fewer marks (review S1.70b L8; the PNG joins the points with lines).
      if (previous && Math.hypot(point.x - previous.x, point.y - previous.y) < MIN_STEP) return s;
      return [...s.slice(0, -1), [...last, point]];
    }),
  }), []); // the pad's size is read through the ref
  const shown = width.current / SIGNATURE_WIDTH;
  return (
    <Card title={t('tf.sig.title')}>
      <Body muted>{t('tf.sig.note')}</Body>
      <View
        accessible
        accessibilityLabel={t('tf.sig.pad')}
        onLayout={(e) => { width.current = e.nativeEvent.layout.width; }}
        style={[styles.pad, { borderColor: c.colorBorder, backgroundColor: c.colorSurface }]}
        {...responder.panHandlers}
      >
        {strokes.flatMap((s, i) => s.map((p, j) => <View key={`${i}-${j}`} style={[styles.ink, { backgroundColor: c.colorText, start: p.x * shown - INK / 2, top: p.y * shown - INK / 2 }]} />))}
      </View>
      <Row>
        <Button label={t('tf.sig.keep')} onPress={() => onDone(strokes)} />
        <Button label={t('tf.sig.clear')} secondary onPress={() => setStrokes([])} />
        <Button label={t('tf.act.cancel')} secondary onPress={onCancel} />
      </Row>
    </Card>
  );
}

/** The recipient's typed name, asked beside the signature. */
export function RecipientName({ value, onChange }: { value: string; onChange: (v: string) => void }) {
  const { t, themeName } = useLook();
  const c = colours(themeName);
  return <TextInput accessibilityLabel={t('tf.sig.recipient')} placeholder={t('tf.sig.recipient')} value={value} onChangeText={onChange} maxLength={200} style={[styles.input, { borderColor: c.colorBorder, color: c.colorText }]} />;
}

// ------------------------------------------------------------------ the task map (item 10, finding 6)
const PLOT_MAX = theme.scale.space8 * 5;

/**
 * The assigned place and, when the person asks, their own recorded points of this task (MOB-92): no street map and no tiles (nothing is fetched from another host), north up; a list of
 * the points in words beside the drawing (the drawing alone is not accessible). The points are read from the server each time, never kept; the screen holds the secure window while
 * they are shown. Another person's points are never asked for (the server's read is the person's own).
 */
export function TaskMap({ controller, task, timeZone }: { controller: TasksController; task: TaskDetail; timeZone: () => string }) {
  const { t, language, themeName } = useLook();
  const c = colours(themeName);
  const [points, setPoints] = useState<MyTaskPoint[] | 'offline' | 'error' | null>(null);
  const [size, setSize] = useState(PLOT_MAX);
  useSecureWindow(Array.isArray(points) && points.some((p) => p.position !== null));
  const place = task.assignedLocation;
  const centre = place?.kind === 'point' ? place : null;
  const shown = Array.isArray(points) ? points : [];
  const plot = plotTaskMap(centre, shown.flatMap((p) => (p.position ? [p.position] : [])), size);
  const load = () => void controller.myPoints(task.id).then((r) => setPoints(r.kind === 'server' ? r.value : r.kind === 'offline' ? 'offline' : 'error'));
  let mark = 0;
  return (
    <Card title={t('tf.map.title')}>
      <Body muted>{t('tf.map.note')}</Body>
      {centre?.radiusM ? <Body muted>{t('tf.map.place', { radius: formatNumber(language, Math.round(centre.radiusM)) })}</Body> : null}
      {place?.kind === 'site' ? <Body muted>{t('tf.map.site')}</Body> : null}
      {centre || shown.some((p) => p.position) ? (
        <View
          accessible
          accessibilityLabel={t('tf.map.plot')}
          onLayout={(e) => setSize(Math.min(PLOT_MAX, Math.round(e.nativeEvent.layout.width)))}
          style={[styles.plot, { height: size, borderColor: c.colorBorder, backgroundColor: c.colorSurface }]}
        >
          {plot.place ? <View style={[styles.place, { borderColor: c.colorPrimary, width: plot.place.r * 2, height: plot.place.r * 2, borderRadius: plot.place.r, start: plot.place.x - plot.place.r, top: plot.place.y - plot.place.r }]} /> : null}
          {plot.points.map((p, i) => <View key={i} style={[styles.dot, { backgroundColor: c.colorText, start: p.x - DOT / 2, top: p.y - DOT / 2 }]} />)}
        </View>
      ) : null}
      {Array.isArray(points) && plot.points.length > 0 ? <Body muted>{t('tf.map.scale', { metres: formatNumber(language, Math.max(1, Math.round(plot.metresPerPixel * 40))) })}</Body> : null}
      {points === null ? <Button label={t('tf.map.show')} secondary onPress={load} /> : points === 'offline' ? <Body muted>{t('tf.map.needs_connection')}</Body>
        : points === 'error' ? <Body>{t('tf.reason.generic')}</Body> : points.length === 0 ? <Body muted>{t('tf.map.none')}</Body>
          : points.map((p, i) => {
            if (p.position) mark += 1;
            const verdict = text(t, `tf.loc.${locationResultCode(p.result)}`, 'tf.loc.other', { distance: formatNumber(language, Math.round(p.distanceM ?? 0)) });
            const line = t('tf.map.point', {
              n: p.position ? mark : '-',
              event: text(t, `tf.event.${p.eventKind}`, 'tf.event.other'),
              time: p.capturedAt ? formatDateTime(language, new Date(p.capturedAt), timeZone()) : '',
              result: verdict,
            });
            return <Body key={i}>{[line, p.position ? null : t('tf.map.no_position'), p.syncedLater ? t('tf.map.later') : null].filter(Boolean).join(' ')}</Body>;
          })}
    </Card>
  );
}

const styles = StyleSheet.create({
  item: { gap: theme.scale.space2, paddingVertical: theme.scale.space2 },
  row: { flexDirection: 'row', flexWrap: 'wrap', gap: theme.scale.space2, alignItems: 'center' },
  thumb: { width: THUMB_W, height: THUMB_H },
  signatureThumb: { width: THUMB_W, height: THUMB_W * (SIGNATURE_HEIGHT / SIGNATURE_WIDTH) },
  // A picture, not text: kept left to right in both languages.
  pad: { direction: 'ltr', width: '100%', aspectRatio: SIGNATURE_WIDTH / SIGNATURE_HEIGHT, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, overflow: 'hidden' },
  ink: { position: 'absolute', width: INK, height: INK, borderRadius: INK / 2 },
  plot: { direction: 'ltr', width: '100%', maxWidth: PLOT_MAX, borderWidth: theme.scale.borderWidth, overflow: 'hidden' },
  place: { position: 'absolute', borderWidth: theme.scale.borderWidth * 2 },
  dot: { position: 'absolute', width: DOT, height: DOT, borderRadius: DOT / 2 },
  input: { minHeight: touchTarget, borderWidth: theme.scale.borderWidth, borderRadius: theme.scale.radiusControl, paddingHorizontal: theme.scale.space2 },
});
