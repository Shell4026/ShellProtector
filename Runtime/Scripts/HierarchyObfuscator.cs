#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Shell.Protector
{
    // Renames every GameObject below the avatar root and rewrites what refers to them by name: animation paths, avatar
    // masks, VRCAnimatorPlayAudio source paths and the root Animator's Avatar. It runs last in the NDMF build, because
    // tools before it (Modular Avatar, VRCFury, optimizers) find objects by name and add clips with the original paths.
    // A name maps to the same new name everywhere, so a path maps segment by segment, whatever animator it is relative to.
    public sealed class HierarchyObfuscator
    {
        const string ClipSuffix = "_hierarchy";
        // MMD worlds animate the blendshapes of the root's "Body" by path.
        const string MmdBody = "Body";

        readonly GameObject avatar;
        readonly ClipCopies copies;
        readonly OutputPaths paths;
        readonly AssetWriter writer;
        readonly Dictionary<string, string> names = new Dictionary<string, string>(); // original, obfuscated
        readonly HashSet<string> preserved = new HashSet<string>();
        readonly Dictionary<Transform, string> originalNames = new Dictionary<Transform, string>();
        readonly Dictionary<AnimationClip, AnimationClip> clips = new Dictionary<AnimationClip, AnimationClip>();
        readonly Dictionary<AvatarMask, AvatarMask> masks = new Dictionary<AvatarMask, AvatarMask>();
        readonly HashSet<Motion> visitedTrees = new HashSet<Motion>();

        HierarchyObfuscator(GameObject avatar, ClipCopies copies, OutputPaths paths, AssetWriter writer)
        {
            this.avatar = avatar;
            this.copies = copies;
            this.paths = paths;
            this.writer = writer;
        }

        // Returns the number of renamed objects, or 0 if the avatar was left as it was.
        public static int Obfuscate(GameObject avatar, bool preserveMmd, ClipCopies copies, OutputPaths paths, AssetWriter writer)
        {
            if (avatar == null)
                return 0;
            return new HierarchyObfuscator(avatar, copies, paths, writer).Run(preserveMmd);
        }

        int Run(bool preserveMmd)
        {
            Transform root = avatar.transform;
            if (preserveMmd && root.Find(MmdBody) != null)
                preserved.Add(MmdBody);

            // A child Animator's controller is relative to it and isn't rewritten, so the names below it stay.
            foreach (Animator nested in avatar.GetComponentsInChildren<Animator>(true))
            {
                if (nested.transform == root)
                    continue;
                foreach (Transform t in nested.GetComponentsInChildren<Transform>(true))
                {
                    if (t != nested.transform)
                        preserved.Add(t.name);
                }
            }

            Animator animator = avatar.GetComponent<Animator>();
            var humanBones = new Dictionary<HumanBodyBones, Transform>();
            Transform armature = null;
            if (animator != null && animator.avatar != null && animator.avatar.isValid && animator.avatar.isHuman)
            {
                for (HumanBodyBones bone = 0; bone < HumanBodyBones.LastBone; ++bone)
                {
                    Transform t = animator.GetBoneTransform(bone);
                    if (t != null)
                        humanBones.Add(bone, t);
                }
                if (humanBones.TryGetValue(HumanBodyBones.Hips, out Transform hips))
                {
                    armature = hips;
                    while (armature.parent != null && armature.parent != root)
                        armature = armature.parent;
                    if (armature.parent != root)
                        armature = null;
                }
            }

            foreach (Transform t in avatar.GetComponentsInChildren<Transform>(true))
            {
                if (t == root)
                    continue;
                originalNames.Add(t, t.name);
                t.name = Map(t.name);
            }

            if (animator != null && !RebuildAvatar(animator, armature, humanBones))
            {
                Restore();
                return 0;
            }

            var controllers = new HashSet<AnimatorController>();
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor != null)
            {
                var layers = (descriptor.baseAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                    .Concat(descriptor.specialAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>());
                foreach (var layer in layers)
                {
                    if (layer.animatorController is AnimatorController ac)
                        controllers.Add(ac);
                    else if (layer.animatorController != null)
                        Debug.LogWarningFormat("[ShellProtector] {0} isn't an AnimatorController, so its animation paths keep the original names.", layer.animatorController.name);
                }
            }

            // Masks are created before any clip is edited: CreateAsset can discard unsaved edits of a new clip (ClipCopies).
            copies.SaveDirty();
            foreach (AnimatorController controller in controllers)
                RewriteMasks(controller);
            foreach (AnimatorController controller in controllers)
                RewriteController(controller);
            copies.SaveAll(paths, writer);

            return originalNames.Count;
        }

        string Map(string name)
        {
            if (string.IsNullOrEmpty(name) || preserved.Contains(name))
                return name;
            if (!names.TryGetValue(name, out string obfuscated))
            {
                obfuscated = GUID.Generate().ToString();
                names.Add(name, obfuscated);
            }
            return obfuscated;
        }

        string MapPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            string[] segments = path.Split('/');
            for (int i = 0; i < segments.Length; ++i)
                segments[i] = Map(segments[i]);
            return string.Join("/", segments);
        }

        void Restore()
        {
            foreach (var pair in originalNames)
            {
                if (pair.Key != null)
                    pair.Key.name = pair.Value;
            }
        }

        // Unity checks each skeleton bone's parent against this internal name (set by the model importer), so it is renamed
        // along with the bones.
        static readonly FieldInfo SkeletonParentName = typeof(SkeletonBone).GetField("parentName", BindingFlags.Instance | BindingFlags.NonPublic);

        // Unity builds an Avatar by looking its skeleton up by name, so it has to be built again with the new names.
        bool RebuildAvatar(Animator animator, Transform armature, Dictionary<HumanBodyBones, Transform> humanBones)
        {
            Avatar original = animator.avatar;
            if (original == null || !original.isValid)
                return true;

            Avatar rebuilt;
            if (original.isHuman)
            {
                HumanDescription description = original.humanDescription;
                SkeletonBone[] skeleton = description.skeleton.ToArray();
                // The first entry is the model's root, named as it was at import (an FBX's file name), not as the avatar is now.
                string rootName = skeleton.Length > 0 ? skeleton[0].name : null;
                for (int i = 0; i < skeleton.Length; ++i)
                {
                    skeleton[i].name = i == 0 ? avatar.name : Map(skeleton[i].name);
                    if (SkeletonParentName != null)
                    {
                        object bone = skeleton[i];
                        string parent = (string)SkeletonParentName.GetValue(bone);
                        if (!string.IsNullOrEmpty(parent))
                        {
                            SkeletonParentName.SetValue(bone, parent == rootName ? avatar.name : Map(parent));
                            skeleton[i] = (SkeletonBone)bone;
                        }
                    }
                }
                HumanBone[] human = description.human.ToArray();
                for (int i = 0; i < human.Length; ++i)
                    human[i].boneName = Map(human[i].boneName);
                description.skeleton = skeleton;
                description.human = human;

                // Other root children can hold objects named like bones (an outfit's own armature), and BuildHumanAvatar
                // takes the first match. They are moved out while it runs, without changing their local transforms.
                var moved = new List<(Transform child, int index)>();
                Transform root = avatar.transform;
                if (armature != null)
                {
                    for (int i = 0; i < root.childCount; ++i)
                    {
                        Transform child = root.GetChild(i);
                        if (child != armature)
                            moved.Add((child, i));
                    }
                    foreach (var (child, _) in moved)
                        child.SetParent(null, false);
                }
                try
                {
                    rebuilt = AvatarBuilder.BuildHumanAvatar(avatar, description);
                }
                finally
                {
                    foreach (var (child, index) in moved)
                    {
                        child.SetParent(root, false);
                        child.SetSiblingIndex(index);
                    }
                }
            }
            else
            {
                rebuilt = AvatarBuilder.BuildGenericAvatar(avatar, "");
            }

            if (rebuilt == null || !rebuilt.isValid || rebuilt.isHuman != original.isHuman)
            {
                Debug.LogErrorFormat(avatar, "[ShellProtector] The Avatar of {0} couldn't be rebuilt with the obfuscated names, so the hierarchy keeps its names.", avatar.name);
                return false;
            }

            rebuilt.name = GUID.Generate().ToString();
            animator.avatar = rebuilt;
            animator.Rebind();
            foreach (var pair in humanBones)
            {
                if (animator.GetBoneTransform(pair.Key) != pair.Value)
                {
                    Debug.LogErrorFormat(avatar, "[ShellProtector] The rebuilt Avatar of {0} maps {1} to another object, so the hierarchy keeps its names.", avatar.name, pair.Key);
                    animator.avatar = original;
                    animator.Rebind();
                    Object.DestroyImmediate(rebuilt);
                    return false;
                }
            }
            writer.CreateAssetInFolder(rebuilt, paths.Folders.AvatarGuid, "avatar.asset");
            return true;
        }

        void RewriteMasks(AnimatorController controller)
        {
            AnimatorControllerLayer[] layers = controller.layers;
            bool changed = false;
            foreach (AnimatorControllerLayer layer in layers)
            {
                AvatarMask mask = RewriteMask(layer.avatarMask);
                if (mask != layer.avatarMask)
                {
                    layer.avatarMask = mask;
                    changed = true;
                }
            }
            if (changed)
            {
                controller.layers = layers;
                EditorUtility.SetDirty(controller);
            }
        }

        AvatarMask RewriteMask(AvatarMask mask)
        {
            if (mask == null)
                return null;
            if (masks.TryGetValue(mask, out AvatarMask done))
                return done;

            bool changes = false;
            for (int i = 0; i < mask.transformCount && !changes; ++i)
                changes = MapPath(mask.GetTransformPath(i)) != mask.GetTransformPath(i);
            if (!changes)
            {
                masks.Add(mask, mask);
                return mask;
            }

            AvatarMask copy = Object.Instantiate(mask);
            copy.name = mask.name;
            for (int i = 0; i < copy.transformCount; ++i)
                copy.SetTransformPath(i, MapPath(copy.GetTransformPath(i)));
            writer.CreateAssetInFolder(copy, paths.Folders.AnimGuid, (string.IsNullOrEmpty(mask.name) ? "mask" : mask.name) + ClipSuffix + ".mask");
            masks.Add(mask, copy);
            return copy;
        }

        void RewriteController(AnimatorController controller)
        {
            AnimatorControllerLayer[] layers = controller.layers;
            bool layersChanged = false;
            foreach (AnimatorControllerLayer layer in layers)
            {
                if (layer.stateMachine != null)
                    RewriteStateMachine(layer.stateMachine);

                // A synced layer keeps its own motions for the states of the layer it follows.
                if (layer.syncedLayerIndex >= 0 && layer.syncedLayerIndex < layers.Length && layers[layer.syncedLayerIndex].stateMachine != null)
                {
                    foreach (AnimatorState state in AllStates(layers[layer.syncedLayerIndex].stateMachine))
                    {
                        Motion motion = layer.GetOverrideMotion(state);
                        Motion rewritten = RewriteMotion(motion);
                        if (rewritten != motion)
                        {
                            layer.SetOverrideMotion(state, rewritten);
                            layersChanged = true;
                        }
                    }
                }
            }
            if (layersChanged)
                controller.layers = layers;
            EditorUtility.SetDirty(controller);
        }

        static IEnumerable<AnimatorState> AllStates(AnimatorStateMachine stateMachine)
        {
            foreach (ChildAnimatorState child in stateMachine.states)
                yield return child.state;
            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
            {
                foreach (AnimatorState state in AllStates(child.stateMachine))
                    yield return state;
            }
        }

        void RewriteStateMachine(AnimatorStateMachine stateMachine)
        {
            RewriteBehaviours(stateMachine.behaviours);
            foreach (ChildAnimatorState child in stateMachine.states)
            {
                AnimatorState state = child.state;
                Motion rewritten = RewriteMotion(state.motion);
                if (rewritten != state.motion)
                    state.motion = rewritten;
                RewriteBehaviours(state.behaviours);
            }
            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
                RewriteStateMachine(child.stateMachine);
        }

        void RewriteBehaviours(StateMachineBehaviour[] behaviours)
        {
            foreach (StateMachineBehaviour behaviour in behaviours)
            {
                if (behaviour is VRCAnimatorPlayAudio playAudio && !string.IsNullOrEmpty(playAudio.SourcePath))
                {
                    string mapped = MapPath(playAudio.SourcePath);
                    if (mapped != playAudio.SourcePath)
                    {
                        playAudio.SourcePath = mapped;
                        EditorUtility.SetDirty(playAudio);
                    }
                }
            }
        }

        // Blend trees are changed in place, like the blendshape obfuscation does: the build's controllers are copies.
        Motion RewriteMotion(Motion motion)
        {
            if (motion is AnimationClip clip)
                return RewriteClip(clip);
            if (motion is BlendTree tree)
            {
                if (!visitedTrees.Add(tree))
                    return tree;
                ChildMotion[] children = tree.children;
                bool changed = false;
                for (int i = 0; i < children.Length; ++i)
                {
                    Motion rewritten = RewriteMotion(children[i].motion);
                    if (rewritten != children[i].motion)
                    {
                        children[i].motion = rewritten;
                        changed = true;
                    }
                }
                if (changed)
                {
                    tree.children = children;
                    EditorUtility.SetDirty(tree);
                }
            }
            return motion;
        }

        AnimationClip RewriteClip(AnimationClip clip)
        {
            if (clip == null)
                return null;
            if (clips.TryGetValue(clip, out AnimationClip done))
                return done;

            EditorCurveBinding[] floatBindings = AnimationUtility.GetCurveBindings(clip).Where(b => MapPath(b.path) != b.path).ToArray();
            EditorCurveBinding[] objectBindings = AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => MapPath(b.path) != b.path).ToArray();
            if (floatBindings.Length == 0 && objectBindings.Length == 0)
            {
                clips.Add(clip, clip);
                return clip;
            }

            AnimationClip writable = copies.GetWritable(clip, ClipSuffix, paths);
            if (floatBindings.Length > 0)
            {
                AnimationCurve[] curves = floatBindings.Select(b => AnimationUtility.GetEditorCurve(writable, b)).ToArray();
                AnimationUtility.SetEditorCurves(writable, floatBindings, new AnimationCurve[floatBindings.Length]);
                AnimationUtility.SetEditorCurves(writable, floatBindings.Select(Remap).ToArray(), curves);
            }
            if (objectBindings.Length > 0)
            {
                ObjectReferenceKeyframe[][] curves = objectBindings.Select(b => AnimationUtility.GetObjectReferenceCurve(writable, b)).ToArray();
                AnimationUtility.SetObjectReferenceCurves(writable, objectBindings, new ObjectReferenceKeyframe[objectBindings.Length][]);
                AnimationUtility.SetObjectReferenceCurves(writable, objectBindings.Select(Remap).ToArray(), curves);
            }

            clips[clip] = writable;
            clips[writable] = writable;
            return writable;
        }

        EditorCurveBinding Remap(EditorCurveBinding binding)
        {
            binding.path = MapPath(binding.path);
            return binding;
        }
    }
}
#endif
