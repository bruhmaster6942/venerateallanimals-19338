using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace VenerateAllAnimals
{
    [StaticConstructorOnStartup]
    public static class VenerateAllAnimalsMod
    {
        private static readonly List<ThingDef> cachedAllAnimals = new List<ThingDef>();

        static VenerateAllAnimalsMod()
        {
            Harmony harmony = new Harmony("com.bluemesh.venerateallanimals");

            int defPatched = PatchAnimalDefs();

            harmony.PatchAll();
            int harmonyPatched = PatchDynamicMethods(harmony);

            cachedAllAnimals.AddRange(
                DefDatabase<ThingDef>.AllDefsListForReading
                    .Where(d => d.race != null && d.race.Animal)
                    .OrderBy(d => d.label));

            Log.Message(
                $"[Venerate All Animals] {defPatched} animals given wildBiome entries, " +
                $"{harmonyPatched} Harmony patches applied. " +
                $"{cachedAllAnimals.Count} total animals now eligible for ideology precepts.");
        }

        public static List<ThingDef> AllAnimals => cachedAllAnimals;

        /// <summary>
        /// Adds a zero-weight wildBiomes entry to every animal ThingDef that lacks one.
        /// This is the primary mechanism: Ideology filters animals by checking
        /// wildBiomes.NullOrEmpty(), so a zero-weight entry passes the check
        /// without causing the animal to actually spawn in that biome.
        /// </summary>
        private static int PatchAnimalDefs()
        {
            int count = 0;

            BiomeDef fallback = DefDatabase<BiomeDef>.GetNamedSilentFail("TemperateForest");
            if (fallback == null)
            {
                fallback = DefDatabase<BiomeDef>.AllDefsListForReading.FirstOrDefault();
            }
            if (fallback == null)
            {
                Log.Error("[Venerate All Animals] No BiomeDefs found — cannot patch animal defs.");
                return 0;
            }

            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                if (def.race == null || !def.race.Animal)
                    continue;

                if (def.race.wildBiomes == null)
                    def.race.wildBiomes = new List<AnimalBiomeRecord>();

                if (def.race.wildBiomes.Count == 0)
                {
                    def.race.wildBiomes.Add(new AnimalBiomeRecord
                    {
                        biome = fallback,
                        commonality = 0f
                    });
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// Attempts to find and patch additional filter methods at runtime.
        /// RimWorld version differences mean method names aren't guaranteed,
        /// so each attempt fails silently if the target doesn't exist.
        /// </summary>
        private static int PatchDynamicMethods(Harmony harmony)
        {
            int patched = 0;

            string[][] targets = new string[][]
            {
                new[] { "RimWorld.Precept_ThingDef", "AllPossibleThingDefs" },
                new[] { "RimWorld.Precept_ThingDef", "PossibleThingDefs" },
                new[] { "RimWorld.IdeoUtility", "AllVeneratableAnimals" },
                new[] { "RimWorld.IdeoUtility", "AllPossibleAnimals" },
                new[] { "RimWorld.IdeoFoundation_Normal", "GetPossibleAnimals" },
                new[] { "RimWorld.PreceptWorker_Animal", "PossibleAnimals" },
            };

            MethodInfo postfix = AccessTools.Method(
                typeof(Patches_AnimalListExpander), nameof(Patches_AnimalListExpander.ExpandAnimalList));

            if (postfix == null)
            {
                Log.Warning("[Venerate All Animals] Could not find postfix method.");
                return 0;
            }

            foreach (string[] target in targets)
            {
                try
                {
                    Type type = AccessTools.TypeByName(target[0]);
                    if (type == null) continue;

                    MethodInfo method = AccessTools.Method(type, target[1]);
                    if (method == null) continue;

                    if (!typeof(IEnumerable<ThingDef>).IsAssignableFrom(method.ReturnType))
                        continue;

                    harmony.Patch(method, postfix: new HarmonyMethod(postfix));
                    Log.Message($"[Venerate All Animals] Patched {target[0]}.{target[1]}");
                    patched++;
                }
                catch (Exception ex)
                {
                    // Expected for methods that don't exist in this RimWorld version.
                }
            }

            return patched;
        }
    }

    /// <summary>
    /// Postfix that expands any IEnumerable&lt;ThingDef&gt; result to include all animals.
    /// Used as a catch-all for any filter method that returns animal lists.
    /// </summary>
    public static class Patches_AnimalListExpander
    {
        public static void ExpandAnimalList(ref IEnumerable<ThingDef> __result)
        {
            if (__result == null) return;

            HashSet<ThingDef> combined = new HashSet<ThingDef>(__result);

            foreach (ThingDef def in VenerateAllAnimalsMod.AllAnimals)
            {
                combined.Add(def);
            }

            __result = combined;
        }
    }

    /// <summary>
    /// Attribute-based Harmony patch: if Precept_ThingDef has a method called
    /// CanUseThingDef (a common validation gate), patch it to accept all animals.
    /// The Prepare() method returns false if the target doesn't exist, so this
    /// patch is silently skipped on versions that use a different name.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_CanUseThingDef
    {
        static bool Prepare()
        {
            return TargetMethod() != null;
        }

        static MethodBase TargetMethod()
        {
            Type type = AccessTools.TypeByName("RimWorld.Precept_ThingDef");
            if (type == null) return null;

            foreach (string name in new[] { "CanUseThingDef", "IsValidThingDef", "ThingDefAllowed" })
            {
                MethodInfo m = AccessTools.Method(type, name, new Type[] { typeof(ThingDef) });
                if (m != null && m.ReturnType == typeof(bool))
                    return m;
            }

            return null;
        }

        static void Postfix(ref bool __result, ThingDef __0)
        {
            if (!__result && __0 != null && __0.race != null && __0.race.Animal)
            {
                __result = true;
            }
        }
    }

    /// <summary>
    /// Attribute-based Harmony patch: targets PreceptComp_UniversalAnimalType or
    /// similar components that may restrict which animals qualify for veneration
    /// beyond the wildBiome check.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_AnimalPreceptComp
    {
        static bool Prepare()
        {
            return TargetMethod() != null;
        }

        static MethodBase TargetMethod()
        {
            string[] typeNames = new[]
            {
                "RimWorld.PreceptComp_UniversalAnimalType",
                "RimWorld.PreceptComp_Animal",
                "RimWorld.PreceptComp_AnimalThingDef",
            };

            string[] methodNames = new[] { "Allowed", "IsAllowed", "CanUse", "Matches" };

            foreach (string typeName in typeNames)
            {
                Type type = AccessTools.TypeByName(typeName);
                if (type == null) continue;

                foreach (string methodName in methodNames)
                {
                    MethodInfo m = AccessTools.Method(type, methodName, new Type[] { typeof(ThingDef) });
                    if (m != null && m.ReturnType == typeof(bool))
                        return m;
                }
            }

            return null;
        }

        static void Postfix(ref bool __result, ThingDef __0)
        {
            if (!__result && __0 != null && __0.race != null && __0.race.Animal)
            {
                __result = true;
            }
        }
    }
}
