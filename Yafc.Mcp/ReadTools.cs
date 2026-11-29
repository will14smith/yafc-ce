using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Yafc.Model;

namespace Yafc.Mcp;

[McpServerToolType]
public static class ReadTools {
    [McpServerTool(Name = "get_current_project", ReadOnly = true)]
    [Description("Returns basic information about the project currently open in the YAFC window, including its pages.")]
    public static async Task<object> GetCurrentProject() {
        await Yafc.UI.Ui.EnterMainThread();
        Project? project = Project.current;
        if (project == null) {
            return new { loaded = false };
        }

        return new {
            loaded = true,
            file = project.attachedFileName,
            version = project.projectVersion,
            unsavedChanges = project.unsavedChangesCount,
            activePage = McpSupport.ActivePageProvider?.Invoke()?.guid,
            pages = project.pages.Select(p => new {
                guid = p.guid,
                name = p.name,
                type = p.contentType.Name,
                icon = McpSupport.Ref(p.icon),
                rows = (p.content as ProductionTable)?.recipes.Count,
                desiredProducts = p.content is ProductionTable t && McpSupport.DesiredProducts(t) is { Length: > 0 } d ? d : null,
            }).ToArray(),
        };
    }

    [McpServerTool(Name = "get_project_summary", ReadOnly = true)]
    [Description("One compact overview of every production page: desired products, net import/export flows (positive = excess/export, negative = unmet consumption/import, per second) and warning counts. Use it to check balances across pages before drilling into one.")]
    public static async Task<object> GetProjectSummary() {
        Project project = await McpSupport.EnterProject();
        List<object> pages = [];
        foreach (ProjectPage p in project.pages) {
            if (p.content is not ProductionTable root) {
                pages.Add(new { guid = p.guid, name = p.name, type = p.contentType.Name });
                continue;
            }

            string? error = await McpSupport.Commit(project, p);
            RecipeRow[] all = [.. root.GetAllRecipes()];
            pages.Add(new {
                guid = p.guid,
                name = p.name,
                type = p.contentType.Name,
                rows = all.Length,
                solveError = error,
                desiredProducts = McpSupport.DesiredProducts(root),
                netFlow = McpSupport.NetFlow(root),
                rowWarnings = all.Count(r => r.warningFlags != 0),
            });
        }
        return new { activePage = McpSupport.ActivePageProvider?.Invoke()?.guid, pages };
    }

    [McpServerTool(Name = "get_page", ReadOnly = true)]
    [Description("Returns metadata about one page: type, solve state and solve error. Use get_production_table for the contents.")]
    public static async Task<object> GetPage([Description("Page guid or name.")] string page) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        return new {
            guid = p.guid,
            name = p.name,
            type = p.contentType.Name,
            icon = p.icon == null ? null : McpSupport.Ref(p.icon),
            solving = p.isSolving,
            solveError = p.modelError,
            rootRowCount = (p.content as ProductionTable)?.recipes.Count,
        };
    }

    [McpServerTool(Name = "get_production_table", ReadOnly = true)]
    [Description("Returns the rows, desired-product links and net flows of a production table. Amounts are per second. Row paths ('2', '2.0') identify rows for the mutating tools.")]
    public static async Task<object> GetProductionTable(
        [Description("Page guid or name.")] string page,
        [Description("Optional row path of a row with a nested table; omit for the page's root table.")] string? path = null,
        [Description("Include per-row ingredient flows and fuel (outputs are always included).")] bool detailed = false,
        [Description("Expand nested tables inline this many levels deep (0 = none; use a large number for the whole tree).")] int maxDepth = 0) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        await McpSupport.Commit(project, p);
        return McpSupport.TableDto(p, McpSupport.FindTable(p, path), detailed, Math.Max(0, maxDepth));
    }

    [McpServerTool(Name = "get_recipe_row", ReadOnly = true)]
    [Description("Returns the full detail of one recipe row, including ingredient and product flows.")]
    public static async Task<object> GetRecipeRow([Description("Page guid or name.")] string page, [Description("Row path, e.g. '2' or '2.0'.")] string path) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        await McpSupport.Commit(project, p);
        return McpSupport.RowDto(McpSupport.FindRow(p, path), true);
    }

    [McpServerTool(Name = "get_warnings", ReadOnly = true)]
    [Description("Lists every problem on a production page: solver errors, row warnings (missing crafter or fuel, overproduction needed, etc.) and link warnings.")]
    public static async Task<object> GetWarnings([Description("Page guid or name.")] string page) {
        Project project = await McpSupport.EnterProject();
        ProjectPage p = McpSupport.FindPage(project, page);
        string? error = await McpSupport.Commit(project, p);
        ProductionTable root = McpSupport.RootTable(p);
        List<ProductionTable> tables = [root, .. root.GetAllRecipes().Where(r => r.subgroup != null).Select(r => r.subgroup!)];
        return new {
            solveError = error,
            rows = root.GetAllRecipes().Where(r => r.warningFlags != 0)
                .Select(r => new { path = McpSupport.PathOf(r), recipe = McpSupport.Ref(r.recipe), warnings = r.warningFlags.ToString() }).ToArray(),
            links = tables.SelectMany(t => t.links.Select(l => new { table = t.owner is RecipeRow o ? McpSupport.PathOf(o) : "", goods = McpSupport.Ref(l.goods), warnings = l.LinkWarnings.ToArray() }))
                .Where(l => l.warnings.Length > 0).ToArray(),
        };
    }

    [McpServerTool(Name = "search_objects", ReadOnly = true)]
    [Description("Searches game objects by name. Returns ids such as 'Item.iron-plate' to use with other tools.")]
    public static async Task<object> SearchObjects(
        [Description("Case-insensitive text matched against the internal and localized name.")] string query,
        [Description("Optional type filter: Item, Fluid, Recipe, Entity, Technology, Quality, Location, Special, Mechanics.")] string? type = null,
        [Description("Maximum results (default 25, max 200).")] int limit = 25) {
        _ = await McpSupport.EnterProject();
        limit = Math.Clamp(limit, 1, 200);
        return Database.objects.explorable
            .Where(o => (type == null || string.Equals(o.type, type, StringComparison.OrdinalIgnoreCase))
                && (o.name.Contains(query, StringComparison.OrdinalIgnoreCase) || o.locName.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(o => !o.name.Equals(query, StringComparison.OrdinalIgnoreCase)).ThenBy(o => o.name.Length)
            .Take(limit).Select(o => new { id = o.typeDotName, name = o.locName, kind = o.factorioType }).ToArray();
    }

    [McpServerTool(Name = "get_object", ReadOnly = true)]
    [Description("Describes a game object (item, fluid, recipe, entity, technology): its properties plus, for goods, the recipes that produce and consume it; for recipes, ingredients, products and crafters; for technologies, prerequisites and unlocks.")]
    public static async Task<object> GetObject([Description("Object id, e.g. 'Item.iron-plate'.")] string id) {
        _ = await McpSupport.EnterProject();
        FactorioObject obj = McpSupport.Lookup<FactorioObject>(id);
        const int cap = 40;

        object? details = obj switch {
            Goods g => new {
                fuelValueMJ = g.fuelValue,
                stackSize = (g as Item)?.stackSize,
                producedBy = g.production.Take(cap).Select(McpSupport.RecipeSummary).ToArray(),
                producedByCount = g.production.Length,
                consumedBy = g.usages.Take(cap).Select(McpSupport.RecipeSummary).ToArray(),
                consumedByCount = g.usages.Length,
                fuelFor = g.fuelFor.Take(cap).Select(McpSupport.Ref).ToArray(),
                module = (g as Module) is { } m ? ModuleDto(m) : null,
            },
            Technology t => new {
                prerequisites = t.prerequisites.Select(McpSupport.Ref).ToArray(),
                unlocksRecipes = t.unlockRecipes.Select(McpSupport.Ref).ToArray(),
                ingredients = t.ingredients.Select(i => new { goods = McpSupport.Ref(i.goods), amount = i.amount }).ToArray(),
                unitCount = t.count,
                time = t.time,
            },
            RecipeOrTechnology r => new {
                time = r.time,
                ingredients = r.ingredients.Select(i => new { goods = McpSupport.Ref(i.goods), amount = i.amount, variants = i.variants?.Select(McpSupport.Ref).ToArray() }).ToArray(),
                products = r.products.Select(p => new { goods = McpSupport.Ref(p.goods), amount = p.amount }).ToArray(),
                crafters = r.crafters.Select(McpSupport.Ref).ToArray(),
                enabledAtStart = r.enabled,
                unlockedBy = (r as Recipe)?.technologyUnlock.Select(McpSupport.Ref).ToArray(),
            },
            EntityCrafter c => CrafterDto(c),
            EntityBeacon b => new { moduleSlots = b.moduleSlots, efficiency = b.baseBeaconEfficiency, allowedEffects = b.allowedEffects.ToString(), powerMW = b.basePower },
            Entity e => new { powerMW = e.basePower, size = e.size, energy = e.energy?.type.ToString() },
            _ => null,
        };

        return new {
            id = obj.typeDotName,
            name = obj.locName,
            kind = obj.factorioType,
            accessibility = AccessibilityDto(obj),
            details,
        };
    }

    [McpServerTool(Name = "list_crafters", ReadOnly = true)]
    [Description("Lists crafting entities: those that can craft a given recipe, or all crafters when no recipe is given.")]
    public static async Task<object> ListCrafters([Description("Optional recipe id, e.g. 'Recipe.iron-gear-wheel'.")] string? recipe = null) {
        _ = await McpSupport.EnterProject();
        IEnumerable<EntityCrafter> crafters = recipe == null ? Database.allCrafters : McpSupport.Lookup<RecipeOrTechnology>(recipe).crafters;
        return crafters.Select(c => new { entity = McpSupport.Ref(c), details = CrafterDto(c), accessible = c.IsAccessibleWithCurrentMilestones() }).ToArray();
    }

    [McpServerTool(Name = "list_modules", ReadOnly = true)]
    [Description("Lists modules with their normal-quality effects, optionally only those usable in a given entity and/or recipe.")]
    public static async Task<object> ListModules(
        [Description("Optional entity id (crafter or beacon).")] string? entity = null,
        [Description("Optional recipe id.")] string? recipe = null) {
        _ = await McpSupport.EnterProject();
        EntityWithModules? e = entity == null ? null : McpSupport.Lookup<EntityWithModules>(entity);
        Recipe? r = recipe == null ? null : McpSupport.Lookup<Recipe>(recipe);
        return Database.allModules
            .Where(m => (e == null || e.CanAcceptModule(m.moduleSpecification)) && (r == null || r.CanAcceptModule(m)))
            .Select(m => new { module = McpSupport.Ref(m), details = ModuleDto(m), accessible = m.IsAccessibleWithCurrentMilestones() }).ToArray();
    }

    [McpServerTool(Name = "get_milestones", ReadOnly = true)]
    [Description("Returns the project's milestones and whether each is marked unlocked. Accessibility results depend on which milestones are unlocked.")]
    public static async Task<object> GetMilestones() {
        Project project = await McpSupport.EnterProject();
        return Milestones.Instance.currentMilestones.Select(m => new {
            milestone = McpSupport.Ref(m),
            unlocked = project.settings.Flags(m).HasFlag(ProjectPerItemFlags.MilestoneUnlocked),
        }).ToArray();
    }

    [McpServerTool(Name = "get_cost", ReadOnly = true)]
    [Description("Returns YAFC's abstract cost estimate for an object, and for recipes the cost of the recipe and its waste percentage.")]
    public static async Task<object> GetCost([Description("Object id.")] string id, [Description("Use costs computed at the currently unlocked milestones.")] bool atCurrentMilestones = false) {
        _ = await McpSupport.EnterProject();
        FactorioObject obj = McpSupport.Lookup<FactorioObject>(id);
        return new {
            id = obj.typeDotName,
            cost = obj.Cost(atCurrentMilestones),
            recipeCost = obj is Recipe r ? CostAnalysis.Get(atCurrentMilestones).recipeCost[r] : (float?)null,
            recipeWastePercentage = obj is Recipe r2 ? r2.RecipeWaste(atCurrentMilestones) : (float?)null,
        };
    }

    [McpServerTool(Name = "get_accessibility", ReadOnly = true)]
    [Description("Returns whether an object is accessible, at which milestone, and whether it can be automated.")]
    public static async Task<object> GetAccessibility([Description("Object id.")] string id) {
        _ = await McpSupport.EnterProject();
        return AccessibilityDto(McpSupport.Lookup<FactorioObject>(id));
    }

    private static object AccessibilityDto(FactorioObject obj) => new {
        accessible = obj.IsAccessible(),
        accessibleWithCurrentMilestones = obj.IsAccessibleWithCurrentMilestones(),
        highestMilestone = Milestones.Instance.GetHighest(obj, false) is { } m ? McpSupport.Ref(m) : null,
        automatable = AutomationAnalysis.Instance.automatable[obj].ToString(),
        cost = obj.Cost(),
    };

    private static object CrafterDto(EntityCrafter c) => new {
        craftingSpeed = c.baseCraftingSpeed,
        moduleSlots = c.moduleSlots,
        powerMW = c.basePower,
        energyType = c.energy?.type.ToString(),
        fuels = c.energy?.fuels.Take(20).Select(McpSupport.Ref).ToArray(),
        itemInputs = c.itemInputs,
        fluidInputs = c.fluidInputs,
        allowedEffects = c.allowedEffects.ToString(),
    };

    private static object ModuleDto(Module m) {
        var s = m.moduleSpecification;
        return new { category = s.category, speed = s.baseSpeed, productivity = s.baseProductivity, consumption = s.baseConsumption, pollution = s.basePollution, quality = s.baseQuality };
    }
}
