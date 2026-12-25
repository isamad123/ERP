// Entry of the vendor platform console (slice S1.17a, ruling Q1): its own page (platform.html), served by the API host only on
// the platform host names. It shares the design system and the localisation package with the customer application, never
// its shell, screens or API client, so neither adds to the other's scripts.
import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import '@fontsource/inter/400.css';
import '@fontsource/inter/500.css';
import '@fontsource/inter/600.css';
import '@fontsource/inter/700.css';
import '@fontsource/noto-naskh-arabic/arabic-400.css';
import '@fontsource/noto-naskh-arabic/arabic-600.css';
import '@erp/ui';
import '../app/app.css';
import './console.css';
import './console-messages';
import { ConsoleApp } from './ConsoleApp';

const root = document.getElementById('root');
if (root) {
  createRoot(root).render(
    <StrictMode>
      <ConsoleApp />
    </StrictMode>,
  );
}
