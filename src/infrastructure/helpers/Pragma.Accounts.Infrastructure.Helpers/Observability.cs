using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Pragma.Accounts.Infrastructure.Helpers;

/// <summary>Business metrics of the service (System.Diagnostics.Metrics), exported by OpenTelemetry through <see cref="MeterName"/>.</summary>
public sealed class AccountsMetrics
{
    public const string MeterName = "Pragma.Accounts";

    private readonly Counter<long> _accountsCreated;
    private readonly Counter<long> _eventsDispatched;
    private readonly Counter<long> _eventDispatchFailures;
    private readonly Counter<long> _eventsDeadLettered;
    private readonly Counter<long> _streamEventsDropped;
    private readonly Counter<long> _consumerMessages;
    private readonly UpDownCounter<long> _streamSubscribers;
    private long _outboxBacklog;

    public AccountsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName, "1.0.0");
        _accountsCreated = meter.CreateCounter<long>("accounts.created", "{account}", "Accounts opened");
        _eventsDispatched = meter.CreateCounter<long>("accounts.events.dispatched", "{event}", "Outbox events delivered to the message broker");
        _eventDispatchFailures = meter.CreateCounter<long>("accounts.events.dispatch_failures", "{event}", "Failed attempts to deliver an outbox event");
        _eventsDeadLettered = meter.CreateCounter<long>("accounts.events.dead_lettered", "{event}", "Outbox events that exhausted their delivery attempts");
        _streamEventsDropped = meter.CreateCounter<long>("accounts.stream.dropped", "{event}", "Live stream events dropped for slow subscribers (DropOldest)");
        _consumerMessages = meter.CreateCounter<long>("accounts.consumer.messages", "{message}", "Messages handled by the optional broker consumer, by outcome");
        _streamSubscribers = meter.CreateUpDownCounter<long>("accounts.stream.subscribers", "{subscriber}", "Active live stream subscribers");
        meter.CreateObservableGauge("accounts.outbox.backlog", () => Interlocked.Read(ref _outboxBacklog), "{event}", "Outbox events waiting for delivery");
    }

    public void AccountCreated(string accountType) =>
        _accountsCreated.Add(1, new KeyValuePair<string, object?>("account.type", accountType));

    public void EventsDispatched(int count) => _eventsDispatched.Add(count);

    public void EventDispatchFailed(string eventType) =>
        _eventDispatchFailures.Add(1, new KeyValuePair<string, object?>("event.type", eventType));

    public void EventDeadLettered(string eventType) =>
        _eventsDeadLettered.Add(1, new KeyValuePair<string, object?>("event.type", eventType));

    public void ConsumerMessageHandled(string outcome) =>
        _consumerMessages.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void StreamEventDropped() => _streamEventsDropped.Add(1);

    public void StreamSubscriberAdded() => _streamSubscribers.Add(1);

    public void StreamSubscriberRemoved() => _streamSubscribers.Add(-1);

    public void SetOutboxBacklog(int pending) => Interlocked.Exchange(ref _outboxBacklog, pending);
}

/// <summary>Copies the current correlation id to outgoing HTTP calls so traces can be joined across services.</summary>
public sealed class CorrelationIdDelegatingHandler(IHttpContextAccessor accessor) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (accessor.HttpContext?.Items[CorrelationIdMiddleware.ItemKey] is string correlationId
            && !request.Headers.Contains(CorrelationIdMiddleware.HeaderName))
        {
            request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, correlationId);
        }

        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>Options of the JSON console formatter.</summary>
public sealed class PragmaJsonFormatterOptions : ConsoleFormatterOptions
{
    /// <summary>Value of the <c>service</c> field of every log line.</summary>
    public string ServiceName { get; set; } = "pragma-accounts";
}

/// <summary>
/// One JSON object per line: timestamp (UTC), level, service, category, message, trace and correlation ids,
/// and the exception when present. Structured for Azure Monitor / Log Analytics ingestion.
/// </summary>
public sealed class PragmaJsonConsoleFormatter(IOptionsMonitor<PragmaJsonFormatterOptions> options) : ConsoleFormatter(FormatterName)
{
    public const string FormatterName = "pragma-json";

    public override void Write<TState>(in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        ArgumentNullException.ThrowIfNull(textWriter);
        var message = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (message is null && logEntry.Exception is null)
        {
            return;
        }

        var settings = options.CurrentValue;
        var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("timestamp", TimeProvider.System.GetUtcNow().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            json.WriteString("level", logEntry.LogLevel.ToString());
            json.WriteString("service", settings.ServiceName);
            json.WriteString("category", logEntry.Category);
            json.WriteString("message", message);
            var activity = Activity.Current;
            if (activity is not null)
            {
                json.WriteString("traceId", activity.TraceId.ToString());
                json.WriteString("spanId", activity.SpanId.ToString());
            }

            string? correlationId = null;
            scopeProvider?.ForEachScope(
                (scope, _) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object>> pairs)
                    {
                        foreach (var pair in pairs)
                        {
                            if (pair.Key == "correlationId")
                            {
                                correlationId = pair.Value?.ToString();
                            }
                        }
                    }
                },
                state: 0);
            if (correlationId is not null)
            {
                json.WriteString("correlationId", correlationId);
            }

            if (logEntry.Exception is not null)
            {
                json.WriteString("exception", logEntry.Exception.ToString());
            }

            json.WriteEndObject();
        }

        textWriter.Write(Encoding.UTF8.GetString(buffer.ToArray()));
        textWriter.Write('\n');
    }
}

/// <summary>Data classification taxonomy used to annotate log parameters (see docs/sensitive-data-catalog.md).</summary>
public static class PragmaTaxonomy
{
    public const string Name = "Pragma";

    public static DataClassification Pii { get; } = new(Name, nameof(Pii));

    public static DataClassification Financial { get; } = new(Name, nameof(Financial));

    public static DataClassification Secret { get; } = new(Name, nameof(Secret));
}

/// <summary>Marks a log parameter as personal data: it is erased by the redaction pipeline before reaching any sink.</summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.Field)]
public sealed class PiiDataAttribute() : DataClassificationAttribute(PragmaTaxonomy.Pii);

/// <summary>Marks a log parameter as financial data.</summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property | AttributeTargets.Field)]
public sealed class FinancialDataAttribute() : DataClassificationAttribute(PragmaTaxonomy.Financial);

public static class ObservabilityServiceCollectionExtensions
{
    /// <summary>Registers business metrics and the JSON console formatter.</summary>
    public static IServiceCollection AddPragmaObservability(this IServiceCollection services, string serviceName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        services.AddMetrics();
        services.AddSingleton<AccountsMetrics>();
        services.AddLogging(logging => logging.AddConsoleFormatter<PragmaJsonConsoleFormatter, PragmaJsonFormatterOptions>(
            options => options.ServiceName = serviceName));
        return services;
    }

    /// <summary>
    /// Erases classified data (PII, financial, secret) from structured logs. Parameters annotated with
    /// <see cref="PiiDataAttribute"/> or <see cref="FinancialDataAttribute"/> never reach the sink.
    /// </summary>
    public static IServiceCollection AddPragmaRedaction(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddRedaction(redaction => redaction.SetRedactor<ErasingRedactor>(
            new DataClassificationSet(PragmaTaxonomy.Pii, PragmaTaxonomy.Financial, PragmaTaxonomy.Secret)));
        services.AddLogging(logging => logging.EnableRedaction());
        return services;
    }

    /// <summary>Adds the correlation id of the current request to outgoing calls made through the HTTP client.</summary>
    public static IHttpClientBuilder AddCorrelationIdPropagation(this IHttpClientBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTransient<CorrelationIdDelegatingHandler>();
        return builder.AddHttpMessageHandler<CorrelationIdDelegatingHandler>();
    }
}
