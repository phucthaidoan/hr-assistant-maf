// Default (development) environment — used by `ng serve` / `npm start`.
// The production build swaps this file for environment.prod.ts (see angular.json
// fileReplacements under the "production" configuration).
export const environment = {
  production: false,
  // HrAssistant.Api's default HTTPS dev URL (see HrAssistant.Api/Properties/launchSettings.json).
  apiOrigin: 'https://localhost:7114',
};
