using System.Globalization;
using GameServer.Core;
using GameServer.Core.Protocol.Instance;

namespace GameServer.Modules.Heist;

static partial class HeistWingGuards
{
    sealed record EquipmentAura(PlayerMinions.Aura? Allies, int Radius, int Min, int Max);
    sealed record CombatReady(int Effect, BuffSpec Buff, double Duration, double Delay, double Cooldown);
    sealed record Conversion(int Effect, double Duration, double Delay, double Cooldown);
    sealed record Support(byte Rogue, EquipmentAura? Aura, CombatReady? Huck, Conversion? Niles = null)
    {
        public double CastAt;
        // The allied fighters holding this cast's Combat-Ready, and until when.
        public double BuffedUntil;
        public List<uint> Buffed = [];
        // The enemy Niles' cast aims at. Once converted it is kept in the instance (Converted).
        public uint ConvertTarget;
    }

    // A string owner stays the same object across a module reload, so a reload
    // cannot leave a buff behind that nothing removes.
    const string CombatReadyOwner = "Heist.CombatReady";
    const double CrewTick = 0.25;
    // How near Niles an enemy must be to take his conversion (Estimated: the skill's stat set names no range).
    const int ConversionRange = 60;

    // The weapon suffix is exclusive. Resolve the signed crew's level, not the
    // level a monster of this area would have chosen for its innate abilities.
    static EquipmentAura? Equipment(Player p, Func<uint, int> bonus)
    {
        foreach (var row in ClientTables.Table("HeistNPCAuras"))
        {
            int level = bonus((uint)row.Int("Stat") + 1);
            if (level <= 0) continue;
            int effect = row.Int("GrantedEffect");
            var skills = SkillsFor(p);
            if (skills.EffectId(effect) is not { } name || !AuraCatalog.Supported(name)) continue;
            ushort buff = AuraCatalog.BuffRow(name);
            var aura = new AuraCatalog.Aura(0, effect, name, name, 0, buff, 0, 0, Level: level);
            int radius = AuraRadius.Of(aura, 0, skills, Program.Stats);
            if (name == "Pride")
            {
                var (min, max) = AuraCatalog.PridePhysicalDamageTaken(aura, 0, skills, Program.Stats);
                return new(null, radius, min, max);
            }
            var stats = AuraCatalog.RawStats([aura], 0, skills, Program.Stats).ToArray();
            var allies = new PlayerMinions.Aura(name, buff, radius, stats)
            {
                SharesWithAllies = true,
                PoolBonus = AuraCatalog.Bonus([aura], 0, skills, Program.Stats),
            };
            return new(allies, radius, 0, 0);
        }
        return null;
    }

    static bool IsHuckCry(Player p, int effect) => SkillsFor(p).EffectId(effect) == "HeistHuckGrantBuff";
    static bool IsConversion(Player p, int effect) => SkillsFor(p).EffectId(effect) == "HeistConversion";

    // Niles' HeistConversion (in his monster variety's kit): a 1.5 s cast, 15 s cooldown and
    // 10 s duration that deals no damage. The enemy fights for the crew, then dies (poewiki,
    // "Niles, the Interrogator").
    static Conversion? Niles(Player p, byte hired)
    {
        var skills = SkillsFor(p);
        int effect = skills.EffectRow("HeistConversion");
        int row = ClientTables.Table("HeistNPCs")[hired].Int("MonsterVarietiesKey");
        if (effect < 0 || Monsters.Find(row.ToString())?.GrantedEffects?.Contains(effect) != true) return null;
        int duration = skills.EffectStats(effect, 1).FirstOrDefault(s => s.Item1 == Stat.BaseSkillEffectDuration).Item2;
        return duration <= 0 ? null : new(effect, duration / 1000d,
            skills.CastTimeMs(effect) / 1000d, skills.CooldownMs(effect, 1) / 1000d);
    }

    static CombatReady Huck(Player p)
    {
        var skills = SkillsFor(p);
        int effect = skills.EffectRow("HeistHuckGrantBuff");
        int duration = skills.EffectStats(effect, 1).FirstOrDefault(s => s.Item1 == Stat.BaseSkillEffectDuration).Item2;
        // The row names damage, attack, cast and movement speed but has no
        // BuffTemplates values, so the magnitudes are server-side. Estimated
        // from poewiki ("Huck, the Soldier", "The Dutiful Soldier"): 100% damage,
        // 25% attack and cast speed, 15% movement speed.
        return new(effect, BuffWithValues("master_buff_huck", [100, 25, 25, 15]), duration / 1000d,
            skills.CastTimeMs(effect) / 1000d, skills.CooldownMs(effect, 1) / 1000d);
    }

    static async Task SupportCrew(Player player, HeistContractPlan plan, Duty duty, double dt)
    {
        if ((duty.Refresh -= dt) > 0) return;
        duty.Refresh = CrewTick;
        duty.Crew ??= duty.Hired.Select(hired => new Support(hired,
            Equipment(player, stat => HeistCrew.Bonus(player, plan, stat, hired)),
            HeistCrew.Bonus(player, plan, Stat.HeistNpcDisplayHuckCombat, hired) != 0 ? Huck(player) : null,
            Niles(player, hired)))
            .Where(s => s.Aura != null || s.Huck != null || s.Niles != null).ToArray();
        var instance = player.Instance;
        foreach (var support in duty.Crew)
        {
            await SupportRogue(player, CompanionId(player, plan, support.Rogue), support, plan.WingIndex);
            if (player.Closed || player.LeavingArea || instance != player.Instance) return;
        }
    }

    static async Task SupportRogue(Player player, uint id, Support support, int? wing)
    {
        double now = AreaTime(player);
        // Expire Combat-Ready before the body check, so it still ends once Huck is dead or gone.
        if (support.BuffedUntil > 0 && now >= support.BuffedUntil) EndCombatReady(player, support);
        if (!player.Area.Monsters.TryGetValue(id, out var ally) || ally.Dead) return;
        if (support.Aura is { Allies: { } allies }) SyncAllyNpcAura(player, id, ally, allies, now);
        else if (support.Aura is { } aura) SyncAllyNpcPride(player, id, ally, aura.Radius, aura.Min, aura.Max, now);
        if (support.Niles is { } conversion && wing is { } index)
        {
            await ConvertEnemy(player, id, ally, conversion, support, index, now);
            return;
        }

        // Huck plays his warcry (HeistHuckGrantBuff, a MasterGrantBuff action)
        // and the buff lands at the end of its cast time. Keep the cooldown on
        // the actor so a module reload cannot grant a free cast.
        if (support.Huck is not { } ready) return;
        if (support.CastAt > 0)
        {
            if (now < support.CastAt) return;
            support.CastAt = 0;
            GrantCombatReady(player, ally.Walk.Position(now), ready, wing, now);
            BuffAllies(player, ally.Walk.Position(now), ready, support, now);
            return;
        }
        if (now < ally.KitReadyAt.GetValueOrDefault(ready.Effect) || now < ally.BusyUntil || !ally.Aggro
            || player.Minions.Attacks.ContainsKey(id)) return;
        ally.KitReadyAt[ready.Effect] = now + ready.Cooldown;
        support.CastAt = now + ready.Delay;
        ally.BusyUntil = support.CastAt;
        var at = ally.Walk.Position(now);
        ally.Walk.Order(at.X, at.Y, now);
        // A rogue spawned before the skill was granted still gets the buff.
        if (ally.SkillIds.FirstOrDefault(s => s.Effect == ready.Effect).Id is not (> 0 and var skill)) return;
        // Sent as an instant action (0x1ce): as an ordered action (0x1ab, with or without 0x1ac, any sequence or
        // flags) the client keeps the MasterGrantBuff as Huck's current action for good, and he plays no later
        // walk, swing or job, frozen in one pose. The instant action runs without its animation.
        _ = SendWorldRecord(player, id, InstanceProtocol.InstantAction(id, skill, at.X, at.Y),
            $"Heist Huck 0x{id:x} casts Combat-Ready with skill 0x{skill:x}");
    }

    // Niles casts at the nearest enemy that can be converted; at the end of the cast it turns
    // to the crew's side (the Conversion Trap rules: no uniques, no invulnerable or immune monsters).
    static async Task ConvertEnemy(Player player, uint id, SpawnedMonster ally, Conversion conversion, Support support,
        int wing, double now)
    {
        if (support.CastAt > 0)
        {
            if (now < support.CastAt) return;
            support.CastAt = 0;
            uint target = support.ConvertTarget;
            support.ConvertTarget = 0;
            if (!player.Area.Monsters.TryGetValue(target, out var enemy) || !Convertible(enemy)) return;
            player.Instance.ContentState[Converted(wing)] =
                FormattableString.Invariant($"{target} {now + conversion.Duration}");
            Console.WriteLine($"[heist] Niles 0x{id:x} converts 0x{target:x} for {conversion.Duration:0.#} s");
            await MakeMonsterAlly(player, target, conversion.Duration);
            return;
        }
        if (player.Instance.ContentState.ContainsKey(Converted(wing)) || now < ally.KitReadyAt.GetValueOrDefault(conversion.Effect) || now < ally.BusyUntil
            || !ally.Aggro || player.Minions.Attacks.ContainsKey(id)) return;
        var from = ally.Walk.Position(now);
        uint pick = 0;
        var at = from;
        long best = (long)ConversionRange * ConversionRange;
        foreach (var (enemyId, enemy) in player.Area.MonstersNear(from, ConversionRange))
        {
            if (!Convertible(enemy)) continue;
            var pos = enemy.Walk.Position(now);
            long dx = pos.X - from.X, dy = pos.Y - from.Y;
            if (dx * dx + dy * dy > best) continue;
            best = dx * dx + dy * dy;
            (pick, at) = (enemyId, pos);
        }
        if (pick == 0 || ally.SkillIds.FirstOrDefault(s => s.Effect == conversion.Effect).Id is not (> 0 and var skill)) return;
        ally.KitReadyAt[conversion.Effect] = now + conversion.Cooldown;
        support.CastAt = now + conversion.Delay;
        support.ConvertTarget = pick;
        ally.BusyUntil = support.CastAt;
        ally.Walk.Order(from.X, from.Y, now);
        // An instant action, as Huck's warcry (SupportRogue): an ordered action can freeze the rogue's pose.
        await SendWorldRecord(player, id, InstanceProtocol.InstantAction(id, skill, at.X, at.Y),
            $"Heist Niles 0x{id:x} casts Conversion at 0x{pick:x} with skill 0x{skill:x}, cooldown {conversion.Cooldown:0.#} s");
    }

    static bool Convertible(SpawnedMonster m) =>
        m is { Hostile: true, Dead: false, Life: > 0, WorldHidden: false, Asleep: false, Invulnerable: false, ScriptHeld: false }
        && m.Rarity != MonsterRarity.Unique && m.Effects[Stat.CannotBeConvertedOrDominated] == 0;

    // A wing's converted enemy and the area time its conversion ends. In the instance, so it still dies when the
    // player has left the wing or the module was reloaded meanwhile.
    static string Converted(int wing) => $"Heist.converted.{wing}";

    static async Task ConversionTick(Player player, double dt)
    {
        if (player.Closed || player.LeavingArea || player.Paused || !IsMonsterRunner(player)
            || HeistTrip.Current(player) is not { } run) return;
        var instance = player.Instance;
        foreach (var plan in run.Wings)
        {
            string key = Converted(plan.WingIndex);
            if (!instance.ContentState.TryGetValue(key, out var held)) continue;
            // Dies just before the conversion would hand the enemy back to its own side.
            if (held.Split(' ') is [var target, var until] && uint.TryParse(target, out uint id)
                && double.TryParse(until, CultureInfo.InvariantCulture, out double end))
            {
                if (AreaTime(player) < end - CrewTick) continue;
                instance.ContentState.TryRemove(key, out _);
                await KillConverted(player, id);
                if (player.Closed || player.LeavingArea || instance != player.Instance) return;
            }
            else instance.ContentState.TryRemove(key, out _);
        }
    }

    // The converted enemy dies where it stands and counts as a kill by the crew.
    static async Task KillConverted(Player player, uint id)
    {
        var instance = player.Instance;
        SpawnedMonster? body;
        using (ProjectileMutation(player))
        {
            // Whatever side it is on now: Conversion Trap's expiry may have handed it back a moment earlier.
            if (!player.Area.Monsters.TryGetValue(id, out body) || body.Dead || body.Life <= 0) return;
            body.Life = 0;
            body.Dead = true;
            body.ActionGeneration++;
            CleanupDeadMonsterLocked(player.Area, id, body);
        }
        Console.WriteLine($"[heist] Niles' converted 0x{id:x} dies");
        await SendWorldRecord(player, id, InstanceProtocol.LifeUpdate(id, 0), $"0x01b1 Heist converted 0x{id:x} dies");
        if (player.Closed || player.LeavingArea || instance != player.Instance) return;
        await MonsterKilled(player, id, body, byMinion: true, byHit: false);
    }

    // The allied fighters near Huck (the rogues, Huck himself) take the same stats
    // as an area stat buff: their temporary stats, so the ally hit path adds the
    // damage and the monster walk the movement speed. Their attack and cast
    // speed is not applied: an ally's swing time is fixed in its kit.
    static void BuffAllies(Player player, (int X, int Y) at, CombatReady ready, Support support, double now)
    {
        EndCombatReady(player, support);
        var stats = new Dictionary<uint, int>();
        foreach (var (key, value) in ready.Buff.Stats) stats[key] = value;
        foreach (var (id, m) in player.Area.Monsters)
        {
            if (!m.AlliedFighter || m.Dead || m.Hostile) continue;
            var pos = m.Walk.Position(now);
            int dx = pos.X - at.X, dy = pos.Y - at.Y;
            if (dx * dx + dy * dy > AuraCatalog.BaseRadius * AuraCatalog.BaseRadius) continue;
            player.Area.SetStatBuff(new(id), CombatReadyOwner, stats);
            support.Buffed.Add(id);
        }
        support.BuffedUntil = support.Buffed.Count > 0 ? now + ready.Duration : 0;
    }

    static void EndCombatReady(Player player, Support support)
    {
        foreach (uint id in support.Buffed) player.Area.RemoveStatBuff(new(id), CombatReadyOwner);
        support.Buffed.Clear();
        support.BuffedUntil = 0;
    }

    // Radius: the skill's stat set has none (Estimated: the aura base radius).
    static void GrantCombatReady(Player player, (int X, int Y) at, CombatReady ready, int? wing, double now)
    {
        foreach (var peer in player.Frames.Players())
        {
            if (peer.Closed || peer.LeavingArea || peer.PlayerLife == 0
                || wing.HasValue && HeistTrip.WingAt(peer)?.WingIndex != wing) continue;
            var pos = peer.Walk.Position(now);
            int dx = pos.X - at.X, dy = pos.Y - at.Y;
            if (dx * dx + dy * dy <= AuraCatalog.BaseRadius * AuraCatalog.BaseRadius)
                GainTimedBuff(peer, ready.Buff, ready.Duration);
        }
    }
}
