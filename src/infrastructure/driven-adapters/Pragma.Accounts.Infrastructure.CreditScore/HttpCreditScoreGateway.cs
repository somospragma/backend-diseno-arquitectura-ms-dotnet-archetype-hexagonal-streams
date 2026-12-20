using System.ComponentModel.DataAnnotations;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Timeout;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.CreditScore;

public sealed class CreditScoreOptions
{
    public const string Section = "CreditScore";

    [Required]
    public Uri? BaseUrl { get; set; }

    /// <summary>Time budget of one HTTP attempt.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Time budget of the whole call, retries included. Keep it below the client request timeout.</summary>
    public TimeSpan TotalTimeout { get; set; } = TimeSpan.FromSeconds(10);

    [Range(1, 10)]
    public int MaxRetryAttempts { get; set; } = 3;

    /// <summary>Base delay of the exponential backoff (with jitter) between retries.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Bulkhead: maximum concurrent calls to the provider. Excess calls fail fast instead of queueing.</summary>
    [Range(1, 1000)]
    public int MaxConcurrentRequests { get; set; } = 20;

    public TimeSpan CircuitBreakSamplingDuration { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan CircuitBreakDuration { get; set; } = TimeSpan.FromSeconds(15);
}

internal sealed class CreditScoreOptionsValidator : IValidateOptions<CreditScoreOptions>
{
    public ValidateOptionsResult Validate(string? name, CreditScoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        if (options.AttemptTimeout <= TimeSpan.Zero || options.RetryDelay < TimeSpan.Zero || options.CircuitBreakDuration <= TimeSpan.Zero)
        {
            failures.Add("CreditScore timeouts and delays must be positive");
        }

        if (options.TotalTimeout <= options.AttemptTimeout)
        {
            failures.Add("CreditScore:TotalTimeout must be greater than AttemptTimeout");
        }

        if (options.CircuitBreakSamplingDuration < options.AttemptTimeout * 2)
        {
            failures.Add("CreditScore:CircuitBreakSamplingDuration must be at least twice the AttemptTimeout");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

/// <summary>Provider DTO: the external contract does not leak into the domain.</summary>
internal sealed record CreditScoreDto(string? AccountId, int Score, string? Rating);

/// <summary>HTTP client of the credit score provider.</summary>
internal sealed class HttpCreditScoreGateway(HttpClient http) : ICreditScoreGateway
{
    public async Task<Domain.Model.Accounts.CreditScore> GetAsync(string accountId, CancellationToken cancellationToken)
    {
        try
        {
            var dto = await http.GetFromJsonAsync<CreditScoreDto>(
                    $"/api/v1/credit-scores/{Uri.EscapeDataString(accountId)}", cancellationToken)
                .ConfigureAwait(false);
            return dto is null
                ? throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Empty response from credit score provider")
                : new Domain.Model.Accounts.CreditScore(accountId, dto.Score, dto.Rating ?? "UNKNOWN");
        }
        catch (HttpRequestException ex)
        {
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, innerException: ex);
        }
        catch (JsonException ex)
        {
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Malformed response from credit score provider", ex);
        }
        catch (ExecutionRejectedException ex)
        {
            // Open circuit, bulkhead rejection or pipeline timeout: the provider is not usable right now.
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Credit score provider rejected by resilience policy", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Client timeout (not a cancellation by the caller).
            throw new TechnicalException(ErrorCatalog.CreditScoreUnavailable, "Credit score provider timed out", ex);
        }
    }
}

public static class CreditScoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers the HTTP client with an explicit resilience pipeline: attempt and total timeouts, retry with exponential
    /// backoff and jitter, circuit breaker and a concurrency limiter (bulkhead) dedicated to this dependency.
    /// Returns the builder so the composition root can add cross-cutting handlers (correlation id).
    /// </summary>
    public static IHttpClientBuilder AddHttpCreditScoreGateway(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<CreditScoreOptions>()
            .BindConfiguration(CreditScoreOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<CreditScoreOptions>, CreditScoreOptionsValidator>();

        var client = services.AddHttpClient<ICreditScoreGateway, HttpCreditScoreGateway>((provider, http) =>
        {
            var options = provider.GetRequiredService<IOptions<CreditScoreOptions>>().Value;
            http.BaseAddress = options.BaseUrl;
            http.Timeout = options.TotalTimeout + TimeSpan.FromSeconds(1);
        });
        client.AddStandardResilienceHandler().Configure((resilience, provider) =>
        {
            var options = provider.GetRequiredService<IOptions<CreditScoreOptions>>().Value;
            resilience.AttemptTimeout.Timeout = options.AttemptTimeout;
            resilience.TotalRequestTimeout.Timeout = options.TotalTimeout;
            resilience.Retry.MaxRetryAttempts = options.MaxRetryAttempts;
            resilience.Retry.Delay = options.RetryDelay;
            resilience.Retry.BackoffType = DelayBackoffType.Exponential;
            resilience.Retry.UseJitter = true;
            resilience.CircuitBreaker.SamplingDuration = options.CircuitBreakSamplingDuration;
            resilience.CircuitBreaker.BreakDuration = options.CircuitBreakDuration;
            resilience.RateLimiter.DefaultRateLimiterOptions.PermitLimit = options.MaxConcurrentRequests;
            resilience.RateLimiter.DefaultRateLimiterOptions.QueueLimit = 0;
        });
        return client;
    }
}
