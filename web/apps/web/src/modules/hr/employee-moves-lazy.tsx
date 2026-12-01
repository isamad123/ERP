// One lazy entry for the transfer wizard and the rehire dialog, so the timeline loads neither until one is opened (slice S1.21b).
import type { EmploymentAsOf } from '../../api/employees';
import { RehireDialog, TransferWizard } from './employee-moves';

export default function Moves({ kind, employment, onClose }: { kind: 'transfer' | 'rehire'; employment: EmploymentAsOf; onClose: () => void }) {
  return kind === 'transfer' ? <TransferWizard employment={employment} onClose={onClose} /> : <RehireDialog former={employment} onClose={onClose} />;
}
