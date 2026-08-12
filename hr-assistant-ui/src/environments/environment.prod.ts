// Production environment — swapped in for environment.ts during `ng build --configuration
// production` (see angular.json fileReplacements). deployment/azure/deploy.sh rewrites
// apiOrigin below to the real deployed App Service URL immediately before that build step.
export const environment = {
  production: true,
  apiOrigin: 'REPLACE_WITH_DEPLOYED_API_ORIGIN',
};
