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

        public AnimationClip GetWritable(AnimationClip clip, string suffix, OutputPaths paths)
        {
            if (created.Contains(clip))
            {
                if (EditorUtility.IsPersistent(clip))
                    dirty.Add(clip);
                return clip;
            }
            if (copies.TryGetValue(clip, out AnimationClip copy))
            {
                if (EditorUtility.IsPersistent(copy))
                    dirty.Add(copy);
                return copy;
            }

            copy = Object.Instantiate(clip);
            copy.name = clip.name;
            copies.Add(clip, copy);
            created.Add(copy);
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
