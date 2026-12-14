#!/usr/bin/env node
// Native library gate (S1.65a item 3; D-09): every library Gradle resolves for the release package (the list written by build-android.mjs) must belong
// to a group named in native-dependencies.json with a permissive licence and its evidence. A new group (Google Play services, Firebase, ML Kit, anything
// else) fails here until it is reviewed, recorded in docs/registers/dependencies.md and added with its evidence. Usage: node scripts/native-check.mjs <list>
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const config = JSON.parse(readFileSync(join(root, 'native-dependencies.json'), 'utf8'));

export function resolvedGroups(text) {
  const groups = new Map();
  for (const m of text.matchAll(/([a-zA-Z0-9._-]+):([a-zA-Z0-9._-]+):([0-9][^\s]*)/g)) {
    const [, group, artifact] = m;
    groups.set(group, (groups.get(group) ?? new Set()).add(artifact));
  }
  return groups;
}

// Artefacts that never ship, even inside an allowed group (R-772: push messaging only; no analytics, crash reporting, performance, remote config, ads or ML Kit).
export const DENIED_ARTEFACT = /analytics|crashlytics|measurement(?!-connector)|perf|remote-config|-abt|-ads|mlkit|vision|firebase-appcheck|firebase-auth|firestore|firebase-database|firebase-storage|firebase-functions|dynamic-links|inappmessaging/i;

export function unreviewed(text, groups = config.gradleGroups) {
  const known = (g) => groups.some((x) => g === x.group || (x.prefix && g.startsWith(x.prefix)));
  const unknownGroups = [...resolvedGroups(text).keys()].filter((g) => !known(g));
  // A group with a list of artefacts (the R-772 push groups) allows only those artefacts, and never a denied one.
  const unknownArtefacts = [];
  for (const [group, artefacts] of resolvedGroups(text)) {
    const entry = groups.find((x) => x.group === group);
    if (!entry || !entry.artifacts) continue;
    for (const a of artefacts) if (!entry.artifacts.includes(a) || DENIED_ARTEFACT.test(a)) unknownArtefacts.push(`${group}:${a}`);
  }
  return [...unknownGroups, ...unknownArtefacts].sort();
}

if (process.argv[2] === '--self-test') {
  const bad = unreviewed('+--- com.google.firebase:firebase-messaging:24.0.0', [{ group: 'androidx.core' }]);
  const good = unreviewed('+--- androidx.core:core:1.0', [{ group: 'androidx.core' }]);
  const push = [{ group: 'com.google.firebase', artifacts: ['firebase-messaging'] }];
  const fcm = unreviewed('+--- com.google.firebase:firebase-messaging:24.0.0', push);
  const analytics = unreviewed('+--- com.google.firebase:firebase-analytics:22.0.0\n+--- com.google.firebase:firebase-messaging:24.0.0', push);
  const connector = unreviewed('+--- com.google.firebase:firebase-measurement-connector:19.0.0', [{ group: 'com.google.firebase', artifacts: ['firebase-measurement-connector'] }]);
  if (bad.length !== 1 || good.length !== 0 || fcm.length !== 0 || analytics.length !== 1 || connector.length !== 0) { console.error('native-check self-test FAILED'); process.exit(1); }
  console.log('native-check self-test passed');
} else {
  const list = readFileSync(process.argv[2], 'utf8');
  const missing = unreviewed(list);
  const groups = resolvedGroups(list);
  console.log(`${[...groups.values()].reduce((n, s) => n + s.size, 0)} native libraries in ${groups.size} groups resolved for the release package`);
  if (missing.length) {
    console.error('native libraries of a group nobody has reviewed (D-09):\n  ' + missing.join('\n  ') + '\nReview the licence, record it in docs/registers/dependencies.md, then add the group to native-dependencies.json.');
    process.exit(1);
  }
  console.log('native library gate passed');
}
