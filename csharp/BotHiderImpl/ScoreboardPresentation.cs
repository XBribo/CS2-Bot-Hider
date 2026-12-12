using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory;

namespace BotHiderImpl;

// Restore only fields still holding our last write on the same controller.
internal sealed class ScoreboardPresentation(ulong incarnation, uint controller, int userId)
{
    public ulong Incarnation { get; } = incarnation;
    private Field<string> _name, _crosshair;
    private Field<ulong> _steamId;
    private Field<uint> _ping;
    private Field<(string Tag, uint GroupId)> _clan;
    private Field<MedalRank_t>[]? _ranks;
    private bool _ranksPending;

    public bool Matches(CCSPlayerController player)
        => player.EntityHandle.Raw == controller && player.UserId == userId;

    public void Restore(CCSPlayerController player) => Apply(player, default);

    public void Apply(CCSPlayerController player, BridgeClient.SlotSnapshot snapshot)
    {
        bool restore = snapshot.Managed == 0;
        _name.Sync(player, restore, snapshot.PersonaName, static p => p.PlayerName, static (p, name) =>
        {
            p.PlayerName = name;
            Utilities.SetStateChanged(p, "CBasePlayerController", "m_iszPlayerName");
        }, "name");
        _steamId.Sync(player, restore, snapshot.SteamId, static p => p.SteamID, static (p, sid) =>
        {
            Schema.SetSchemaValue(p.Handle, "CBasePlayerController", "m_steamID", sid);
            Utilities.SetStateChanged(p, "CBasePlayerController", "m_steamID");
        }, "SteamID");
        _ping.Sync(player, restore || snapshot.Ping <= 0, (uint)snapshot.Ping, static p => p.Ping, static (p, ping) =>
        {
            p.Ping = ping;
            Utilities.SetStateChanged(p, "CCSPlayerController", "m_iPing");
        }, "ping");
        _crosshair.Sync(player, restore, snapshot.CrosshairCode, static p => p.CrosshairCodes, static (p, code) =>
        {
            p.CrosshairCodes = code;
            Utilities.SetStateChanged(p, "CCSPlayerController", "m_szCrosshairCodes");
        }, "crosshair");
        var clan = snapshot.Clan;
        _clan.Sync(player, restore || clan.GroupId == 0 || clan.Tag.Length == 0, clan,
            static p => (p.Clan ?? string.Empty, Schema.GetRef<uint>(p.Handle, "CCSPlayerController", "m_unClanId32bit")),
            static (p, value) =>
            {
                p.Clan = value.Tag;
                Schema.SetSchemaValue(p.Handle, "CCSPlayerController", "m_unClanId32bit", value.GroupId);
                Utilities.SetStateChanged(p, "CCSPlayerController", "m_szClan");
                Utilities.SetStateChanged(p, "CCSPlayerController", "m_unClanId32bit");
            }, "clan");
        SyncRanks(player, (MedalRank_t)snapshot.ScoreboardFlair, restore);
    }

    private void SyncRanks(CCSPlayerController player, MedalRank_t flair, bool restore)
    {
        if (restore && _ranks == null) return;
        var inventory = player.InventoryServices;
        if (inventory == null) return;
        var ranks = inventory.Rank;
        if (ranks.Length == 0) return;
        _ranks ??= new Field<MedalRank_t>[ranks.Length];
        for (int i = 0; i < Math.Min(ranks.Length, _ranks.Length); ++i)
        {
            if (!_ranks[i].TryChange(restore, ranks[i], flair, out var value)) continue;
            ranks[i] = value;
            _ranksPending = true;
        }
        if (!_ranksPending) return;
        int offset = Schema.GetSchemaOffset("CCSPlayerController_InventoryServices", "m_rank");
        NativeAPI.SchemaNetworkStateChanged(inventory.__m_pChainEntity.Handle, (uint)offset, uint.MaxValue, uint.MaxValue);
        _ranksPending = false;
    }

    private struct Field<T>
    {
        private T _original, _written;
        private bool _active, _pending;

        public bool TryChange(bool restore, T current, T requested, out T value)
        {
            var comparer = EqualityComparer<T>.Default;
            value = restore ? _original : requested;
            if (restore)
            {
                if (!_active || !comparer.Equals(current, _written)) return false;
            }
            else
            {
                if (!_pending && comparer.Equals(current, requested)) return false;
                if (!_active) _original = current;
                _written = requested;
                _active = true;
            }
            return true;
        }

        public void Sync(CCSPlayerController player, bool restore, T requested,
                         Func<CCSPlayerController, T> read, Action<CCSPlayerController, T> write, string field)
        {
            if (restore && !_active) return;
            try
            {
                if (!TryChange(restore, read(player), requested, out var value)) return;
                _pending = true;
                write(player, value);
                _pending = false;
                if (restore) _active = false;
            }
            catch (Exception e)
            {
                Server.PrintToConsole($"[BotHider] {field} write failed: {e.Message}");
            }
        }
    }
}
