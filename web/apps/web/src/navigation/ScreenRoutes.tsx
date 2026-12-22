// The module screens as routes (slice S1.78b): the list arrives from the server with the shell's data, so it is matched here, under the
// shell, instead of in the router built at start-up. Ranking of the patterns is the router's own, as before.
import { Route, Routes, useOutletContext } from 'react-router';
import { NotFoundPage } from '../pages/errors';
import { Screen } from './Screen';
import type { ScreenDeclaration } from './screens';

export function ScreenRoutes() {
  const screens = useOutletContext<readonly ScreenDeclaration[]>();
  return (
    <Routes>
      {screens.map((screen) => <Route key={screen.id} path={screen.path} element={<Screen screen={screen} />} />)}
      <Route path="*" element={<NotFoundPage />} />
    </Routes>
  );
}
