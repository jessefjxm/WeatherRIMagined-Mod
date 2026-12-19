using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace WrSmoothCompat
{
    /// <summary>
    /// Core compatibility fix (default on, Release included):
    ///
    /// Weather Reimagined stores frozen water as temporary terrain WR_Ice / WR_IceDeep. The terrain layer
    /// (vanilla or SmoothTerrain) draws each temporary terrain cell as a 1-cell square; SmoothTerrain cannot
    /// smooth ice<->water because water is not in its smoothable set. WR's own LivingWeather.Eisdecke overlay
    /// already draws the intended smooth ice, but it is covered by those terrain quads.
    ///
    /// This runtime installs a Harmony prefix on Verse.SectionLayer_Terrain.Regenerate at mod construction
    /// (priority 950, before RimExodusWaves 900 and SmoothTerrain 800). While the fix is active it temporarily
    /// nulls tempGrid entries whose TerrainDef is WR_Ice or WR_IceDeep inside the section CellRect expanded by
    /// 6 cells (covers SmoothTerrain.ReadCells +/-6 and vanilla fan neighbours), so the terrain layer draws the
    /// base water/land and Eisdecke's smooth ice remains visible. Postfix/Finalizer restore tempGrid immediately
    /// and idempotently. Only the render pass sees the hidden temporary terrain: persistent tempGrid data,
    /// saves, movement, temperature and tick logic are untouched.
    ///
    /// Activation requires:
    ///   - WrSmoothCompatSettings.hideIceFromTerrain (default true) and no %TEMP%\rex-wr-smooth-hide-off gate;
    ///   - WR_Ice and WR_IceDeep TerrainDefs resolvable;
    ///   - LivingWeather.Eisdecke type present and its static An field is true.
    /// Otherwise the prefix does nothing (fail-open back to the original squares).
    ///
    /// SmoothTerrain is optional: when active and ShaderTerrain exists, redraws call
    /// ShaderTerrain.RedrawLoadedMaps(); otherwise maps are marked dirty with WholeMapChanged(Terrain|Snow).
    /// </summary>
    internal static class IceHideRuntime
    {
        internal const string HideOffGateName = "rex-wr-smooth-hide-off";
        private const string SmoothPackageId = "chaoticenrico.smoothterrain";
        private const int PriorityBeforeSmoothTerrain = 950;
        private const int ExpandCells = 6;
        private const int GateCheckFrames = 10;
        private const int RefRetryFrames = 120;
        private const int WarnPatchFailedId = 8341810;
        private const int WarnPrefixFailedId = 8341811;

        private static Harmony harmony;
        private static bool hidePatchInstalled;
        private static string hidePatchError = "";
        private static bool initialRedrawDone;
        private static bool lastEffectiveHide;
        private static bool hasLastEffectiveHide;

        // diagnostics / counters (cheap; useful for DevProbes)
        internal static int TerrainRegenCalls;
        internal static long HideCalls;
        internal static long HideCells;
        internal static int Redraws;
        internal static string LastRedraw = "";
        internal static string HideError = "";
        internal static bool HidePatchInstalled => hidePatchInstalled;
        internal static string HidePatchError => hidePatchError;
        internal static bool InitialRedrawDone => initialRedrawDone;
        internal static bool LastEffectiveHide => lastEffectiveHide;
        internal static bool HideOffGate => hideOffGate;

        private static bool gateInit;
        private static int lastGateFrame = -99999;
        private static bool hideOffGate;

        private static TerrainDef wrIce;
        private static TerrainDef wrIceDeep;
        private static Type eisType;
        private static FieldInfo fEisAn;
        private static bool refsTried;
        private static int lastRefTryFrame = -99999;
        private static bool refsReady;
        private static Type shaderTerrainType;
        private static bool smoothActiveCached;
        private static int smoothCheckedFrame = -99999;

        private static AccessTools.FieldRef<SectionLayer, Section> sectionRef;
        private static AccessTools.FieldRef<TerrainGrid, TerrainDef[]> tempGridRef;

        private static bool loggedPrefixError;
        private static bool loggedHideApplied;

        private struct HideChange
        {
            public int Index;
            public TerrainDef Def;
        }

        private sealed class HideState
        {
            public TerrainDef[] Temp;
            public List<HideChange> Changes;
            public bool Restored;
        }

        internal static void Initialize(Harmony instance)
        {
            harmony = instance;
            try { sectionRef = AccessTools.FieldRefAccess<SectionLayer, Section>("section"); } catch { }
            try { tempGridRef = AccessTools.FieldRefAccess<TerrainGrid, TerrainDef[]>("tempGrid"); } catch { }
            EnsureHidePatch();
        }

        internal static void EnsureHidePatch()
        {
            if (hidePatchInstalled) return;
            try
            {
                if (harmony == null) { hidePatchError = "no-harmony"; return; }
                var regen = AccessTools.Method(typeof(SectionLayer_Terrain), "Regenerate", Type.EmptyTypes);
                if (regen == null) { hidePatchError = "Regenerate-not-found"; return; }
                harmony.Patch(regen,
                    prefix: new HarmonyMethod(typeof(IceHideRuntime), nameof(IceHidePrefix))
                    {
                        priority = PriorityBeforeSmoothTerrain
                    },
                    postfix: new HarmonyMethod(typeof(IceHideRuntime), nameof(TerrainRegenPostfix)),
                    finalizer: new HarmonyMethod(typeof(IceHideRuntime), nameof(TerrainRegenFinalizer)));
                hidePatchInstalled = true;
                hidePatchError = "";
            }
            catch (Exception error)
            {
                var inner = Unwrap(error);
                hidePatchError = inner.GetType().Name + ":" + SafeMessage(inner);
                Log.WarningOnce("[WrSmoothCompat] hide patch install failed: " + inner, WarnPatchFailedId);
            }
        }

        private static void RefreshGate(int frame, bool force = false)
        {
            if (!force && gateInit && frame - lastGateFrame < GateCheckFrames) return;
            gateInit = true;
            lastGateFrame = frame;
            try
            {
                hideOffGate = File.Exists(Path.Combine(Path.GetTempPath(), HideOffGateName));
            }
            catch
            {
                hideOffGate = false;
            }
        }

        private static void ResolveRefs()
        {
            if (refsReady) return;
            var frame = Time.frameCount;
            if (refsTried && frame - lastRefTryFrame < RefRetryFrames) return;
            refsTried = true;
            lastRefTryFrame = frame;
            try
            {
                if (wrIce == null) wrIce = DefDatabase<TerrainDef>.GetNamedSilentFail("WR_Ice");
                if (wrIceDeep == null) wrIceDeep = DefDatabase<TerrainDef>.GetNamedSilentFail("WR_IceDeep");
            }
            catch { }
            try
            {
                if (eisType == null) eisType = FindType("LivingWeather.Eisdecke");
                if (eisType != null && fEisAn == null)
                    fEisAn = eisType.GetField("An", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch { }
            if (shaderTerrainType == null)
                shaderTerrainType = FindType("ChaoticEnrico.SmoothTerrain.ShaderTerrain");
            if (wrIce != null && wrIceDeep != null && eisType != null && fEisAn != null) refsReady = true;
        }

        private static bool WrEisdeckeReady()
        {
            ResolveRefs();
            if (wrIce == null || wrIceDeep == null) return false;
            if (eisType == null || fEisAn == null) return false;
#if WRSMOOTH_DEV_PROBES
            // Dev-only isolation: with rex-wr-smooth-an-off the probe sets Eisdecke.An=false to suppress
            // the WR ice sheet; keep the terrain hide active so remaining squares can only come from
            // another layer (otherwise turning An off would also turn the hide off and show the WR_Ice
            // terrain squares again, confounding the A/B).
            if (WrSmoothProbe.AnOffGateActive) return true;
#endif
            try
            {
                return (bool)fEisAn.GetValue(null);
            }
            catch
            {
                return false;
            }
        }

        internal static bool EffectiveHideActive
        {
            get
            {
                RefreshGate(Time.frameCount);
                if (hideOffGate) return false;
                var settings = WrSmoothCompatMod.Settings;
                if (settings == null || !settings.hideIceFromTerrain) return false;
                return WrEisdeckeReady();
            }
        }

        internal static bool WrRefsReady => wrIce != null && wrIceDeep != null && eisType != null && fEisAn != null;

        internal static string WrRefsSummary()
        {
            ResolveRefs();
            var an = "0";
            if (fEisAn != null)
            {
                try { an = (bool)fEisAn.GetValue(null) ? "1" : "0"; }
                catch { an = "err"; }
            }
            return "wrIce=" + (wrIce != null ? wrIce.defName : "missing")
                + " wrIceDeep=" + (wrIceDeep != null ? wrIceDeep.defName : "missing")
                + " eisType=" + (eisType != null ? "found" : "missing")
                + " eisAnField=" + (fEisAn != null ? "found" : "missing")
                + " eisAn=" + an;
        }

        internal static bool IsSmoothTerrainActive()
        {
            var frame = Time.frameCount;
            if (frame - smoothCheckedFrame < 30) return smoothActiveCached;
            smoothCheckedFrame = frame;
            var active = false;
            try
            {
                if (ModsConfig.IsActive(SmoothPackageId)) active = true;
                else
                {
                    foreach (var pack in LoadedModManager.RunningModsListForReading)
                    {
                        if (pack != null && string.Equals(pack.PackageId, SmoothPackageId, StringComparison.OrdinalIgnoreCase))
                        {
                            active = true;
                            break;
                        }
                    }
                }
            }
            catch { }
            smoothActiveCached = active;
            return active;
        }

        internal static void Tick()
        {
            try
            {
                EnsureHidePatch();
                var frame = Time.frameCount;
                RefreshGate(frame);
                var active = EffectiveHideActive;
                if (!initialRedrawDone)
                {
                    initialRedrawDone = true;
                    lastEffectiveHide = active;
                    hasLastEffectiveHide = true;
                    // One fallback redraw at first Game.UpdatePlay: sections generated before the early
                    // prefix was relevant (or before defs/types were resolvable) are rebuilt under the
                    // current hide state. The hide prefix itself is installed in the Mod constructor.
                    RedrawAllMaps("initial");
                    return;
                }
                if (!hasLastEffectiveHide || lastEffectiveHide != active)
                {
                    hasLastEffectiveHide = true;
                    lastEffectiveHide = active;
                    RedrawAllMaps(active ? "on" : "off");
                }
            }
            catch (Exception error)
            {
                HideError = Unwrap(error).GetType().Name + ":" + SafeMessage(Unwrap(error));
            }
        }

        private static void IceHidePrefix(SectionLayer_Terrain __instance, out object __state)
        {
            __state = null;
            try
            {
                if (!EffectiveHideActive) return;
                if (__instance == null || sectionRef == null || tempGridRef == null) return;
                var section = sectionRef(__instance);
                if (section == null) return;
                var map = section.map;
                if (map == null || map.Disposed || map.terrainGrid == null) return;
                var temp = tempGridRef(map.terrainGrid);
                if (temp == null) return;
                var rect = section.CellRect.ExpandedBy(ExpandCells).ClipInsideMap(map);
                var indices = map.cellIndices;
                List<HideChange> changes = null;
                for (var z = rect.minZ; z <= rect.maxZ; z++)
                {
                    for (var x = rect.minX; x <= rect.maxX; x++)
                    {
                        var idx = indices.CellToIndex(x, z);
                        if ((uint)idx >= (uint)temp.Length) continue;
                        var def = temp[idx];
                        if (def == null) continue;
                        if (!ReferenceEquals(def, wrIce) && !ReferenceEquals(def, wrIceDeep)) continue;
                        if (changes == null) changes = new List<HideChange>(16);
                        changes.Add(new HideChange { Index = idx, Def = def });
                        temp[idx] = null;
                    }
                }
                if (changes != null)
                {
                    __state = new HideState { Temp = temp, Changes = changes };
                    HideCalls++;
                    HideCells += changes.Count;
                    if (!loggedHideApplied)
                    {
                        loggedHideApplied = true;
                        Log.Message("[WrSmoothCompat] hiding WR temporary ice terrain during terrain Regenerate (render-only; tempGrid restored immediately; Eisdecke draws the ice).");
                    }
                }
            }
            catch (Exception error)
            {
                var inner = Unwrap(error);
                HideError = inner.GetType().Name + ":" + SafeMessage(inner);
                var state = __state as HideState;
                if (state != null)
                {
                    RestoreHide(state);
                    __state = null;
                }
                if (!loggedPrefixError)
                {
                    loggedPrefixError = true;
                    Log.WarningOnce("[WrSmoothCompat] hide-ice prefix failed (restored, continuing original): " + inner, WarnPrefixFailedId);
                }
            }
        }

        private static void RestoreHide(object stateObj)
        {
            var state = stateObj as HideState;
            if (state == null || state.Restored) return;
            state.Restored = true;
            try
            {
                if (state.Temp == null || state.Changes == null) return;
                for (var i = 0; i < state.Changes.Count; i++)
                {
                    var change = state.Changes[i];
                    if ((uint)change.Index < (uint)state.Temp.Length) state.Temp[change.Index] = change.Def;
                }
            }
            catch { }
        }

        private static void TerrainRegenPostfix(object __state)
        {
            TerrainRegenCalls++;
            RestoreHide(__state);
        }

        private static Exception TerrainRegenFinalizer(Exception __exception, object __state)
        {
            RestoreHide(__state);
            return __exception;
        }

        internal static void RedrawAllMaps(string reason)
        {
            Redraws++;
            try
            {
                if (IsSmoothTerrainActive() && shaderTerrainType != null)
                {
                    var redraw = shaderTerrainType.GetMethod("RedrawLoadedMaps",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (redraw != null)
                    {
                        try
                        {
                            redraw.Invoke(null, null);
                            LastRedraw = reason + ":redrawLoadedMaps(maps=" + MapCount() + ")";
                            return;
                        }
                        catch (Exception error)
                        {
                            LastRedraw = reason + ":redrawLoadedMaps-failed:" + Unwrap(error).GetType().Name;
                        }
                    }
                }
                var maps = 0;
                if (Current.Game != null && Find.Maps != null)
                {
                    for (var i = 0; i < Find.Maps.Count; i++)
                    {
                        var map = Find.Maps[i];
                        if (map == null || map.Disposed || map.mapDrawer == null) continue;
                        map.mapDrawer.WholeMapChanged((ulong)MapMeshFlagDefOf.Terrain | (ulong)MapMeshFlagDefOf.Snow);
                        maps++;
                    }
                }
                LastRedraw = reason + ":wholeMapChanged(maps=" + maps + ")";
                if (reason == "initial")
                {
                    // keep any earlier failure text visible only in LastRedraw
                }
            }
            catch (Exception error)
            {
                LastRedraw = reason + ":failed:" + Unwrap(error).GetType().Name;
            }
        }

        private static int MapCount()
        {
            try { if (Current.Game != null && Find.Maps != null) return Find.Maps.Count; } catch { }
            return 0;
        }

        internal static Type FindType(string fullName)
        {
            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (var i = 0; i < assemblies.Length; i++)
                {
                    try
                    {
                        var type = assemblies[i].GetType(fullName, false);
                        if (type != null) return type;
                    }
                    catch { }
                }
            }
            catch { }
            try { return AccessTools.TypeByName(fullName); }
            catch { return null; }
        }

        internal static Exception Unwrap(Exception error)
        {
            var current = error;
            while (current is TargetInvocationException && current.InnerException != null) current = current.InnerException;
            while (current is TypeInitializationException && current.InnerException != null) current = current.InnerException;
            return current ?? error;
        }

        internal static string SafeMessage(Exception error)
        {
            try { return (error.Message ?? "").Replace('\n', ' ').Replace('\r', ' '); }
            catch { return ""; }
        }
    }
}
