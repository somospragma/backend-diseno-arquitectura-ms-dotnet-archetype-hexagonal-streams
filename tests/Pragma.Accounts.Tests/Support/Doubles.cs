using Pragma.Accounts.Domain.Ports.Accounts;

namespace Pragma.Accounts.Tests.Support;

/// <summary>Unit of work double that just runs the delegate and records how many times it ran.</summary>
internal sealed class PassThroughUnitOfWork : IUnitOfWork
{
    public int Executions { get; private set; }

    public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        Executions++;
        return await work(cancellationToken);
    }
}
