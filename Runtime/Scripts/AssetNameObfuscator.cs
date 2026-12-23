#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Object = UnityEngine.Object;

namespace Shell.Protector
{
    // Gives the assets an uploaded avatar carries meaningless names. It runs at the end of the NDMF build, so assets the
    // build made (in memory, in this avatar's output folder, or in NDMF's temporary folder) are renamed where they are.
    // The user's own materials, clips, masks, blend trees and menus are cheap to copy, so the avatar gets renamed copies;
    // the user's textures, meshes and audio would cost a full copy each and keep their names. Shaders keep theirs:
    // VRChat's Safety fallback picks a fallback shader by name.
    public sealed class AssetNameObfuscator
    {
        // NDMF saves the assets a build made here when the build ends (older versions used the Assets folder).
        static readonly string[] NdmfAssetRoots = { "Packages/nadena.dev.ndmf/__Generated/", "Assets/ZZZ_GeneratedAssets_" };
        // VRChat swaps the SDK's proxy_ animations for its own (standing, sitting, AFK, …), so they keep their names, and no
        // asset of the VRChat SDK is copied.
        const string ProxyPrefix = "proxy_";
        const string VrcSdkRoot = "Packages/com.vrchat.";

        readonly OutputPaths paths;
        readonly HashSet<Object> named = new HashSet<Object>();
        readonly Dictionary<Object, Object> copies = new Dictionary<Object, Object>();
        readonly HashSet<AnimatorStateMachine> visitedMachines = new HashSet<AnimatorStateMachine>();
        readonly HashSet<VRCExpressionsMenu> visitedMenus = new HashSet<VRCExpressionsMenu>();
        int renamed;

        AssetNameObfuscator(OutputPaths paths)
        {
            this.paths = paths;
        }

        // Returns the number of renamed or copied assets.
        public static int Obfuscate(GameObject avatar, OutputPaths paths)
        {
            if (avatar == null)
                return 0;
            return new AssetNameObfuscator(paths).Run(avatar);
        }

        int Run(GameObject avatar)
        {
            var controllers = new List<AnimatorController>();
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor != null)
            {
                descriptor.baseAnimationLayers = RewriteLayers(descriptor.baseAnimationLayers, controllers);
                descriptor.specialAnimationLayers = RewriteLayers(descriptor.specialAnimationLayers, controllers);
                descriptor.expressionParameters = Name(descriptor.expressionParameters);
                descriptor.expressionsMenu = NameMenu(descriptor.expressionsMenu);
                EditorUtility.SetDirty(descriptor);
            }
            var rewritten = controllers.Where(RewriteController).ToList();

            // After the controllers: every clip left in them is now renamed in place or a copy, so material swaps can be
            // pointed at the material copies.
            var clips = rewritten.SelectMany(c => c.animationClips).Where(IsWritable).Distinct().ToList();
            var materials = new HashSet<Material>();
            foreach (Renderer renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                Material[] slots = renderer.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < slots.Length; ++i)
                {
                    Material material = Name(slots[i]);
                    changed |= material != slots[i];
                    slots[i] = material;
                    if (material != null)
                        materials.Add(material);
                }
                if (changed)
                    renderer.sharedMaterials = slots;
                if (renderer is ParticleSystemRenderer particles && particles.trailMaterial != null)
                {
                    particles.trailMaterial = Name(particles.trailMaterial);
                    materials.Add(particles.trailMaterial);
                }
            }
            foreach (AnimationClip clip in clips)
                RewriteMaterialSwaps(clip, materials);

            foreach (Material material in materials)
            {
                foreach (string property in material.GetTexturePropertyNames())
                    RenameInPlace(material.GetTexture(property));
            }
            foreach (SkinnedMeshRenderer skinned in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                RenameInPlace(skinned.sharedMesh);
            foreach (MeshFilter filter in avatar.GetComponentsInChildren<MeshFilter>(true))
                RenameInPlace(filter.sharedMesh);
            return renamed;
        }

        static string NewName() => GUID.Generate().ToString();

        bool IsBuildOwned(string path)
        {
            if (path.StartsWith(paths.Avatar + "/", StringComparison.Ordinal))
                return !path.StartsWith(paths.Shader + "/", StringComparison.Ordinal);
            return IsNdmfAsset(path);
        }

        internal static bool IsNdmfAsset(string path)
        {
            return NdmfAssetRoots.Any(root => path.StartsWith(root, StringComparison.Ordinal));
        }

        static bool IsVrcSdkAsset(Object asset)
        {
            return EditorUtility.IsPersistent(asset) && AssetDatabase.GetAssetPath(asset).StartsWith(VrcSdkRoot, StringComparison.Ordinal);
        }

        bool IsWritable(AnimationClip clip)
        {
            if (clip == null || IsProxy(clip))
                return false;
            return !EditorUtility.IsPersistent(clip) || IsBuildOwned(AssetDatabase.GetAssetPath(clip));
        }

        static bool IsProxy(AnimationClip clip) => clip.name.StartsWith(ProxyPrefix, StringComparison.Ordinal) || IsVrcSdkAsset(clip);

        // Renames an asset the build made; returns false for the user's own assets.
        bool RenameInPlace(Object asset)
        {
            if (asset == null || asset is Shader || named.Contains(asset))
                return true;
            if (EditorUtility.IsPersistent(asset))
            {
                string path = AssetDatabase.GetAssetPath(asset);
                if (!IsBuildOwned(path))
                    return false;
                if (AssetDatabase.IsMainAsset(asset))
                {
                    // The main object of a native asset is named by its file.
                    string error = AssetDatabase.RenameAsset(path, NewName());
                    if (!string.IsNullOrEmpty(error))
                    {
                        Debug.LogWarningFormat(asset, "[ShellProtector] {0} keeps its name: {1}", path, error);
                        return false;
                    }
                }
                else
                {
                    asset.name = NewName();
                    EditorUtility.SetDirty(asset);
                }
            }
            else
            {
                asset.name = NewName();
            }
            named.Add(asset);
            ++renamed;
            return true;
        }

        // A renamed asset, or a renamed copy of the user's own. NDMF saves the copies with the avatar.
        T Name<T>(T asset) where T : Object
        {
            if (asset == null || named.Contains(asset))
                return asset;
            if (copies.TryGetValue(asset, out Object done))
                return (T)done;
            if (IsVrcSdkAsset(asset) || RenameInPlace(asset))
                return asset;

            T copy = Object.Instantiate(asset);
            copy.name = NewName();
            copies.Add(asset, copy);
            named.Add(copy);
            ++renamed;
            return copy;
        }

        VRCAvatarDescriptor.CustomAnimLayer[] RewriteLayers(VRCAvatarDescriptor.CustomAnimLayer[] layers, List<AnimatorController> controllers)
        {
            if (layers == null)
                return null;
            for (int i = 0; i < layers.Length; ++i)
            {
                layers[i].mask = Name(layers[i].mask);
                if (layers[i].animatorController is AnimatorController controller && !controllers.Contains(controller))
                    controllers.Add(controller);
            }
            return layers;
        }

        // Modular Avatar cloned the playable layers in Resolving. A controller that is still the user's asset is left as it is.
        bool RewriteController(AnimatorController controller)
        {
            if (EditorUtility.IsPersistent(controller) && !IsBuildOwned(AssetDatabase.GetAssetPath(controller)))
            {
                Debug.LogWarningFormat(controller, "[ShellProtector] {0} is the project's own controller, so its names are kept.", controller.name);
                return false;
            }
            RenameInPlace(controller);

            AnimatorControllerLayer[] layers = controller.layers;
            foreach (AnimatorControllerLayer layer in layers)
            {
                layer.name = NewName();
                layer.avatarMask = Name(layer.avatarMask);
                if (layer.stateMachine != null)
                    RewriteStateMachine(layer.stateMachine);
            }
            foreach (AnimatorControllerLayer layer in layers)
            {
                if (layer.syncedLayerIndex < 0 || layer.syncedLayerIndex >= layers.Length || layers[layer.syncedLayerIndex].stateMachine == null)
                    continue;
                foreach (AnimatorState state in AllStates(layers[layer.syncedLayerIndex].stateMachine))
                {
                    Motion motion = layer.GetOverrideMotion(state);
                    Motion target = NameMotion(motion);
                    if (target != motion)
                        layer.SetOverrideMotion(state, target);
                }
            }
            controller.layers = layers;
            EditorUtility.SetDirty(controller);
            return true;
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
            if (!visitedMachines.Add(stateMachine))
                return;
            stateMachine.name = NewName();
            foreach (ChildAnimatorState child in stateMachine.states)
            {
                AnimatorState state = child.state;
                state.name = NewName();
                Motion motion = NameMotion(state.motion);
                if (motion != state.motion)
                    state.motion = motion;
            }
            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
                RewriteStateMachine(child.stateMachine);
        }

        Motion NameMotion(Motion motion)
        {
            if (motion is AnimationClip clip)
                return IsProxy(clip) ? clip : Name(clip);
            if (motion is BlendTree tree)
            {
                bool visited = named.Contains(tree) || copies.ContainsKey(tree);
                BlendTree target = Name(tree);
                if (visited)
                    return target;
                ChildMotion[] children = target.children;
                for (int i = 0; i < children.Length; ++i)
                    children[i].motion = NameMotion(children[i].motion);
                target.children = children;
                EditorUtility.SetDirty(target);
                return target;
            }
            return motion;
        }

        void RewriteMaterialSwaps(AnimationClip clip, HashSet<Material> materials)
        {
            foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                ObjectReferenceKeyframe[] keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                bool changed = false;
                for (int i = 0; i < keys.Length; ++i)
                {
                    if (!(keys[i].value is Material material))
                        continue;
                    Material target = Name(material);
                    materials.Add(target);
                    if (target != material)
                    {
                        keys[i].value = target;
                        changed = true;
                    }
                }
                if (changed)
                {
                    AnimationUtility.SetObjectReferenceCurve(clip, binding, keys);
                    EditorUtility.SetDirty(clip);
                }
            }
        }

        VRCExpressionsMenu NameMenu(VRCExpressionsMenu menu)
        {
            if (menu == null)
                return null;
            VRCExpressionsMenu target = Name(menu);
            if (!visitedMenus.Add(target) || target.controls == null)
                return target;
            foreach (var control in target.controls)
            {
                if (control != null && control.subMenu != null)
                    control.subMenu = NameMenu(control.subMenu);
            }
            EditorUtility.SetDirty(target);
            return target;
        }
    }
}
#endif
