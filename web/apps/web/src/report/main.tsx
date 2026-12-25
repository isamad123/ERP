// Entry of the public anonymous-report page (slice S1.72e; FR-HRM-ERL-03; threat model docs/security/employee-relations-threat-model.md). It is a page of its own (report.html).
// RULE: nothing under src/report imports from src/app, src/session, src/shell or src/api. Those restore the browser's signed-in session, read or write its storage, or add the
// session's token to calls, and any of them would put the reporter's own account next to their report. The test `report.test.tsx` fails when this rule is broken.
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import '@fontsource/inter/400.css';
import '@fontsource/inter/500.css';
import '@fontsource/inter/600.css';
import '@fontsource/inter/700.css';
import '@fontsource/noto-naskh-arabic/arabic-400.css';
import '@fontsource/noto-naskh-arabic/arabic-600.css';
import '@erp/ui';
import { ReportApp } from './ReportApp';

// Coming back to a page the browser kept in memory (the Back button on a shared computer) must not show what was typed or the code: it starts again, empty.
window.addEventListener('pageshow', (event) => { if (event.persisted) window.location.reload(); });

const root = document.getElementById('root');
if (root) {
  createRoot(root).render(
    <StrictMode>
      <ReportApp />
    </StrictMode>,
  );
}
