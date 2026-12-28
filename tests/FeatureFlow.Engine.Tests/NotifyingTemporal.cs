using FeatureFlow.Providers.Abstractions;
using Temporalio.Client;
using Temporalio.Client.Interceptors;

namespace FeatureFlow.Engine.Tests;

/// <summary>
/// A Temporal client with no server, which stands in for <see cref="NotifyWorkflow"/>: each notice handed to it is sent at
/// once, through its payload form, and the workflow id it was handed to is kept.
/// </summary>
sealed class NotifyingTemporal : IClientInterceptor
{
    readonly EngineServices services;

    public NotifyingTemporal(EngineServices services)
    {
        this.services = services;
        Client = new TemporalClient(TemporalConnection.CreateLazy(new TemporalConnectionOptions("127.0.0.1:1")), new TemporalClientOptions { Interceptors = [this] });
    }

    public ITemporalClient Client { get; }

    public List<string> WorkflowIds { get; } = [];

    public ClientOutboundInterceptor InterceptClient(ClientOutboundInterceptor nextInterceptor) => new Outbound(this, nextInterceptor);

    sealed class Outbound(NotifyingTemporal temporal, ClientOutboundInterceptor next) : ClientOutboundInterceptor(next)
    {
        public override async Task<WorkflowHandle<TWorkflow, TResult>> StartWorkflowAsync<TWorkflow, TResult>(StartWorkflowInput input)
        {
            temporal.WorkflowIds.Add(input.Options.Id!);
            var converter = Temporalio.Converters.DataConverter.Default.PayloadConverter;
            var notices = (IReadOnlyList<Notice>)converter.ToValue(converter.ToPayload(input.Options.StartSignalArgs!.Single()), typeof(IReadOnlyList<Notice>))!;
            foreach (var notice in notices)
                await new RunNotifier(temporal.services).SendAsync(notice, TestContext.Current.CancellationToken);
            return new WorkflowHandle<TWorkflow, TResult>(temporal.Client, input.Options.Id!);
        }
    }
}
