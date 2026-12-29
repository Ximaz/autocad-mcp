using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO.Pipes;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using AutocadMcp.Plugin;
using AutocadMcp.Protocol;
using Application = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace AutocadMcp.HeadlessTests;

/// <summary>
/// The checks, in order: each one can use what those before it made. They start in the new
/// drawing that Core Console makes from acadiso.dwt: layer 0, two layouts, no block, no entity.
/// </summary>
internal sealed class Tests(Plugin plugin)
{
    private static readonly ProtocolJsonContext Json = ProtocolJsonContext.Default;

    // Removed by run-tests.cmd: open_drawing keeps a file open until Core Console exits.
    private readonly string folder = Path.Combine(Path.GetTempPath(), "autocad-mcp-tests", Guid.NewGuid().ToString("N"));

    // The handles that create_entities gave, with their types.
    private readonly Dictionary<string, string> created = [];
    private int beforeUndo = -1;

    public Plugin Plugin => plugin;

    public IEnumerable<TestCase> BeforeUndo =>
    [
        new("The plugin listens on its pipe, and MCPSTATUS says so (PLG-01, PLG-06)", Listens),
        new("get_drawing_info counts a known drawing (TOOL-01)", CountsKnownDrawing),
        new("list_layers gives each layer, with its entities", ListsLayers),
        new("list_blocks gives the blocks", ListsBlocks),
        new("manage_layers creates, changes and deletes layers, and an item that fails doesn't stop the others", ManagesLayers),
        new("create_entities makes each type, and get_entities reads them", CreatesEachType),
        new("query_entities filters by type, layer and window", Queries),
        new("modify_entities moves, rotates and changes entities", Modifies),
        new("save_copy keeps the handles, and never replaces a file (TOOL-11, PLG-05)", SavesCopy),
        new("import_blocks takes a block from another drawing, once", ImportsBlocks),
        new("match_entities finds what to delete, and delete_entities deletes it", MatchesAndDeletes),
        new("A bad item in a batch doesn't stop the others (PLG-04)", IsolatesFailures),
        new("100,000 entities in 100 requests, then deleted (PLG-04)", HundredThousand),
        new("1,000 circles in one request, before UNDO 1 (TOOL-12)", BeforeUndoStep),
    ];

    public IEnumerable<TestCase> AfterUndo =>
    [
        new("UNDO 1 removes the last request's 1,000 circles, and nothing else (TOOL-12)", AfterUndoStep),
        new("open_drawing opens a file, once", Opens),
        new("new_drawing makes a drawing", MakesNew),
    ];

    private void Listens()
    {
        var pid = Environment.ProcessId;
        var name = PipeNames.ForProcess(pid);
        Check(
            Directory.GetFiles(@"\\.\pipe\").Any(pipe => string.Equals(pipe, @"\\.\pipe\" + name, StringComparison.OrdinalIgnoreCase)),
            $"No pipe is named {name}.");

        var lines = EntryPoint.Status().Split('\n');
        Equal($"autocad-mcp plugin {EntryPoint.Version}, protocol {Handshake.ProtocolVersion}", lines[0]);
        Equal($"Pipe: autocad-mcp.<user SID>.{pid}", lines.ElementAtOrDefault(1));
        Equal($"Connected servers: 0 (at most {PipeHost.MaxConnections})", lines.ElementAtOrDefault(2));
        Equal("Requests waiting or running: 0", lines.ElementAtOrDefault(3));
        Equal("Last failed requests: none", lines.ElementAtOrDefault(4));
        var log = lines.ElementAtOrDefault(5) ?? "";
        Check(
            log.StartsWith(@"Log file: %LOCALAPPDATA%\autocad-mcp\logs\plugin-", StringComparison.Ordinal) && log.EndsWith($"-{pid}.log", StringComparison.Ordinal),
            $"Wrong log file line: {log}");

        // A server can connect, and the plugin offers every method.
        var ack = Task.Run(async () =>
        {
            using var pipe = new NamedPipeClientStream(
                ".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(2_000);
            await using var connection = new MessageConnection(pipe);
            var hello = new Hello { ProtocolVersion = Handshake.ProtocolVersion, ClientName = "autocad-mcp-tests", ClientVersion = EntryPoint.Version };
            return await Handshake.ConnectAsync(connection, hello, CancellationToken.None);
        }).GetAwaiter().GetResult();
        Equal(Sorted(plugin.Methods), Sorted(ack.Methods));
    }

    private void CountsKnownDrawing()
    {
        Change((database, transaction) =>
        {
            var layers = (LayerTable)transaction.GetObject(database.LayerTableId, OpenMode.ForWrite);
            foreach (var (name, color) in new[] { ("Walls", (short)1), ("Doors", (short)3) })
            {
                var layer = new LayerTableRecord { Name = name, Color = Color.FromColorIndex(ColorMethod.ByAci, color) };
                layers.Add(layer);
                transaction.AddNewlyCreatedDBObject(layer, true);
            }

            var model = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForWrite);
            for (var y = 0; y <= 10; y += 5)
            {
                Add(model, transaction, new Line(new Point3d(0, y, 0), new Point3d(10, y, 0)), "Walls");
            }

            Add(model, transaction, new Circle(new Point3d(20, 0, 0), Vector3d.ZAxis, 1), "Doors");
            Add(model, transaction, new Circle(new Point3d(20, 10, 0), Vector3d.ZAxis, 1), "Doors");
            Add(model, transaction, new DBText { Position = new Point3d(0, 20, 0), Height = 2.5, TextString = "Plan" });

            var blocks = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForWrite);
            var door = new BlockTableRecord { Name = "Door" };
            blocks.Add(door);
            transaction.AddNewlyCreatedDBObject(door, true);
            Add(door, transaction, new Line(Point3d.Origin, new Point3d(1, 0, 0)));
        });

        var info = Info();
        Equal(6, info.Entities);
        Equal("LINE 3, CIRCLE 2, TEXT 1", string.Join(", ", info.EntityTypes.Select(type => $"{type.Type} {type.Count}")));
        Equal(3, info.Layers);
        Equal(1, info.Blocks);
        Equal(2, info.Layouts);
        Equal("0", info.CurrentLayer);
        Equal("millimeters", info.Units);
        Equal(true, info.Modified);
        Equal(1, info.OpenDrawings.Count);
        Equal((string)Application.GetSystemVariable("ACADVER"), info.AutocadVersion);
        Equal(EntryPoint.Version, info.PluginVersion);
        Equal(Handshake.ProtocolVersion, info.ProtocolVersion);
    }

    private void ListsLayers()
    {
        var layers = Layers();
        Equal("0, Doors, Walls", Sorted(layers.Select(layer => layer.Name)));
        var walls = layers.Single(layer => layer.Name == "Walls");
        Equal("red", walls.Color);
        Equal(3, walls.Entities);
        var doors = layers.Single(layer => layer.Name == "Doors");
        Equal("green", doors.Color);
        Equal(2, doors.Entities);
        Equal(true, layers.Single(layer => layer.Name == "0").Current);
    }

    private void ListsBlocks()
    {
        var door = Equal1(Blocks());
        Equal("Door", door.Name);
        Equal(1, door.Entities);
        Equal(0, door.References);
    }

    private void ManagesLayers()
    {
        var result = plugin.Batch(
            LayerChanges.Method,
            new LayerChanges
            {
                Items =
                [
                    new() { Action = LayerAction.Create, Name = "MCP A", Color = "blue" },
                    new() { Action = LayerAction.Create, Name = "MCP A" },
                    new() { Action = LayerAction.Update, Name = "MCP A", Locked = true },
                    new() { Action = LayerAction.Delete, Name = "MCP Missing" },
                ],
            },
            Json.LayerChanges);
        Equal(2, result.Ok);
        Equal("1 InvalidArguments, 3 NotFound", Failures(result));
        var layer = Layers().Single(layer => layer.Name == "MCP A");
        Equal("blue", layer.Color);
        Equal(true, layer.Locked);

        result = plugin.Batch(
            LayerChanges.Method,
            new LayerChanges
            {
                Items =
                [
                    new() { Action = LayerAction.Update, Name = "MCP A", Locked = false },
                    new() { Action = LayerAction.Delete, Name = "MCP A" },
                ],
            },
            Json.LayerChanges);
        Equal(2, result.Ok);
        Equal("0, Doors, Walls", Sorted(Layers().Select(layer => layer.Name)));
    }

    private void CreatesEachType()
    {
        NewEntity[] items =
        [
            new() { Type = EntityType.Line, Start = [100, 0], End = [110, 0] },
            new() { Type = EntityType.Circle, Center = [100, 20], Radius = 2.5 },
            new() { Type = EntityType.Arc, Center = [100, 40], Radius = 3, StartAngle = 0, EndAngle = 90 },
            new() { Type = EntityType.Lwpolyline, Vertices = [[100, 60], [110, 60], [110, 70]], Closed = true },
            new() { Type = EntityType.Text, Content = "Hello", Position = [100, 80], Height = 2 },
            new() { Type = EntityType.Mtext, Content = "Hello again", Position = [100, 90], Height = 2 },
            new() { Type = EntityType.Insert, Block = "Door", Position = [100, 100], Layer = "Doors" },
        ];
        var result = plugin.Batch(EntityCreation.Method, new EntityCreation { Items = items }, Json.EntityCreation);
        Equal(7, result.Ok);
        Equal("", Failures(result));
        Equal("0, 1, 2, 3, 4, 5, 6", string.Join(", ", result.Created.Select(item => item.Index)));

        var details = Details([.. result.Created.Select(item => item.Handle)]);
        Equal("LINE, CIRCLE, ARC, LWPOLYLINE, TEXT, MTEXT, INSERT", string.Join(", ", details.Select(entity => entity.Type)));
        Equal("100, 0", Point(details[0].Start));
        Equal("110, 0", Point(details[0].End));
        Equal("100, 20", Point(details[1].Center));
        Equal(2.5, details[1].Radius);
        Equal(90, details[2].EndAngle);
        Equal(3, details[3].VertexCount);
        Equal(true, details[3].Closed);
        Equal("Hello", details[4].Content);
        Equal("Hello again", details[5].Content);
        Equal("Door", details[6].Block);
        Equal("Doors", details[6].Layer);
        foreach (var entity in details)
        {
            created[entity.Handle] = entity.Type!;
        }
    }

    private void Queries()
    {
        Equal(2, Query(new EntityQuery { Types = ["CIRCLE"], Layers = ["Doors"], Offset = 0, Limit = EntityQuery.MaxLimit }).Total);
        var window = new EntityWindow { MinX = -1, MinY = -1, MaxX = 11, MaxY = 11 };
        Equal(3, Query(new EntityQuery { Types = ["LINE"], Window = window, Offset = 0, Limit = EntityQuery.MaxLimit }).Total);

        var all = Query(new EntityQuery { Offset = 0, Limit = EntityQuery.MaxLimit });
        Equal(13, all.Total);
        Equal(
            "ARC 1, CIRCLE 3, INSERT 1, LINE 4, LWPOLYLINE 1, MTEXT 1, TEXT 2",
            string.Join(", ", all.ByType.OrderBy(type => type.Key, StringComparer.Ordinal).Select(type => $"{type.Key} {type.Value}")));
    }

    private void Modifies()
    {
        var (line, circle, text) = (Created("LINE"), Created("CIRCLE"), Created("TEXT"));
        var result = plugin.Batch(
            EntityChanges.Method,
            new EntityChanges
            {
                Items =
                [
                    new() { Handle = circle, Move = [5, 0], Color = "blue" },
                    new() { Handle = line, Rotate = new Rotation { Center = [100, 0], Angle = 90 } },
                    new() { Handle = text, Content = "Changed" },
                ],
            },
            Json.EntityChanges);
        Equal(3, result.Ok);
        Equal("", Failures(result));

        var details = Details([circle, line, text]);
        Equal("105, 20", Point(details[0].Center));
        Equal("blue", details[0].Color);
        Equal("100, 10", Point(details[1].End));
        Equal("Changed", details[2].Content);
    }

    private void SavesCopy()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "copy.dwg");
        Equal(path, plugin.Ask(DrawingCopy.Method, new DrawingCopy { Path = path }, Json.DrawingCopy, Json.SavedCopy).Path);
        Check(File.Exists(path), $"No file at {path}.");

        // The drawing itself stays unsaved.
        Equal(true, Info().Modified);
        Equal(ErrorCode.InvalidArguments, plugin.Refused(DrawingCopy.Method, new DrawingCopy { Path = path }, Json.DrawingCopy).Code);

        using var copy = new Database(false, true);
        copy.ReadDwgFile(path, FileOpenMode.OpenForReadAndAllShare, true, null);
        foreach (var (handle, type) in created)
        {
            Check(
                copy.TryGetObjectId(new Handle(Convert.ToInt64(handle, 16)), out var id) && !id.IsErased,
                $"The copy has no entity {handle}.");
            Equal(type, id.ObjectClass.DxfName);
        }
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "AddNewlyCreatedDBObject gives the new block and circle to the transaction, which disposes them.")]
    private void ImportsBlocks()
    {
        Directory.CreateDirectory(folder);
        var source = Path.Combine(folder, "blocks.dwg");
        using (var database = new Database(true, true))
        {
            using (var transaction = database.TransactionManager.StartTransaction())
            {
                var blocks = (BlockTable)transaction.GetObject(database.BlockTableId, OpenMode.ForWrite);
                var window = new BlockTableRecord { Name = "Window" };
                blocks.Add(window);
                transaction.AddNewlyCreatedDBObject(window, true);
                Add(window, transaction, new Circle(Point3d.Origin, Vector3d.ZAxis, 1));
                transaction.Commit();
            }

            database.SaveAs(source, DwgVersion.Current);
        }

        var import = new BlockImport { Path = source, Blocks = ["Window"], WholeDrawing = false, ReplaceExisting = false };
        var first = plugin.Ask(BlockImport.Method, import, Json.BlockImport, Json.ImportedBlocks);
        Equal("Window", string.Join(", ", first.Imported));
        Equal("", string.Join(", ", first.Skipped));
        var second = plugin.Ask(BlockImport.Method, import, Json.BlockImport, Json.ImportedBlocks);
        Equal("", string.Join(", ", second.Imported));
        Equal("Window", string.Join(", ", second.Skipped));
        Equal(1, Blocks().Single(block => block.Name == "Window").Entities);
    }

    private void MatchesAndDeletes()
    {
        // The known drawing's text, and the text and mtext of create_entities.
        var match = new EntityMatch { Types = ["TEXT", "MTEXT"], ExpectedCount = 3 };
        var refused = plugin.Refused(EntityMatch.Method, match with { ExpectedCount = 2 }, Json.EntityMatch);
        Equal(ErrorCode.InvalidArguments, refused.Code);
        Equal(EntityMatch.Mismatch(2), refused.Message);

        var handles = plugin.Ask(EntityMatch.Method, match, Json.EntityMatch, Json.EntityHandles).Handles;
        Equal(3, handles.Count);
        var deleted = plugin.Batch(EntityDeletion.Method, new EntityDeletion { Handles = [.. handles, "FFFFFFF"] }, Json.EntityDeletion);
        Equal(3, deleted.Ok);
        Equal("3 NotFound", Failures(deleted));
        Equal(0, Query(new EntityQuery { Types = ["TEXT", "MTEXT"], Offset = 0, Limit = EntityQuery.MaxLimit }).Total);
    }

    private void IsolatesFailures()
    {
        NewEntity[] items = [Circle(200, 0), Circle(200, 10) with { Layer = "MCP Missing" }, Circle(200, 20)];
        var result = plugin.Batch(EntityCreation.Method, new EntityCreation { Items = items }, Json.EntityCreation);
        Equal(2, result.Ok);
        Equal("1 NotFound", Failures(result));
        Equal("0, 2", string.Join(", ", result.Created.Select(item => item.Index)));
    }

    // Like the server, which sends 1,000 items per request.
    private void HundredThousand()
    {
        var before = ModelSpaceCount();
        var handles = new List<string>();
        for (var request = 0; request < 100; request++)
        {
            var items = Enumerable.Range(0, 1_000).Select(i => Circle(1_000 + i, 1_000 + request)).ToList();
            var result = plugin.Batch(EntityCreation.Method, new EntityCreation { Items = items }, Json.EntityCreation);
            Equal(1_000, result.Ok);
            handles.AddRange(result.Created.Select(item => item.Handle));
        }

        Equal(100_000, handles.Distinct(StringComparer.Ordinal).Count());
        Equal(before + 100_000, ModelSpaceCount());
        foreach (var chunk in handles.Chunk(1_000))
        {
            Equal(1_000, plugin.Batch(EntityDeletion.Method, new EntityDeletion { Handles = chunk }, Json.EntityDeletion).Ok);
        }

        Equal(before, ModelSpaceCount());
    }

    // The last request before run-tests.scr's UNDO 1.
    private void BeforeUndoStep()
    {
        var before = ModelSpaceCount();
        var items = Enumerable.Range(0, 1_000).Select(i => Circle(-100, i)).ToList();
        Equal(1_000, plugin.Batch(EntityCreation.Method, new EntityCreation { Items = items }, Json.EntityCreation).Ok);
        Equal(before + 1_000, ModelSpaceCount());
        beforeUndo = before;
    }

    private void AfterUndoStep() => Equal(beforeUndo, ModelSpaceCount());

    private void Opens()
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "open.dwg");
        plugin.Ask(DrawingCopy.Method, new DrawingCopy { Path = path }, Json.DrawingCopy, Json.SavedCopy);

        var opening = new DrawingOpening { Path = path };
        var opened = plugin.Ask(DrawingOpening.Method, opening, Json.DrawingOpening, Json.OpenedDrawing, withDrawing: false);
        Equal("open.dwg", Path.GetFileName(opened.Name));
        Check(opened.AlreadyOpen != true, "It was already open.");
        var again = plugin.Ask(DrawingOpening.Method, opening, Json.DrawingOpening, Json.OpenedDrawing, withDrawing: false);
        Equal(true, again.AlreadyOpen);
        Equal(opened.Id, again.Id);
    }

    private void MakesNew()
    {
        var made = plugin.Ask(DrawingCreation.Method, new DrawingCreation(), Json.DrawingCreation, Json.OpenedDrawing, withDrawing: false);
        Check(made.Id.Length > 0 && made.Id != plugin.DrawingId, $"Wrong ID: {made.Id}");
    }

    private static NewEntity Circle(double x, double y) => new() { Type = EntityType.Circle, Center = [x, y], Radius = 0.5 };

    private static void Add(BlockTableRecord owner, Transaction transaction, Entity entity, string? layer = null)
    {
        entity.SetDatabaseDefaults(owner.Database);
        owner.AppendEntity(entity);
        transaction.AddNewlyCreatedDBObject(entity, true);
        if (layer is not null)
        {
            entity.Layer = layer;
        }
    }

    private static string Sorted(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal));

    private static string Failures(BatchResult result) => string.Join(", ", result.Failed.Select(item => $"{item.Index} {item.Code}"));

    // Rounded, as a rotation leaves tiny errors. Adding 0 makes -0 into 0.
    private static string Point(IReadOnlyList<double>? point) =>
        string.Join(", ", (point ?? []).Take(2).Select(value => (Math.Round(value, 6) + 0.0).ToString(CultureInfo.InvariantCulture)));

    private static void Check(bool condition, string failure)
    {
        if (!condition)
        {
            throw new TestFailure(failure);
        }
    }

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}, but got {actual}.");

    private static T Equal1<T>(IReadOnlyList<T> items)
    {
        Check(items.Count == 1, $"Expected 1 item, but got {items.Count}.");
        return items[0];
    }

    private string Created(string type) => created.First(entity => entity.Value == type).Key;

    private DrawingInfo Info() => plugin.Ask(DrawingInfo.Method, new NoParams(), Json.NoParams, Json.DrawingInfo);

    private IReadOnlyList<LayerInfo> Layers() =>
        plugin.Ask(LayerList.Method, new LayerListParams { Offset = 0, Limit = LayerListParams.MaxLimit, WithCounts = true }, Json.LayerListParams, Json.LayerList).Layers;

    private IReadOnlyList<BlockInfo> Blocks() =>
        plugin.Ask(
            BlockListParams.Method,
            new BlockListParams { Offset = 0, Limit = BlockListParams.MaxLimit, IncludeAnonymous = false, WithReferenceCounts = true },
            Json.BlockListParams,
            Json.BlockList).Blocks;

    private EntityList Query(EntityQuery query) => plugin.Ask(EntityQuery.Method, query, Json.EntityQuery, Json.EntityList);

    private IReadOnlyList<EntityDetails> Details(IReadOnlyList<string> handles) =>
        plugin.Ask(EntityDetailsQuery.Method, new EntityDetailsQuery { Handles = handles }, Json.EntityDetailsQuery, Json.EntityDetailsList).Entities;

    private int ModelSpaceCount()
    {
        var database = plugin.Drawing.Database;
        using var transaction = database.TransactionManager.StartOpenCloseTransaction();
        var model = (BlockTableRecord)transaction.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(database), OpenMode.ForRead);
        return model.Cast<ObjectId>().Count();
    }

    // In a transaction, with the drawing locked like the plugin's requests.
    private void Change(Action<Database, Transaction> change)
    {
        using var locked = plugin.Drawing.LockDocument();
        var database = plugin.Drawing.Database;
        using var transaction = database.TransactionManager.StartTransaction();
        change(database, transaction);
        transaction.Commit();
    }
}
