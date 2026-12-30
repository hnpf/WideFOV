using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace WideFOV
{
    internal static class FovPatches
    {
        private static readonly Plane[] _planes = new Plane[6];
        private static Vector2 _loggedProj, _loggedCull;
        private static MethodInfo _getProj, _assignCull;
        public static bool PatchRan { get; private set; }
        public static void Apply(Harmony harmony)
        {
            if (harmony == null) return;
            ResetLogState();
            _getProj = TryPatch(harmony, "GetProjMatrix",
                new[] { typeof(int) },
                postfix: new HarmonyMethod(typeof(FovPatches), nameof(GetProjMatrixPostfix)));
            _assignCull = TryPatch(harmony, "AssignCullingParams",
                new[] { typeof(int), typeof(ScriptableCullingParameters) },
                prefix: new HarmonyMethod(typeof(FovPatches), nameof(AssignCullingParamsPrefix)));
        }
        
        // this returns null if it didn't stick so Unpatch knows to skip it
        private static MethodInfo TryPatch(Harmony harmony, string name, Type[] args,
            HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            MethodInfo target = AccessTools.Method(typeof(XRPass), name, args);
            if (target == null)
            {
                Plugin.Log.LogError($"Failed to find XRPass.{name}");
                return null;
            }

            try
            {
                harmony.Patch(target, prefix: prefix, postfix: postfix);
                Plugin.Log.LogInfo($"Patched XRPass.{name}");
                return target;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"Failed to patch XRPass.{name}: {ex}");
                return null;
            }
        }

        public static void Unpatch(Harmony harmony)
        {
            if (harmony == null) return;

            if (_getProj != null)
                harmony.Unpatch(_getProj, HarmonyPatchType.Postfix, harmony.Id);

            if (_assignCull != null)
                harmony.Unpatch(_assignCull, HarmonyPatchType.Prefix, harmony.Id);

            _getProj = _assignCull = null;
        }

        public static void ResetLogState()
        {
            _loggedProj = _loggedCull = new Vector2(-1f, -1f);
        }

        // harmony matches params by name, do not rename viewIndex / __result / cullingParams
        private static void GetProjMatrixPostfix(int viewIndex, ref Matrix4x4 __result)
        {
            PatchRan = true;
            if (IsVanilla(out float kx, out float ky)) return;

            Matrix4x4 before = __result;
            __result.m00 *= kx;
            __result.m11 *= ky;

            if (ShouldLog(ref _loggedProj, kx, ky))
            {
                Plugin.Log.LogInfo(
                    $"XRPass.GetProjMatrix[eye={viewIndex}] kx={kx:F3} ky={ky:F3} | " +
                    $"before(m00={before.m00:F4}, m11={before.m11:F4}) -> " +
                    $"after(m00={__result.m00:F4}, m11={__result.m11:F4})");
            }
        }

        // stuff can pop out at the edges, prevent by widening culling
        private static void AssignCullingParamsPrefix(ref ScriptableCullingParameters cullingParams)
        {
            PatchRan = true;
            if (IsVanilla(out float kx, out float ky)) return;
            Matrix4x4 before = cullingParams.cullingMatrix;
            Matrix4x4 after = before;
            after.SetRow(0, before.GetRow(0) * kx);
            after.SetRow(1, before.GetRow(1) * ky);
            cullingParams.cullingMatrix = after;

            // planes need rebuilding
            GeometryUtility.CalculateFrustumPlanes(after, _planes);
            cullingParams.cullingPlaneCount = Math.Max(cullingParams.cullingPlaneCount, 6);
            for (int i = 0; i < 6; i++)
                cullingParams.SetCullingPlane(i, _planes[i]);

            if (ShouldLog(ref _loggedCull, kx, ky))
            {
                Plugin.Log.LogInfo(
                    $"XRPass.AssignCullingParams kx={kx:F3} ky={ky:F3} | " +
                    $"before(row0={before.GetRow(0).ToString("F3")}, row1={before.GetRow(1).ToString("F3")}) -> " +
                    $"after(row0={after.GetRow(0).ToString("F3")}, row1={after.GetRow(1).ToString("F3")})");
            }
        }

        private static bool IsVanilla(out float kx, out float ky)
        {
            kx = Plugin.CurrentKx;
            ky = Plugin.CurrentKy;
            return Mathf.Approximately(kx, 1f) && Mathf.Approximately(ky, 1f);
        }

        // true once per target and after the ease has actually landed
        private static bool ShouldLog(ref Vector2 logged, float kx, float ky)
        {
            float tx = Plugin.EffectiveTargetKx;
            float ty = Plugin.EffectiveTargetKy;

            if (!Mathf.Approximately(kx, tx) || !Mathf.Approximately(ky, ty)) return false;
            if (Mathf.Approximately(logged.x, tx) && Mathf.Approximately(logged.y, ty)) return false;

            logged = new Vector2(tx, ty);
            return true;
        }
    }
}
