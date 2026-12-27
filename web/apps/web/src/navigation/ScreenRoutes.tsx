// The module screens as routes (slice S1.78b): the list arrives from the server with the shell's data, so it is matched here, under the
// shell, instead of in the router built at start-up. Ranking of the patterns is the router's own, as before.
import { generatePath, matchPath, Navigate, Route, Routes, useLocation, useOutletContext } from 'react-router';
import { NotFoundPage } from '../pages/errors';
import { Screen } from './Screen';
import type { ScreenDeclaration } from './screens';

/**
 * Addresses the server's notices and approval types name that are no page (S1.95, R-2905): they lead to the page that shows the thing, or to its list. Kept here, so messages sent earlier work too.
 * `menu-manifest.test.ts` compares every approval type's link with the pages.
 */
export const MOVED: readonly (readonly [string, string])[] = [
  ['/hrm/employments/:id', '/people/employees/:id'],
  ['/hrm/rosters/:id', '/time/rosters/:id'],
  ['/pay/loans/:id?', '/payroll/loans/:id?'],
  ['/pay/runs/:id', '/payroll/runs/:id'],
  ['/payroll/parallel/:id', '/payroll/parallel'],
  ['/comp/increments/:id', '/payroll/increments'],
  ['/people/learning/bonds', '/learning/compliance'],
  ['/recruitment/:list/:id', '/recruitment'],
];

function Elsewhere() {
  const { pathname } = useLocation();
  for (const [from, to] of MOVED) {
    const match = matchPath(from, pathname);
    if (match) return <Navigate to={generatePath(to, match.params)} replace />;
  }
  return <NotFoundPage />;
}

export function ScreenRoutes() {
  const screens = useOutletContext<readonly ScreenDeclaration[]>();
  return (
    <Routes>
      {screens.map((screen) => <Route key={screen.id} path={screen.path} element={<Screen screen={screen} />} />)}
      <Route path="*" element={<Elsewhere />} />
    </Routes>
  );
}
