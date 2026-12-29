// The tasks a task waits for (G11; FR-HRM-TFA-06): found among the tasks of the company the person may see, by number or title; at most twenty, as the server allows.
import { useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { IconButton, SelectField, TextField } from '@erp/ui';
import { useText } from '@erp/i18n';
import { X } from 'lucide-react';
import { tasksApi } from '../../api/tasks';
import { TASKS_KEY } from './tasks-parts';

export interface Chosen { id: string; label: string }

export function DependencyPicker({ companyId, self, value, onChange, error }: { companyId: string; self: string | null; value: Chosen[]; onChange: (next: Chosen[]) => void; error: string | null }) {
  const { t } = useText();
  const [search, setSearch] = useState('');
  const found = useQuery({
    queryKey: [...TASKS_KEY, 'depends', companyId, search.trim()], enabled: !!companyId && search.trim().length >= 2, retry: false,
    queryFn: ({ signal }) => tasksApi.list({ companyId, search: search.trim(), limit: 20 }, signal),
  });
  const options = (found.data?.items ?? []).filter((x) => x.id !== self && !value.some((v) => v.id === x.id)).map((x) => ({ id: x.id, label: `${x.taskNo} ${x.title}` }));
  return (
    <fieldset className="erp-stack">
      <legend>{t('tf.form.depends')}</legend>
      {value.map((d) => (
        <div key={d.id} className="erp-row">
          <bdi>{d.label}</bdi>
          <IconButton label={t('tf.form.depends.remove', { task: d.label })} icon={<X size={16} aria-hidden="true" />} onPress={() => onChange(value.filter((x) => x.id !== d.id))} />
        </div>))}
      {value.length < 20 && (
        <div className="erp-row erp-wrap">
          <TextField label={t('tf.form.depends.search')} value={search} onChange={setSearch} maxLength={100} />
          {options.length > 0 && <SelectField label={t('tf.form.depends.found')} value="" placeholder={t('tf.form.depends.choose')} options={options}
            onChange={(id) => { const o = options.find((x) => x.id === id); if (o) { onChange([...value, o]); setSearch(''); } }} />}
          {search.trim().length >= 2 && found.isSuccess && options.length === 0 && <span className="erp-muted">{t('tf.form.depends.none')}</span>}
        </div>)}
      {error && <span role="alert">{error}</span>}
    </fieldset>
  );
}
