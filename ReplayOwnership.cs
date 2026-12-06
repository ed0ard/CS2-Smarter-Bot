using CounterStrikeSharp.API.Core.Capabilities;
using System.Reflection;

namespace BotState;

internal static class ReplayOwnership
{
    // DemoTracer uses a separate controller. A loaded recording may still be
    // associated with a bot after handoff, so ask who currently owns the slot.
    // Resolve once at plugin load, with no DemoTracer assembly reference.
    internal static Func<int, bool>? Resolve()
    {
        var contract = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "DemoTracerApi")
            ?.GetType("DemoTracerApi.IDemoTracerApi");
        var owns = contract?.GetMethod("IsDemoTracerBot", [typeof(int)]);
        if (contract == null || owns?.ReturnType != typeof(bool)) return null;

        var type = typeof(PluginCapability<>).MakeGenericType(contract);
        var capability = Activator.CreateInstance(type, "demotracer:api");
        try
        {
            var provider = type.GetMethod("Get")!.Invoke(capability, null);
            return provider == null ? null : owns.CreateDelegate<Func<int, bool>>(provider);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is KeyNotFoundException)
        {
            // Shared API installed without its provider.
            return null;
        }
    }
}
