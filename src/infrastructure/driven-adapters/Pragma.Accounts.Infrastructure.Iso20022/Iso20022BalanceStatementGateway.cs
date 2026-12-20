using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Infrastructure.Iso20022;

/// <summary>Destination of the generated statement messages (file drop, broker, SFTP...). The default sink only logs the message id.</summary>
public interface IStatementXmlSink
{
    Task WriteAsync(string messageId, string xml, CancellationToken cancellationToken);
}

/// <summary>Default sink: logs the message id and size, never the content (it carries an IBAN).</summary>
internal sealed partial class LoggingStatementXmlSink(ILogger<LoggingStatementXmlSink> logger) : IStatementXmlSink
{
    public Task WriteAsync(string messageId, string xml, CancellationToken cancellationToken)
    {
        Emitted(logger, messageId, xml.Length);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "camt.053 statement {MessageId} emitted ({Length} characters)")]
    private static partial void Emitted(ILogger logger, string messageId, int length);
}

/// <summary>Issues balance statements as ISO 20022 camt.053.001.xx messages (version of <see cref="Camt053Mapper.Schema"/>) through an <see cref="IStatementXmlSink"/>.</summary>
public sealed class Iso20022BalanceStatementGateway(IStatementXmlSink sink, Camt053Mapper mapper, TimeProvider clock) : IBalanceStatementGateway
{
    public async Task EmitAsync(BalanceStatement statement, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var messageId = "ST" + Guid.CreateVersion7(now).ToString("N", CultureInfo.InvariantCulture);
        var document = mapper.ToXml(statement, messageId, messageId, now);
        await sink.WriteAsync(messageId, document.ToString(), cancellationToken).ConfigureAwait(false);
    }
}

public static class Iso20022ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the camt.053 adapter as the balance statement gateway (profile: iso20022). The version comes from
    /// <c>Iso20022:Camt053Version</c> ("13" by default, "08" for CBPR+ clients) and is validated at startup.
    /// </summary>
    public static IServiceCollection AddIso20022BalanceStatements(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<Iso20022Options>()
            .Bind(configuration.GetSection(Iso20022Options.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(provider => new Camt053Mapper(Camt053Schema.Of(provider.GetRequiredService<IOptions<Iso20022Options>>().Value.Camt053Version)));
        services.AddSingleton<IStatementXmlSink, LoggingStatementXmlSink>();
        services.AddSingleton<IBalanceStatementGateway, Iso20022BalanceStatementGateway>();
        return services;
    }
}
