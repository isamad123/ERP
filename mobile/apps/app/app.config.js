// Dynamic part of the app configuration (S1.65c; R-772, R-773). app.json holds everything fixed. The only dynamic part is the push configuration: the Firebase project file
// (google-services.json) is supplied at BUILD time by the product owner through the secure credential flow and named by ERP_GOOGLE_SERVICES_FILE. It is never kept in the
// repository. Without it the build still succeeds and the app reports "notifications are not enabled" (the app asks the platform for a token; none can be had).
const fs = require('node:fs');

module.exports = ({ config }) => {
  const file = process.env.ERP_GOOGLE_SERVICES_FILE;
  const present = typeof file === 'string' && file.length > 0 && fs.existsSync(file);
  return {
    ...config,
    android: { ...config.android, ...(present ? { googleServicesFile: file } : {}) },
    // `store` (public store build) or `private` (the customer's own package): same code, different update text (S1.65c item 20, MOB-06).
    // The "technology check" screen of the stack spike opens only in a package built for the device workflow (S1.76b): a released app has no way to it.
    extra: { ...config.extra, pushConfigured: present, distribution: process.env.ERP_DISTRIBUTION === 'private' ? 'private' : 'store', technologyCheck: process.env.ERP_TECHNOLOGY_CHECK === '1' },
  };
};
