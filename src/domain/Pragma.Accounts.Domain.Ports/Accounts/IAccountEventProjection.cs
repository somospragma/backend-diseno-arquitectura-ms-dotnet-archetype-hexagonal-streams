using Pragma.Accounts.Domain.Model.Accounts;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Read model fed by consumed account events. Optional consumer profile.</summary>
public interface IAccountEventProjection
{
    Task ProjectAsync(AccountEvent accountEvent, CancellationToken cancellationToken);
}
