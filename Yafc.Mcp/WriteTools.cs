using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Yafc.Model;

namespace Yafc.Mcp;

[McpServerToolType]
public static class WriteTools {
    // ---- pages ----

    [McpServerTool(Name = "create_page", Destructive = false)]
    [Description("Creates a new page. Type is 'ProductionTable' (default) or 'ProductionSummary'.")]
    public static async Task<object> CreatePage([Description("Page name.")] string name, string type = "ProductionTable") {
        Project project = await McpSupport.EnterProject();
        Type contentType = type switch {
            "ProductionTable" => typeof(ProductionTable),
            "ProductionSummary" => typeof(ProductionSummary),
            _ => throw new McpException("type must be 'ProductionTable' or 'ProductionSummary'."),
        };
        ProjectPage page = new(project, contentType) { name = name };
        page.content.InitNew();
        project.RecordUndo().pages.Add(page);
        await McpSupport.Commit(project, null);
        return new { guid = page.guid, name = page.name, type };
    }

    [McpServerTool(Name = "rename_page")]
    [Description("Renames a page.")]
    public static async Task<object> RenamePage(string page, string newName) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        p.RecordUndo().name = newName;
        await McpSupport.Commit(project, null);
        return new { guid = p.guid, name = p.name };
    }

    [McpServerTool(Name = "delete_page", Destructive = true)]
    [Description("Deletes a page. This can be undone with the undo tool.")]
    public static async Task<object> DeletePage(string page) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        if (!p.canDelete) {
            throw new McpException("This page cannot be deleted.");
        }
        project.RemovePage(p);
        await McpSupport.Commit(project, null);
        return new { deleted = p.guid };
    }

    [McpServerTool(Name = "export_share_string", ReadOnly = true)]
    [Description("Exports a page as a YAFC share string, or one recipe row if a row path is given.")]
    public static async Task<object> ExportShareString(string page, string? path = null) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        return new { shareString = path == null ? ShareString.Encode(p) : ShareString.Encode(McpSupport.FindRow(p, path)) };
    }

    [McpServerTool(Name = "import_share_string")]
    [Description("Imports a page share string as a new page (given a fresh guid), or a recipe-row share string into a table.")]
    public static async Task<object> ImportShareString(
        string shareString,
        [Description("For row share strings: the page to paste into.")] string? page = null,
        [Description("For row share strings: optional row path of a nested table to paste into.")] string? tablePath = null) {
        Project project = await McpSupport.EnterProject();
        ErrorCollector collector = new();
        if (ShareString.Contains<ProjectPage>(shareString)) {
            ProjectPage imported = ShareString.Decode<ProjectPage>(shareString, project, collector)
                ?? throw new McpException("Could not decode page: " + Errors(collector));
            imported.GenerateNewGuid();
            project.RecordUndo().pages.Add(imported);
            string? solveError = await McpSupport.Commit(project, imported);
            return new { guid = imported.guid, name = imported.name, solveError, problems = Errors(collector) };
        }

        if (page == null) {
            throw new McpException("The 'page' argument is required when importing a recipe row.");
        }
        ProjectPage target = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(target, tablePath);
        RecipeRow row = table.PasteRecipeRow(shareString, collector)
            ?? throw new McpException("Could not decode recipe row: " + Errors(collector));
        string? error = await McpSupport.Commit(project, target);
        return new { path = McpSupport.PathOf(row), solveError = error, problems = Errors(collector) };
    }

    // ---- table contents ----

    [McpServerTool(Name = "add_recipe")]
    [Description("Adds a recipe to a production table. YAFC auto-selects a crafter, fuel and modules. Returns the new row after solving (or the whole table with returnTable). To add several recipes, prefer add_recipes.")]
    public static async Task<object> AddRecipe(
        [Description("Page guid or name.")] string page,
        [Description("Recipe id, e.g. 'Recipe.iron-gear-wheel'.")] string recipe,
        [Description("Optional row path of a nested table to add into.")] string? tablePath = null,
        [Description("Recipe quality (default Normal).")] string? quality = null,
        [Description("Optional fuel id.")] string? fuel = null,
        [Description("Return the entire table instead of just the new row.")] bool returnTable = false) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(p, tablePath);
        AddOne(table, recipe, quality, fuel);
        string? error = await McpSupport.Commit(project, p);
        return new {
            solveError = error,
            row = returnTable ? null : McpSupport.RowDto(table.recipes[^1], false),
            table = returnTable ? McpSupport.TableDto(p, table, false) : null,
        };
    }

    public class RecipeSpec {
        [Description("Recipe id, e.g. 'Recipe.iron-gear-wheel'.")] public string recipe { get; set; } = "";
        [Description("Recipe quality (default Normal).")] public string? quality { get; set; }
        [Description("Optional fuel id.")] public string? fuel { get; set; }
    }

    [McpServerTool(Name = "add_recipes")]
    [Description("Adds several recipes to a production table with a single solve, returning the new rows. Much cheaper than repeated add_recipe calls.")]
    public static async Task<object> AddRecipes(
        [Description("Page guid or name.")] string page,
        [Description("Recipes to add, in order.")] RecipeSpec[] recipes,
        [Description("Optional row path of a nested table to add into.")] string? tablePath = null,
        [Description("Return the entire table instead of just the new rows.")] bool returnTable = false) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(p, tablePath);
        int first = table.recipes.Count;
        foreach (RecipeSpec spec in recipes) {
            AddOne(table, spec.recipe, spec.quality, spec.fuel);
        }
        string? error = await McpSupport.Commit(project, p);
        return new {
            solveError = error,
            rows = returnTable ? null : table.recipes.Skip(first).Select(r => McpSupport.RowDto(r, false)).ToArray(),
            table = returnTable ? McpSupport.TableDto(p, table, false) : null,
        };
    }

    private static void AddOne(ProductionTable table, string recipe, string? quality, string? fuel) {
        var r = McpSupport.Lookup<RecipeOrTechnology>(recipe).With(McpSupport.FindQuality(quality));
        var fuelObj = fuel == null ? null : McpSupport.Lookup<Goods>(fuel).With(Quality.Normal);
        table.AddRecipe(r, McpSupport.DefaultVariantOrdering, fuelObj);
    }

    [McpServerTool(Name = "add_header_row")]
    [Description("Adds a collapsible nested table (a 'header' row with its own sub-table) to a production table. Use its path as tablePath to add recipes into it.")]
    public static async Task<object> AddNestedTable(string page, [Description("Header text.")] string title, string? tablePath = null) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(p, tablePath);
        RecipeRow row = new(table, null) { description = title };
        row.subgroup = new ProductionTable(row);
        table.RecordUndo().recipes.Add(row);
        string? error = await McpSupport.Commit(project, p);
        return new { path = McpSupport.PathOf(row), solveError = error };
    }

    [McpServerTool(Name = "remove_recipe", Destructive = true)]
    [Description("Removes a recipe row (and any nested table). Paths of later rows shift.")]
    public static async Task<object> RemoveRecipe(string page, [Description("Row path.")] string path) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        RecipeRow row = McpSupport.FindRow(p, path);
        _ = row.owner.RecordUndo().recipes.Remove(row);
        string? error = await McpSupport.Commit(project, p);
        return new { removed = path, solveError = error };
    }

    [McpServerTool(Name = "move_recipe")]
    [Description("Moves a row to another index within its own table.")]
    public static async Task<object> MoveRecipe(string page, string path, [Description("New zero-based index in the same table.")] int newIndex) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        RecipeRow row = McpSupport.FindRow(p, path);
        ProductionTable table = row.owner;
        if (newIndex < 0 || newIndex >= table.recipes.Count) {
            throw new McpException("newIndex is out of range.");
        }
        List<RecipeRow> list = table.RecordUndo().recipes;
        _ = list.Remove(row);
        list.Insert(newIndex, row);
        string? error = await McpSupport.Commit(project, p);
        return new { path = McpSupport.PathOf(row), solveError = error };
    }

    [McpServerTool(Name = "set_recipe_row")]
    [Description("Changes settings of a recipe row. Omit an argument to leave it unchanged. Use set_modules for modules.")]
    public static async Task<object> SetRecipeRow(
        string page,
        string path,
        [Description("Crafter entity id.")] string? crafter = null,
        [Description("Crafter quality.")] string? crafterQuality = null,
        [Description("Fuel item/fluid id.")] string? fuel = null,
        [Description("Fixed building count; 0 clears the fixed amount.")] float? fixedBuildings = null,
        [Description("When fixedBuildings is set: what the number refers to: 'buildings' (default), 'fuel', or an ingredient/product object id.")] string? fixedMode = null,
        [Description("Number of buildings already built (for the built-count warning). -1 clears.")] int? builtBuildings = null,
        bool? enabled = null,
        [Description("Color tag 0-4: none, green, yellow, red, blue.")] int? tag = null) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        RecipeRow row = McpSupport.FindRow(p, path);
        if (row.recipe == null) {
            throw new McpException("Header rows only support 'enabled'.");
        }

        if (crafter != null) {
            var entity = McpSupport.Lookup<EntityCrafter>(crafter);
            if (!row.recipe.target.crafters.Contains(entity)) {
                throw new McpException($"{crafter} cannot craft {row.recipe.target.typeDotName}. Use list_crafters.");
            }
            row.RecordUndo().entity = entity.With(McpSupport.FindQuality(crafterQuality));
        }
        else if (crafterQuality != null && row.entity != null) {
            row.RecordUndo().entity = row.entity.target.With(McpSupport.FindQuality(crafterQuality));
        }
        if (fuel != null) {
            row.RecordUndo().fuel = McpSupport.Lookup<Goods>(fuel).With(Quality.Normal);
        }
        if (enabled != null) {
            row.RecordUndo().enabled = enabled.Value;
        }
        if (tag != null) {
            row.RecordUndo().tag = Math.Clamp(tag.Value, 0, 4);
        }
        if (builtBuildings != null) {
            row.RecordUndo().builtBuildings = builtBuildings.Value < 0 ? null : builtBuildings.Value;
        }
        if (fixedBuildings != null) {
            RecipeRow r = row.RecordUndo();
            r.fixedBuildings = fixedBuildings.Value;
            if (fixedBuildings.Value != 0) {
                r.fixedFuel = fixedMode == "fuel";
                if (fixedMode is not (null or "buildings" or "fuel")) {
                    var goods = McpSupport.Lookup<Goods>(fixedMode).With(Quality.Normal);
                    if (row.recipe.target.ingredients.Any(i => i.goods == goods.target)) {
                        r.fixedIngredient = goods;
                    }
                    else {
                        r.fixedProduct = goods;
                    }
                }
            }
        }
        string? error = await McpSupport.Commit(project, p);
        return new { row = McpSupport.RowDto(row, true), solveError = error };
    }

    [McpServerTool(Name = "set_modules")]
    [Description("Sets the modules of a recipe row. Pass module ids to fill the crafter's slots in order of the list (each entry may repeat); empty list with clear=true removes the custom template so table defaults apply.")]
    public static async Task<object> SetModules(
        string page,
        string path,
        [Description("Modules in the crafter. Each is {module: id, count: n}; count 0 or omitted fills remaining slots.")] ModuleSpec[]? crafterModules = null,
        [Description("Beacon entity id; empty modules for beacons means none.")] string? beacon = null,
        [Description("Modules in the beacons.")] ModuleSpec[]? beaconModules = null,
        bool clear = false) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        RecipeRow row = McpSupport.FindRow(p, path);
        if (clear) {
            row.RecordUndo().modules = null;
        }
        else {
            var builder = row.modules?.GetBuilder() ?? new ModuleTemplateBuilder();
            if (crafterModules != null) {
                builder.list.Clear();
                builder.list.AddRange(crafterModules.Select(Convert));
            }
            if (beacon != null) {
                builder.beacon = beacon == "" ? null : McpSupport.Lookup<EntityBeacon>(beacon).With(Quality.Normal);
            }
            if (beaconModules != null) {
                builder.beaconList.Clear();
                builder.beaconList.AddRange(beaconModules.Select(Convert));
            }
            row.RecordUndo().modules = builder.Build(row);
        }
        string? error = await McpSupport.Commit(project, p);
        return new { row = McpSupport.RowDto(row, false), solveError = error };

        static (IObjectWithQuality<Module>, int) Convert(ModuleSpec spec) =>
            (McpSupport.Lookup<Module>(spec.module).With(McpSupport.FindQuality(spec.quality)), spec.count);
    }

    // ---- links ----

    [McpServerTool(Name = "set_link")]
    [Description("Creates or updates a link on a table. A desired product is a link with a non-zero amount (items/fluid per second; negative amounts mean consumption). Amount 0 keeps it as a plain link.")]
    public static async Task<object> SetLink(
        string page,
        [Description("Goods id, e.g. 'Item.iron-plate'.")] string goods,
        [Description("Desired amount per second.")] double? amount = null,
        [Description("'Match', 'AllowOverProduction' or 'AllowOverConsumption'.")] string? algorithm = null,
        string? tablePath = null,
        string? quality = null) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(p, tablePath);
        var g = McpSupport.Lookup<Goods>(goods).With(McpSupport.FindQuality(quality));
        LinkAlgorithm? algo = null;
        if (algorithm != null) {
            algo = Enum.TryParse(algorithm, true, out LinkAlgorithm parsed) ? parsed : throw new McpException("Unknown algorithm.");
        }

        ProductionLink? link = table.links.FirstOrDefault(l => l.goods == g);
        if (link == null) {
            link = new ProductionLink(table, g);
            table.RecordUndo().links.Add(link);
            table.RebuildLinkMap();
        }
        if (amount != null) {
            link.RecordUndo().amount = (float)amount.Value;
        }
        if (algo != null) {
            link.RecordUndo().algorithm = algo.Value;
        }
        string? error = await McpSupport.Commit(project, p);
        return new { link = McpSupport.LinkDto(link), solveError = error };
    }

    [McpServerTool(Name = "remove_link", Destructive = true)]
    [Description("Removes a link (or desired product) from a table.")]
    public static async Task<object> RemoveLink(string page, string goods, string? tablePath = null, string? quality = null) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(p, tablePath);
        var g = McpSupport.Lookup<Goods>(goods).With(McpSupport.FindQuality(quality));
        ProductionLink link = table.links.FirstOrDefault(l => l.goods == g) ?? throw new McpException("That table has no link for that goods.");
        link.Destroy();
        table.RebuildLinkMap();
        string? error = await McpSupport.Commit(project, p);
        return new { removed = goods, solveError = error };
    }

    // ---- table module defaults / settings ----

    [McpServerTool(Name = "set_table_module_defaults")]
    [Description("Sets the automatic module/beacon defaults of a table.")]
    public static async Task<object> SetTableModuleDefaults(
        string page,
        string? tablePath = null,
        [Description("Module to auto-fill into crafters, or '' to clear.")] string? fillerModule = null,
        [Description("Payback time in seconds for autofill (0 = fill all slots).")] float? autoFillPayback = null,
        string? beacon = null,
        string? beaconModule = null,
        int? beaconsPerBuilding = null) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        ProductionTable table = McpSupport.FindTable(p, tablePath);
        ModuleFillerParameters parameters = table.modules ?? throw new McpException("Nested tables inherit the module defaults of the root table; set them on the root table.");
        parameters.RecordUndo();
        if (fillerModule != null) {
            parameters.fillerModule = fillerModule == "" ? null : McpSupport.Lookup<Module>(fillerModule).With(Quality.Normal);
        }
        if (autoFillPayback != null) {
            parameters.autoFillPayback = autoFillPayback.Value;
        }
        if (beacon != null) {
            parameters.beacon = beacon == "" ? null : McpSupport.Lookup<EntityBeacon>(beacon).With(Quality.Normal);
        }
        if (beaconModule != null) {
            parameters.beaconModule = beaconModule == "" ? null : McpSupport.Lookup<Module>(beaconModule).With(Quality.Normal);
        }
        if (beaconsPerBuilding != null) {
            parameters.beaconsPerBuilding = beaconsPerBuilding.Value;
        }
        string? error = await McpSupport.Commit(project, p);
        return new { solveError = error };
    }

    [McpServerTool(Name = "set_milestone_unlocked")]
    [Description("Marks a milestone as unlocked or locked. Accessibility and cost analyses depend on this.")]
    public static async Task<object> SetMilestoneUnlocked(string milestone, bool unlocked) {
        Project project = await McpSupport.EnterProject();
        var obj = McpSupport.Lookup<FactorioObject>(milestone);
        if (!project.settings.milestones.Contains(obj)) {
            throw new McpException("That object is not one of the project's milestones. See get_milestones.");
        }
        project.settings.SetFlag(obj, ProjectPerItemFlags.MilestoneUnlocked, unlocked);
        await McpSupport.Commit(project, null);
        return new { milestone, unlocked };
    }

    // ---- solving, saving, undo ----

    [McpServerTool(Name = "solve")]
    [Description("Waits for a page to finish solving and returns its table. Mutating tools already do this.")]
    public static async Task<object> Solve(string page) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        string? error = await McpSupport.Commit(project, p);
        return new { solveError = error, table = p.content is ProductionTable t ? McpSupport.TableDto(p, t, false) : null };
    }

    [McpServerTool(Name = "save_project")]
    [Description("Saves the project to its current file, or to the given path.")]
    public static async Task<object> SaveProject(string? path = null) {
        Project project = await McpSupport.EnterProject();
        path ??= project.attachedFileName ?? throw new McpException("The project has no file yet; pass a path.");
        project.Save(path);
        return new { saved = path };
    }

    [McpServerTool(Name = "undo")]
    [Description("Undoes the last change.")]
    public static async Task<object> Undo() {
        Project project = await McpSupport.EnterProject();
        project.undo.FlushPendingChanges();
        bool could = project.undo.CanUndo;
        if (could) {
            project.undo.PerformUndo();
        }
        return new { undone = could };
    }

    [McpServerTool(Name = "redo")]
    [Description("Redoes the last undone change.")]
    public static async Task<object> Redo() {
        Project project = await McpSupport.EnterProject();
        project.undo.PerformRedo();
        return new { ok = true };
    }

    private static string Errors(ErrorCollector c) => string.Join("; ", c.GetArrErrors().Select(e => e.error));
}

public class ModuleSpec {
    [Description("Module id, e.g. 'Item.speed-module-3'.")]
    public string module { get; set; } = "";
    [Description("Module quality (default Normal).")]
    public string? quality { get; set; }
    [Description("Count; 0 means fill remaining slots.")]
    public int count { get; set; }
}
