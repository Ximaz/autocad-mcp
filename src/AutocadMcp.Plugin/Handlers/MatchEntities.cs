using System.Globalization;
using System.Text.Json;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using AutocadMcp.Plugin.Logic;
using AutocadMcp.Protocol;

namespace AutocadMcp.Plugin.Handlers;

/// <summary>
/// The match_entities method, for delete_entities (TOOL-08): the handles of the entities that
/// match the filters, only if they are exactly as many as expected. Reads only, in one step, like
/// query_entities, with the same filters.
/// </summary>
internal static class MatchEntities
{
    public static Handler<EntityMatch, Document> Create() =>
        (match, context) =>
        {
            var database = context.Drawing.Database;
            using var transaction = database.TransactionManager.StartOpenCloseTransaction();
            if (QueryEntities.Missing(match, database, transaction) is { } missing)
            {
                return Response.Failure(context.RequestId, ErrorCode.NotFound, missing);
            }

            // One more than expected is enough to know that the count is wrong.
            List<string> handles =
            [
                .. QueryEntities.Matches(match, database, transaction)
                    .Take(match.ExpectedCount + 1)
                    .Select(found => found.Id.Handle.ToString(CultureInfo.InvariantCulture)),
            ];
            return handles.Count != match.ExpectedCount
                ? Response.Failure(context.RequestId, ErrorCode.InvalidArguments, EntityMatch.Mismatch(match.ExpectedCount))
                : new Response
                {
                    Id = context.RequestId,
                    Result = JsonSerializer.SerializeToElement(new EntityHandles { Handles = handles }, ProtocolJsonContext.Default.EntityHandles),
                };
        };
}
