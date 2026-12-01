using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Keen.VRage.Voxels.Components;

namespace SE2Vesper.Game;

/// <summary>
/// Compatibility check against the running game build: forces the JIT over every method of the binding (which
/// resolves every game type and member they use) and looks up the private members read by reflection.
/// </summary>
internal static class SelfCheck
{
    private static readonly Type[] Binding = [typeof(GameApi), typeof(GameDrone), typeof(GameWorld), typeof(Convert), typeof(GameIds)];

    /// <summary>Returns the methods that failed to compile; fills <paramref name="diag"/> with optional members.</summary>
    public static List<string> Run(Dictionary<string, string> diag)
    {
        var broken = new List<string>();
        foreach (var root in Binding)
        {
            foreach (var type in Nested(root))
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                IEnumerable<MethodBase> methods = type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all));
                foreach (var m in methods)
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m.GetMethodBody() is null)
                        continue;
                    try
                    {
                        RuntimeHelpers.PrepareMethod(m.MethodHandle);
                    }
                    catch (Exception e)
                    {
                        broken.Add($"{type.Name}.{m.Name}: {e.GetType().Name}: {e.Message}");
                    }
                }
            }
        }
        diag["ore_state_field"] = AccessTools.Field(typeof(OreDetectorComponent), "_deposits") is null ? "missing (ore signals only)" : "ok";
        diag["self_check"] = broken.Count == 0 ? "ok" : $"{broken.Count} failures";
        return broken;
    }

    private static IEnumerable<Type> Nested(Type t)
    {
        yield return t;
        foreach (var n in t.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            foreach (var x in Nested(n))
            {
                if (!x.ContainsGenericParameters)
                    yield return x;
            }
        }
    }
}
