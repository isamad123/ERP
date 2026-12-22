// Page design (slice S1.74c, FR-KRN-DOC-06): the choices become the letterhead part, a hand-written letterhead is not overwritten silently,
// the preview prints the design before it is saved, and activation is confirmed.
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import PageDesignScreen from './pagedesign';
import { buildLetterhead, NEW_DESIGN, parseLetterhead } from './pagedesign-model';
import type { TemplateRow, TemplateVersion } from '../../api/templates';
import { json, shell, show } from './access-test-support';

const ALL_RIGHTS = ['doc.templates.read', 'doc.templates.create', 'doc.template_versions.read', 'doc.template_versions.create', 'doc.template_versions.update'];
const row: TemplateRow = { id: 'lh', code: 'letterhead', nameI18n: { en: 'Letterhead' }, kind: 'part', entityType: '-', companyId: null, language: 'en', source: 'tenant', activeVersionId: null, isActive: true, rowVersion: 1 };
const version = (over: Partial<TemplateVersion>): TemplateVersion => ({ id: 'v1', templateId: 'lh', version: 1, status: 'draft', outputFormat: 'pdf', body: buildLetterhead({ ...NEW_DESIGN, header: 'Acme' }), rowVersion: 2, ...over });

interface Server { sent: { method: string; url: string; body: Record<string, unknown> }[]; templates: TemplateRow[]; versions: TemplateVersion[] }

function serve(s: Server) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const [path = ''] = url.split('?');
    const method = init?.method ?? 'GET';
    if (method !== 'GET') {
      s.sent.push({ method, url: path, body: JSON.parse(String(init?.body ?? 'null')) });
      if (path.endsWith('/preview')) return json({ html: '<p/>', pdf: btoa('%PDF-1.4'), usedFields: [] });
      return json(path === '/api/doc/templates' ? row : version({}));
    }
    if (path === '/api/doc/templates') return json({ items: s.templates, next: null });
    if (path === '/api/doc/templates/lh/versions') return json(s.versions);
    return json({ title: 'errors.data.not_found' }, 404);
  }));
  vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: () => 'blob:preview', revokeObjectURL: () => undefined }));
}

const open = (rights = ALL_RIGHTS) => show('/settings/page-design', '/settings/page-design', <PageDesignScreen />, shell(rights));
afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('FR-KRN-DOC-06 page design', () => {
  it('keeps the choices in the body and reads them back, and leaves hand-written bodies alone', () => {
    const design = { ...NEW_DESIGN, header: 'A <b>\nB & {{ company.name }}', footer: 'کمپنی', orientation: 'landscape' as const, margin: 25, logo: 'data:image/png;base64,QUJD' };
    const body = buildLetterhead(design);
    expect(parseLetterhead(body)).toEqual(design);
    expect(body).toContain('A &lt;b&gt;<br>B &amp; {{ company.name }}');
    expect(body).toContain('@page{size:A4 landscape;margin:25mm}');
    expect(body).toContain('{{ content }}');
    expect(parseLetterhead(`${body}<p>added</p>`)).toBeNull();
    expect(parseLetterhead('<header>ACME</header>{{ content }}')).toBeNull();
  });

  it('creates the letterhead part of the language from the choices', async () => {
    const s: Server = { sent: [], templates: [], versions: [] };
    serve(s);
    open();
    await userEvent.type(await screen.findByLabelText('Header text'), 'Acme');
    await userEvent.click(screen.getByRole('button', { name: 'Save the draft' }));
    await waitFor(() => expect(s.sent[0]).toMatchObject({ method: 'POST', url: '/api/doc/templates', body: { code: 'letterhead', kind: 'part', entityType: '-', language: 'en', companyId: null, outputFormat: 'pdf' } }));
    expect(parseLetterhead(String(s.sent[0]?.body.body))?.header).toBe('Acme');
  });

  it('previews the design before it is saved and activates the draft after confirming', async () => {
    const s: Server = { sent: [], templates: [row], versions: [version({})] };
    serve(s);
    open();
    expect(await screen.findByDisplayValue('Acme')).toBeTruthy();
    await userEvent.click(screen.getByRole('button', { name: 'Preview' }));
    expect(await screen.findByRole('link', { name: 'Open the preview (PDF, new tab)' })).toBeTruthy();
    expect(String(s.sent[0]?.body.letterheadBody)).toContain('Acme');
    await userEvent.click(screen.getByRole('button', { name: 'Use this design' }));
    await userEvent.click(screen.getAllByRole('button', { name: 'Use this design' }).at(-1)!);
    await waitFor(() => expect(s.sent.at(-1)).toMatchObject({ url: '/api/doc/templates/versions/v1/activate', body: { rowVersion: 2 } }));
  });

  it('warns before replacing a letterhead written by hand, and shows nothing to change to a reader', async () => {
    serve({ sent: [], templates: [row], versions: [version({ body: '<header>x</header>{{ content }}' })] });
    open(['doc.templates.read', 'doc.template_versions.read']);
    expect(await screen.findByRole('link', { name: 'Open it in the text editor' })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'Save the draft' })).toBeNull();
  });
});
