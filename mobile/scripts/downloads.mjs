// Says whether Gradle failed because a library or plugin could not be downloaded (R-2204), from what it wrote to the error stream. Used by
// scripts/build-android.mjs to try again; its self-test is in scripts/gates.mjs.
const SIGNS = [
  /was not found in any of the following sources:/,
  /Could not (?:resolve|GET|HEAD|download) /,
  /Received status code (?:429|5\d\d) from server/,
  /(?:Connect|Read) timed out|Connection reset|UnknownHostException/,
];

export const isDownloadFailure = (errors) => SIGNS.some((sign) => sign.test(errors));
