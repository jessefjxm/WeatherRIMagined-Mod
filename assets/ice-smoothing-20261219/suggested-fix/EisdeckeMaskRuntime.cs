using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace WrSmoothCompat
{
    /// <summary>
    /// Optional (default on) smoothing of Weather Reimagined's Eisdecke mask.
    ///
    /// WR's Eisdecke draws the ice sheet with one map quad and the WR_Ice shader, using a 300x300
    /// (1 texel per cell) binary mask. With that resolution the visible ice edge can still look like
    /// 1-cell squares. This runtime patches Eisdecke.Bauen (which rebuilds the mask from tempGrid) and
    /// replaces the per-map 300x300 mask with a 4x (1200x1200) bilinearly filtered mask whose R/G/B
    /// channels are a blurred, two-octave-noise-warped version of the original mask. WR's own material,
    /// mesh and shader still draw the ice; only the mask texture contents/resolution change.
    ///
    /// Per-map state: the patch runs inside Eisdecke.Bauen while RimExodusWaves' WrIceSnowCompat (if
    /// present) has the map's state active, so replacing the static `maske` field writes the current
    /// map's state. The patch does not depend on RimExodusWaves; without it the same field replacement
    /// works for WR's single-map rendering. Old masks are destroyed deferred (UnityEngine.Object.Destroy);
    /// a per-map content-hash cache avoids regenerating masks when the ice layout did not change.
    ///
    /// Settings: WrSmoothCompatSettings.smoothEisdeckeMask (default true). Production A/B gate:
    /// %TEMP%\rex-wr-smooth-mask-off. Disabling (setting or gate) calls WR Eisdecke.Geaendert() so every
    /// map state rebuilds its original 300x300 mask; re-enabling does the same to rebuild the 4x mask.
    /// </summary>
    internal static class EisdeckeMaskRuntime
    {
        internal const string MaskOffGateName = "rex-wr-smooth-mask-off";
        private const int Scale = 4;
        private const int GateCheckFrames = 10;
        private const int RefRetryFrames = 120;
        private const int WarnPatchFailedId = 8341830;
        private const int WarnBuildFailedId = 8341831;

        private static Harmony harmony;
        private static Type eisType;
        private static MethodInfo bauenMethod;
        private static MethodInfo zeichnenMethod;
        private static MethodInfo geaendertMethod;
        private static bool geaendertPatched;
        private static FieldInfo fMaske;
        private static FieldInfo fPixel;
        private static FieldInfo fVeraltet;
        private static FieldInfo fMaterial;
        private static FieldInfo fAn;
        private static readonly int MaskeId = Shader.PropertyToID("_WR_EisMaske");
        private const string OverlayShaderDefName = "WrSmoothIce";
        private static UnityEngine.Shader overlayUnityShader;
        private static Material overlayMaterial;
        private static Mesh overlayMesh;
        private static Texture2D overlayMainTexture;
        private static Texture2D overlayMask;
        private static int overlayMaskMapId = -1;
        private static int overlayMaskHash;
        private static bool overlayDirty = true;
        private static int overlayShaderTryFrame = -99999;
        private static bool overlayShaderLoggedMissing;
        private static string overlayError = "";
        private static long overlayDraws;
        private static bool overlayActive;
        private static Material hostMaterial;
        private static Texture2D hostMask;
        private static long hostBindCount;
        private static string hostMatTexInfo = "?";
        private static string hostGlobTexInfo = "?";
#if WRSMOOTH_DEV_PROBES
        private static int lastBoundDumpFrame = -99999;
#endif
        private static bool patchTried;
        private static int lastRefTryFrame = -99999;
        private static bool patched;
        private static bool zeichnenPatched;
        private static string patchError = "";
#if WRSMOOTH_DEV_PROBES
        private static bool lastDebugGate;
        private static bool lastDumpGate;
        private static bool lastEmptyGate;
#endif
        private static bool gateInit;
        private static int lastGateFrame = -99999;
        private static bool maskOffGate;

        private static bool? lastEffective;
        private static bool loggedError;

        private static readonly HashSet<int> ourMasks = new HashSet<int>();
        private sealed class CacheEntry
        {
            public int Hash;
            public Texture2D Tex;
            public int W;
            public int H;
        }
        private static readonly Dictionary<int, CacheEntry> cache = new Dictionary<int, CacheEntry>();

        // diagnostics / probe
        internal static bool MaskOffGate => maskOffGate;
        internal static bool PatchInstalled => patched;
        internal static string PatchError => patchError;
        internal static long Builds;
        internal static long Reuses;
        internal static int LastBuildsMade => (int)Builds;
        internal static int LastMaskW;
        internal static int LastMaskH;
        internal static bool LastMaskHighRes;
        internal static double LastBuildMs;
        internal static string LastInfo = "";
        internal static string LastError = "";

        internal static void Initialize(Harmony instance)
        {
            harmony = instance;
            EnsurePatch();
        }

        private static void EnsurePatch()
        {
            if (patched) return;
            var frame = Time.frameCount;
            if (patchTried && frame - lastRefTryFrame < RefRetryFrames) return;
            patchTried = true;
            lastRefTryFrame = frame;
            try
            {
                if (harmony == null) { patchError = "no-harmony"; return; }
                if (eisType == null) eisType = IceHideRuntime.FindType("LivingWeather.Eisdecke");
                if (eisType == null) return;
                if (bauenMethod == null) bauenMethod = AccessTools.Method(eisType, "Bauen", new[] { typeof(Map) });
                if (geaendertMethod == null) geaendertMethod = AccessTools.Method(eisType, "Geaendert", Type.EmptyTypes);
                if (fMaske == null) fMaske = AccessTools.Field(eisType, "maske");
                if (fPixel == null) fPixel = AccessTools.Field(eisType, "pixel");
                if (fVeraltet == null) fVeraltet = AccessTools.Field(eisType, "veraltet");
                if (fMaterial == null) fMaterial = AccessTools.Field(eisType, "material");
                if (fAn == null) fAn = AccessTools.Field(eisType, "An");
                if (bauenMethod == null) return;
                harmony.Patch(bauenMethod,
                    prefix: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(BauenPrefix)),
                    postfix: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(BauenPostfix)) { priority = 500 });
                if (!geaendertPatched && geaendertMethod != null)
                {
                    harmony.Patch(geaendertMethod,
                        postfix: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(GeaendertPostfix)));
                    geaendertPatched = true;
                }
                if (!zeichnenPatched)
                {
                    if (zeichnenMethod == null) zeichnenMethod = AccessTools.Method(eisType, "Zeichnen", new[] { typeof(Map) });
                    if (zeichnenMethod != null)
                    {
                        // Overlay prefix runs first (priority 1000): when active it draws our own smooth
                        // ice sheet with plugin-owned shader/uniforms and skips WR's original draw.
                        harmony.Patch(zeichnenMethod,
                            prefix: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(EisdeckeOverlayPrefix)) { priority = 1000 });
                        harmony.Patch(zeichnenMethod,
                            prefix: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(ZeichnenPrefix)) { priority = 300 });
                        harmony.Patch(zeichnenMethod,
                            finalizer: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(ZeichnenFinalizerLate)) { priority = 100 });
                        harmony.Patch(zeichnenMethod,
                            finalizer: new HarmonyMethod(typeof(EisdeckeMaskRuntime), nameof(ZeichnenFinalizerLate2)) { priority = 700 });
                        zeichnenPatched = true;
                    }
                }
                patched = true;
                patchError = "";
            }
            catch (Exception error)
            {
                var inner = IceHideRuntime.Unwrap(error);
                patchError = inner.GetType().Name + ":" + IceHideRuntime.SafeMessage(inner);
                Log.WarningOnce("[WrSmoothCompat] Eisdecke mask patch failed: " + inner, WarnPatchFailedId);
            }
        }

        private static void RefreshGate(int frame, bool force = false)
        {
            if (!force && gateInit && frame - lastGateFrame < GateCheckFrames) return;
            gateInit = true;
            lastGateFrame = frame;
            try
            {
                maskOffGate = System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.GetTempPath(), MaskOffGateName));
            }
            catch
            {
                maskOffGate = false;
            }
        }

        internal static bool MaskSmoothingActive
        {
            get
            {
                RefreshGate(Time.frameCount);
                if (maskOffGate) return false;
                var settings = WrSmoothCompatMod.Settings;
                if (settings == null || !settings.smoothEisdeckeMask) return false;
                return patched;
            }
        }

        private static bool IsHost(Map map)
        {
            try
            {
                if (map == null) return false;
                var game = Current.Game;
                return game != null && ReferenceEquals(map, game.CurrentMap);
            }
            catch { return false; }
        }

        private static void GeaendertPostfix()
        {
            overlayDirty = true;
        }

        private static bool EisdeckeAnTrue()
        {
            try
            {
                return fAn != null && (bool)fAn.GetValue(null);
            }
            catch { return false; }
        }

        private static Mesh EnsureOverlayMesh()
        {
            if (overlayMesh != null) return overlayMesh;
            var mesh = new Mesh();
            mesh.name = "WrSmoothIceQuad";
            mesh.SetVertices(new List<Vector3>
            {
                Vector3.zero, Vector3.right, Vector3.forward, new Vector3(1f, 0f, 1f)
            });
            mesh.SetUVs(0, new List<Vector2>
            {
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f)
            });
            mesh.SetTriangles(new List<int> { 0, 2, 3, 0, 3, 1 }, 0);
            mesh.bounds = new Bounds(new Vector3(0.5f, 0f, 0.5f), new Vector3(1f, 1f, 1f));
            overlayMesh = mesh;
            return overlayMesh;
        }

        private static bool EnsureOverlayShader()
        {
            if (overlayMaterial != null && overlayUnityShader != null) return true;
            try
            {
                if (!UnityEngine.Shader.EngineRegistryReady) return false;
                var frame = Time.frameCount;
                if (frame - overlayShaderTryFrame < 120) return false;
                overlayShaderTryFrame = frame;
                if (DefDatabase<ShaderDef>.GetNamedSilentFail(OverlayShaderDefName) == null)
                {
                    overlayError = "shaderdef-missing";
                    return false;
                }
                Waylith.Rendering.Shader wl;
                if (!Waylith.Rendering.ShaderRegistry.TryResolve(OverlayShaderDefName, out wl)
                    || wl == null || wl.HasErrors)
                {
                    overlayError = "shader-resolve-failed";
                    return false;
                }
                var unityShader = UnityEngine.Shader.ForDef(OverlayShaderDefName, wl);
                if (unityShader == null)
                {
                    overlayError = "unity-shader-null";
                    return false;
                }
                var tex = ContentFinder<Texture2D>.Get("Terrain/WR_Ice", false);
                if (tex == null)
                {
                    overlayError = "wr-ice-texture-missing";
                    return false;
                }
                tex.wrapMode = TextureWrapMode.Repeat;
                var mat = new UnityEngine.Material(unityShader);
                mat.name = "WrSmoothIceOverlay";
                mat.mainTexture = tex;
                mat.SetTexture("_MainTex", tex);
                mat.SetVector("_MainTex_ST", new Vector4(1f, 1f, 0f, 0f));
                mat.SetColor("_Color", Color.white);
                mat.SetVector("_WrSmoothEis", new Vector4(300f, 300f, 0.1f, 0f));
                overlayMaterial = mat;
                overlayUnityShader = unityShader;
                overlayMainTexture = tex;
                EnsureOverlayMesh();
                overlayError = "";
                Log.Message("[WrSmoothCompat] overlay shader WrSmoothIce ready; drawing plugin smooth ice sheet.");
                return true;
            }
            catch (Exception error)
            {
                overlayError = IceHideRuntime.Unwrap(error).GetType().Name + ":" + IceHideRuntime.SafeMessage(IceHideRuntime.Unwrap(error));
                if (!overlayShaderLoggedMissing)
                {
                    overlayShaderLoggedMissing = true;
                    Log.WarningOnce("[WrSmoothCompat] overlay shader setup failed: " + overlayError, 8341841);
                }
                return false;
            }
        }

        private static bool ShouldSelfDraw(Map map)
        {
            try
            {
                if (map == null || map.Disposed) return false;
                var game = Current.Game;
                if (game == null || !ReferenceEquals(map, game.CurrentMap)) return false;
                if (!EisdeckeAnTrue()) return false; // honor WR / DevProbes an-off
                if (!IceHideRuntime.EffectiveHideActive) return false; // hide setting + hide-off gate + defs
                if (!MaskSmoothingActive) return false; // smooth setting + mask-off gate
#if WRSMOOTH_DEV_PROBES
                if (WrSmoothProbe.AnOffGateActive || WrSmoothProbe.SheetOffGateActive) return false;
#endif
                return EnsureOverlayShader();
            }
            catch { return false; }
        }

        private static bool EnsureOverlayMask(Map map, out Texture2D mask)
        {
            mask = null;
            try
            {
                var sx = map.Size.x;
                var sz = map.Size.z;
                if (overlayMask != null && overlayMaskMapId == map.uniqueID && !overlayDirty)
                {
                    mask = overlayMask;
                    return true;
                }
                var wrIce = DefDatabase<TerrainDef>.GetNamedSilentFail("WR_Ice");
                var wrDeep = DefDatabase<TerrainDef>.GetNamedSilentFail("WR_IceDeep");
                var pixels = new Color32[sx * sz];
                var grid = map.terrainGrid;
                var indices = map.cellIndices;
                for (var z = 0; z < sz; z++)
                {
                    for (var x = 0; x < sx; x++)
                    {
                        var c = new IntVec3(x, 0, z);
                        var temp = grid.TempTerrainAt(c);
                        byte r = 0, g = 0, b = 0;
                        if (temp != null && (ReferenceEquals(temp, wrIce) || ReferenceEquals(temp, wrDeep)))
                        {
                            r = 255;
                            b = 255;
                            if (ReferenceEquals(temp, wrDeep)) g = 255;
                        }
                        else
                        {
                            var baseDef = grid.TerrainAtIgnoreTemp(indices.CellToIndex(c));
                            if (baseDef != null && baseDef.IsWater) b = 255;
                        }
                        pixels[z * sx + x] = new Color32(r, g, b, 255);
                    }
                }
                var hash = HashPixels(pixels);
                if (overlayMask != null && overlayMaskMapId == map.uniqueID && overlayMaskHash == hash)
                {
                    overlayDirty = false;
                    mask = overlayMask;
                    return true;
                }
                int newHash;
                Color32[] hiPixels;
                Texture2D built;
#if WRSMOOTH_DEV_PROBES
                if (WrSmoothProbe.MaskDebugGateActive) built = BuildDebugMask(sx, sz, out newHash, out hiPixels);
                else if (WrSmoothProbe.MaskEmptyGateActive) built = BuildEmptyMask(sx, sz, out newHash, out hiPixels);
                else
#endif
                built = BuildHiResMask(map, pixels, sx, sz, out newHash, out hiPixels);
                if (built == null)
                {
                    overlayError = "overlay-mask-build-failed";
                    return false;
                }
                if (overlayMask != null) DestroyPlain(overlayMask);
                overlayMask = built;
                overlayMaskMapId = map.uniqueID;
                overlayMaskHash = hash;
                overlayDirty = false;
#if WRSMOOTH_DEV_PROBES
                if (WrSmoothProbe.MaskDumpGateActive && hiPixels != null)
                {
                    try
                    {
                        var baseName = "rex-wr-smooth-overlay-mask-" + map.uniqueID + "-" + built.width + "x" + built.height;
                        WritePng(Path.Combine(Path.GetTempPath(), baseName + ".png"), built.width, built.height, hiPixels, false);
                        WritePng(Path.Combine(Path.GetTempPath(), baseName + "-R.png"), built.width, built.height, hiPixels, true);
                    }
                    catch { }
                }
#endif
                mask = built;
                return true;
            }
            catch (Exception error)
            {
                overlayError = IceHideRuntime.Unwrap(error).GetType().Name + ":" + IceHideRuntime.SafeMessage(IceHideRuntime.Unwrap(error));
                return false;
            }
        }

        private static bool EisdeckeOverlayPrefix(Map __0)
        {
            try
            {
                if (__0 == null) return true;
                var game = Current.Game;
                if (game == null || !ReferenceEquals(__0, game.CurrentMap)) return true; // host only; keep last host state
                overlayActive = false;
                if (!ShouldSelfDraw(__0)) return true;
                Texture2D mask;
                if (!EnsureOverlayMask(__0, out mask) || mask == null) return true;
                var mat = overlayMaterial;
                if (mat == null) return true;
                mat.SetTexture("_WrSmoothMask", mask);
                if (overlayMainTexture != null) mat.SetTexture("_MainTex", overlayMainTexture);
                var eis = new Vector4(__0.Size.x, __0.Size.z, 0.1f, 0f);
                mat.SetVector("_WrSmoothEis", eis);
                UnityEngine.Shader.SetGlobalVector("_WrSmoothEis", eis);
                UnityEngine.Shader.SetGlobalTexture("_WrSmoothMask", mask);
                var pos = new Vector3(0f, Altitudes.AltitudeFor((AltitudeLayer)2) + 0.12f, 0f);
                var matrix = Matrix4x4.TRS(pos, Quaternion.identity, new Vector3(__0.Size.x, 1f, __0.Size.z));
                UnityEngine.Graphics.DrawMesh(EnsureOverlayMesh(), matrix, mat, 0);
                overlayDraws++;
                overlayActive = true;
                return false;
            }
            catch (Exception error)
            {
                overlayError = IceHideRuntime.Unwrap(error).GetType().Name + ":" + IceHideRuntime.SafeMessage(IceHideRuntime.Unwrap(error));
                return true;
            }
        }

        internal static bool OverlayActive => overlayActive;
        internal static long OverlayDraws => overlayDraws;
        internal static string OverlayError => overlayError;
        internal static bool OverlayShaderReady => overlayMaterial != null;
        internal static string OverlayInfo()
        {
            return "active=" + (overlayActive ? 1 : 0)
                + " draws=" + overlayDraws
                + " shaderReady=" + (overlayMaterial != null ? 1 : 0)
                + " mask=" + (overlayMask != null ? overlayMask.width + "x" + overlayMask.height : "null")
                + " map=" + overlayMaskMapId
                + " error=" + (string.IsNullOrEmpty(overlayError) ? "-" : overlayError);
        }

        private static void ZeichnenPrefix(Map __0)
        {
            try
            {
                if (__0 == null || fMaske == null) return;
                if (!MaskSmoothingActive) return;
                CacheEntry entry = null;
                if (!cache.TryGetValue(__0.uniqueID, out entry) || entry.Tex == null) return;
                var hi = entry.Tex;
                // Safety: make sure this map state's mask is our high-res mask before WR's Zeichnen
                // binds it. If the ice layout changed, WR's veraltet/Bauen path still runs and our
                // Bauen postfix re-validates via the content-hash cache.
                fMaske.SetValue(null, hi);
                var mat = fMaterial != null ? fMaterial.GetValue(null) as Material : null;
                if (IsHost(__0))
                {
                    hostMask = hi;
                    if (mat != null) hostMaterial = mat;
                    Shader.SetGlobalTexture(MaskeId, hi);
                }
                if (mat != null)
                {
                    mat.SetTexture(MaskeId, hi);
                    if (IsHost(__0)) Shader.SetGlobalTexture(MaskeId, hi);
                }
            }
            catch { }
        }

        private static void EnforceHostBinding(Map map)
        {
            try
            {
                if (!IsHost(map) || fMaske == null) return;
                CacheEntry entry = null;
                if (!MaskSmoothingActive || !cache.TryGetValue(map.uniqueID, out entry) || entry.Tex == null) return;
                hostMask = entry.Tex;
                var mat = fMaterial != null ? fMaterial.GetValue(null) as Material : null;
                if (mat != null) hostMaterial = mat;
                Shader.SetGlobalTexture(MaskeId, hostMask);
                if (hostMaterial != null)
                {
                    hostMaterial.SetTexture(MaskeId, hostMask);
                    try
                    {
                        var bound = hostMaterial.GetTexture(MaskeId) as Texture2D;
                        hostMatTexInfo = bound != null ? bound.width + "x" + bound.height + ":" + bound.filterMode : "null";
#if WRSMOOTH_DEV_PROBES
                        if (bound != null && WrSmoothProbe.MaskDumpGateActive && Time.frameCount - lastBoundDumpFrame >= 120)
                        {
                            lastBoundDumpFrame = Time.frameCount;
                            try
                            {
                                var path = Path.Combine(Path.GetTempPath(), "rex-wr-smooth-bound-mask.png");
                                WritePng(path, bound.width, bound.height, bound.GetPixels32(), false);
                            }
                            catch { }
                        }
#endif
                    }
                    catch { hostMatTexInfo = "err"; }
                }
                try
                {
                    var globalTex = Shader.GetGlobalTexture(MaskeId) as Texture2D;
                    hostGlobTexInfo = globalTex != null ? globalTex.width + "x" + globalTex.height + ":" + globalTex.filterMode : "null";
                }
                catch { hostGlobTexInfo = "err"; }
                hostBindCount++;
            }
            catch { }
        }

        private static Exception ZeichnenFinalizerLate(Exception __exception, Map __0)
        {
            EnforceHostBinding(__0);
            return __exception;
        }

        private static Exception ZeichnenFinalizerLate2(Exception __exception, Map __0)
        {
            EnforceHostBinding(__0);
            return __exception;
        }

        internal static long HostBindCount => hostBindCount;
        internal static string HostBindingInfo()
        {
            return "material=" + (hostMaterial != null ? 1 : 0)
                + " assignMask=" + (hostMask != null ? hostMask.width + "x" + hostMask.height : "null")
                + " matTex=" + hostMatTexInfo
                + " globTex=" + hostGlobTexInfo;
        }

        internal static void Tick()
        {
            try
            {
                EnsurePatch();
                RefreshGate(Time.frameCount);
#if WRSMOOTH_DEV_PROBES
                var debugGate = WrSmoothProbe.MaskDebugGateActive;
                var dumpGate = WrSmoothProbe.MaskDumpGateActive;
                var emptyGate = WrSmoothProbe.MaskEmptyGateActive;
                if (lastDebugGate != debugGate || lastDumpGate != dumpGate || lastEmptyGate != emptyGate)
                {
                    lastDebugGate = debugGate;
                    lastDumpGate = dumpGate;
                    lastEmptyGate = emptyGate;
                    RequestRebuild();
                }
#endif
                var active = MaskSmoothingActive;
                if (active)
                {
                    try
                    {
                        var game = Current.Game;
                        var map = game != null ? game.CurrentMap : null;
                        if (map != null)
                        {
                            CacheEntry tickEntry = null;
                            if (cache.TryGetValue(map.uniqueID, out tickEntry) && tickEntry.Tex != null)
                            {
                                hostMask = tickEntry.Tex;
                                Shader.SetGlobalTexture(MaskeId, hostMask);
                                if (hostMaterial != null) hostMaterial.SetTexture(MaskeId, hostMask);
                            }
                        }
                    }
                    catch { }
                }
                if (!patched) return;
                if (!lastEffective.HasValue)
                {
                    lastEffective = active;
                    // Also forces a rebuild if the patch was installed after some maps already drew
                    // WR's original 300x300 masks (e.g. WR type resolution was delayed).
                    if (active) RequestRebuild();
                    return;
                }
                if (lastEffective.Value != active)
                {
                    lastEffective = active;
                    RequestRebuild();
                }
            }
            catch (Exception error)
            {
                LastError = IceHideRuntime.Unwrap(error).GetType().Name + ":" + IceHideRuntime.SafeMessage(IceHideRuntime.Unwrap(error));
            }
        }

        private static void RequestRebuild()
        {
            try
            {
                if (geaendertMethod != null)
                {
                    geaendertMethod.Invoke(null, null);
                    return;
                }
                if (fVeraltet != null) fVeraltet.SetValue(null, true);
            }
            catch (Exception error)
            {
                LastError = "rebuild:" + IceHideRuntime.Unwrap(error).GetType().Name;
            }
        }

        private static void BauenPrefix(out object __state)
        {
            __state = null;
            try
            {
                if (fMaske != null) __state = fMaske.GetValue(null);
            }
            catch { }
        }

        private static void BauenPostfix(Map map, object __state)
        {
            var oldMask = __state as Texture2D;
            try
            {
                EnsurePatch();
                if (!patched || map == null || fMaske == null || fPixel == null) return;
                if (IsHost(map) && fMaterial != null)
                {
                    var mat = fMaterial.GetValue(null) as Material;
                    if (mat != null) hostMaterial = mat;
                }
                var lowMask = fMaske.GetValue(null) as Texture2D;
                var pixels = fPixel.GetValue(null) as Color32[];
                var sx = map.Size.x;
                var sz = map.Size.z;
                if (pixels == null || sx <= 0 || sz <= 0 || pixels.Length != sx * sz) return;

                if (!MaskSmoothingActive)
                {
                    // Disabled: keep WR's original low-res mask. If the original just allocated a new
                    // low-res mask because our high-res mask was in place, destroy our old one.
                    if (oldMask != null && IsOurMask(oldMask) && !ReferenceEquals(oldMask, lowMask)) DestroyOurMask(oldMask);
                    cache.Remove(map.uniqueID);
                    LastMaskHighRes = false;
                    LastMaskW = lowMask != null ? lowMask.width : -1;
                    LastMaskH = lowMask != null ? lowMask.height : -1;
                    return;
                }

#if WRSMOOTH_DEV_PROBES
                var debugMask = WrSmoothProbe.MaskDebugGateActive;
                var dumpMask = WrSmoothProbe.MaskDumpGateActive;
                var emptyMask = WrSmoothProbe.MaskEmptyGateActive;
#else
                const bool debugMask = false;
                const bool dumpMask = false;
                const bool emptyMask = false;
#endif
                var hash = HashPixels(pixels);
                CacheEntry entry = null;
                if (!debugMask && !dumpMask && !emptyMask
                    && cache.TryGetValue(map.uniqueID, out entry)
                    && entry.Tex != null
                    && entry.Hash == hash
                    && entry.W == sx * Scale
                    && entry.H == sz * Scale)
                {
                    var hi = entry.Tex;
                    fMaske.SetValue(null, hi);
                    if (lowMask != null && !ReferenceEquals(lowMask, hi) && !IsOurMask(lowMask)) DestroyPlain(lowMask);
                    if (oldMask != null && !ReferenceEquals(oldMask, hi) && !ReferenceEquals(oldMask, lowMask) && IsOurMask(oldMask))
                        DestroyOurMask(oldMask);
                    Reuses++;
                    LastMaskHighRes = true;
                    LastMaskW = hi.width;
                    LastMaskH = hi.height;
                    LastInfo = "reuse map=" + map.uniqueID + " " + hi.width + "x" + hi.height;
                    return;
                }

                var sw = Stopwatch.StartNew();
                int newHash;
                Color32[] hiPixels;
                Texture2D built;
#if WRSMOOTH_DEV_PROBES
                if (debugMask) built = BuildDebugMask(sx, sz, out newHash, out hiPixels);
                else if (emptyMask) built = BuildEmptyMask(sx, sz, out newHash, out hiPixels);
                else
#endif
                built = BuildHiResMask(map, pixels, sx, sz, out newHash, out hiPixels);
                sw.Stop();
                if (built == null)
                {
                    LastError = "build-failed";
                    return;
                }
                fMaske.SetValue(null, built);
                ourMasks.Add(built.GetInstanceID());
                if (lowMask != null && !ReferenceEquals(lowMask, built) && !IsOurMask(lowMask)) DestroyPlain(lowMask);
                if (oldMask != null && !ReferenceEquals(oldMask, built) && !ReferenceEquals(oldMask, lowMask) && IsOurMask(oldMask))
                    DestroyOurMask(oldMask);
                if (entry != null && entry.Tex != null && !ReferenceEquals(entry.Tex, built) && !ReferenceEquals(entry.Tex, oldMask))
                    DestroyOurMask(entry.Tex);
                if (!debugMask && !emptyMask)
                    cache[map.uniqueID] = new CacheEntry { Hash = newHash, Tex = built, W = built.width, H = built.height };
#if WRSMOOTH_DEV_PROBES
                if (dumpMask && hiPixels != null)
                {
                    try
                    {
                        var baseName = "rex-wr-smooth-mask-" + map.uniqueID + "-" + built.width + "x" + built.height;
                        var pathRgb = Path.Combine(Path.GetTempPath(), baseName + ".png");
                        var pathR = Path.Combine(Path.GetTempPath(), baseName + "-R.png");
                        WritePng(pathRgb, built.width, built.height, hiPixels, false);
                        WritePng(pathR, built.width, built.height, hiPixels, true);
                        LastInfo = (LastInfo.Length > 0 ? LastInfo + " " : "") + "dump=" + pathRgb;
                    }
                    catch (Exception dumpError)
                    {
                        LastError = "dump:" + IceHideRuntime.Unwrap(dumpError).GetType().Name;
                    }
                }
#endif
                Builds++;
                LastBuildMs = sw.Elapsed.TotalMilliseconds;
                LastMaskHighRes = true;
                LastMaskW = built.width;
                LastMaskH = built.height;
                LastInfo = "build map=" + map.uniqueID + " " + built.width + "x" + built.height
                    + " " + LastBuildMs.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "ms";
                LastError = "";
            }
            catch (Exception error)
            {
                var inner = IceHideRuntime.Unwrap(error);
                LastError = inner.GetType().Name + ":" + IceHideRuntime.SafeMessage(inner);
                if (!loggedError)
                {
                    loggedError = true;
                    Log.WarningOnce("[WrSmoothCompat] Eisdecke mask smoothing failed (falling back to WR mask): " + inner, WarnBuildFailedId);
                }
            }
        }

        private static bool IsOurMask(Texture2D tex)
        {
            if (tex == null) return false;
            try { return ourMasks.Contains(tex.GetInstanceID()); }
            catch { return false; }
        }

        private static void DestroyOurMask(Texture2D tex)
        {
            if (tex == null) return;
            try
            {
                var id = tex.GetInstanceID();
                if (ourMasks.Remove(id)) UnityEngine.Object.Destroy(tex);
            }
            catch { }
        }

        private static void DestroyPlain(Texture2D tex)
        {
            if (tex == null) return;
            try { UnityEngine.Object.Destroy(tex); }
            catch { }
        }

        private static int HashPixels(Color32[] pixels)
        {
            unchecked
            {
                uint h = 2166136261u;
                for (var i = 0; i < pixels.Length; i++)
                {
                    var p = pixels[i];
                    h = (h ^ p.r) * 16777619u;
                    h = (h ^ p.g) * 16777619u;
                    h = (h ^ p.b) * 16777619u;
                }
                return (int)h;
            }
        }

        private static Texture2D BuildHiResMask(Map map, Color32[] pixels, int sx, int sz, out int hash, out Color32[] hiPixels)
        {
            hash = HashPixels(pixels);
            var hiW = sx * Scale;
            var hiZ = sz * Scale;
            var n = sx * sz;
            var r = new float[n];
            var g = new float[n];
            var b = new float[n];
            for (var i = 0; i < n; i++)
            {
                var p = pixels[i];
                r[i] = p.r * (1f / 255f);
                g[i] = p.g * (1f / 255f);
                b[i] = p.b * (1f / 255f);
            }
            int seed;
            unchecked { seed = map.uniqueID * 73856093 ^ map.Tile * 19349663; }
            var du = new float[n];
            var dv = new float[n];
            for (var y = 0; y < sz; y++)
            {
                var v = y + 0.5f;
                for (var x = 0; x < sx; x++)
                {
                    var u = x + 0.5f;
                    var idx = y * sx + x;
                    du[idx] = (Noise(u * 0.13f + 9f, v * 0.13f + 53f, seed + 7) - 0.5f) * 2.4f
                            + (Noise(u * 0.37f + 5f, v * 0.37f + 77f, seed + 11) - 0.5f) * 0.9f;
                    dv[idx] = (Noise(u * 0.13f + 31f, v * 0.13f + 19f, seed + 9) - 0.5f) * 2.4f
                            + (Noise(u * 0.37f + 23f, v * 0.37f + 41f, seed + 13) - 0.5f) * 0.9f;
                }
            }
            var br = Blur(r, sx, sz);
            var bg = Blur(g, sx, sz);
            var bb = Blur(b, sx, sz);
            var hi = new Color32[hiW * hiZ];
            hiPixels = hi;
            try
            {
                Parallel.For(0, hiZ, hy =>
                    FillHiRow(hy, sx, sz, hiW, br, bg, bb, du, dv, hi));
            }
            catch
            {
                for (var hy = 0; hy < hiZ; hy++) FillHiRow(hy, sx, sz, hiW, br, bg, bb, du, dv, hi);
            }
            var tex = new Texture2D(hiW, hiZ, TextureFormat.RGBA32, false);
            tex.name = "WrSmoothEisMaske";
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.SetPixels32(hi);
            tex.Apply(false);
            return tex;
        }

        private static void FillHiRow(int hy, int sx, int sz, int hiW, float[] br, float[] bg, float[] bb,
            float[] du, float[] dv, Color32[] hi)
        {
            var v = (hy + 0.5f) / Scale;
            var row = hy * hiW;
            for (var hx = 0; hx < hiW; hx++)
            {
                var u = (hx + 0.5f) / Scale;
                var offU = SampleClamped(du, sx, sz, u, v);
                var offV = SampleClamped(dv, sx, sz, u, v);
                var rr = SampleClamped(br, sx, sz, u + offU, v + offV);
                var gg = SampleClamped(bg, sx, sz, u + offU, v + offV);
                var bv = SampleClamped(bb, sx, sz, u + offU, v + offV);
                hi[row + hx] = new Color32(
                    (byte)(Clamp01(rr) * 255f),
                    (byte)(Clamp01(gg) * 255f),
                    (byte)(Clamp01(bv) * 255f),
                    255);
            }
        }

        private static float Clamp01(float value)
        {
            if (value < 0f) return 0f;
            if (value > 1f) return 1f;
            return value;
        }

        private static float[] Blur(float[] src, int sx, int sz)
        {
            var tmp = new float[src.Length];
            var dst = new float[src.Length];
            const float k0 = 0.25f, k1 = 0.5f, k2 = 0.25f;
            for (var y = 0; y < sz; y++)
            {
                var row = y * sx;
                for (var x = 0; x < sx; x++)
                {
                    var xm = x > 0 ? x - 1 : 0;
                    var xp = x < sx - 1 ? x + 1 : sx - 1;
                    tmp[row + x] = src[row + xm] * k0 + src[row + x] * k1 + src[row + xp] * k2;
                }
            }
            for (var y = 0; y < sz; y++)
            {
                var ym = (y > 0 ? y - 1 : 0) * sx;
                var y0 = y * sx;
                var yp = (y < sz - 1 ? y + 1 : sz - 1) * sx;
                for (var x = 0; x < sx; x++)
                    dst[y0 + x] = tmp[ym + x] * k0 + tmp[y0 + x] * k1 + tmp[yp + x] * k2;
            }
            return dst;
        }

#if WRSMOOTH_DEV_PROBES
        internal static bool IsOurMaskForProbe(Texture2D tex)
        {
            return IsOurMask(tex);
        }

        private static Texture2D BuildDebugMask(int sx, int sz, out int hash, out Color32[] hiPixels)
        {
            var hiW = sx * Scale;
            var hiZ = sz * Scale;
            var hi = new Color32[hiW * hiZ];
            for (var hy = 0; hy < hiZ; hy++)
            {
                var row = hy * hiW;
                var cz = hy / Scale;
                for (var hx = 0; hx < hiW; hx++)
                {
                    var cx = hx / Scale;
                    var on = (((cx / 4) + (cz / 4)) & 1) == 0;
                    hi[row + hx] = new Color32(on ? (byte)255 : (byte)0, (byte)0, (byte)255, (byte)255);
                }
            }
            hash = 0x5A5A5A5A;
            hiPixels = hi;
            var tex = new Texture2D(hiW, hiZ, TextureFormat.RGBA32, false);
            tex.name = "WrSmoothEisMaskeDebug";
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.SetPixels32(hi);
            tex.Apply(false);
            return tex;
        }

        private static Texture2D BuildEmptyMask(int sx, int sz, out int hash, out Color32[] hiPixels)
        {
            var hiW = sx * Scale;
            var hiZ = sz * Scale;
            var hi = new Color32[hiW * hiZ];
            for (var i = 0; i < hi.Length; i++) hi[i] = new Color32(0, 0, 255, 255);
            hash = 0x0E0E0E0E;
            hiPixels = hi;
            var tex = new Texture2D(hiW, hiZ, TextureFormat.RGBA32, false);
            tex.name = "WrSmoothEisMaskeEmpty";
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.SetPixels32(hi);
            tex.Apply(false);
            return tex;
        }

        private static void WritePng(string path, int w, int h, Color32[] pixels, bool coverageOnly)
        {
            var raw = new byte[h * (1 + w * 4)];
            var p = 0;
            for (var y = h - 1; y >= 0; y--)
            {
                raw[p++] = 0;
                var row = y * w;
                for (var x = 0; x < w; x++)
                {
                    var c = pixels[row + x];
                    byte r = c.r, g = c.g, b = c.b;
                    if (coverageOnly) { r = g = b = c.r; }
                    raw[p++] = r;
                    raw[p++] = g;
                    raw[p++] = b;
                    raw[p++] = 255;
                }
            }
            byte[] idat;
            using (var ms = new MemoryStream())
            {
                ms.WriteByte(0x78);
                ms.WriteByte(0x9C);
                using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true))
                    ds.Write(raw, 0, raw.Length);
                var adler = Adler32(raw);
                ms.WriteByte((byte)(adler >> 24));
                ms.WriteByte((byte)(adler >> 16));
                ms.WriteByte((byte)(adler >> 8));
                ms.WriteByte((byte)adler);
                idat = ms.ToArray();
            }
            using (var fs = File.Create(path))
            {
                fs.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                var ihdr = new byte[13];
                WriteBe32(ihdr, 0, w);
                WriteBe32(ihdr, 4, h);
                ihdr[8] = 8;
                ihdr[9] = 6;
                WriteChunk(fs, "IHDR", ihdr, 0, ihdr.Length);
                WriteChunk(fs, "IDAT", idat, 0, idat.Length);
                WriteChunk(fs, "IEND", new byte[0], 0, 0);
            }
        }

        private static void WriteChunk(Stream stream, string type, byte[] data, int offset, int length)
        {
            var len = new byte[4];
            WriteBe32(len, 0, length);
            stream.Write(len, 0, 4);
            var typeBytes = new byte[] { (byte)type[0], (byte)type[1], (byte)type[2], (byte)type[3] };
            stream.Write(typeBytes, 0, 4);
            if (length > 0) stream.Write(data, offset, length);
            uint crc = Crc32(typeBytes, 0, 4, 0xFFFFFFFFu);
            crc = Crc32(data, offset, length, crc);
            var crcBytes = new byte[4];
            WriteBe32(crcBytes, 0, unchecked((int)(crc ^ 0xFFFFFFFFu)));
            stream.Write(crcBytes, 0, 4);
        }

        private static void WriteBe32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        private static uint[] crcTable;
        private static uint Crc32(byte[] data, int offset, int length, uint crc)
        {
            if (crcTable == null)
            {
                crcTable = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (var k = 0; k < 8; k++)
                        c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    crcTable[n] = c;
                }
            }
            for (var i = 0; i < length; i++)
                crc = crcTable[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        private static uint Adler32(byte[] data)
        {
            uint a = 1, b = 0;
            for (var i = 0; i < data.Length; i++)
            {
                a = (a + data[i]) % 65521;
                b = (b + a) % 65521;
            }
            return (b << 16) | a;
        }
#endif

        private static float SampleClamped(float[] field, int sx, int sz, float x, float y)
        {
            x -= 0.5f;
            y -= 0.5f;
            var ix = (int)MathF.Floor(x);
            var iy = (int)MathF.Floor(y);
            var fx = x - ix;
            var fy = y - iy;
            var x0 = ix < 0 ? 0 : ix >= sx ? sx - 1 : ix;
            var x1 = ix + 1 < 0 ? 0 : ix + 1 >= sx ? sx - 1 : ix + 1;
            var y0 = iy < 0 ? 0 : iy >= sz ? sz - 1 : iy;
            var y1 = iy + 1 < 0 ? 0 : iy + 1 >= sz ? sz - 1 : iy + 1;
            var a = field[y0 * sx + x0];
            var b = field[y0 * sx + x1];
            var c = field[y1 * sx + x0];
            var d = field[y1 * sx + x1];
            var ab = a + (b - a) * fx;
            var cd = c + (d - c) * fx;
            return ab + (cd - ab) * fy;
        }

        private static float Hash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0xFFFFFF) * (1f / 0xFFFFFF);
            }
        }

        private static float Noise(float x, float y, int seed)
        {
            var ix = (int)MathF.Floor(x);
            var iy = (int)MathF.Floor(y);
            var fx = x - ix;
            var fy = y - iy;
            fx = fx * fx * (3f - 2f * fx);
            fy = fy * fy * (3f - 2f * fy);
            var a = Hash(ix, iy, seed);
            var b = Hash(ix + 1, iy, seed);
            var c = Hash(ix, iy + 1, seed);
            var d = Hash(ix + 1, iy + 1, seed);
            var ab = a + (b - a) * fx;
            var cd = c + (d - c) * fx;
            return ab + (cd - ab) * fy;
        }
    }
}
