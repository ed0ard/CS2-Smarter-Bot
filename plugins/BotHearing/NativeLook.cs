using System.Numerics;
using System.Runtime.InteropServices;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory;

namespace BotHearing;

internal sealed class NativeLook
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void SetLookAt(nint bot, nint description, in Vector3 target,
        int priority, float duration, byte clearIfClose, float tolerance, byte attack);

    private readonly SetLookAt setLookAt;
    private readonly int lookState;
    private readonly nint label;

    internal NativeLook(HearingData data)
    {
        var entry = NativeAPI.FindSignature(Addresses.ServerPath, data.SetLookAt);
        if (entry == 0)
            throw new InvalidOperationException("CCSBot::SetLookAt signature not found");

        // The state is private. Cross-check the cmp [rdi+state],0 inside SetLookAt
        // with the public schema before ever reading it from a bot.
        if (data.LookStateCheck is < 0 or > 256)
            throw new InvalidDataException("Invalid look-state check");
        nint check = entry + data.LookStateCheck;
        lookState = Schema.GetSchemaOffset("CCSBot", "m_lookAtSpot") - sizeof(int);
        if (lookState <= 0 || Marshal.ReadByte(check) != 0x83 || Marshal.ReadByte(check, 1) != 0xbf
            || Marshal.ReadInt32(check, 2) != lookState || Marshal.ReadByte(check, 6) != 0)
            throw new InvalidOperationException("CCSBot look-state layout changed");

        setLookAt = Marshal.GetDelegateForFunctionPointer<SetLookAt>(entry);

        // CS2 stores this pointer even after the request expires. Share a single
        // process-lifetime string across plugin reloads.
        const string key = "BotHearing.NativeLook.Label";
        if (AppContext.GetData(key) is not nint pointer)
        {
            pointer = Marshal.StringToHGlobalAnsi("BotHearing");
            AppContext.SetData(key, pointer);
        }
        label = pointer;
    }

    private bool Busy(CCSBot bot) => Marshal.ReadInt32(bot.Handle, lookState) != 0;

    internal bool Request(CCSBot bot, Vector3 target, bool close)
    {
        setLookAt(bot.Handle, label, target, priority: close ? 2 : 1, duration: close ? 0.78f : 0.42f,
            clearIfClose: 0, tolerance: 12, attack: 0);
        // The native call can decline a request. Only count accepted requests.
        return Busy(bot) && Vector3.DistanceSquared((Vector3)bot.LookAtSpot, target) < 1;
    }
}
