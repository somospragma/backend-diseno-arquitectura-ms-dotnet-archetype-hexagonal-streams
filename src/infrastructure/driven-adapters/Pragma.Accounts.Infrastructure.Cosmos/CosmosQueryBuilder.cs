namespace Pragma.Accounts.Infrastructure.Cosmos;

/// <summary>Builds the parameterized Cosmos SQL of a listing: no value is ever concatenated into the text of the query.</summary>
internal static class CosmosQueryBuilder
{
    public static (string Sql, IReadOnlyDictionary<string, object> Parameters) Build(AccountQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var clauses = new List<string> { "(NOT IS_DEFINED(c.deletedAt) OR IS_NULL(c.deletedAt))" };
        var parameters = new Dictionary<string, object>(StringComparer.Ordinal) { ["@limit"] = query.Limit };
        if (query.OwnerId is not null)
        {
            clauses.Add("c.ownerId = @ownerId");
            parameters["@ownerId"] = query.OwnerId;
        }

        if (query.AfterId is not null)
        {
            clauses.Add("c.id > @after");
            parameters["@after"] = query.AfterId;
        }

        if (query.Status is not        if (query.Status is not        if (qstatus = @status");
            parameters["@status"] = query.Status;
        }

        if (query.AccountType is not null)
        {
            clauses.Add("c.accountType = @accountType");
            parameters["@accountType"] = query.AccountType;
        }

        if (query.HolderNameContains is not null)
        {
            clauses.Add("CONTAINS(LOWER(c.holderName), @holderName)");
            parameters["@holderName"] = query.HolderNameContains.ToLowerInvariant();
        }

        var sql = "SELECT * FROM c WHERE " + string.Join(" AND ", clauses) + " ORDER BY c.id OFFSET 0 LIMIT @limit";
        return (sql, parameters);
    }
}
