// The OrchestrationWorker host: composes the standard providers through FeatureFlow.Hosting (docs/11 section 2.3, docs/06 section 4).
// Every host registers the same factories, because each composes every provider the installation configures. Only a
// host built with -p:TestDoubles=true holds the test doubles as well (docs/06 section 3).
using FeatureFlow.Hosting;
using FeatureFlow.Providers.Standard;

var factories = StandardProviders.Factories;
#if TEST_DOUBLES
factories = [.. factories, .. FeatureFlow.Providers.Testing.TestingProviders.Factories];
#endif
return await HostArguments.RunAsync(args, factories, orchestration: true, agent: false, apiHost: false);
