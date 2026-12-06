using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;

namespace BotHearing;

internal sealed record HearingData(string ServerSha256, string AudibleEvent, string SetLookAt,
    int LookStateCheck, int TreeOffset, int AreaOffset, float LookHeight)
{
    internal static HearingData Load(string directory)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Bot Hearing requires Windows x64");
        var data = JsonSerializer.Deserialize<HearingData>(File.ReadAllBytes(Path.Combine(directory, "gamedata.json")))
            ?? throw new InvalidDataException("Empty Bot Hearing gamedata");
        using var process = Process.GetCurrentProcess();
        var server = process.Modules.Cast<ProcessModule>().Single(m =>
            m.FileName.Replace('\\', '/').EndsWith("/csgo/bin/win64/server.dll", StringComparison.OrdinalIgnoreCase));
        using var file = File.OpenRead(server.FileName);
        if (!Convert.ToHexString(SHA256.HashData(file)).Equals(data.ServerSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unsupported server.dll");

        int source = Schema.GetSchemaOffset("CCSBot", "m_noiseSource");
        if (data.TreeOffset <= 0 || data.TreeOffset >= source || data.AreaOffset != source + nint.Size
            || data.AreaOffset >= Schema.GetSchemaOffset("CCSBot", "m_noiseBendTimer")
            || !float.IsFinite(data.LookHeight))
            throw new InvalidDataException("Invalid CCSBot noise layout");
        return data;
    }
}

// Observe the legacy FSM's accepted memory before Update/InvestigateNoise can
// clear it. Never suppress the native event, mutate its memory or invoke it twice.
internal sealed class NativeBotHearing : IDisposable
{
    private readonly MemoryFunctionVoid<nint, nint, nint, float, int, byte, byte, nint> audible;
    private readonly HearingData data;
    private readonly Action<CCSPlayerPawn, CCSBot, uint, Vector3> accept;
    private readonly Action<Exception> fault;
    private readonly int thread = Environment.CurrentManagedThreadId;
    private bool hooked, failed;
    internal long TreeEventsSkipped { get; private set; }
    internal int HeardShots;
    internal float LookHeight => data.LookHeight;
    internal bool UsesTree(CCSBot bot) => Marshal.ReadIntPtr(bot.Handle, data.TreeOffset) != 0;

    internal NativeBotHearing(HearingData data, Action<CCSPlayerPawn, CCSBot, uint, Vector3> accept, Action<Exception> fault)
    {
        this.accept = accept;
        this.fault = fault;
        this.data = data;
        audible = new(data.AudibleEvent);
        if (audible.Handle == 0) throw new InvalidOperationException("Native hearing binding failed");
        audible.Hook(OnAudible, HookMode.Post); hooked = true;
    }

    private HookResult OnAudible(DynamicHook hook)
    {
        if (!hooked || failed || Environment.CurrentManagedThreadId != thread) return HookResult.Continue;
        try
        {
            nint address = hook.GetParam<nint>(0), source = hook.GetParam<nint>(2), ev = hook.GetParam<nint>(1);
            if (address == 0 || ev == 0 || source == 0) return HookResult.Continue;
            if (Marshal.ReadIntPtr(address, data.TreeOffset) != 0) { TreeEventsSkipped++; return HookResult.Continue; }
            // Only the listener's accepted, nav-projected noise is a cue.
            var bot = new CCSBot(address);
            if (bot.NoiseTimestamp != Server.CurrentTime || bot.NoiseSource?.Handle != source
                || Marshal.ReadIntPtr(address, data.AreaOffset) == 0)
                return HookResult.Continue;
            if (bot.Player is not { IsValid: true, LifeState: 0, Health: > 0, TeamNum: 2 or 3 } ear
                || ear.Bot?.Handle != address) return HookResult.Continue;
            if (new GameEvent(ev).EventName != "weapon_fire") return HookResult.Continue;
            var player = new EventWeaponFire(ev).Userid;
            if (player is not { IsValid: true, TeamNum: 2 or 3 } || player.TeamNum == ear.TeamNum
                || player.PlayerPawn.Value is not { IsValid: true } other || other.Handle != source)
                return HookResult.Continue;
            HeardShots++;
            Vector3 position = (Vector3)bot.NoisePosition;
            position.Z += data.LookHeight;
            if (float.IsFinite(position.LengthSquared()))
                accept(ear, bot, other.EntityHandle.Raw, position);
        }
        catch (Exception ex) { failed = true; fault(ex); }
        return HookResult.Continue;
    }

    public void Dispose()
    {
        if (!hooked) return;
        audible.Unhook(OnAudible, HookMode.Post);
        hooked = false;
    }
}
