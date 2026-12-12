using BotHiderApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using HarmonyLib;

namespace BotHiderImpl;

public partial class BotHiderImplPlugin : BasePlugin
{
    public override string ModuleName => "BotHiderImpl";
    public override string ModuleVersion => PluginBuildInfo.DisplayVersion;
    public override string ModuleAuthor => "XBribo";
    public override string ModuleDescription =>
        "BotHider CSS Plugin";

    public static PluginCapability<IBotHiderApi> Capability { get; } =
        new("bothider:api");

    private delegate void IsBotPostfix(object __instance, ref bool __result);
    private const string ModuleInterface = "BotHider_ModuleHandle001";

    private BridgeClient? _client;
    private readonly ScoreboardPresentation?[] _presentations = new ScoreboardPresentation?[64];
    private Harmony? _harmony;
    private int _presentationGeneration;
    private double _nextPresentationUpdate;

    public override void Load(bool hotReload)
    {
        const string unavailable = ModuleInterface + " unavailable; check the Metamod package.";
        if (TryStart(hotReload)) return;
        if (hotReload) throw new InvalidOperationException(unavailable);

        string? failure = null;
        Listeners.OnMetamodAllPluginsLoaded retry = () =>
        {
            if (_client != null || failure != null) return;
            try
            {
                if (!TryStart(false)) failure = unavailable;
            }
            catch (Exception ex) { failure = ex.Message; }
        };
        RegisterListener(retry);
        Server.NextWorldUpdate(() =>
        {
            if (!Listeners.ContainsKey(retry)) return; // Unloaded before the callback.
            RemoveListener(retry);
            retry(); // Also handles manual loads after the Metamod event.
            if (failure != null) TerminateSelf(failure);
        });
    }

    private bool TryStart(bool hotReload)
    {
        if (Utilities.MetaFactory(ModuleInterface) is not { } module) return false;
        Server.PrintToConsole($"[BotHider] {ModuleVersion}");
        LoadCommandPermissions();
        // Bind scoreboard updates.
        _client = new BridgeClient(module,
            Path.Combine(Server.GameDirectory, "csgo", "addons", "avatars"),
            QueueVisibleWrite);
        try
        {
            BotHiderProvider.Attach(_client, supplier => Capabilities.RegisterPluginCapability(Capability, supplier),
                static player => ((CCSPlayerController)player).Slot);
            _harmony = new Harmony("net.linyz.bothider.isbot");
            _harmony.Patch(AccessTools.PropertyGetter(typeof(CCSPlayerController), nameof(CCSPlayerController.IsBot)),
                postfix: new HarmonyMethod(((IsBotPostfix)BotHiderProvider.ApplyIsBot).Method));

            RegisterListener<Listeners.OnMapStart>(OnMapStart);
            RegisterListener<Listeners.OnMapEnd>(OnMapEnd);
            RegisterListener<Listeners.OnClientDisconnect>(OnClientDisconnect);
            RegisterListener<Listeners.OnTick>(OnTick);
            ApplyManagedSlots();
            // Register events after initialization succeeds.
            RegisterEventHandler<EventRoundStart>(OnRoundStart);
            RegisterEventHandler<EventPlayerConnectFull>(OnPlayerConnectFull);
            RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
            RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
            return true;
        }
        catch
        {
            Unload(hotReload);
            throw;
        }
    }

    public override void Unload(bool hotReload)
    {
        try
        {
            ResetAppliedState();
            _harmony?.UnpatchAll(_harmony.Id);
        }
        finally
        {
            _harmony = null;
            BotHiderProvider.Detach(_client);
            _client?.Dispose();
            _client = null;
        }
    }

    // Reset presentation on map start.
    private void OnMapStart(string mapName)
    {
        ResetAppliedState();
        ApplyManagedSlots();
    }

    // Clear presentation on map end.
    private void OnMapEnd()
    {
        ResetAppliedState();
    }

    // Clear the disconnected slot's presentation.
    private void OnClientDisconnect(int slot)
    {
        ResetAppliedSlot(slot);
    }

    private void OnTick()
    {
        _client?.FinishAvatarReads(Server.PrintToConsole);
        if (Server.TickedTime >= _nextPresentationUpdate) ApplyManagedSlots();
    }

    // Reapply bot presentation at round start.
    public HookResult OnRoundStart(EventRoundStart @event, GameEventInfo info)
    {
        ApplyManagedSlots();
        return HookResult.Continue;
    }

    // Apply presentation on full connect.
    public HookResult OnPlayerConnectFull(EventPlayerConnectFull @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player != null && player.IsValid) ApplyManagedSlot(player.Slot);
        return HookResult.Continue;
    }

    // Restores presentation after spawn.
    public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player != null && player.IsValid) ApplyManagedSlot(player.Slot);
        return HookResult.Continue;
    }

    // Reapply presentation after death.
    public HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo info)
    {
        var player = @event.Userid;
        if (player != null && player.IsValid) ApplyManagedSlot(player.Slot);
        return HookResult.Continue;
    }

    private void QueueVisibleWrite(int slot, ulong incarnation)
    {
        int generation = _presentationGeneration;
        Server.NextFrame(() =>
        {
            if (_presentationGeneration == generation) ApplyManagedSlot(slot, incarnation);
        });
    }

    private void ResetAppliedState()
    {
        ++_presentationGeneration;
        for (int slot = 0; slot < _presentations.Length; slot++)
            ResetAppliedSlot(slot);
    }

    private void ResetAppliedSlot(int slot)
    {
        if ((uint)slot >= _presentations.Length || _presentations[slot] is not { } state) return;
        _presentations[slot] = null;
        try
        {
            if (_client != null && _client.ReadSlot(slot, out var snapshot) &&
                snapshot.Managed != 0 && snapshot.Incarnation != state.Incarnation) return;
            var player = Utilities.GetPlayerFromSlot(slot);
            if (player is { IsValid: true } && state.Matches(player)) state.Restore(player);
        }
        catch (Exception e)
        {
            Server.PrintToConsole($"[BotHider] presentation reset failed slot={slot}: {e.Message}");
        }
    }

    private void ApplyManagedSlots()
    {
        if (_client == null) return;
        _nextPresentationUpdate = Server.TickedTime + 2.0;
        for (int slot = 0; slot < _presentations.Length; slot++)
            ApplyManagedSlot(slot);
    }

    private void ApplyManagedSlot(int slot, ulong expected = 0)
    {
        if (_client == null || (uint)slot >= _presentations.Length) return;
        try
        {
            if (!_client.ReadSlot(slot, out var snapshot)) return;
            if (expected != 0 && snapshot.Incarnation != expected) return;
            if (snapshot.Managed == 0)
            {
                ResetAppliedSlot(slot);
                return;
            }

            var player = Utilities.GetPlayerFromSlot(slot);
            if (player is not { IsValid: true } || player.UserId is not int userId) return;
            var state = _presentations[slot];
            if (state == null || state.Incarnation != snapshot.Incarnation || !state.Matches(player))
                _presentations[slot] = state = new ScoreboardPresentation(snapshot.Incarnation, player.EntityHandle.Raw, userId);
            state.Apply(player, snapshot);
        }
        catch (Exception e)
        {
            Server.PrintToConsole($"[BotHider] presentation update failed slot={slot}: {e.Message}");
        }
    }
}
