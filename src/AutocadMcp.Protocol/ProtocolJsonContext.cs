using System.Text.Json.Serialization;

namespace AutocadMcp.Protocol;

/// <summary>
/// JSON code generated at build time, without reflection. Each tool adds its own types here,
/// and their round-trip tests.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = 64)]
[JsonSerializable(typeof(Message))]
[JsonSerializable(typeof(NoParams))]
[JsonSerializable(typeof(DrawingInfo))]
[JsonSerializable(typeof(DrawingList))]
[JsonSerializable(typeof(LayerListParams))]
[JsonSerializable(typeof(LayerList))]
[JsonSerializable(typeof(LayerChanges))]
[JsonSerializable(typeof(EntityQuery))]
[JsonSerializable(typeof(EntityList))]
[JsonSerializable(typeof(EntityDetailsQuery))]
[JsonSerializable(typeof(EntityDetailsList))]
[JsonSerializable(typeof(EntityCreation))]
[JsonSerializable(typeof(EntityChanges))]
[JsonSerializable(typeof(EntityMatch))]
[JsonSerializable(typeof(EntityHandles))]
[JsonSerializable(typeof(EntityDeletion))]
[JsonSerializable(typeof(BlockListParams))]
[JsonSerializable(typeof(BlockList))]
[JsonSerializable(typeof(DrawingOpening))]
[JsonSerializable(typeof(DrawingCreation))]
[JsonSerializable(typeof(OpenedDrawing))]
[JsonSerializable(typeof(DrawingSave))]
[JsonSerializable(typeof(SavedDrawing))]
[JsonSerializable(typeof(BlockImport))]
[JsonSerializable(typeof(ImportedBlocks))]
[JsonSerializable(typeof(BatchResult))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;
