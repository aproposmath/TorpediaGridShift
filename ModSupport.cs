using System.Reflection;
using HarmonyLib;
using TorpediaML;

// Lets this assembly use the game's non-public members, which the publicized reference exposes at compile time.
// Declared here because Krafs.Publicizer writes an empty name on incremental builds.
[assembly: System.Runtime.CompilerServices.IgnoresAccessChecksTo("Torpedia")]

namespace GridShift;

static class Patches
{
    // Each [HarmonyPatch] class on its own, so one broken by a game update does not stop the others
    public static int Apply(ModContext context, Assembly assembly)
    {
        int failed = 0;
        foreach (Type type in AccessTools.GetTypesFromAssembly(assembly))
        {
            if (!type.GetCustomAttributes<HarmonyPatch>().Any())
                continue;
            try
            {
                context.Harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception e)
            {
                failed++;
                context.LogError($"patch {type.FullName} failed: {e}");
            }
        }
        context.Log($"version {assembly.GetName().Version?.ToString(3)}: {context.Harmony.GetPatchedMethods().Count()} patched method(s), {failed} failed patch class(es)");
        return failed;
    }
}
