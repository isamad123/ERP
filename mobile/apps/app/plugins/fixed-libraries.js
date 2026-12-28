// Config plugin (S1.76b, MSEC-17, R-1804): the lowest versions of libraries that other libraries bring in an old version with a published vulnerability. A Gradle constraint
// only raises a version, never lowers one, so a line does no harm once the library asks for a newer version itself; remove it then. `scripts/native-audit.mjs` finds the next one.
const { withAppBuildGradle } = require('expo/config-plugins');

const MARK = '// erp: libraries raised to a version without a known vulnerability';
const LOWEST = {
  'com.google.code.gson:gson:2.8.9': 'CVE-2022-25647; @expo/log-box asks for 2.8.6',
  'com.google.guava:guava:33.7.2-android': 'CVE-2026-102554',
  'commons-io:commons-io:2.14.0': 'CVE-2024-47554 and CVE-2021-29425; expo-document-picker asks for 2.6',
};

module.exports = function fixedLibraries(config) {
  return withAppBuildGradle(config, (c) => {
    if (!c.modResults.contents.includes(MARK)) {
      const lines = Object.entries(LOWEST).map(([library, why]) => `        implementation('${library}') { because '${why}' }`);
      c.modResults.contents += `\n${MARK}\ndependencies {\n    constraints {\n${lines.join('\n')}\n    }\n}\n`;
    }
    return c;
  });
};
