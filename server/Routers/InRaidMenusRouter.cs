using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Utils;
using InRaidMenus.Server.Models;

namespace InRaidMenus.Server.Routers;

/// <summary>
/// Support routes for the in-raid menus client mod.
///
/// Main mechanism: the raid-end stash merge (see StashMergeService / StashMergePatch).
/// The /inraidmenus/stash/deposit route is an experimental fallback kept for compatibility; it is
/// disabled unless config.json sets enableDepositRoute=true.
/// </summary>
[Injectable(InjectionType.Transient, OnLoadOrder.Routers + 1)]
public sealed class InRaidMenusRouter : StaticRouter
{
    private const int MaxItemsPerRequest = 64;

    public InRaidMenusRouter(
        JsonUtil jsonUtil,
        ProfileHelper profileHelper,
        TemplateTable templateTable,
        HttpResponseUtil httpResponseUtil,
        SaveServer saveServer,
        ConfigService configService,
        ISptLogger<InRaidMenusRouter> logger)
        : base(jsonUtil, CreateRoutes(profileHelper, templateTable, httpResponseUtil, saveServer, configService, logger))
    {
    }

    private static RouteAction[] CreateRoutes(
        ProfileHelper profileHelper,
        TemplateTable templateTable,
        HttpResponseUtil httpResponseUtil,
        SaveServer saveServer,
        ConfigService configService,
        ISptLogger<InRaidMenusRouter> logger)
    {
        return new RouteAction[]
        {
            new RouteAction<EmptyRequestData>(
                "/inraidmenus/ping",
                (url, info, sessionId, output, cancellationToken) =>
                {
                    configService.EnsureFresh();
                    return new ValueTask<string>(httpResponseUtil.GetBody(new ModInfoResult
                    {
                        MergeClientStashAtRaidEnd = configService.Current.MergeClientStashAtRaidEnd,
                        DepositRouteEnabled = configService.Current.EnableDepositRoute,
                    }));
                }),
            new RouteAction<StashDepositRequest>(
                "/inraidmenus/stash/deposit",
                (url, info, sessionId, output, cancellationToken) =>
                    new ValueTask<string>(
                        DepositAsync(profileHelper, templateTable, httpResponseUtil, saveServer, configService, logger, info, sessionId, cancellationToken))),
        };
    }

    private static async Task<string> DepositAsync(
        ProfileHelper profileHelper,
        TemplateTable templateTable,
        HttpResponseUtil httpResponseUtil,
        SaveServer saveServer,
        ConfigService configService,
        ISptLogger<InRaidMenusRouter> logger,
        StashDepositRequest request,
        MongoId sessionId,
        CancellationToken cancellationToken)
    {
        configService.EnsureFresh();
        if (!configService.Current.EnableDepositRoute)
        {
            return Fail(httpResponseUtil, "Deposit route is disabled (enableDepositRoute=false). Use the raid-end stash merge instead.");
        }

        try
        {
            var pmcData = profileHelper.GetPmcProfile(sessionId);
            var inventory = pmcData?.Inventory;
            if (inventory?.Items is null || inventory.Stash is not { } stashId)
            {
                return Fail(httpResponseUtil, "PMC profile or stash was not found");
            }

            var incoming = request.Items;
            if (incoming is null || incoming.Count == 0)
            {
                return Fail(httpResponseUtil, "No items supplied");
            }

            if (incoming.Count > MaxItemsPerRequest)
            {
                return Fail(httpResponseUtil, $"Too many items in one request (max {MaxItemsPerRequest})");
            }

            var incomingIds = new HashSet<MongoId>();
            var existingIds = inventory.Items.Select(i => i.Id).ToHashSet();

            foreach (var item in incoming)
            {
                if (item.Id.IsEmpty)
                {
                    return Fail(httpResponseUtil, "An item has an empty id");
                }

                if (!incomingIds.Add(item.Id))
                {
                    return Fail(httpResponseUtil, $"Duplicate item id in request: {item.Id}");
                }

                if (existingIds.Contains(item.Id))
                {
                    return Fail(httpResponseUtil, $"Item already exists in the profile: {item.Id}");
                }

                if (!templateTable.Items.ContainsKey(item.Template))
                {
                    return Fail(httpResponseUtil, $"Unknown item template: {item.Template}");
                }
            }

            var stored = new List<Item>(incoming.Count);
            foreach (var item in incoming)
            {
                var parent = item.ParentId;
                var parentIsIncoming = parent is not null && MongoId.IsValidMongoId(parent) && incomingIds.Contains(new MongoId(parent));
                var parentIsStash = parent is not null && MongoId.IsValidMongoId(parent) && new MongoId(parent) == stashId;

                if (!parentIsIncoming || parentIsStash)
                {
                    // Root of the handed-over tree (or already targeted at the stash): pin it to the stash grid.
                    item.ParentId = stashId.ToString();
                    item.SlotId = "hideout";
                }

                item.Location ??= new ItemLocation { X = 0, Y = 0 };

                inventory.Items.Add(item);
                stored.Add(item);
            }

            await saveServer.SaveProfileAsync(sessionId, cancellationToken);

            logger.Info($"[InRaidMenus] (deposit route) Stored {stored.Count} raid item(s) in the stash for {sessionId}");

            return httpResponseUtil.GetBody(new StashDepositResult
            {
                Success = true,
                Stored = stored.Select(i => i.Id.ToString()).ToList(),
            });
        }
        catch (Exception e)
        {
            logger.Error($"[InRaidMenus] Stash deposit failed for {sessionId}: {e}");
            return Fail(httpResponseUtil, "Stash deposit failed: " + e.Message);
        }
    }

    private static string Fail(HttpResponseUtil httpResponseUtil, string reason)
    {
        return httpResponseUtil.GetBody(new StashDepositResult { Success = false, Reason = reason });
    }
}
