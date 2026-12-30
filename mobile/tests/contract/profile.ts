// The profile, documents and letters scenarios of the contract tests (slice S1.68c Build item 18; R-1110 to R-1119), run by tests/Erp.IntegrationTests/Mobile/ProfileContractTests.cs against a real
// host of a customer with two employees (one with a pay account), each with a device-bound phone session. They use the app's real client layer (profile.ts, documents.ts, uploads.ts): the profile
// and its summary, the person's own pay account masked and revealed only after a fresh proof, change requests that apply at once or wait for HR, the profile photo through the resumable upload, the
// vault and the letters, and the server's refusals as the app reads them. The app never decides: every verdict below is the server's.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import type { World } from './harness.ts';

interface Setup {
  employeeToken: string;
  employeeSession: string;
  strangerToken: string;
  strangerSession: string;
  employmentId: string;
  personId: string;
  accountId: string;
  iban: string;
  today: string;
}

const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==', 'base64');

async function profileWorld(w: World) {
  const s = (await w.ask('profile_setup')) as Setup;
  const as = (who: 'employee' | 'stranger') => {
    w.tokens.current = who === 'employee'
      ? { accessToken: s.employeeToken, refreshToken: 'contract-no-refresh', sessionId: s.employeeSession }
      : { accessToken: s.strangerToken, refreshToken: 'contract-no-refresh', sessionId: s.strangerSession };
    return w.newApi();
  };
  return { s, as, c: w.client as any };
}

export const profileScenarios: Record<string, (w: World) => Promise<void>> = {
  // MOB-60, MOB-61: the profile and its summary are one's own; the pay account is masked, and the full number needs a fresh proof on the phone and is read only by its owner.
  async profile_summary_pay_account_and_reveal(w) {
    const { s, as, c } = await profileWorld(w);
    const api = as('employee');
    const { profile, summary } = await c.fetchProfile(api);
    assert.equal(profile.employmentId, s.employmentId);
    assert.equal(summary.employmentId, s.employmentId);
    assert.equal(summary.job.title, 'Officer');
    assert.equal(summary.photo.mode, 'approval');
    assert.equal(summary.photo.personId, s.personId);
    assert.deepEqual(summary.mobile.downloadAllowedTypes, []);
    assert.equal(summary.mobile.documentsCacheAllowed, false);
    assert.equal(summary.mobile.bankRevealSeconds, 15);
    assert.ok(!JSON.stringify(profile).toLowerCase().includes('salary'), 'no salary in the profile');
    const accounts = await c.fetchBankAccounts(api);
    assert.equal(accounts.length, 1);
    const [account] = accounts;
    assert.equal(account.id, s.accountId);
    assert.notEqual(account.iban, s.iban, 'the list never carries the full number');
    assert.ok(String(account.iban).endsWith(s.iban.slice(-4)));
    // no fresh proof: the server asks for one, and the app reads the word for it
    await assert.rejects(c.revealBankAccount(api, s.accountId), (error: any) => {
      assert.equal(error.status, 403);
      assert.equal(error.code, 'errors.iam.step_up.required');
      assert.equal(c.profileReasonCode(error.code), 'step_up');
      return true;
    });
    await w.ask('profile_step_up', { session: s.employeeSession });
    const full = await c.revealBankAccount(api, s.accountId);
    assert.equal(full.iban, s.iban);
    // another person's account is "not found", never "forbidden" (nothing is given away)
    const stranger = as('stranger');
    await w.ask('profile_step_up', { session: s.strangerSession });
    await assert.rejects(c.revealBankAccount(stranger, s.accountId), (error: any) => error.status === 404);
    assert.deepEqual(await c.fetchBankAccounts(stranger), []);
  },

  // G4 (MOB-62, EMP-06, FR-XM-32): the person asks for another account on the phone. It wants a fresh proof, waits for HR although HR's own changes apply at once here, is told by its last four characters only,
  // blocks a second one, is no business of a stranger, and can be taken back.
  async own_bank_request_waits_and_is_taken_back(w) {
    const { s, as, c } = await profileWorld(w);
    const api = as('employee');
    const bank = await c.fetchOwnBank(api);
    assert.equal(bank.mayAsk, true);
    assert.equal(bank.request, null);
    const banks = await c.fetchBanks(api);
    assert.ok(banks.length > 0);
    const target = bank.accounts[0];
    const form = { paymentMode: 'bank_transfer', bankId: target.bankId, title: 'Ayesha Khan', iban: '', number: '00998877665544', from: bank.firstDay, share: 'percent', value: '30', other: 'none', otherValue: '' };
    assert.deepEqual(c.bankGaps(form, null, bank), []);
    const changes = c.bankChanges(form, null, bank);
    await assert.rejects(c.requestBankChange(api, changes), (error: any) => error.status === 403 && error.code === 'errors.iam.step_up.required');
    await w.ask('profile_step_up', { session: s.employeeSession });
    await c.requestBankChange(api, changes);
    const waiting = await c.fetchOwnBank(api);
    assert.equal(waiting.accounts.length, 1, 'nothing changed yet');
    assert.equal(waiting.request.status, 'pending');
    assert.deepEqual(waiting.request.last4, ['5544']);
    assert.ok(!JSON.stringify(waiting).includes('00998877665544'));
    await assert.rejects(c.requestBankChange(api, changes), (error: any) => c.profileReasonCode(error.code) === 'bank_own_waiting');
    await assert.rejects(c.withdrawBankRequest(as('stranger'), waiting.request.id), (error: any) => error.status === 404);
    await c.withdrawBankRequest(as('employee'), waiting.request.id);
    assert.equal((await c.fetchOwnBank(api)).request.status, 'withdrawn');
  },

  // MOB-62, MOB-63, FR-XM-32: a contact change applies at once, an address change waits for HR and can be withdrawn, a refused value names its field, and a photo goes through the resumable
  // upload to the person's own record and then waits for HR (the person cannot approve their own request).
  async profile_changes_photo_and_withdraw(w) {
    const { s, as, c } = await profileWorld(w);
    const api = as('employee');
    const rules = await c.fetchChangeRules(api);
    assert.equal(rules.kinds.find((k: any) => k.kind === 'contact').mode, 'direct');
    assert.equal(rules.kinds.find((k: any) => k.kind === 'address').mode, 'approval');
    const applied = await c.sendChange(api, { kind: 'contact', entityId: null, proposed: { kind: 'mobile', value: '03005550101', isPrimary: true } });
    assert.equal(applied.status, 'applied');
    assert.ok((await c.fetchProfile(api)).profile.contacts.some((x: any) => x.value === '03005550101' && x.isPrimary));
    const waiting = await c.sendChange(api, { kind: 'address', entityId: null, proposed: { kind: 'current', address: { line1: '12 Garden Road', city: 'Karachi' } } });
    assert.equal(waiting.status, 'submitted');
    assert.ok(waiting.instanceId);
    const rows = await c.fetchChangeRequests(api);
    const mine = rows.find((r: any) => r.id === waiting.id);
    assert.deepEqual(c.changeChip(mine), { code: 'pending', tone: 'wait' });
    await c.withdrawChange(api, waiting.instanceId, 'Changed my mind');
    assert.equal(c.changeChip((await c.fetchChangeRequests(api)).find((r: any) => r.id === waiting.id)).code, 'withdrawn');
    // a refused value: the server names the field and the code the app turns into words
    await assert.rejects(c.sendChange(api, { kind: 'contact', entityId: null, proposed: { kind: 'carrier_pigeon', value: 'x' } }), (error: any) => {
      assert.equal(error.status, 400);
      assert.match(JSON.stringify(error.extensions), /unknown_code/);
      return true;
    });
    // the photo: checked on the device, uploaded to the person's own record in pieces, then asked for
    assert.deepEqual(c.photoProblems(PNG), ['too_small']);
    const chunk: number = ((await api.policy()).body as any)?.sync?.uploadChunkBytes ?? 65536;
    const uploader = new w.client.Uploader(api, w.kv, w.sha256, chunk, () => randomUUID());
    const fileId = await c.uploadPhoto(uploader, s.personId, new Uint8Array(PNG), 'me.png');
    assert.ok(fileId);
    const asked = await c.sendChange(api, { kind: 'photo', entityId: null, proposed: { fileId } });
    assert.equal(asked.status, 'submitted');
    assert.equal((await c.fetchProfile(api)).summary.photo.waiting, true);
    // a stranger can neither upload to this person's record nor name their file
    const stranger = as('stranger');
    const strangerUploader = new w.client.Uploader(stranger, w.kv, w.sha256, chunk, () => randomUUID());
    await assert.rejects(c.uploadPhoto(strangerUploader, s.personId, new Uint8Array(PNG), 'x.png'), (error: any) => error.status >= 400);
    await assert.rejects(c.sendChange(stranger, { kind: 'photo', entityId: null, proposed: { fileId } }), (error: any) => error.status === 400);
  },

  // MOB-70, MOB-73: the person's own vault and letters, a letter asked for in the person's language, and a document of the vault handed in with its file.
  async documents_and_letters(w) {
    const { s, as, c } = await profileWorld(w);
    const api = as('employee');
    const shelf = await c.fetchMyDocuments(api);
    assert.ok(Array.isArray(shelf));
    const types = await c.fetchDocumentTypes(api);
    assert.ok(types.length > 0, 'the vault types are readable');
    const type = types.find((t: any) => !t.expires) ?? types[0];
    const entry = await c.createDocument(api, { documentType: type.code, title: 'Contract test', issueDate: null, expiryDate: type.expires ? `${Number(s.today.slice(0, 4)) + 2}-01-01` : null });
    assert.equal(entry.status, 'requested');
    const chunk: number = ((await api.policy()).body as any)?.sync?.uploadChunkBytes ?? 65536;
    const uploader = new w.client.Uploader(api, w.kv, w.sha256, chunk, () => randomUUID());
    const file = Buffer.concat([Buffer.from('%PDF-1.7\n'), Buffer.alloc(200, 0x20), Buffer.from('\n%%EOF\n')]);
    await c.uploadProof(uploader, 'hrm.employee_documents', entry.id, { name: 'scan.pdf', bytes: new Uint8Array(file) }, true);
    const files = await c.listFiles(api, 'hrm.employee_documents', entry.id);
    assert.equal(files.length, 1);
    const handed = await c.submitDocument(api, entry, { title: 'Contract test', issueDate: null, expiryDate: type.expires ? `${Number(s.today.slice(0, 4)) + 2}-01-01` : null });
    assert.equal(handed.status, 'submitted');
    assert.ok((await c.fetchMyDocuments(api)).some((d: any) => d.id === entry.id && d.status === 'submitted'));
    // another person sees none of it
    assert.equal((await c.fetchMyDocuments(as('stranger'))).some((d: any) => d.id === entry.id), false);
    // letters: the person asks for a self-service type (when the company has one) and sees it among their own
    const letterTypes = await c.fetchLetterTypes(as('employee'));
    if (letterTypes.length > 0) {
      const asked = await c.requestLetter(as('employee'), letterTypes[0].code, 'en');
      assert.ok(asked.id);
      assert.ok((await c.fetchMyLetters(as('employee'))).some((l: any) => l.id === asked.id));
    }
  },
};
