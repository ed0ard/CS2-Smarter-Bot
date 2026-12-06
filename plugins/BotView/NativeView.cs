using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;

namespace BotView;

internal sealed class NativeView : IDisposable
{
    private record Entry(string Rva, string Expected);
    private record Data(string ServerSha256, string Build, Dictionary<string, Entry> Entries,
        Dictionary<string, string> Offsets, string AimPunch);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GetPunch(nint pawn, out Vector3 result, byte mode);

    private readonly GetPunch getPunch;
    private readonly int pathActive, fallbackActive;
    private readonly Stack<(nint Function, Func<DynamicHook, HookResult> Handler, bool Post)> hooks = new();

    internal NativeView(string directory, Func<DynamicHook, HookResult> before,
        Func<DynamicHook, HookResult> after, Func<DynamicHook, HookResult> set)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Bot View requires a supported Windows x64 server");
        var data = JsonSerializer.Deserialize<Data>(File.ReadAllBytes(Path.Combine(directory, "bot-native.json")), Settings.Json)!;
        using var process = Process.GetCurrentProcess();
        var server = process.Modules.Cast<ProcessModule>().Single(m =>
            m.FileName.Replace('\\', '/').EndsWith("/csgo/bin/win64/server.dll", StringComparison.OrdinalIgnoreCase));
        using var file = File.OpenRead(server.FileName);
        if (!Convert.ToHexString(SHA256.HashData(file)).Equals(data.ServerSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unsupported server.dll (expected {data.Build})");

        int Offset(string key) => Convert.ToInt32(data.Offsets[key], 16);
        nint Resolve(string key)
        {
            var entry = data.Entries[key];
            int rva = Convert.ToInt32(entry.Rva, 16);
            var expected = Convert.FromHexString(entry.Expected);
            if (rva <= 0 || rva > server.ModuleMemorySize - expected.Length)
                throw new InvalidDataException($"Invalid {key} RVA");
            nint address = server.BaseAddress + rva;
            int skip = Offset(key + "HookBytes");
            // The bundled BotController shares both engine detours with CSS.
            if (skip < 5 || skip >= expected.Length || Marshal.ReadByte(address) != 0xE9)
                throw new InvalidOperationException($"Missing {key} detour");
            for (int i = 5; i < expected.Length; i++)
                if (Marshal.ReadByte(address, i) != (i < skip ? 0x90 : expected[i]))
                    throw new InvalidOperationException($"Unexpected {key} code");
            return address;
        }

        nint look = Resolve("look"), setter = Resolve("setAngles");
        pathActive = Offset("pathActive");
        fallbackActive = Offset("fallbackActive");
        if (pathActive <= 0 || fallbackActive <= 0 || Math.Max(pathActive, fallbackActive) >= Schema.GetSchemaOffset("CCSBot", "m_lookPitch"))
            throw new InvalidDataException("Invalid path offsets");
        nint punch = NativeAPI.FindSignature(Addresses.ServerPath, data.AimPunch);
        if (punch == 0) throw new InvalidOperationException("Missing aim punch function");
        getPunch = Marshal.GetDelegateForFunctionPointer<GetPunch>(punch);
        try
        {
            nint update = Function(look, 1);
            Attach(Function(setter, 2), set, false);
            Attach(update, after, true);
            Attach(update, before, false);
        }
        catch { Dispose(); throw; }
    }

    internal bool Traversing(nint bot) => Marshal.ReadByte(bot, pathActive) != 0 || Marshal.ReadByte(bot, fallbackActive) != 0;

    internal Vector2 Punch(nint pawn)
    {
        getPunch(pawn, out var result, 1);
        return new(result.X, result.Y);
    }

    private static nint Function(nint address, int count)
    {
        // CSS retains the native registration across plugin reloads.
        string key = $"BotView:{address:x}:{count}";
        if (AppContext.GetData(key) is nint existing) return existing;
        nint table = Marshal.AllocHGlobal(nint.Size);
        try
        {
            Marshal.WriteIntPtr(table, address);
            object pointer = typeof(nint).ToValidDataType();
            nint function = NativeAPI.CreateVirtualFunctionFromVTable(table, 0, count,
                (int)DataType.DATA_TYPE_VOID, Enumerable.Repeat(pointer, count).ToArray());
            if (function == 0) throw new InvalidOperationException("Failed to register view function");
            AppContext.SetData(key, function);
            return function;
        }
        finally { Marshal.FreeHGlobal(table); }
    }

    private void Attach(nint function, Func<DynamicHook, HookResult> handler, bool post)
    {
        NativeAPI.HookFunction(function, handler, post);
        hooks.Push((function, handler, post));
    }

    public void Dispose()
    {
        while (hooks.TryPop(out var h)) NativeAPI.UnhookFunction(h.Function, h.Handler, h.Post);
    }
}
