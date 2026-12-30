// The profile photo of a person (gap part G3, line B11; FR-HRM-EMP-14): shown only to who may read the file (the server decides), added, replaced or taken away by HR on the person's record. The picture is loaded
// as a data address and kept in memory only while it is on show.
import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Upload, X } from 'lucide-react';
import { Banner, Button, useToast } from '@erp/ui';
import { useText } from '@erp/i18n';
import { ApiProblem } from '../../api/client';
import { employeesApi } from '../../api/employees';
import { useShell } from '../../shell/context';
import './employees-messages';

const ACCEPT = 'image/jpeg,image/png';

export function usePhoto(fileId: string | null | undefined) {
  return useQuery({ queryKey: ['hrm', 'photo', fileId ?? null], enabled: !!fileId, staleTime: 300_000, gcTime: 0, retry: false, queryFn: ({ signal }) => employeesApi.photoImage(fileId ?? '', signal) });
}

/** The picture, or nothing when there is none or it may not be shown. */
export function PersonPhoto({ fileId, name }: { fileId: string | null | undefined; name: string }) {
  const { t } = useText();
  const image = usePhoto(fileId);
  return image.data ? <img className="erp-emp-photo" src={image.data} alt={t('emp.photo.alt', { name })} width={96} height={96} /> : null;
}

export function PhotoManager({ personId }: { personId: string }) {
  const { t, server } = useText();
  const { can, writable } = useShell();
  const toast = useToast();
  const queryClient = useQueryClient();
  const input = useRef<HTMLInputElement>(null);
  const [error, setError] = useState<string | null>(null);
  const person = useQuery({ queryKey: ['hrm', 'person', personId], queryFn: () => employeesApi.person(personId), retry: false });
  const fileId = (person.data as { photoFileId?: string | null } | undefined)?.photoFileId;
  const may = can('hrm.persons.update') && writable;
  const save = useMutation({
    mutationFn: async (file: File | null) => {
      const body = file ? { photoFileId: (await employeesApi.uploadPhoto(personId, file)).id } : { clear: ['photoFileId'] };
      await employeesApi.updatePerson(personId, { rowVersion: person.data?.rowVersion, ...body });
    },
    onSuccess: async (_x, file) => { setError(null); toast.success(t(file ? 'emp.photo.saved' : 'emp.photo.removed')); await queryClient.invalidateQueries({ queryKey: ['hrm', 'person', personId] }); },
    onError: (e) => setError(e instanceof ApiProblem ? Object.values(e.fieldErrors)[0]?.map((k) => server(k) ?? k).join(' ') ?? server(e.key) ?? t('emp.error.generic') : t('emp.error.network')),
  });
  if (!person.data) return null;
  const name = [person.data.firstName, person.data.lastName].filter(Boolean).join(' ');
  return (
    <div className="erp-row erp-wrap" role="group" aria-label={t('emp.photo.title')}>
      <PersonPhoto fileId={fileId} name={name} />
      {!fileId && <span className="erp-muted">{t('emp.photo.none')}</span>}
      {may && (
        <>
          <input ref={input} type="file" accept={ACCEPT} hidden aria-hidden="true" tabIndex={-1} data-testid="photo-file"
            onChange={(e) => { const f = e.target.files?.[0]; if (f && !save.isPending) save.mutate(f); e.target.value = ''; }} />
          <Button variant="secondary" icon={<Upload size={16} aria-hidden="true" />} isPending={save.isPending} onPress={() => input.current?.click()}>{t(fileId ? 'emp.photo.replace' : 'emp.photo.add')}</Button>
          {fileId && <Button variant="quiet" icon={<X size={16} aria-hidden="true" />} isDisabled={save.isPending} onPress={() => save.mutate(null)}>{t('emp.photo.remove')}</Button>}
        </>
      )}
      {error && <Banner tone="danger">{error}</Banner>}
    </div>
  );
}
