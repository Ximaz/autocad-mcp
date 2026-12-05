namespace AutocadMcp.Protocol;

/// <summary>
/// What a batch method did with its items (PLG-04): the result of a finished request, or the
/// details of a cancelled one. Ok, the failed ones and Skipped add up to Total. The server
/// shapes it for the model (SRV-06).
/// </summary>
public sealed record BatchResult
{
    public required int Total { get; init; }

    /// <summary>The items whose changes are in the drawing.</summary>
    public required int Ok { get; init; }

    /// <summary>The items that weren't done, because the request stopped first. They changed nothing.</summary>
    public required int Skipped { get; init; }

    /// <summary>The items that changed nothing, because of an error.</summary>
    public required IReadOnlyList<ItemError> Failed { get; init; }

    /// <summary>The objects that the items created.</summary>
    public required IReadOnlyList<CreatedObject> Created { get; init; }
}

public sealed record ItemError
{
    /// <summary>The item's position in the request, from 0.</summary>
    public required int Index { get; init; }

    public required ErrorCode Code { get; init; }
    public required string Message { get; init; }
}

public sealed record CreatedObject
{
    /// <summary>The position, from 0, of the item that created it.</summary>
    public required int Index { get; init; }

    /// <summary>AutoCAD's handle, in hexadecimal.</summary>
    public required string Handle { get; init; }
}
