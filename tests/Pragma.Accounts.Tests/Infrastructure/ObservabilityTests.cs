using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pragma.Accounts.Infrastructure.Api;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Tests.Infrastructure;

public sealed class JsonLogFormatterTests
{
    private static string Format(LogLevel level, string message, Exception? exception = null, string? correlationId = null)
    {
        var formatter = new PragmaJsonConsoleFormatter(new TestOptionsMonitor(new PragmaJsonFormatterOptions { ServiceName = "svc-under-test" }));
        var scopes = new LoggerExternalScopeProvider();
        using var scope = correlationId is null ? null : scopes.Push(new Dictionary<string, object> { ["correlationId"] = correlationId });
        var writer = new StringWriter();
        formatter.Write(new LogEntry<string>(level, "Some.Category", new EventId(1), message, exception, (state, _) => state), scopes, writer);
        return writer.ToString();
    }

    [Fact]
    public void Line_IsOneJsonObjectWithTimestampLevelServiceAndCategory()
    {
        var line = Format(LogLevel.Warning, "hello world");

        Assert.EndsWith("\n", line, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(line);
        var root = json.RootElement;
        Assert.Equal("Warning", root.GetProperty("level").GetString());
        Assert.Equal("svc-under-test", root.GetProperty("service").GetString());
        Assert.Equal("Some.Category", root.GetProperty("category").GetString());
        Assert.Equal("hello world", root.GetProperty("message").GetString());
        Assert.True(DateTimeOffset.TryParse(root.GetProperty("timestamp").GetString(), out var timestamp));
        Assert.Equal(TimeSpan.Zero, timestamp.Offset);
    }

    [Fact]
    public void Line_IncludesCorrelationIdFromScope_AndTraceIds()
    {
        using var activity = new Activity("test").Start();

        var line = Format(LogLevel.Information, "with context", correlationId: "corr-12345678");

        using var json = JsonDocument.Parse(line);
        Assert.Equal("corr-12345678", json.RootElement.GetProperty("correlationId").GetString());
        Assert.Equal(activity.TraceId.ToString(), json.RootElement.GetProperty("traceId").GetString());
        Assert.Equal(activity.SpanId.ToString(), json.RootElement.GetProperty("spanId").GetString());
    }

    [Fact]
    public void Line_IncludesTheException()
    {
        var line = Format(LogLevel.Error, "failed", new InvalidOperationException("boom"));

        using var json = JsonDocument.Parse(line);
        Assert.Contains("boom", json.RootElement.GetProperty("exception").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Line_IsEscapedSoLogInjectionCannotForgeAnotherEntry()
    {
        var line = Format(LogLevel.Information, "evil\n{\"level\":\"Critical\"}");

        Assert.Single(line.TrimEnd('\n').Split('\n'));
        using var json = JsonDocument.Parse(line);
        Assert.Equal("Information", json.RootElement.GetProperty("level").GetString());
    }

    [Fact]
    public void Registration_AddsTheFormatterByName()
    {
        using var provider = new ServiceCollection().AddPragmaObservability("my-service").BuildServiceProvider();

        var formatters = provider.GetServices<ConsoleFormatter>().ToList();

        Assert.Contains(formatters, f => f.Name == PragmaJsonConsoleFormatter.FormatterName);
        Assert.Equal("my-service", provider.GetRequiredService<IOptionsMonitor<PragmaJsonFormatterOptions>>().CurrentValue.ServiceName);
    }

    private sealed class TestOptionsMonitor(PragmaJsonFormatterOptions value) : IOptionsMonitor<PragmaJsonFormatterOptions>
    {
        public PragmaJsonFormatterOptions CurrentValue => value;

        public PragmaJsonFormatterOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<PragmaJsonFormatterOptions, string?> listener) => null;
    }
}

/// <summary>Automatic redaction: classified log parameters never reach a log sink.</summary>
public sealed class LogRedactionTests
{
    [Fact]
    public void ClassifiedParameters_AreErasedFromTheLogOutput()
    {
        using var provider = new ServiceCollection()
            .AddLogging(logging => logging.AddFakeLogging())
            .AddPragmaRedaction()
            .BuildServiceProvider();
        var logger = provider.GetRequiredService<ILogger<AccountAuditCategory>>();

        AccountAudit.Created(logger, "acc-1", "Ana Perez Secretname");

        var record = provider.GetFakeLogCollector().GetSnapshot().Single();
        Assert.Contains("acc-1", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Ana", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Secretname", record.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(record.StructuredState ?? [], pair => pair.Value?.Contains("Secretname", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void TaxonomyClassifications_AreDistinct()
    {
        Assert.NotEqual(PragmaTaxonomy.Pii, PragmaTaxonomy.Financial);
        Assert.NotEqual(PragmaTaxonomy.Financial, PragmaTaxonomy.Secret);
        Assert.Equal(PragmaTaxonomy.Name, PragmaTaxonomy.Pii.TaxonomyName);
    }
}

public sealed class CorrelationIdPropagationTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutgoingCall_CarriesTheCorrelationIdOfTheCurrentRequest()
    {
        var context = new DefaultHttpContext();
        context.Items[CorrelationIdMiddleware.ItemKey] = "corr-abcdef12";
        var recorder = new RecordingHandler();
        using var client = new HttpClient(new CorrelationIdDelegatingHandler(Accessor(context)) { InnerHandler = recorder });

        await client.GetAsync(new Uri("http://downstream/x"), _ct);

        Assert.Equal("corr-abcdef12", recorder.Request!.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());
    }

    [Fact]
    public async Task ExistingHeader_IsNotOverwritten_AndNoRequestContextMeansNoHeader()
    {
        var context = new DefaultHttpContext();
        context.Items[CorrelationIdMiddleware.ItemKey] = "corr-abcdef12";
        var recorder = new RecordingHandler();
        using var withHeader = new HttpClient(new CorrelationIdDelegatingHandler(Accessor(context)) { InnerHandler = recorder });
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://downstream/x");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, "already-set-1");

        await withHeader.SendAsync(request, _ct);
        Assert.Equal("already-set-1", recorder.Request!.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single());

        using var withoutContext = new HttpClient(new CorrelationIdDelegatingHandler(Accessor(null)) { InnerHandler = recorder });
        await withoutContext.GetAsync(new Uri("http://downstream/y"), _ct);
        Assert.False(recorder.Request!.Headers.Contains(CorrelationIdMiddleware.HeaderName));
    }

    // HttpContextAccessor keeps its context in a shared AsyncLocal, so each case gets its own accessor double.
    private static IHttpContextAccessor Accessor(HttpContext? context)
    {
        var accessor = NSubstitute.Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        return accessor;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}

public sealed class BusinessMetricsTests
{
    private readonly TestMeterFactory _factory = new();

    [Fact]
    public void BusinessCounters_AreRecordedWithTheirTags()
    {
        var metrics = new AccountsMetrics(_factory);
        using var created = new MetricCollector<long>(_factory, AccountsMetrics.MeterName, "accounts.created");
        using var dispatched = new MetricCollector<long>(_factory, AccountsMetrics.MeterName, "accounts.events.dispatched");
        using var failures = new MetricCollector<long>(_factory, AccountsMetrics.MeterName, "accounts.events.dispatch_failures");
        using var backlog = new MetricCollector<long>(_factory, AccountsMetrics.MeterName, "accounts.outbox.backlog");

        metrics.AccountCreated("SAVINGS");
        metrics.EventsDispatched(5);
        metrics.EventDispatchFailed("ACCOUNT_CREATED");
        metrics.SetOutboxBacklog(42);
        backlog.RecordObservableInstruments();

        Assert.Equal("SAVINGS", created.LastMeasurement!.Tags["account.type"]);
        Assert.Equal(1, created.GetMeasurementSnapshot().EvaluateAsCounter());
        Assert.Equal(5, dispatched.GetMeasurementSnapshot().EvaluateAsCounter());
        Assert.Equal("ACCOUNT_CREATED", failures.LastMeasurement!.Tags["event.type"]);
        Assert.Equal(42, backlog.LastMeasurement!.Value);
    }
}

public sealed class SecurityHeadersTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("/api/v1/accounts", "default-src 'none'; frame-ancestors 'none'")]
    [InlineData("/swagger/index.html", SecurityHeadersMiddleware.SwaggerContentSecurityPolicy)]
    public async Task Middleware_SetsEverySecurityHeader(string path, string expectedCsp)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        var started = new List<Func<Task>>();
        var features = Substitute.For<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>();
        features.Headers.Returns(context.Response.Headers);
        features.When(f => f.OnStarting(Arg.Any<Func<object, Task>>(), Arg.Any<object>()))
            .Do(call => started.Add(() => call.Arg<Func<object, Task>>()(call.Arg<object>())));
        context.Features.Set(features);

        await new SecurityHeadersMiddleware(_ => Task.CompletedTask).InvokeAsync(context);
        foreach (var callback in started)
        {
            await callback();
        }

        var headers = context.Response.Headers;
        Assert.Equal("max-age=31536000; includeSubDomains", headers["Strict-Transport-Security"]);
        Assert.Equal("nosniff", headers["X-Content-Type-Options"]);
        Assert.Equal("DENY", headers["X-Frame-Options"]);
        Assert.Equal("no-referrer", headers["Referrer-Policy"]);
        Assert.Equal(expectedCsp, headers["Content-Security-Policy"]);
        Assert.Equal("no-store", headers["Cache-Control"]);
    }

    [Fact]
    public void NullGuards()
    {
        Assert.Throws<ArgumentNullException>(() => HelpersApplicationBuilderExtensions.UsePragmaHelpers(null!));
        Assert.Throws<ArgumentException>(() => new ServiceCollection().AddPragmaObservability(" "));
        _ = NullLogger.Instance;
    }
}
