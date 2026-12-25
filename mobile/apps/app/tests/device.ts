// The native cases of the offline matrix (slice S1.76a Build item 4; FR-HRM-OFF-02, OFF-03, OFF-12, OFF-16): the app's REAL encrypted store, key store, outbox and evidence shelf on a phone, driven by
// mobile/scripts/device-offline.sh, which kills the app, restarts the phone and changes its clock between the steps. This file is the entry of a TEST package only (`ENTRY_FILE=tests/device.ts`, workflow
// mobile-device-test.yml, job `offline`); nothing of the app imports it, so it is never in a package anybody installs. One step per start, named by the start's link (erpmobile://device-test/<step>/<number of the start>); each
// says how it ended on one log line `DEVICE-TEST {…}`. The server's part of the matrix runs under Node against the real host (mobile/tests/offline).
import { createElement } from 'react';
import { Linking, Text } from 'react-native';
import { registerRootComponent } from 'expo';
import * as Crypto from 'expo-crypto';
import * as SecureStore from 'expo-secure-store';
import * as SQLite from 'expo-sqlite';
import { ApiClient, EvidenceShelf, Outbox, outboxStoreOf } from '@erp/mobile-api-client';
import type { HttpRequest, HttpResponse } from '@erp/mobile-api-client';
import { DATABASE_KEY, DatabaseKeeper } from '../src/offline/keeper';
import { openEncrypted } from '../src/offline/sqlite';

const NAME = 'device-test.db';
/** Words the script looks for in the raw files of the phone: finding them means something is not encrypted. */
const MARKER = 'PLAINTEXT-MARKER-7391';
const FILE_BYTES = 300_000;

const keeper = new DatabaseKeeper({
  keys: { get: (k) => SecureStore.getItemAsync(k), set: (k, v) => SecureStore.setItemAsync(k, v), remove: (k) => SecureStore.deleteItemAsync(k) },
  randomBytes: (n) => Crypto.getRandomBytes(n),
  open: openEncrypted,
  deleteFiles: async () => { await SQLite.deleteDatabaseAsync(NAME).catch(() => undefined); }, // absent is fine, as the app's own (App.tsx)
}, NAME);

const encoder = new TextEncoder();
const clock = { now: () => new Date() };
type Send = (r: HttpRequest) => Promise<HttpResponse>;
const accepts: Send = async (r) => ({
  status: 201, headers: {}, body: encoder.encode(JSON.stringify({ key: r.headers['idempotency-key'], command: 'x', outcome: 'accepted', receivedAt: clock.now().toISOString(), resultRef: 'r' })),
});

async function open(send: Send) {
  const store = await keeper.open(false);
  if (!store) throw new Error('the store did not open');
  const api = new ApiClient({
    transport: send, clock, sha256: async () => '', tokens: { read: async () => null, write: async () => undefined, clear: async () => undefined },
    device: { installId: 'device-test', platform: 'android', appVersion: '1.1.0', osVersion: '0', model: 'device-test' },
  });
  return { store, outbox: new Outbox(api, outboxStoreOf(store), clock, () => Crypto.randomUUID()), shelf: new EvidenceShelf(store) };
}

const pattern = () => Uint8Array.from({ length: FILE_BYTES }, (_, i) => (i * 31 + (i >> 7)) % 256);
const same = (a: Uint8Array | null, b: Uint8Array) => a !== null && a.length === b.length && a.every((v, i) => v === b[i]);
const note = (text: string, orderGroup?: string) => ({ command: 'device.note', path: '/api/note', body: { text: `${MARKER} ${text}` }, orderGroup });

/** The queue as the step before the restart left it: three actions, the first half sent, the file whole. */
async function asLeft(outbox: Outbox, shelf: EvidenceShelf): Promise<string | null> {
  const items = await outbox.list();
  const states = items.map((i) => i.state).join();
  if (items.length !== 3) return `${items.length} actions, not 3`;
  if (states !== 'uploading,captured,captured' && states !== 'captured,captured,captured') return `states ${states}`;
  return same(await shelf.bytes('file'), pattern()) ? null : 'the file is not whole';
}

const steps: Record<string, () => Promise<string | null>> = {
  /** Three actions and a file are kept; the first is being sent (nobody answers) when the script kills the app. */
  capture: async () => {
    await keeper.erase();
    const { outbox, shelf } = await open(() => new Promise<HttpResponse>(() => undefined));
    await shelf.add({ ref: 'file', ownerType: 'device', ownerId: 'o', kind: 'photo', name: 'p.jpg', contentType: 'image/jpeg', takenAt: clock.now().toISOString(), checkpointId: null }, pattern());
    for (const text of ['one', 'two', 'three']) await outbox.enqueue(note(text, 'group'));
    void outbox.flush(true);
    while ((await outbox.list())[0]?.state !== 'uploading') await new Promise((r) => setTimeout(r, 50));
    return null;
  },
  /** After the kill, and again after the phone itself was restarted: everything is there, under the key of the phone's own key store. */
  reopened: async () => {
    const { outbox, shelf } = await open(accepts);
    return asLeft(outbox, shelf);
  },
  /** The phone's clock is a day ahead now: a try fails and sets the next one by the wrong clock. */
  clock_wrong: async () => {
    const { outbox } = await open(async () => { throw new Error('no connection'); });
    await outbox.recover();
    const { offline } = await outbox.flush(true);
    const next = (await outbox.list())[0]?.nextAttemptAt;
    return offline && next ? null : `offline ${offline}, next try ${next}`;
  },
  /** The clock is right again: the actions go without anybody pressing anything, in the order they were made. */
  clock_repaired: async () => {
    const sent: string[] = [];
    const { outbox } = await open(async (r) => { sent.push((JSON.parse(r.body as string) as { text: string }).text.slice(MARKER.length + 1)); return accepts(r); });
    const result = await outbox.flush(false);
    return result.accepted === 3 && sent.join() === 'one,two,three' ? null : `accepted ${result.accepted}: ${sent.join()}`;
  },
  /** The file opened with another key is refused, in the words the keeper knows a wrong key by; the right key still opens it after. */
  wrong_key: async () => {
    await keeper.close();
    let said = 'nothing: it opened';
    try {
      await (await openEncrypted(NAME, 'ab'.repeat(32))).close();
    } catch (error) {
      said = (error as Error).message;
    }
    const { outbox } = await open(accepts);
    const left = (await outbox.list()).length;
    return /not a database/i.test(said) && left === 3 ? null : `a wrong key said "${said}", ${left} actions after`;
  },
  /** Sign-out and wipe: the key and the file are gone (the script looks for the file). */
  erase: async () => {
    await open(accepts);
    await keeper.erase();
    return (await SecureStore.getItemAsync(DATABASE_KEY)) === null ? null : 'the key is still there';
  },
};

function report(start: string, step: string, problem: string | null): void {
  console.warn(`DEVICE-TEST ${start} ${JSON.stringify({ step, ok: problem === null, problem })}`);
}

async function run(): Promise<void> {
  const link = (await Linking.getInitialURL()) ?? '';
  const [, step = '', start = '0'] = /device-test\/([a-z_]+)\/(\d+)/.exec(link) ?? [];
  try {
    report(start, step, steps[step] ? await steps[step]() : `no such step in "${link}"`);
  } catch (error) {
    report(start, step, (error as Error).stack ?? String(error));
  }
}

void run();
registerRootComponent(() => createElement(Text, null, 'device test'));
