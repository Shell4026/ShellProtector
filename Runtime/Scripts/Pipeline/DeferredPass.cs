#if UNITY_EDITOR
using System;
using System.Linq;
using UnityEngine;

namespace Shell.Protector
{
    // What the NDMF build's Transforming pass leaves for Optimizing (after VRCFury, before AAO) and PlatformFinish
    // (after optimizers and tools that validate blendshapes by their original names).
    public sealed class DeferredPass
    {
        readonly BuildSettings settings;
        readonly BuildResult result;
        // Taken while the renderers still exist: a renderer that is gone by the PlatformFinish phase has no name anymore.
        readonly string[] rendererNames;

        public DeferredPass(BuildSettings settings, BuildResult result)
        {
            this.settings = settings;
            this.result = result;
            settings.ObfuscationRenderers.RemoveAll(r => r == null);
            rendererNames = settings.ObfuscationRenderers.Select(r => r.name).ToArray();
        }

        public void RunMaterialRewrites(GameObject avatar, Func<Material, Material> originalOf = null)
        {
            Pipeline.RunDeferredMaterialRewrites(avatar, settings, result, originalOf);
        }

        public void Run(GameObject avatar, Func<Material, Material> originalOf = null)
        {
            // Avatar Optimizer's automatic mesh merging replaces the renderers it merges, and their blendshapes would
            // silently keep their names.
            for (int i = 0; i < rendererNames.Length; ++i)
            {
                if (settings.ObfuscationRenderers[i] == null)
                    Debug.LogWarningFormat("[ShellProtector] {0} was removed during the build before its blendshapes were obfuscated, so they keep their names. If Avatar Optimizer merged it, exclude it in Trace and Optimize.", rendererNames[i]);
            }
            Pipeline.RunDeferredPass(avatar, settings, result, originalOf);
        }
    }
}
#endif
