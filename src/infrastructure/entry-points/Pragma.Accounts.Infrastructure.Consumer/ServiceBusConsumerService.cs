using System.Diagnostics.CodeAnalysis;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;
using Pragma.Accounts.Domain.UseCases.Accounts;

namespace Pragma.Accounts.Infrastructure.Consumer;

/// <summary>
/// Hosts a <see cref="ServiceBusProcessor"/> and forwards every message to <see cref="AccountEventMessageProcessor"/>.
/// Thin SDK glue: the settlement rules live in the processor, which is tested with doubles.
/// </summary>
[ExcludeFromCodeCoverage(Justification = "Thin glue over the Azure Service Bus SDK; the behavior is covered through AccountEventMessageProcessor")]
internal sealed partial class ServiceBusConsumerService(
    [FromKeyedServices(ConsumerServiceCollectionExtensions.ClientKey)] ServiceBusClient client,
    AccountEventMessageProcessor processor,
    IOptions<ConsumerOptions> options,
    ILogger<ServiceBusConsumerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var serviceBusProcessor = client.CreateProcessor(
            settings.QueueName,
            new ServiceBusProcessorOptions
            {
                AutoCompleteMessages = false,
                MaxConcurrentCalls = settings.MaxConcurrentCalls,
                PrefetchCount = settings.PrefetchCount,
                ReceiveMode = ServiceBusReceiveMode.PeekLock,
            });
        await using (serviceBusProcessor.ConfigureAwait(false))
        {
            serviceBusProcessor.ProcessMessageAsync += args => HandleAsync(args, stoppingToken);
            serviceBusProcessor.ProcessErrorAsync += args =>
            {
                ProcessorFailed(logger, args.Exception, args.ErrorSource.ToString());
                return Task.CompletedTask;
            };
            await serviceBusProcessor.StartProcessingAsync(stoppingToken).ConfigureAwait(false);
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Host shutdown: stop the processor below.
            }

            await serviceBusProcessor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(ProcessMessageEventArgs args, CancellationToken stoppingToken)
    {
        var message = args.Message;
        var properties = message.ApplicationProperties.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        var incoming = new IncomingMessage(message.MessageId, message.Subject, message.DeliveryCount, message.Body, properties);
        try
        {
            await processor.ProcessAsync(incoming, new ProcessMessageSettlement(args), stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One failing message never stops the processor: the lock expires and the broker redelivers it.
            ProcessorFailed(logger, ex, "Handler");
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Service Bus consumer error ({Source})")]
    private static partial void ProcessorFailed(ILogger logger, Exception exception, string source);

    private sealed class ProcessMessageSettlement(ProcessMessageEventArgs args) : IMessageSettlement
    {
        public Task CompleteAsync(CancellationToken cancellationToken) => args.CompleteMessageAsync(args.Message, cancellationToken);

        public Task AbandonAsync(CancellationToken cancellationToken) => args.AbandonMessageAsync(args.Message, cancellationToken: cancellationToken);

        public Task DeadLetterAsync(string reason, string description, CancellationToken cancellationToken) =>
            args.DeadLetterMessageAsync(args.Message, reason, description, cancellationToken);
    }
}

public static class ConsumerServiceCollectionExtensions
{
    /// <summary>Key of the consumer ServiceBusClient, so it never replaces the client of the outbox relay.</summary>
    public const string ClientKey = "account-event-consumer";

    /// <summary>
    /// Registers the optional consumer worker when <c>Consumer:Enabled</c> is true; otherwise it registers nothing.
    /// The caller provides <see cref="IIdempotencyStore"/> (the persistence adapter) for deduplication by MessageId.
    /// </summary>
    public static IServiceCollection AddAccountEventConsumer(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        var settings = configuration.GetSection(ConsumerOptions.Section).Get<ConsumerOptions>();
        if (settings is not { Enabled: true })
        {
            return services;
        }

        services.AddOptions<ConsumerOptions>()
            .BindConfiguration(ConsumerOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<ConsumerOptions>, ConsumerOptionsValidator>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IProcessedMessageStore, IdempotencyProcessedMessageStore>();
        services.AddSingleton<IAccountEventProjection, LoggingAccountEventProjection>();
        services.AddScoped<HandleAccountEventUseCase>();
        services.AddSingleton<AccountEventMessageProcessor>();
        services.AddKeyedSingleton(ClientKey, (provider, _) => CreateClient(provider.GetRequiredService<IOptions<ConsumerOptions>>().Value));
        services.AddHostedService<ServiceBusConsumerService>();
        return services;
    }

    [ExcludeFromCodeCoverage(Justification = "Creates the SDK client with real credentials")]
    private static ServiceBusClient CreateClient(ConsumerOptions options) =>
        string.IsNullOrWhiteSpace(options.ConnectionString)
            ? new ServiceBusClient(options.FullyQualifiedNamespace, new DefaultAzureCredential())
            : new ServiceBusClient(options.ConnectionString);
}
