namespace Joist.AspNetCore.ApiContracts.Internal;

/// <summary>
/// Finds changes that affect clients. Requests and responses are judged in opposite directions: a request
/// may accept more than before but not less, and a response may promise less than before but not more.
/// </summary>
internal sealed class ContractComparer
{
    private enum Direction { Request, Response }

    private readonly ApiContract _baseline;
    private readonly ApiContract _current;
    private readonly List<ApiChange> _changes = [];
    private string _endpoint = string.Empty;
    private HashSet<(string?, string?, Direction)> _visited = [];

    private ContractComparer(ApiContract baseline, ApiContract current)
    {
        _baseline = baseline;
        _current = current;
    }

    public static IReadOnlyList<ApiChange> Compare(ApiContract baseline, ApiContract current)
    {
        var comparer = new ContractComparer(baseline, current);
        comparer.CompareEndpoints();
        return comparer._changes
            .OrderByDescending(c => c.Severity)
            .ThenBy(c => c.Endpoint, StringComparer.Ordinal)
            .ThenBy(c => c.Location, StringComparer.Ordinal)
            .ToList();
    }

    private void CompareEndpoints()
    {
        var before = Index(_baseline);
        var after = Index(_current);

        foreach (var (key, endpoint) in before)
        {
            _endpoint = endpoint.ToString();
            if (!after.TryGetValue(key, out var now))
            {
                Add(ApiChangeSeverity.Breaking, string.Empty, "Endpoint was removed.");
                continue;
            }

            _visited = [];
            CompareParameters(endpoint, now);
            CompareRequestBody(endpoint.RequestBody, now.RequestBody);
            CompareResponses(endpoint, now);
        }

        foreach (var (key, endpoint) in after)
        {
            if (!before.ContainsKey(key))
            {
                _endpoint = endpoint.ToString();
                Add(ApiChangeSeverity.Safe, string.Empty, "Endpoint was added.");
            }
        }
    }

    private static Dictionary<string, ApiEndpoint> Index(ApiContract contract)
    {
        var index = new Dictionary<string, ApiEndpoint>(StringComparer.Ordinal);
        foreach (var endpoint in contract.Endpoints)
        {
            index.TryAdd(ContractReader.MatchKey(endpoint), endpoint);
        }

        return index;
    }

    private void CompareParameters(ApiEndpoint before, ApiEndpoint after)
    {
        // Path parameters are matched by position: renaming {id} to {orderId} doesn't change the URL.
        var beforePath = before.Parameters.Where(p => p.In == "path").ToList();
        var afterPath = after.Parameters.Where(p => p.In == "path").ToList();
        for (var i = 0; i < Math.Min(beforePath.Count, afterPath.Count); i++)
        {
            CompareSchema(beforePath[i].Schema, afterPath[i].Schema, Direction.Request, $"path parameter '{afterPath[i].Name}'");
        }

        static string Key(ApiParameter p) => p.In + ":" + p.Name.ToLowerInvariant();
        var beforeOther = before.Parameters.Where(p => p.In != "path").GroupBy(Key).ToDictionary(g => g.Key, g => g.First());
        var afterOther = after.Parameters.Where(p => p.In != "path").GroupBy(Key).ToDictionary(g => g.Key, g => g.First());

        foreach (var (key, parameter) in beforeOther)
        {
            var where = $"{parameter.In} parameter '{parameter.Name}'";
            if (!afterOther.TryGetValue(key, out var now))
            {
                Add(ApiChangeSeverity.PotentiallyBreaking, where, "Parameter was removed. Clients that send it are ignored, which may change what they get.");
                continue;
            }

            if (!parameter.Required && now.Required)
            {
                Add(ApiChangeSeverity.Breaking, where, "Parameter is now required.");
            }
            else if (parameter.Required && !now.Required)
            {
                Add(ApiChangeSeverity.Safe, where, "Parameter is now optional.");
            }

            CompareSchema(parameter.Schema, now.Schema, Direction.Request, where);
        }

        foreach (var (key, parameter) in afterOther)
        {
            if (!beforeOther.ContainsKey(key))
            {
                var where = $"{parameter.In} parameter '{parameter.Name}'";
                Add(parameter.Required ? ApiChangeSeverity.Breaking : ApiChangeSeverity.Safe, where,
                    parameter.Required ? "Required parameter was added." : "Optional parameter was added.");
            }
        }
    }

    private void CompareRequestBody(ApiRequestBody? before, ApiRequestBody? after)
    {
        const string where = "request body";
        if (before is null && after is null)
        {
            return;
        }

        if (before is null)
        {
            Add(after!.Required ? ApiChangeSeverity.Breaking : ApiChangeSeverity.Safe, where,
                after.Required ? "A request body is now required." : "An optional request body was added.");
            return;
        }

        if (after is null)
        {
            Add(ApiChangeSeverity.PotentiallyBreaking, where, "The request body is no longer read. Clients that send one are ignored.");
            return;
        }

        if (!before.Required && after.Required)
        {
            Add(ApiChangeSeverity.Breaking, where, "The request body is now required.");
        }

        CompareSchema(before.Schema, after.Schema, Direction.Request, where);
    }

    private void CompareResponses(ApiEndpoint before, ApiEndpoint after)
    {
        var beforeByStatus = before.Responses.ToDictionary(r => r.StatusCode);
        var afterByStatus = after.Responses.ToDictionary(r => r.StatusCode);

        foreach (var (status, response) in beforeByStatus)
        {
            var where = $"response {status}";
            if (!afterByStatus.TryGetValue(status, out var now))
            {
                if (IsSuccess(status))
                {
                    Add(ApiChangeSeverity.Breaking, where, $"Status {status} is no longer returned. Clients that check for it will fail.");
                }
                else
                {
                    Add(ApiChangeSeverity.Safe, where, $"Status {status} is no longer documented.");
                }

                continue;
            }

            if (response.Schema is null && now.Schema is not null)
            {
                Add(ApiChangeSeverity.Safe, where, $"The response now has a body ({now.Schema}).");
            }
            else if (response.Schema is not null && now.Schema is null)
            {
                Add(ApiChangeSeverity.Breaking, where, $"The response no longer has a body (was {response.Schema}).");
            }
            else if (response.Schema is not null && now.Schema is not null)
            {
                CompareSchema(response.Schema, now.Schema, Direction.Response, where);
            }
        }

        foreach (var (status, _) in afterByStatus)
        {
            if (!beforeByStatus.ContainsKey(status))
            {
                Add(IsSuccess(status) ? ApiChangeSeverity.PotentiallyBreaking : ApiChangeSeverity.Safe, $"response {status}",
                    IsSuccess(status) ? $"New success status {status}. Clients may not expect it." : $"Status {status} is now documented.");
            }
        }
    }

    private static bool IsSuccess(int status) => status is >= 200 and < 300;

    private void CompareSchema(ApiSchema before, ApiSchema after, Direction direction, string where)
    {
        var isRequest = direction == Direction.Request;

        if (!before.Nullable && after.Nullable && !isRequest)
        {
            Add(ApiChangeSeverity.Breaking, where, "Can now be null.");
        }
        else if (before.Nullable && !after.Nullable && isRequest)
        {
            Add(ApiChangeSeverity.PotentiallyBreaking, where, "No longer declared nullable. The server may reject null.");
        }

        if (before.Type == "any" || after.Type == "any")
        {
            if (before.Type != after.Type)
            {
                var widened = after.Type == "any";
                Add(widened == isRequest ? ApiChangeSeverity.Safe : ApiChangeSeverity.PotentiallyBreaking, where,
                    $"Type changed from {Describe(before)} to {Describe(after)}.");
            }

            return;
        }

        if (before.Type != after.Type)
        {
            CompareMismatchedTypes(before, after, isRequest, where);
            return;
        }

        CompareFormats(before, after, isRequest, where);
        CompareEnums(before, after, isRequest, where);

        switch (after.Type)
        {
            case "array":
                CompareSchema(before.Items!, after.Items!, direction, where + "[]");
                break;
            case "dictionary":
                CompareSchema(before.Items!, after.Items!, direction, where + "[*]");
                break;
            case "object":
                CompareObjects(before.Ref, after.Ref, direction, where);
                break;
        }
    }

    private void CompareMismatchedTypes(ApiSchema before, ApiSchema after, bool isRequest, string where)
    {
        // A request that took integers can take any number; a response that sent integers may not start sending fractions.
        if (before.Type == "integer" && after.Type == "number")
        {
            Add(isRequest ? ApiChangeSeverity.Safe : ApiChangeSeverity.Breaking, where,
                isRequest ? "Now accepts any number, not only integers." : "Can now be a non-integer number.");
            return;
        }

        if (before.Type == "number" && after.Type == "integer")
        {
            Add(isRequest ? ApiChangeSeverity.Breaking : ApiChangeSeverity.Safe, where,
                isRequest ? "Now accepts only integers." : "Is now always an integer.");
            return;
        }

        Add(ApiChangeSeverity.Breaking, where, $"Type changed from {Describe(before)} to {Describe(after)}.");
    }

    private void CompareFormats(ApiSchema before, ApiSchema after, bool isRequest, string where)
    {
        if (string.Equals(before.Format, after.Format, StringComparison.Ordinal))
        {
            return;
        }

        if (before.Type == "integer" && IntegerRank(before.Format) is { } was && IntegerRank(after.Format) is { } now)
        {
            var wider = now > was;
            Add(wider == isRequest ? ApiChangeSeverity.Safe : ApiChangeSeverity.Breaking, where,
                wider == isRequest
                    ? $"Integer range changed from {before.Format} to {after.Format}."
                    : isRequest
                        ? $"Now accepts only {after.Format} values (was {before.Format})."
                        : $"Can now exceed the {before.Format} range ({after.Format}).");
            return;
        }

        if (before.Type == "number")
        {
            Add(ApiChangeSeverity.PotentiallyBreaking, where, $"Number format changed from {before.Format} to {after.Format}. Precision may differ.");
            return;
        }

        if (before.Format is null)
        {
            Add(isRequest ? ApiChangeSeverity.Breaking : ApiChangeSeverity.Safe, where,
                isRequest ? $"Now accepts only {after.Format} values." : $"Is now always {after.Format}.");
        }
        else if (after.Format is null)
        {
            Add(isRequest ? ApiChangeSeverity.Safe : ApiChangeSeverity.PotentiallyBreaking, where,
                isRequest ? $"No longer requires the {before.Format} format." : $"Is no longer guaranteed to be {before.Format}.");
        }
        else
        {
            Add(ApiChangeSeverity.Breaking, where, $"Format changed from {before.Format} to {after.Format}.");
        }
    }

    private static int? IntegerRank(string? format) => format switch
    {
        "int32" => 32,
        "int64" => 64,
        "int128" => 128,
        _ => null,
    };

    private void CompareEnums(ApiSchema before, ApiSchema after, bool isRequest, string where)
    {
        if (before.Enum is null && after.Enum is null)
        {
            return;
        }

        if (before.Enum is null)
        {
            Add(isRequest ? ApiChangeSeverity.Breaking : ApiChangeSeverity.Safe, where,
                isRequest ? $"Now accepts only {string.Join(", ", after.Enum!)}." : $"Is now limited to {string.Join(", ", after.Enum!)}.");
            return;
        }

        if (after.Enum is null)
        {
            Add(isRequest ? ApiChangeSeverity.Safe : ApiChangeSeverity.PotentiallyBreaking, where,
                isRequest ? "No longer limited to a set of values." : "Is no longer limited to a set of values. Clients may receive values they don't know.");
            return;
        }

        var removed = before.Enum.Except(after.Enum, StringComparer.Ordinal).ToList();
        var added = after.Enum.Except(before.Enum, StringComparer.Ordinal).ToList();
        if (removed.Count > 0)
        {
            Add(isRequest ? ApiChangeSeverity.Breaking : ApiChangeSeverity.Safe, where,
                $"{Plural(removed.Count, "Value", "Values")} removed: {string.Join(", ", removed)}." +
                (isRequest ? $" Clients that send {Plural(removed.Count, "it", "them")} are rejected." : string.Empty));
        }

        if (added.Count > 0)
        {
            Add(isRequest ? ApiChangeSeverity.Safe : ApiChangeSeverity.PotentiallyBreaking, where,
                $"{Plural(added.Count, "Value", "Values")} added: {string.Join(", ", added)}." +
                (isRequest ? string.Empty : $" Clients that switch over every value may not handle {Plural(added.Count, "it", "them")}."));
        }
    }

    private void CompareObjects(string? beforeRef, string? afterRef, Direction direction, string where)
    {
        // Types are compared by shape, and each pair once, so recursive types terminate.
        if (!_visited.Add((beforeRef, afterRef, direction)))
        {
            return;
        }

        var before = _baseline.Resolve(beforeRef);
        var after = _current.Resolve(afterRef);
        if (before is null || after is null)
        {
            return;
        }

        var isRequest = direction == Direction.Request;
        foreach (var (name, property) in before.Properties)
        {
            var path = Join(where, name);
            if (!after.Properties.TryGetValue(name, out var now))
            {
                if (isRequest)
                {
                    Add(ApiChangeSeverity.PotentiallyBreaking, path, "Property was removed. Clients that send it are ignored.");
                }
                else
                {
                    Add(ApiChangeSeverity.Breaking, path, "Property was removed.");
                }

                continue;
            }

            if (isRequest && !property.Required && now.Required)
            {
                Add(ApiChangeSeverity.Breaking, path, "Property is now required.");
            }
            else if (isRequest && property.Required && !now.Required)
            {
                Add(ApiChangeSeverity.Safe, path, "Property is now optional.");
            }

            CompareSchema(property.Schema, now.Schema, direction, path);
        }

        foreach (var (name, property) in after.Properties)
        {
            if (before.Properties.ContainsKey(name))
            {
                continue;
            }

            var path = Join(where, name);
            if (isRequest && property.Required)
            {
                Add(ApiChangeSeverity.Breaking, path, "Required property was added.");
            }
            else
            {
                Add(ApiChangeSeverity.Safe, path, "Property was added.");
            }
        }
    }

    private static string Join(string where, string property) =>
        where.Contains(':', StringComparison.Ordinal) ? $"{where}.{property}" : $"{where}: {property}";

    private string Describe(ApiSchema schema) => schema.ToString();

    private static string Plural(int count, string one, string many) => count == 1 ? one : many;

    private void Add(ApiChangeSeverity severity, string where, string description) =>
        _changes.Add(new ApiChange(severity, _endpoint, where, description));
}
