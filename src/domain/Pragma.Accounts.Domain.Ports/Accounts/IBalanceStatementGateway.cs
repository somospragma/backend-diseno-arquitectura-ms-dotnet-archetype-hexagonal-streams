using Pragma.Accounts.Domain.Model.Accounts;

namespace Pragma.Accounts.Domain.Ports.Accounts;

/// <summary>Issues a balance statement to the outside world. Optional ISO 20022 profile: the adapter decides the format.</summary>
public interface IBalanceStatementGateway
{
    Task EmitAsync(BalanceStatement statement, CancellationToken cancellationToken);
}
