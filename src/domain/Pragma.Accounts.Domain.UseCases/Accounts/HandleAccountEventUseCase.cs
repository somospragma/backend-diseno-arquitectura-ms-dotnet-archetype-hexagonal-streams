using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Domain.Model.Exceptions;
using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Domain.UseCases.Accounts;

/// <summary>
/// Reacts to an account event received from the broker (optional consumer worker): validates the contract
/// (known type and schema version) and projects it into the read model. An invalid event is a business error
/// the consumer dead-letters instead of retrying.
/// </summary>
public sealed class HandleAccountEventUseCase(IAccountEventProjection projection)
{
    private static readonly string[] KnownTypes = [AccountEventTypes.Created, AccountEventTypes.Updated, AccountEventTypes.Deleted];

    public Task ExecuteAsync(AccountEvent accountEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountEvent);
        if (accountEvent.SchemaVersion != AccountEvent.CurrentSchemaVersion)
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"Unsupported event schema version {accountEvent.SchemaVersion}");
        }

        if (!KnownTypes.Contains(accountEvent.Type, StringComparer.Ordinal))
        {
            throw new BusinessException(ErrorCatalog.ValidationError, $"Unknown event type '{accountEvent.Type}'");
        }

        return projection.ProjectAsync(accountEvent, cancellationToken);
    }
}
