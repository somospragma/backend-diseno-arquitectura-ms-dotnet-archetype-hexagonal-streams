using System.Text;
using System.Text.RegularExpressions;
using Pragma.Accounts.Domain.Model.Accounts;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate;
using Pragma.Accounts.Domain.Model.Accounts.AccountAggregate.Events;
using Pragma.Accounts.Infrastructure.Helpers;

namespace Pragma.Accounts.Infrastructure.Api;

/// <summary>Body of creation (POST) and replacement (PUT).</summary>
public sealed record AccountRequest(string? HolderName, string? Email, string? AccountType, decimal? Balance, string? Status = null);

/// <summary>Body of a partial update (PATCH): only the present fields are applied.</summary>
public sealed record AccountPatchRequest(string? HolderName, string? Email, string? AccountType, decimal? Balance, string? Status);

/// <summary>Search body (HTTP QUERY method).</summary>
public sealed record AccountSearchRequest(string? Status, string? AccountType, string? HolderName);

/// <summary>Public representation of an account. The e-mail is masked.</summary>
public sealed record AccountResponse(
    string Id,
    string HolderName,
    string Email,
    string AccountType,
    decimal Balance,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record CreditScoreResponse(string AccountId, int Score, string Rating);

/// <summary>Event published through Server-Sent Events.</summary>
public sealed record AccountEventResponse(string AccountId, string EventId, string Type, DateTimeOffset OccurredAt);

/// <summary>
/// One page of accounts. <see cref="Items"/> is streamed from the data store while the JSON is written;
/// <see cref="NextCursor"/> is declared after it so it is computed once the last item has been written.
/// </summary>
public sealed class AccountPageResponse(IAsyncEnumerable<AccountResponse> source, int limit)
{
    private string? _lastId;
    private int _count;

    public IAsyncEnumerable<AccountResponse> Items => TrackAsync(source);

    /// <summary>Opaque cursor of the next page, or null when this page was not full.</summary>
    public string? NextCursor => _count >= limit && _lastId is not null ? PageCursor.Encode(_lastId) : null;

    private async IAsyncEnumerable<AccountResponse> TrackAsync(IAsyncEnumerable<AccountResponse> items)
    {
        await foreach (var item in items.ConfigureAwait(false))
        {
            _count++;
            _lastId = item.Id;
            yield return item;
        }
    }
}

/// <summary>Opaque keyset cursor: the last id of the previous page, base64url encoded.</summary>
public static class PageCursor
{
    public static string Encode(string lastId) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(lastId)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool TryDecode(string? cursor, out AccountId? after)
    {
        after = null;
        if (string.IsNullOrEmpty(cursor))
        {
            return true;
        }

        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + ((4 - (padded.Length % 4)) % 4), '=');
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            if (!AccountId.TryParse(text, out var id))
            {
                return false;
            }

            after = id;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

internal static class AccountRestMapper
{
    public static AccountPatch ToDomain(AccountPatchRequest request) =>
        new(request.HolderName?.Trim(), request.Email?.Trim(), request.AccountType?.Trim(), request.Balance, request.Status);

    public static AccountResponse ToResponse(Account account) => new(
        account.Id.Value,
        account.HolderName.Value,
        SensitiveData.Mask(typeof(Account), nameof(Account.Email), account.Email.Value),
        account.AccountType.Value,
        account.Balance.Amount,
        account.Status.ToWire(),
        account.CreatedAt);

    public static CreditScoreResponse ToResponse(CreditScore score) => new(score.AccountId, score.Score, score.Rating);

    public static AccountEventResponse ToResponse(AccountEvent accountEvent) =>
        new(accountEvent.AccountId, accountEvent.EventId, accountEvent.Type, accountEvent.OccurredAt);
}

/// <summary>
/// Explicit input validation with allowlists: every free-text field has a type, a length bound and a
/// character allowlist, so markup and injection payloads are rejected before they reach the domain.
/// </summary>
internal static partial class RequestValidator
{
    private const int MaxSearchTermLength = 120;

    public static bool TryBuildCommand(AccountRequest request, out OpenAccountCommand? command, out Dictionary<string, string[]> errors)
    {
        command = null;
        errors = [];
        if (!TryCommon(request, errors, out var holder, out var email, out var type, out var balance, out _))
        {
            return false;
        }

        command = new OpenAccountCommand(holder, email, type, balance);
        return true;
    }

    public static bool TryBuildReplacement(AccountRequest request, out ReplaceAccountCommand? command, out Dictionary<string, string[]> errors)
    {
        command = null;
        errors = [];
        if (!TryCommon(request, errors, out var holder, out var email, out var type, out var balance, out var status))
        {
            return false;
        }

        command = new ReplaceAccountCommand(holder, email, type, balance, status);
        return true;
    }

    public static Dictionary<string, string[]> Validate(AccountPatchRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (!string.IsNullOrWhiteSpace(request.HolderName) && !HolderName.TryParse(request.HolderName, out _))
        {
            errors["holderName"] = HolderNameMessage;
        }

        if (!string.IsNullOrWhiteSpace(request.Email) && !Email.TryParse(request.Email, out _))
        {
            errors["email"] = ["must be a valid email address"];
        }

        if (!string.IsNullOrWhiteSpace(request.AccountType) && !AccountType.TryParse(request.AccountType, out _))
        {
            errors["accountType"] = AccountTypeMessage;
        }

        if (request.Balance is { } balance && !Money.TryOf(balance, out _))
        {
            errors["balance"] = BalanceMessage;
        }

        if (!string.IsNullOrWhiteSpace(request.Status) && !AccountStatusNames.IsValid(request.Status))
        {
            errors["status"] = StatusMessage;
        }

        return errors;
    }

    public static bool TryBuildCriteria(AccountSearchRequest request, out AccountSearchCriteria? criteria, out Dictionary<string, string[]> errors)
    {
        errors = [];
        criteria = null;
        AccountStatus? status = null;
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (AccountStatusNames.TryParse(request.Status, out var parsed))
            {
                status = parsed;
            }
            else
            {
                errors["status"] = StatusMessage;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.AccountType) && !SearchType().IsMatch(request.AccountType))
        {
            errors["accountType"] = AccountTypeMessage;
        }

        if (!string.IsNullOrWhiteSpace(request.HolderName)
            && (request.HolderName.Length > MaxSearchTermLength || !SearchTerm().IsMatch(request.HolderName)))
        {
            errors["holderName"] = HolderNameMessage;
        }

        if (errors.Count > 0)
        {
            return false;
        }

        criteria = new AccountSearchCriteria(status, request.AccountType?.Trim(), request.HolderName?.Trim());
        return true;
    }

    private static readonly string[] HolderNameMessage =
        [$"must be 1 to {HolderName.MaxLength} letters, spaces, apostrophes, dots or hyphens"];

    private static readonly string[] AccountTypeMessage = ["must be 3 to 30 upper-case letters or underscores"];

    private static readonly string[] BalanceMessage = ["must be between 0 and 999999999999999 with at most 4 decimals"];

    private static readonly string[] StatusMessage =
        [$"must be one of {AccountStatusNames.Active}, {AccountStatusNames.Inactive}, {AccountStatusNames.Blocked}"];

    private static bool TryCommon(
        AccountRequest request,
        Dictionary<string, string[]> errors,
        out HolderName holder,
        out Email email,
        out AccountType type,
        out Money balance,
        out AccountStatus status)
    {
        if (!HolderName.TryParse(request.HolderName, out holder))
        {
            errors["holderName"] = string.IsNullOrWhiteSpace(request.HolderName) ? ["is required"] : HolderNameMessage;
        }

        if (!Email.TryParse(request.Email, out email))
        {
            errors["email"] = string.IsNullOrWhiteSpace(request.Email) ? ["is required"] : ["must be a valid email address"];
        }

        if (!AccountType.TryParse(request.AccountType, out type))
        {
            errors["accountType"] = string.IsNullOrWhiteSpace(request.AccountType) ? ["is required"] : AccountTypeMessage;
        }

        balance = Money.Zero;
        if (request.Balance is { } amount && !Money.TryOf(amount, out balance))
        {
            errors["balance"] = BalanceMessage;
        }

        status = AccountStatus.Active;
        if (!string.IsNullOrWhiteSpace(request.Status) && !AccountStatusNames.TryParse(request.Status, out status))
        {
            errors["status"] = StatusMessage;
        }

        return errors.Count == 0;
    }

    [GeneratedRegex("^[A-Z_]{1,30}$")]
    private static partial Regex SearchType();

    [GeneratedRegex(@"^[\p{L}\p{M} .'-]+$")]
    private static partial Regex SearchTerm();
}
