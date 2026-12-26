import { fireEvent, render, screen, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { clusters, fit, MapView, metresPerPixel, project, tileHref, unproject, type MapTexts } from './MapView';

// FR-KRN-GEO-02 (slice S1.64a): the shared map component.
const texts: MapTexts = {
  table: 'Boundaries', name: 'Name', kind: 'Kind', where: 'Where', size: 'Size', circle: 'Circle', polygon: 'Polygon', marker: 'Point',
  cluster: (n) => `${n} points`, radius: (m) => `radius ${m} m`, corners: (n) => `${n} corners`, grid: 'Drawn on a plain grid', empty: 'Nothing to show',
};

describe('MapView', () => {
  it('FR_KRN_GEO_02 projects and unprojects a point the same at six decimal places', () => {
    const p = { latitude: 24.8607, longitude: 67.0011 };
    for (const z of [3, 12, 18]) {
      const q = project(p, z);
      expect(unproject(q.x, q.y, z)).toEqual(p);
    }
    expect(metresPerPixel(0, 0)).toBeCloseTo(156543.03, 0);
  });

  it('FR_KRN_GEO_02 fits a 100-metre fence at a street-level zoom and clusters nearby markers', () => {
    const view = fit([{ latitude: 24.86, longitude: 67.0 }, { latitude: 24.861, longitude: 67.001 }]);
    expect(view.zoom).toBeGreaterThanOrEqual(15);
    const at = (p: { latitude: number; longitude: number }) => project(p, 17);
    const groups = clusters([
      { id: 'a', label: 'A', point: { latitude: 24.86, longitude: 67.0 } },
      { id: 'b', label: 'B', point: { latitude: 24.86001, longitude: 67.00001 } },
      { id: 'c', label: 'C', point: { latitude: 24.87, longitude: 67.02 } },
    ], at);
    expect(groups.map((g) => g.members.map((m) => m.id))).toEqual([['a', 'b'], ['c']]);
    expect(tileHref('https://tiles.example.test/{z}/{x}/{y}.png', 3, 5, 2)).toBe('https://tiles.example.test/3/5/2.png');
  });

  it('FR_KRN_GEO_02 draws on a plain grid without a tile address and says the same in a table', () => {
    render(<MapView label="Site map" texts={texts} shapes={[
      { id: '1', kind: 'circle', center: { latitude: 24.8607, longitude: 67.0011 }, radiusM: 100, label: 'Gate' },
      { id: '2', kind: 'polygon', vertices: [{ latitude: 24.86, longitude: 67.0 }, { latitude: 24.86, longitude: 67.002 }, { latitude: 24.862, longitude: 67.0 }], label: 'Yard', tone: 'muted' },
    ]} markers={[{ id: 'm', label: 'Punch', point: { latitude: 24.8608, longitude: 67.0012 }, accuracyM: 12 }]} />);
    expect(screen.getByRole('img', { name: 'Site map' })).toBeTruthy();
    expect(document.querySelectorAll('image')).toHaveLength(0); // nothing is fetched from another host
    expect(screen.getByText('Drawn on a plain grid')).toBeTruthy();
    const table = screen.getByRole('table', { name: 'Boundaries' });
    expect(within(table).getByText('Gate')).toBeTruthy();
    expect(within(table).getByText('radius 100 m')).toBeTruthy();
    expect(within(table).getByText('3 corners')).toBeTruthy();
    expect(within(table).getByText('24.860700, 67.001100')).toBeTruthy();
  });

  it('FR_KRN_GEO_02 loads tiles only from the configured address and gives a clicked point', () => {
    const onPick = vi.fn();
    render(<MapView label="Editor" texts={texts} tileUrl="https://tiles.example.test/{z}/{x}/{y}.png" attribution="© Example"
      shapes={[{ id: '1', kind: 'circle', center: { latitude: 24.8607, longitude: 67.0011 }, radiusM: 100, label: 'Gate' }]} onPick={onPick} />);
    const images = [...document.querySelectorAll('image')];
    expect(images.length).toBeGreaterThan(0);
    expect(images.every((i) => i.getAttribute('href')!.startsWith('https://tiles.example.test/'))).toBe(true);
    expect(screen.getByText('© Example')).toBeTruthy();
    const svg = screen.getByRole('img', { name: 'Editor' });
    svg.getBoundingClientRect = () => ({ left: 0, top: 0, width: 640, height: 400, right: 640, bottom: 400, x: 0, y: 0, toJSON: () => ({}) });
    fireEvent.click(svg, { clientX: 320, clientY: 200 });
    const point = onPick.mock.calls[0]![0] as { latitude: number; longitude: number };
    expect(point.latitude).toBeCloseTo(24.8607, 4);
    expect(point.longitude).toBeCloseTo(67.0011, 4);
  });
});

describe('MapView lines', () => {
  it('CR_199 S1.81d draws a route as an open line with its row, and a single point as a dot', () => {
    const { container } = render(<MapView label="Route" texts={{ ...texts, line: 'Route', lineNote: 'drawn on the map' }} shapes={[
      { id: 'a', kind: 'line', label: 'Stretch 1', vertices: [{ latitude: 24.86, longitude: 67 }, { latitude: 24.87, longitude: 67.01 }] },
      { id: 'b', kind: 'line', label: 'Stretch 2', vertices: [{ latitude: 24.88, longitude: 67.02 }] },
    ]} />);
    expect(container.querySelectorAll('.erp-map-line polyline')).toHaveLength(1);
    expect(container.querySelectorAll('.erp-map-line circle')).toHaveLength(1);
    expect(container.querySelector('.erp-map-shape polygon')).toBeNull();
    expect(within(container).getByRole('row', { name: /Stretch 1 Route 24\.860000, 67\.000000 → 24\.870000, 67\.010000 drawn on the map/ })).toBeTruthy();
  });
});
