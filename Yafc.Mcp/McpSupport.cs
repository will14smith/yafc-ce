using ModelContextProtocol;
using Yafc.Model;
using Yafc.UI;

namespace Yafc.Mcp;

/// <summary>Shared helpers for the MCP tools: thread marshaling, lookups, undo/solve handling and DTO conversion.</summary>
internal static class McpSupport {
    public static readonly IComparer<Goods> DefaultVariantOrdering =
        new DataUtils.FactorioObjectComparer<Goods>((x, y) => (y.ApproximateFlow() / MathF.Abs(y.Cost())).CompareTo(x.ApproximateFlow() / MathF.Abs(x.Cost())));

    /// <summary>
    /// Hops to the UI thread and returns the open project, or throws if there isn't one.
    /// This is a custom awaitable (not an async Task) so the calling tool's continuation itself resumes on the UI thread;
    /// awaiting a Task from a thread-pool caller would resume the caller on the pool instead.
    /// </summary>
    public static EnterProjectAwaitable EnterProject() => default;

    public readonly struct EnterProjectAwaitable : System.Runtime.CompilerServices.INotifyCompletion {
        public EnterProjectAwaitable GetAwaiter() => this;
        public bool IsCompleted => Ui.IsMainThread();
        public void OnCompleted(Action continuation) => Ui.EnterMainThread().OnCompleted(continuation);
        public Project GetResult() => Project.current is { } project ? project : throw new McpException("No project is loaded in YAFC yet.");
    }

    public static ProjectPage FindPage(Project project, string page) =>
        Guid.TryParse(page, out Guid guid) && project.FindPage(guid) is { } found ? found
            : project.pages.FirstOrDefault(p => string.Equals(p.name, page, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"No page with guid or name '{page}'. Use get_current_project to list pages.");

    public static ProductionTable RootTable(ProjectPage page) =>
        page.content as ProductionTable ?? throw new McpException($"Page '{page.name}' is a {page.contentType.Name} page, not a production table.");

    /// <summary>Gets the table at <paramref name="path"/>: the root table when empty, otherwise the nested table of the row at that path.</summary>
    public static ProductionTable FindTable(ProjectPage page, string? path) {
        ProductionTable root = RootTable(page);
        return string.IsNullOrWhiteSpace(path) ? root
            : FindRow(page, path).subgroup ?? throw new McpException($"Row '{path}' has no nested table.");
    }

    /// <summary>Row paths are zero-based indexes separated by dots; '2.0' is the first row inside the nested table of row 2.</summary>
    public static RecipeRow FindRow(ProjectPage page, string path) {
        ProductionTable table = RootTable(page);
        RecipeRow? row = null;
        foreach (string segment in path.Split('.', StringSplitOptions.TrimEntries)) {
            if (row != null) {
                table = row.subgroup ?? throw new McpException($"Row path '{path}' passes through a row with no nested table.");
            }
            if (!int.TryParse(segment, out int index) || index < 0 || index >= table.recipes.Count) {
                throw new McpException($"Row path '{path}' is out of range. Use get_production_table to see current paths.");
            }
            row = table.recipes[index];
        }
        return row ?? throw new McpException("A row path is required.");
    }

    public static string PathOf(RecipeRow row) {
        List<int> indexes = [];
        RecipeRow? current = row;
        while (current != null) {
            indexes.Add(current.owner.recipes.IndexOf(current));
            current = current.owner.owner as RecipeRow;
        }
        indexes.Reverse();
        return string.Join('.', indexes);
    }

    public static T Lookup<T>(string id) where T : FactorioObject {
        if (!Database.objectsByTypeName.TryGetValue(id, out FactorioObject? obj)) {
            obj = Database.FindClosestVariant(id);
        }
        return obj as T ?? throw new McpException($"No {typeof(T).Name} found with id '{id}'. Ids look like 'Item.iron-plate', 'Recipe.iron-gear-wheel' or 'Entity.assembling-machine-2'; use search_objects to find them.");
    }

    public static Quality FindQuality(string? name) {
        if (string.IsNullOrWhiteSpace(name)) {
            return Quality.Normal;
        }
        return Database.qualities.all.FirstOrDefault(q => string.Equals(q.name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new McpException($"Unknown quality '{name}'. Known: {string.Join(", ", Database.qualities.all.Select(q => q.name))}.");
    }

    /// <summary>Supplies the page currently shown in the UI; set by the host application.</summary>
    public static Func<ProjectPage?>? ActivePageProvider { get; set; }

    /// <summary>Objects are referenced by id only ('Item.iron-plate'); use get_object for names and details.</summary>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(obj))]
    public static string? Ref(FactorioObject? obj) => obj?.typeDotName;

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(obj))]
    public static string? Ref<T>(IObjectWithQuality<T>? obj) where T : FactorioObject =>
        obj == null ? null : obj.quality == Quality.Normal ? obj.target.typeDotName : $"{obj.target.typeDotName}@{obj.quality.name}";

    private static string Amount(double value) => value.ToString("G5", System.Globalization.CultureInfo.InvariantCulture);

    private static string[]? NullIfEmpty(string[] values) => values.Length == 0 ? null : values;

    private static string ModuleList(IEnumerable<RecipeRowCustomModule> list) =>
        string.Join(", ", list.Select(m => m.fixedCount == 0 ? Ref(m.module) + " (fill)" : $"{Ref(m.module)} x{m.fixedCount}"));

    public static object? ModuleDefaultsDto(ProductionTable table) => table.modules is not { } m ? null : new {
        fillerModule = Ref(m.fillerModule),
        autoFillPayback = m.autoFillPayback,
        beacon = Ref(m.beacon),
        beaconModule = Ref(m.beaconModule),
        beaconsPerBuilding = m.beaconsPerBuilding,
    };

    /// <summary>Describes a recipe in one line, e.g. '2x Iron plate + 1x Water -> 1x Thing (5s)'.</summary>
    public static object RecipeSummary(RecipeOrTechnology r) => new {
        id = Ref(r),
        formula = $"{string.Join(" + ", r.ingredients.Select(i => $"{Amount(i.amount)}x {i.goods.locName}"))} -> {string.Join(" + ", r.products.Select(p => $"{Amount(p.amount)}x {p.goods.locName}"))} ({Amount(r.time)}s)",
        accessible = r.IsAccessibleWithCurrentMilestones(),
    };

    /// <summary>Commits the pending undo batch (so the change is recalculated and is one undo step) and waits for the page to be solved.</summary>
    public static async Task<string?> Commit(Project project, ProjectPage? page) {
        project.undo.FlushPendingChanges();
        if (page == null) {
            return null;
        }

        for (int i = 0; i < 1200; i++) {
            if (page.isSolving) {
                await Task.Delay(25);
            }
            else if (page.IsSolutionStale()) {
                await page.SolvePage();
            }
            else {
                return page.modelError;
            }
        }
        return "Timed out waiting for the solver.";
    }

    public static object RowDto(RecipeRow row, bool detailed, int maxDepth = 0) {
        var modules = row.modules;
        return new {
            path = PathOf(row),
            recipe = Ref(row.recipe),
            header = row.recipe == null ? row.description : null,
            disabled = row.enabled ? null : (bool?)true,
            tag = row.tag == 0 ? null : (int?)row.tag,
            entity = Ref(row.entity),
            fuel = Ref(row.fuel),
            buildings = row.buildingCount,
            recipesPerSecond = row.recipesPerSecond,
            fixedBuildings = row.fixedBuildings == 0 ? (float?)null : row.fixedBuildings,
            fixedMode = row.fixedBuildings == 0 ? null : row.fixedFuel ? "fuel" : row.fixedIngredient != null ? "ingredient:" + row.fixedIngredient.target.typeDotName
                : row.fixedProduct != null ? "product:" + row.fixedProduct.target.typeDotName : "buildings",
            builtBuildings = row.builtBuildings,
            nestedRowCount = row.subgroup?.recipes.Count,
            nestedTable = row.subgroup != null && maxDepth > 0 ? TableContents(row.subgroup, detailed, maxDepth - 1) : null,
            // Custom per-row template only; table defaults are reported by get_production_table as moduleDefaults.
            modules = modules == null ? null : new {
                crafter = modules.list.Count == 0 ? null : ModuleList(modules.list),
                beacon = Ref(modules.beacon),
                inBeacons = modules.beaconList.Count == 0 ? null : ModuleList(modules.beaconList),
            },
            // What is actually in use after auto-fill, e.g. 'Item.speed-module-3 x4'.
            usedModules = NullIfEmpty([.. row.usedModules.modules.Select(m => $"{Ref(m.module)} x{m.count}{(m.beacon ? " (beacon)" : "")}")]),
            beaconCount = row.usedModules.beaconCount == 0 ? null : (int?)row.usedModules.beaconCount,
            warnings = row.warningFlags == 0 ? null : row.warningFlags.ToString(),
            output = row.Products.Select(p => $"{Ref(p.Goods)} {Amount(p.Amount)}").ToArray(),
            input = detailed ? row.Ingredients.Select(i => $"{Ref(i.Goods)} {Amount(i.Amount)}{(i.Link != null ? "" : " (unlinked)")}").ToArray() : null,
            fuelPerSecond = detailed && row.fuel != null ? row.FuelInformation.Amount : (float?)null,
        };
    }

    public static object LinkDto(ProductionLink link) => new {
        goods = Ref(link.goods),
        desiredPerSecond = link.amount == 0 ? null : (float?)link.amount,
        algorithm = link.algorithm == LinkAlgorithm.Match ? null : link.algorithm.ToString(),
        production = link.linkFlow,
        notMatched = link.notMatchedFlow == 0 ? null : (float?)link.notMatchedFlow,
        warnings = NullIfEmpty([.. link.LinkWarnings]),
    };

    private static object TableContents(ProductionTable table, bool detailed, int maxDepth) => new {
        rows = table.recipes.Select(r => RowDto(r, detailed, maxDepth)).ToArray(),
        links = table.links.Select(LinkDto).ToArray(),
    };

    /// <param name="maxDepth">How many levels of nested tables to expand inline below the returned table (0 = none).</param>
    public static object TableDto(ProjectPage page, ProductionTable table, bool detailed, int maxDepth = 0) => new {
        page = page.guid,
        pageName = page.name,
        tablePath = table.owner is RecipeRow owner ? PathOf(owner) : "",
        solveError = page.modelError,
        solving = page.isSolving ? true : (bool?)null,
        moduleDefaults = ModuleDefaultsDto(table),
        rows = table.recipes.Select(r => RowDto(r, detailed, maxDepth)).ToArray(),
        links = table.links.Select(LinkDto).ToArray(),
        netFlow = NetFlow(table),
    };

    /// <summary>Per-second flows of unlinked goods: positive = excess production (export), negative = consumption without a producer (import).</summary>
    public static string[] NetFlow(ProductionTable table) =>
        [.. table.flow.Where(f => Math.Abs(f.amount) > 1e-9).Select(f => $"{Ref(f.goods)} {Amount(f.amount)}")];

    public static string[] DesiredProducts(ProductionTable table) =>
        [.. table.links.Where(l => l.amount != 0).Select(l => $"{Ref(l.goods)} {Amount(l.amount)}")];
}
