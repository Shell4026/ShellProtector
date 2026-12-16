#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Shell.Protector
{
    // The clips a build copied before changing them. A clip is copied once, and its copy is changed in place by the later
    // steps, so the blendshape obfuscation and the material swap rewrite never copy each other's copies.
    // New copies stay in memory until SaveAll creates their assets, because CreateAsset on the next clip can discard
    // unsaved curve edits on an earlier newly created clip.
    public sealed class ClipCopies
    {
        readonly Dictionary<AnimationClip, AnimationClip> copies = new Dictionary<AnimationClip, AnimationClip>(); // original, copy
        readonly HashSet<AnimationClip> created = new HashSet<AnimationClip>();
        readonly List<(AnimationClip clip, string fileName)> pending = new List<(AnimationClip, string)>();
        readonly HashSet<AnimationClip> dirty = new HashSet<AnimationClip>();
        bool keepInMemory;

        // For NDMF's PlatformFinish pass. Optimizers (Avatar Optimizer) have replaced materials with in-memory copies by
        // then, and an asset saves a reference to an in-memory object as null; the next import reloads the clip from disk,
        // so a material swap turns into None. The controllers are NDMF's own by then (its CheckMipStreamingPass commits
        // them), and NDMF saves the in-memory copies with them when the build ends. Not for the Optimizing pass: there the
        // FX is the controller VRCFury saved as an asset, and every material is still an asset.
        // A copy an earlier pass saved as an asset is copied again before it changes.
        public void KeepInMemory() => keepInMemory = true;

        public AnimationClip GetWritable(AnimationClip clip, string suffix, OutputPaths paths)
        {
            AnimationClip source = copies.TryGetValue(clip, out AnimationClip existing) ? existing : clip;
            bool persistent = EditorUtility.IsPersistent(source);
            if (created.Contains(source) && !(keepInMemory && persistent))
            {
                if (persistent)
                    dirty.Add(source);
                return source;
            }

            AnimationClip copy = Object.Instantiate(source);
            copy.name = source.name;
            if (created.Contains(source))
            {
                foreach (AnimationClip original in new List<AnimationClip>(copies.Keys))
                {
                    if (copies[original] == source)
                        copies[original] = copy;
                }
                copies[source] = copy;
            }
            copies[clip] = copy;
            created.Add(copy);
            if (!keepInMemory)
                pending.Add((copy, paths.AnimationClipName(clip, suffix)));
            return copy;
        }

        // Flush edited persistent copies before any later CreateAsset runs.
        public void SaveDirty()
        {
            foreach (AnimationClip clip in dirty)
            {
                if (clip == null)
                    continue;
                EditorUtility.SetDirty(clip);
                AssetDatabase.SaveAssetIfDirty(clip);
            }
            dirty.Clear();
        }

        public void SaveAll(OutputPaths paths, AssetWriter writer)
        {
            SaveDirty();
            foreach (var (clip, fileName) in pending)
                writer.CreateAssetInFolder(clip, paths.Folders.AnimGuid, fileName);
            pending.Clear();
        }
    }
}
#endif
