using System.Runtime.CompilerServices;
using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Data.Terrain.Generation;
using GameServer.Modding;

namespace GameServer.Modules.Heist;

/// <summary>A single-use contract instance. The ticket carries the signed wing and the original
/// mission slot; the owner commits payment only after reaching a generated, playable instance.</summary>
static class HeistTrip
{
    const string StateKey = "Heist.contract", Paid = "Heist.signed", Portal = "Heist.portal";
    const string Slot = "Heist.slot", Payload = "Heist.payload", Cost = "Heist.cost";
    static readonly ConditionalWeakTable<MapDevice.Run, HeistContractPlan> Plans = new();

    // A signed contract opens the harbour's mission portal and the heist starts when it is clicked. hub_1.arm places
    // Heist/Objects/MissionEntryPortal (AdiyahPortal/rig_no_legs.ao) at room cell (152, 289) and the room stands at
    // (92, 92) unturned (TownNpcs); MicrotransactionPortalVariations[144].Index = 145 draws the same Adiyah portal.
    const int LaunchX = 92 + 152, LaunchY = 92 + 289;
    const ushort LaunchVariation = 145;
    const float LaunchRotation = 45 * MathF.PI / 180;
    sealed record Launch(uint Id, int X, int Y, ushort Area, uint Seed, MapDevice.Run Run);
    static readonly ConditionalWeakTable<Player, Launch> Launches = new();

    static HeistContractPlan? Plan(MapDevice.Run? run)
    {
        if (run?.ContentData?.GetValueOrDefault(StateKey) is not { } hex) return null;
        if (Plans.TryGetValue(run, out var existing)) return existing;
        var plan = HeistContractPlan.Restore(run.Area.Id, (byte)run.Area.Level, Convert.FromHexString(hex));
        if (plan is not null) Plans.AddOrUpdate(run, plan);
        return plan;
    }

    public static bool IsOwner(Player player) =>
        string.Equals(MapRunOf(player)?.Owner, CharacterName(player), StringComparison.OrdinalIgnoreCase);

    public static HeistContractPlan? Current(Player player) =>
        player.Instance.HasState(Paid) ? Plan(MapRunOf(player)) : null;
    public static void MarkPaid(Player player) => player.Instance.SetState(Paid);

    // Extra doorway overlays follow the wing rooms in e.g. the Laboratory and the Courts.
    // The encounter and guard slots address only the initial room placements.
    public static IReadOnlyList<PlacedRoom> Rooms(Player player)
    {
        if (Plan(MapRunOf(player)) is not { } plan || player.Layout.Level?.Records.ElementAtOrDefault(2)?.Rooms is not { } rooms)
            return [];
        return rooms.Count == plan.Route.Rooms.Count ? rooms : rooms.Take(plan.Route.Rooms.Count).ToArray();
    }

    public static (int X, int Y)? Door(Player player, int index)
    {
        var placed = Rooms(player);
        if (Current(player) is not { } plan || index <= 0 || index >= plan.Route.Rooms.Count || index >= placed.Count)
            return null;
        var room = plan.Route.Rooms[index];
        if (room.Entry is not { } entry) return null;
        var origin = plan.Route.Rooms[room.Parent].Origin;
        int Tile(int c, int from, int parent, int width) =>
            3 + 6 * (c - from) + 3 * (Math.Clamp(c, parent, parent + (width - 1) / 6 - 1) - c);
        return ((placed[index].X + Tile(entry.X, room.Origin.X, origin.X, placed[room.Parent].Width)) * 23 + 11,
            (placed[index].Y + Tile(entry.Y, room.Origin.Y, origin.Y, placed[room.Parent].Height)) * 23 + 11);
    }

    static bool Ready(ServerLevels.Level? level, HeistContractPlan plan) =>
        level is { Start: not null, Records.Count: 3 } && level.Records[2].Rooms.Count >= plan.Route.Rooms.Count
        && level.Exits.Count(e => e is { Kind: ExitKind.Teleport, Target: not null, Enabled: true }) == 2;

    public static async Task<bool> Start(IModuleContext module, Player player, HeistContractPlan plan,
        InventoryItem entry, int cost, IReadOnlyDictionary<uint, int> stats)
    {
        var state = plan.State();
        if (player.PendingTransfer is not null || plan.Seed == 0
            || !LevelGenerator.ProvidesLayout(HeistTables.HeistPluginId, state)
            || AreaTerrainPlugins.IdOf(HeistTables.HeistPluginId) is not { } plugin
            || AreaTransitionCatalog.HashOf(plan.Area) is not { } area
            || AreaTransitionCatalog.HashOf(WaypointCatalog.HeistHub) is null) return false;
        var destination = new MapDevice.MapArea(area, plan.Area, AreaTransitionCatalog.NameOf(area) ?? plan.Area, 0)
            { Level = plan.AreaLevel };
        var mods = new MapMods(stats) { MapRarity = entry.Item.Rarity, Corrupted = entry.Item.Corrupted };
        var run = new MapDevice.Run(CharacterName(player), destination, mods)
        {
            Atlas = false,
            ContentData = new Dictionary<string, string>
            {
                [StateKey] = Convert.ToHexString(state), [Slot] = entry.Id.ToString(), [Cost] = cost.ToString(),
                [Payload] = Convert.ToHexString(entry.Item.Payload()),
            },
        };
        // Checked with the area stats, category and HardMode flag the instance is prepared with on arrival
        // (PrepareInstanceArea): a seed reserved with other stats is played at a replacement seed.
        var league = ServerLeagues.Resolve(player.Character.LeagueForm, player.Character.League, LeagueCatalog.Startup);
        var request = new AreaStatsRequest(CharacterName(player), player.Character.League, area, run)
            { Seed = plan.Seed, HardMode = league.HardMode };
        uint seed = ServerLevels.PlayableSeed(plan.Area, plan.Seed, plan.AreaLevel, InstanceEvents.ComposeAreaStats(league, request),
            InstanceEvents.ComposeLeagueCategory(league, request), [(plugin, state)], league.HardMode);
        if (!Ready(ServerLevels.For(plan.Area, seed, plan.AreaLevel), plan)) return false;
        Plans.Add(run, plan);
        module.Log($"{run.Owner}: signing contract {plan.ContractRow}, {plan.Area} level {plan.AreaLevel}, seed {plan.Seed}, "
            + $"rogue {plan.Wing.Crew[0]}, objective {plan.Objective}, {cost} Markers due on arrival");
        return await OpenLaunch(player, area, seed, run);
    }

    static async Task<bool> OpenLaunch(Player player, ushort area, uint seed, MapDevice.Run run)
    {
        await CloseLaunch(player);
        var (x, y) = player.Layout.Near((LaunchX, LaunchY));
        uint id = player.Instance.World.TakeObjectId();
        if (!await SendWorldCreate(player, id, () => InstanceEntities.CreateObject(id, InstanceEntities.ObjectTypeHash(MapPortalObject.MetadataPath),
            new MapPortalObject(x, y, -1, MapPortalType, Open: 1, Rotation: LaunchRotation).Blob()),
            $"0x02bb Heist mission portal 0x{id:x} at ({x}, {y})", wake: true, awaitBirth: false)) return false;
        var launch = new Launch(id, x, y, area, seed, run);
        Launches.AddOrUpdate(player, launch);
        // Listed a couple of lockstep frames after its create and once more, with a Portal Scroll's delays (the player
        // stands in the harbour, no area load to wait for), so the client plays the opening at once (ListPortal).
        _ = AreaFrames.Start(async () =>
        {
            try
            {
                foreach (int ms in new[] { PortalScrollListMs, PortalScrollRelistMs })
                {
                    await AreaDelay(player, ms / 1000.0);
                    if (!Launches.TryGetValue(player, out var open) || open != launch || player.LeavingArea) return;
                    await Send(player, InstanceMapDevice.Portals(0, [new(id, area, CharacterName(player), Variation: LaunchVariation)]),
                        $"0x008f Heist mission portal 0x{id:x} leads to 0x{area:x4}");
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        return true;
    }

    static async Task CloseLaunch(Player player)
    {
        if (!Launches.TryGetValue(player, out var launch)) return;
        Launches.Remove(player);
        if (player.Closed || player.LeavingArea) return;
        await Send(player, InstanceMapDevice.Portals(0, [new(launch.Id, 0)]), $"0x008f Heist mission portal 0x{launch.Id:x} closed");
        RemoveAfterDelay(player, launch.Id, 0.5, $"0x02bd remove Heist mission portal 0x{launch.Id:x}");
    }

    public static void Register(IModuleContext module)
    {
        var id = module.Manifest.Id;
        InstanceEvents.TerrainPluginStates.Add(id, request => Plan(request.Map) is { } plan
            && request.Area == request.Map!.Area.Hash16 && AreaTerrainPlugins.IdOf(HeistTables.HeistPluginId) is { } plugin
            ? [(plugin, plan.State())] : null);
        GameEvents.PortalBlocked.Add(id, player => Plan(MapRunOf(player)) is not null);
        GameEvents.PlayerLeaving.Add(id, (player, _) => { Launches.Remove(player); return Task.CompletedTask; });
        GameEvents.ObjectUse.Add(id, async (player, use, at) =>
        {
            if (!Launches.TryGetValue(player, out var launch) || launch.Id != use.TargetId) return false;
            if (player.PlayerLife == 0 || player.LeavingArea || player.PendingTransfer is not null) return true;
            if (!await WorldOf(player).WalkUpTo(launch.X, launch.Y, 10, at)) return true;
            if (!Launches.TryGetValue(player, out var still) || still != launch || player.PendingTransfer is not null) return true;
            Launches.Remove(player);
            await ChangeArea(player, new PendingTransfer(launch.Area, 0, New: true, AtSpawn: true)
            {
                Map = launch.Run, Seed = launch.Seed, TransitionType = InstanceTransfer.TransitionMapPortal,
            }, "Heist contract");
            return true;
        });
        GameEvents.PlayerEntered.Add(id, async player =>
        {
            var run = MapRunOf(player);
            if (Plan(run) is not { } plan || run!.ContentData is not { } data
                || AreaTransitionCatalog.HashOf(WaypointCatalog.HeistHub) is not { } hub) return;
            if (!Ready(player.Layout.Level, plan) || !HeistWingEncounter.Supported(player, plan)
                || !await AddPortal(player, hub)
                || (!player.Instance.HasState(Paid) && (!IsOwner(player)
                    || !await HeistPlanning.Pay(player, plan, uint.Parse(data[Slot]), data[Payload], int.Parse(data[Cost])))))
            {
                module.Log($"{CharacterName(player)}: contract not admitted in {plan.Area} seed {player.Seed}");
                await PlayerOf(player).Tell("Unable to start that Heist. No payment taken.");
                await Return(player, hub);
            }
        });
        // The world create is queued for a frame. Repeat its standalone entry after the client finishes loading.
        GameEvents.MessagesHandled.Add(id, async (player, messages) =>
        {
            if (messages.Contains(InstanceProtocol.ClientLoadedId) && Current(player) is not null
                && player.Instance.ContentState.TryGetValue(Portal, out var value)
                && uint.TryParse(value, out uint portal) && AreaTransitionCatalog.HashOf(WaypointCatalog.HeistHub) is { } hub)
                await ListStandingPortal(player, portal, hub, "Heist extraction");
        });
        GameEvents.ObjectUse.Add(id, async (player, use, at) =>
        {
            if (Current(player) is null || !player.Instance.ContentState.TryGetValue(Portal, out var value)
                || value != use.TargetId.ToString()) return false;
            if (player.PlayerLife == 0 || player.LeavingArea || player.PendingTransfer is not null
                || AreaTransitionCatalog.HashOf(WaypointCatalog.HeistHub) is not { } hub) return true;
            var (x, y) = PortalAt(player);
            if (!await WorldOf(player).WalkUpTo(x, y, 10, at)) return true;
            if (!HeistWingEncounter.CanReturn(player))
            {
                await PlayerOf(player).Tell("Make room in your inventory for the reward before leaving.");
                return true;
            }
            await HeistWingEncounter.Leave(player);
            await Return(player, hub);
            return true;
        });
    }

    static (int X, int Y) PortalAt(Player player)
    {
        var (x, y, _) = player.Layout.Level!.Start!.Value;
        return player.Layout.Near((x + 8, y));
    }

    static async Task<bool> AddPortal(Player player, ushort hub)
    {
        var contents = player.Instance.ContentState;
        if (!contents.TryGetValue(Portal, out var saved) || !uint.TryParse(saved, out uint id)
            || !player.Area.Objects.Has(id))
        {
            var (x, y) = PortalAt(player);
            id = player.Instance.World.TakeObjectId();
            await ListStandingPortal(player, id, hub, "Heist extraction");
            if (!await SendWorldCreate(player, id, () => InstanceEntities.CreateObject(id, InstanceEntities.ObjectTypeHash(MapPortalObject.MetadataPath),
                new MapPortalObject(x, y, -1, MapPortalType, Open: 1, Rotation: player.PortalRotationRadians).Blob()),
                $"0x02bb Heist extraction portal 0x{id:x} at ({x}, {y})", wake: true, awaitBirth: false)) return false;
            contents[Portal] = id.ToString();
        }
        return true;
    }

    static async Task Return(Player player, ushort hub) =>
        await ChangeArea(player, new PendingTransfer(hub, 0, false, AtSpawn: true)
            { TransitionType = InstanceTransfer.TransitionMapPortal }, "Heist extraction");
}
