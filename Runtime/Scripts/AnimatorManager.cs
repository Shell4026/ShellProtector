#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;

namespace Shell.Protector
{
    public class AnimatorManager : ScriptableObject
    {
        // Returns null if a controller can't be copied, because the build would then edit the original.
        public static AnimatorController[] DuplicateAnimators(RuntimeAnimatorController[] animators, OutputPaths paths, AssetWriter writer)
        {
            var targetPaths = new Dictionary<string, string>();
            var duplicatedAnimators = new AnimatorController[animators.Length];
            var copiedBlendTrees = new HashSet<AnimatorController>();

            for (int i = 0; i < animators.Length; ++i)
            {
                if (!(animators[i] is AnimatorController animator))
                    continue;

                string sourcePath = AssetDatabase.GetAssetPath(animator);
                if (string.IsNullOrEmpty(sourcePath))
                {
                    Debug.LogErrorFormat("[ShellProtector] The animator {0} isn't saved as an asset, so it can't be copied.", animator.name);
                    return null;
                }

                if (!targetPaths.TryGetValue(sourcePath, out string targetPath))
                {
                    // CopyAsset copies the file, so unsaved changes have to be written first.
                    AssetDatabase.SaveAssetIfDirty(animator);

                    if (!writer.CopyAssetToFolder(sourcePath, paths.Folders.AnimGuid, paths.ControllerName(animator), out targetPath))
                    {
                        Debug.LogErrorFormat("[ShellProtector] Failed to copy the animator {0}.", animator.name);
                        return null;
                    }
                    targetPaths.Add(sourcePath, targetPath);
                }

                AnimatorController copy = LoadCopy(animator, targetPath);
                if (copy == null)
                {
                    Debug.LogErrorFormat("[ShellProtector] Failed to load the copy of the animator {0}.", animator.name);
                    return null;
                }

                if (copiedBlendTrees.Add(copy))
                    CopyExternalBlendTrees(copy);
                duplicatedAnimators[i] = copy;
            }

            return duplicatedAnimators;
        }

        // CopyAsset keeps local IDs, so a controller stored inside another asset is found in the copy by its ID.
        static AnimatorController LoadCopy(AnimatorController source, string targetPath)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(source, out string _, out long sourceId))
                return null;

            return AssetDatabase.LoadAllAssetsAtPath(targetPath).OfType<AnimatorController>().FirstOrDefault(c =>
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(c, out string _, out long id) && id == sourceId);
        }

        // Blend trees saved in their own asset (locomotion trees, CGE's trees) aren't copied with the controller file,
        // so the build would change the original's animations.
        static void CopyExternalBlendTrees(AnimatorController controller)
        {
            string path = AssetDatabase.GetAssetPath(controller);
            var copies = new Dictionary<BlendTree, BlendTree>();
            RewriteLayerMotions(controller, motion => motion is BlendTree tree ? CopyExternalBlendTree(tree, path, copies) : motion);
        }

        internal static void RewriteLayerMotions(AnimatorController controller, System.Func<Motion, Motion> rewrite, bool skipKeyLayers = false)
        {
            var layers = controller.layers;
            bool changed = false;
            foreach (var layer in layers)
            {
                if (skipKeyLayers && IsKeyLayer(layer))
                    continue;

                if (layer.stateMachine != null)
                {
                    foreach (var state in AllStates(layer.stateMachine))
                    {
                        Motion motion = rewrite(state.motion);
                        if (motion == state.motion)
                            continue;
                        state.motion = motion;
                        EditorUtility.SetDirty(state);
                    }
                }

                // A synced layer can replace the clip of any state on the source layer.
                int index = layer.syncedLayerIndex;
                if (index < 0 || index >= layers.Length || layers[index].stateMachine == null)
                    continue;
                foreach (var state in AllStates(layers[index].stateMachine))
                {
                    Motion original = layer.GetOverrideMotion(state);
                    Motion motion = rewrite(original);
                    if (motion == original)
                        continue;
                    layer.SetOverrideMotion(state, motion);
                    changed = true;
                }
            }
            if (changed)
            {
                controller.layers = layers;
                EditorUtility.SetDirty(controller);
            }
        }

        internal static IEnumerable<AnimatorState> AllStates(AnimatorStateMachine stateMachine)
        {
            foreach (var child in stateMachine.states)
                yield return child.state;
            foreach (var child in stateMachine.stateMachines)
                foreach (var state in AllStates(child.stateMachine))
                    yield return state;
        }

        static BlendTree CopyExternalBlendTree(BlendTree tree, string path, Dictionary<BlendTree, BlendTree> copies)
        {
            if (copies.TryGetValue(tree, out BlendTree copy))
                return copy;

            copy = tree;
            if (AssetDatabase.GetAssetPath(tree) != path)
            {
                // Instantiate trips an engine assertion on blend trees, so the copy is made field by field.
                copy = new BlendTree();
                EditorUtility.CopySerialized(tree, copy);
                copy.hideFlags = HideFlags.HideInHierarchy;
                AssetDatabase.AddObjectToAsset(copy, path);
            }
            copies.Add(tree, copy);

            ChildMotion[] children = copy.children;
            bool changed = false;
            for (int i = 0; i < children.Length; ++i)
            {
                if (!(children[i].motion is BlendTree child))
                    continue;

                BlendTree childCopy = CopyExternalBlendTree(child, path, copies);
                if (childCopy == child)
                    continue;

                children[i].motion = childCopy;
                changed = true;
            }
            if (changed)
                copy.children = children;

            return copy;
        }

        public static string GetKeyLayerName(UserKey key) => key.ObfuscateParameter("layer_key");
        public static string GetMuxLayerName(UserKey key) => key.ObfuscateParameter("layer_mux");
        public static string GetDemuxLayerName(UserKey key) => key.ObfuscateParameter("layer_demux");
        public static string GetKeyWeightName(UserKey key) => key.ObfuscateParameter("key_weight");
        public static string GetDecoyParamName(int index, UserKey key) => key.ObfuscateParameter("decoy_" + index);
        public static string GetKeyClipName(int keyIndex, bool secondKeyClip, UserKey key) =>
            key.ObfuscateParameter("clip_" + keyIndex + (secondKeyClip ? "_b" : "_a")) + ".anim";
        public static string GetDecoyClipName(int decoyIndex, bool secondKeyClip, UserKey key) =>
            key.ObfuscateParameter("dclip_" + decoyIndex + (secondKeyClip ? "_b" : "_a")) + ".anim";

        public static void CreateKeyAnimations(string animationDir, OutputPaths paths, AssetWriter writer, GameObject[] objs, UserKey key = null, ShaderObfuscation obfuscation = null, Transform avatarRoot = null)
        {
            obfuscation = obfuscation ?? ShaderObfuscation.Identity;
            /*
            if (key == null)
            {
                string[] files = Directory.GetFiles(animationDir);
                foreach (string file in files)
                {
                    string filename = Path.GetFileName(file);
                    if (!filename.Contains(".anim") || filename.Contains("dummy"))
                        continue;

                    if (!writer.CopyAssetToFolder(file, paths.Folders.AnimGuid, filename, out string path))
                        continue;
                    AnimationClip clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
                    if (clip == null)
                        continue;

                    Match match = Regex.Match(filename, "key(\\d+).*?\\.anim");
                    int n = match.Success ? int.Parse(match.Groups[1].ToString()) : 0;
                    bool second = filename.Contains("_");
                    foreach (var obj in objs)
                        AddKeyCurve(clip, obj, obfuscation.GetKeyProperty(n), second, obfuscation.IsKeyInverted(n), obfuscation.GetKeyBias(n));
                }
                return;
            }
            */

            for (int n = 0; n < ShaderObfuscation.KeyCount; ++n)
            {
                CreateAnimatedPropertyClip(paths, writer, objs, avatarRoot, GetKeyClipName(n, false, key), obfuscation.GetKeyProperty(n), false, obfuscation.IsKeyInverted(n), obfuscation.GetKeyBias(n));
                CreateAnimatedPropertyClip(paths, writer, objs, avatarRoot, GetKeyClipName(n, true, key), obfuscation.GetKeyProperty(n), true, obfuscation.IsKeyInverted(n), obfuscation.GetKeyBias(n));
            }
            for (int d = 0; d < obfuscation.DecoyKeyCount; ++d)
            {
                CreateAnimatedPropertyClip(paths, writer, objs, avatarRoot, GetDecoyClipName(d, false, key), obfuscation.GetDecoyKeyProperty(d), false, obfuscation.IsDecoyInverted(d), obfuscation.GetDecoyBias(d));
                CreateAnimatedPropertyClip(paths, writer, objs, avatarRoot, GetDecoyClipName(d, true, key), obfuscation.GetDecoyKeyProperty(d), true, obfuscation.IsDecoyInverted(d), obfuscation.GetDecoyBias(d));
            }
        }

        static void CreateAnimatedPropertyClip(OutputPaths paths, AssetWriter writer, GameObject[] objs, Transform avatarRoot, string fileName, string propertyName, bool secondKeyClip, bool invert, int bias)
        {
            var clip = new AnimationClip { name = Path.GetFileNameWithoutExtension(fileName) };
            foreach (var obj in objs)
                AddKeyCurve(clip, obj, propertyName, secondKeyClip, invert, bias, avatarRoot);
            writer.CreateAssetInFolder(clip, paths.Folders.AnimGuid, fileName);
        }

        static void AddKeyCurve(AnimationClip clip, GameObject obj, string propertyName, bool secondKeyClip, bool invert, int bias, Transform avatarRoot = null)
        {
            if (obj == null)
                return;
            System.Type rendererType = obj.GetComponent<SkinnedMeshRenderer>() != null
                ? typeof(SkinnedMeshRenderer)
                : obj.GetComponent<MeshRenderer>() != null ? typeof(MeshRenderer) : null;
            if (rendererType == null)
                return;

            var binding = new EditorCurveBinding
            {
                path = avatarRoot != null ? AnimationUtility.CalculateTransformPath(obj.transform, avatarRoot) : GetAnimationPath(obj.transform),
                propertyName = "material." + propertyName,
                type = rendererType
            };

            AnimationUtility.SetEditorCurve(clip, binding, CreateKeyCurve(secondKeyClip, invert, bias));
        }

        // Optimizers can rename the layer and nest its Direct tree inside another one.
        internal static IEnumerable<BlendTree> KeyTrees(AnimatorController fx)
        {
            var seen = new HashSet<BlendTree>();
            var pending = new Stack<BlendTree>();
            var layers = fx.layers;
            foreach (var layer in layers)
            {
                int index = layer.syncedLayerIndex;
                bool synced = index >= 0 && index < layers.Length;
                var machine = synced ? layers[index].stateMachine : layer.stateMachine;
                if (machine == null) continue;
                foreach (var state in AllStates(machine))
                {
                    Motion motion = synced ? layer.GetOverrideMotion(state) : state.motion;
                    if (motion is BlendTree tree) pending.Push(tree);
                }
            }
            while (pending.Count > 0)
            {
                var tree = pending.Pop();
                if (tree == null || !seen.Add(tree)) continue;
                if (tree.blendType == BlendTreeType.Simple1D) yield return tree;
                foreach (var child in tree.children)
                    if (child.motion is BlendTree nested) pending.Push(nested);
            }
        }

        public static void AddKeyCurvesToController(AnimatorController fx, GameObject avatar, GameObject[] objs, int keyLength, UserKey key, ShaderObfuscation obfuscation,
            System.Func<AnimationClip, AnimationClip> getWritable)
        {
            if (fx == null || objs == null || objs.Length == 0 || key == null)
                return;
            obfuscation = obfuscation ?? ShaderObfuscation.Identity;
            var keys = Enumerable.Range(0, keyLength).Select(i => ParameterManager.GetKeyName(i, key)).ToArray();
            var decoys = Enumerable.Range(0, obfuscation.DecoyKeyCount).Select(i => GetDecoyParamName(i, key)).ToArray();
            RepairKeyCurves(fx, avatar, objs, keys, decoys, obfuscation, getWritable ?? (clip => clip));
        }

        // A split or remapped tree can have the same effect as the generated one. Only edit unambiguous pairs.
        internal static bool IsKeyPair(ChildMotion[] children) =>
            children.Length == 2 && children[0].threshold == -1 && children[1].threshold == 1 &&
            children[0].motion is AnimationClip first && children[1].motion is AnimationClip last && first != last;

        internal static void RepairKeyCurves(AnimatorController fx, GameObject avatar, GameObject[] objs,
            string[] keys, string[] decoys, ShaderObfuscation obfuscation, System.Func<AnimationClip, AnimationClip> getWritable,
            bool inMemoryOnly = false)
        {
            var targets = objs.Where(o => o != null).Select(o => (obj: o,
                path: avatar != null ? AnimationUtility.CalculateTransformPath(o.transform, avatar.transform) : GetAnimationPath(o.transform),
                type: o.GetComponent<SkinnedMeshRenderer>() != null ? typeof(SkinnedMeshRenderer) : typeof(MeshRenderer))).ToArray();
            var paramInfo = new Dictionary<string, (string property, bool invert, int bias)>();
            for (int i = 0; i < keys.Length; ++i)
            {
                int n = ShaderObfuscation.KeyCount - keys.Length + i;
                paramInfo[keys[i]] = (obfuscation.GetKeyProperty(n), obfuscation.IsKeyInverted(n), obfuscation.GetKeyBias(n));
            }
            for (int d = 0; d < decoys.Length; ++d)
                paramInfo[decoys[d]] = (obfuscation.GetDecoyKeyProperty(d), obfuscation.IsDecoyInverted(d), obfuscation.GetDecoyBias(d));

            foreach (var group in KeyTrees(fx).GroupBy(t => t.blendParameter))
            {
                if (group.Key == null || !paramInfo.TryGetValue(group.Key, out var info) || group.Count() != 1) continue;
                var tree = group.First();
                if (inMemoryOnly && EditorUtility.IsPersistent(tree)) continue;
                var children = tree.children;
                if (!IsKeyPair(children)) continue;
                bool changed = false;
                for (int j = 0; j < children.Length; ++j)
                {
                    var clip = (AnimationClip)children[j].motion;
                    var bindings = new HashSet<(string, System.Type)>(AnimationUtility.GetCurveBindings(clip)
                        .Where(b => b.propertyName == "material." + info.property).Select(b => (b.path, b.type)));
                    AnimationClip writable = null;
                    foreach (var target in targets)
                    {
                        if (bindings.Contains((target.path, target.type)) || bindings.Contains((target.path, typeof(Renderer)))) continue;
                        if (writable == null) writable = getWritable(clip);
                        AddKeyCurve(writable, target.obj, info.property, j == 1, info.invert, info.bias, avatar?.transform);
                    }
                    if (writable == null) continue;
                    EditorUtility.SetDirty(writable);
                    children[j].motion = writable;
                    changed = true;
                }
                if (changed)
                {
                    tree.children = children;
                    EditorUtility.SetDirty(tree);
                }
            }
        }

        static string GetAnimationPath(Transform transform)
        {
            var names = new List<string>();
            Transform current = transform;
            while (current != null && current.parent != null)
            {
                names.Add(current.name);
                current = current.parent;
            }
            names.Reverse();
            return string.Join("/", names);
        }

        // The key blend trees map a key parameter p in [-1, 1] to _Key = (p + 1) * 127, so the clips end at 0 and 254.
        // The OSC app sends key byte b as p = (b - 127) / 127. That lands exactly on VRChat's network quantization
        // (synced floats are multiples of 1/127), so remote players decode the same byte as the local player.
        // 255 can't be represented, which is why UserKey never produces it.
        public const float KeyCurveEnd = 2.1333334f;

        public static AnimationCurve CreateKeyCurve(bool secondKeyClip)
        {
            return CreateKeyCurve(secondKeyClip, false, 0);
        }

        public static AnimationCurve CreateKeyCurve(bool secondKeyClip, bool invert, int bias)
        {
            float sign = invert ? -1f : 1f;
            float endValue = secondKeyClip ? bias + sign * UserKey.MaxKeyByte : bias;
            float startValue = endValue - sign * 128f;
            float slope = sign * 59.999996f;
            return new AnimationCurve(
                new Keyframe(0, startValue, -sign * 1919.995f, slope),
                new Keyframe(KeyCurveEnd, endValue, slope, secondKeyClip ? sign * 60f : -sign * 1919.995f)
            );
        }

        private static BlendTree[] CreateKeyTree(string animationDir, int keyLength, float speed, UserKey key, int decoyCount)
        {
            var entries = new List<(string orderKey, BlendTree tree)>(keyLength + decoyCount);
            int offset = 16 - keyLength;
            for (int i = 0; i < keyLength; ++i)
            {
                BlendTree keyTree = new BlendTree();
                keyTree.name = key.ObfuscateParameter("tree_" + i);
                keyTree.blendType = BlendTreeType.Simple1D;
                keyTree.blendParameter = ParameterManager.GetKeyName(i, key);
                keyTree.useAutomaticThresholds = false;

                Motion motion0 = LoadClipOrFallback(animationDir, GetKeyClipName(i + offset, false, key), "key" + (i + offset) + ".anim");
                Motion motion1 = LoadClipOrFallback(animationDir, GetKeyClipName(i + offset, true, key), "key" + (i + offset) + "_2.anim");

                keyTree.AddChild(motion0, -1);
                keyTree.AddChild(motion1, 1);

                ChildMotion[] motions = keyTree.children;
                for (int j = 0; j < motions.Length; ++j)
                    motions[j].timeScale = speed;
                keyTree.children = motions;

                entries.Add((key.ObfuscateParameter("order_k_" + i), keyTree));
            }

            for (int d = 0; d < decoyCount; ++d)
            {
                Motion motion0 = AssetDatabase.LoadAssetAtPath<AnimationClip>(Path.Combine(animationDir, GetDecoyClipName(d, false, key)));
                Motion motion1 = AssetDatabase.LoadAssetAtPath<AnimationClip>(Path.Combine(animationDir, GetDecoyClipName(d, true, key)));
                if (motion0 == null || motion1 == null)
                    continue;

                BlendTree decoyTree = new BlendTree();
                decoyTree.name = key.ObfuscateParameter("dtree_" + d);
                decoyTree.blendType = BlendTreeType.Simple1D;
                decoyTree.blendParameter = GetDecoyParamName(d, key);
                decoyTree.useAutomaticThresholds = false;
                decoyTree.AddChild(motion0, -1);
                decoyTree.AddChild(motion1, 1);

                ChildMotion[] motions = decoyTree.children;
                for (int j = 0; j < motions.Length; ++j)
                    motions[j].timeScale = speed;
                decoyTree.children = motions;

                entries.Add((key.ObfuscateParameter("order_d_" + d), decoyTree));
            }

            entries.Sort((a, b) => string.CompareOrdinal(a.orderKey, b.orderKey));
            return entries.Select(e => e.tree).ToArray();
        }

        static AnimationClip LoadClipOrFallback(string animationDir, string obfuscatedName, string legacyName)
        {
            AnimationClip clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(Path.Combine(animationDir, obfuscatedName));
            if (clip != null)
                return clip;
            return AssetDatabase.LoadAssetAtPath<AnimationClip>(Path.Combine(animationDir, legacyName));
        }

        private static AnimatorConditionMode[] GetSwitchConditions(int switchCount, int index)
        {
            AnimatorConditionMode[] mode = new AnimatorConditionMode[switchCount];
            for (int i = 0; i < switchCount; ++i)
                mode[i] = AnimatorConditionMode.IfNot;
            for (int i = 0; i < switchCount; ++i)
            {
                if ((index & (1 << i)) != 0)
                    mode[i] = AnimatorConditionMode.If;
            }
            return mode;
        }

        private static void AddTransition(AnimatorStateTransition transition, int keyLength, int syncSize, int idx, UserKey key, bool remoteOnly = false)
        {
            if (remoteOnly)
                transition.AddCondition(AnimatorConditionMode.IfNot, 0, ParameterManager.GetIsLocalName());
            transition.AddCondition(AnimatorConditionMode.IfNot, 0, ParameterManager.GetSyncLockName(syncSize, key));
            AnimatorConditionMode[] switchConditions = GetSwitchConditions(ShellProtector.GetRequiredSwitchCount(keyLength, syncSize), idx);
            for (int i = 0; i < switchConditions.Length; ++i)
                transition.AddCondition(switchConditions[i], 0, ParameterManager.GetSyncSwitchName(i, syncSize, key));
        }

        private static void AddParameters(AnimatorController anim, int keyLength, int syncSize, UserKey key, bool broadcastControl, int decoyCount)
        {
            AddParameterIfMissing(anim, new AnimatorControllerParameter
            {
                defaultFloat = 1.0f,
                name = GetKeyWeightName(key),
                type = AnimatorControllerParameterType.Float
            });

            AddParameterIfMissing(anim, new AnimatorControllerParameter
            {
                defaultBool = false,
                name = ParameterManager.GetIsLocalName(),
                type = AnimatorControllerParameterType.Bool
            });

            for (var i = 0; i < keyLength; ++i)
                AddParameterIfMissing(anim, ParameterManager.GetKeyName(i, key), AnimatorControllerParameterType.Float);

            for (var d = 0; d < decoyCount; ++d)
                AddParameterIfMissing(anim, GetDecoyParamName(d, key), AnimatorControllerParameterType.Float);

            AddParameterIfMissing(anim, ParameterManager.GetSyncLockName(syncSize, key), AnimatorControllerParameterType.Bool);
            var switchCount = ShellProtector.GetRequiredSwitchCount(keyLength, syncSize);

            if (!ParameterManager.IsOscMultiplexed(syncSize))
            {
                for (var i = 0; i < keyLength; ++i)
                    AddParameterIfMissing(anim, ParameterManager.GetSavedKeyName(i, key), AnimatorControllerParameterType.Float);
            }
            for (var i = 0; i < syncSize; ++i)
                AddParameterIfMissing(anim, ParameterManager.GetSyncedKeyName(i, syncSize, key), AnimatorControllerParameterType.Float);
            for (var i = 0; i < switchCount; ++i)
                AddParameterIfMissing(anim, ParameterManager.GetSyncSwitchName(i, syncSize, key), AnimatorControllerParameterType.Bool);

            if (broadcastControl)
            {
                AddParameterIfMissing(anim, ParameterManager.GetBroadcastKeyName(key), AnimatorControllerParameterType.Bool);
                AddParameterIfMissing(anim, ParameterManager.GetBurstKeyName(key), AnimatorControllerParameterType.Bool);
            }
        }

        private static void AddParameterIfMissing(AnimatorController anim, string name, AnimatorControllerParameterType type)
        {
            if (anim.parameters.Any(p => p.name == name))
                return;

            anim.AddParameter(name, type);
        }

        private static void AddParameterIfMissing(AnimatorController anim, AnimatorControllerParameter parameter)
        {
            AnimatorControllerParameter existing = anim.parameters.FirstOrDefault(p => p.name == parameter.name);
            if (existing != null)
            {
                if (existing.type != parameter.type)
                    Debug.LogWarningFormat("[ShellProtector] {0}: the parameter {1} is {2}, but the key layers use it as {3}.", anim.name, parameter.name, existing.type, parameter.type);
                return;
            }

            anim.AddParameter(parameter);
        }

        static readonly string[] legacyKeyLayerNames = { "ShellProtector", "ShellProtectorMux", "ShellProtectorDemux", "ShellProtectorDriver" };

        static bool IsHex16(string s)
        {
            if (s == null || s.Length != 16)
                return false;
            for (int i = 0; i < s.Length; ++i)
            {
                char c = s[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            }
            return true;
        }

        public static bool IsKeyLayer(AnimatorControllerLayer layer)
        {
            if (layer == null)
                return false;
            if (legacyKeyLayerNames.Contains(layer.name))
                return true;
            if (!IsHex16(layer.name) || layer.stateMachine == null)
                return false;

            ChildAnimatorState[] states = layer.stateMachine.states;
            if (states == null || states.Length == 0)
                return false;

            if (states.Length == 1 && IsHex16(states[0].state.name) && states[0].state.motion is BlendTree tree &&
                tree.blendType == BlendTreeType.Direct && IsHex16(tree.blendParameter))
                return true;

            if (states.All(s => IsHex16(s.state.name)) &&
                states.SelectMany(s => s.state.behaviours.OfType<VRCAvatarParameterDriver>())
                    .SelectMany(d => d.parameters)
                    .Any(p => IsHex16(p.name)))
                return true;

            return false;
        }

        // Key layers from an earlier build (for example copied into the original FX) drive the parameters of another salt
        // or key size, so they are always built again.
        private static void RemoveKeyLayers(AnimatorController anim)
        {
            for (int i = anim.layers.Length - 1; i >= 0; --i)
            {
                if (IsKeyLayer(anim.layers[i]))
                    anim.RemoveLayer(i);
            }
        }

        public static void AddKeyLayer(AnimatorController anim, string animationDir, int keyLength, int syncSize, float speed, UserKey key, bool enableBroadcastControl = false, int decoyCount = ShaderObfuscation.DecoyCount)
        {
            RemoveKeyLayers(anim);

            bool broadcastControl = enableBroadcastControl && !ParameterManager.IsOscMultiplexed(syncSize);
            string keyWeight = GetKeyWeightName(key);
            AddParameters(anim, keyLength, syncSize, key, broadcastControl, decoyCount);

            int[] stepOrder = GetStepOrder(keyLength / syncSize, syncSize, key);
            AddMuxLayer(anim, keyLength, syncSize, 0.15f, 0.15f, 0.1f, 0.1f, key, broadcastControl, stepOrder);
            AddDemuxLayer(anim, keyLength, syncSize, key, broadcastControl, decoyCount, stepOrder);

            AnimatorStateMachine stateMachine = new AnimatorStateMachine
            {
                name = anim.MakeUniqueLayerName(GetKeyLayerName(key)),
                hideFlags = HideFlags.HideInHierarchy
            };
            AssetDatabase.AddObjectToAsset(stateMachine, anim);
            anim.AddLayer(new AnimatorControllerLayer { name = stateMachine.name, defaultWeight = 1.0f, stateMachine = stateMachine });

            var layer = anim.layers[anim.layers.Length - 1];
            var state = layer.stateMachine.AddState(key.ObfuscateParameter("state_keys"));

            BlendTree rootTree = new BlendTree
            {
                name = key.ObfuscateParameter("tree_root"),
                blendType = BlendTreeType.Direct,
                blendParameter = keyWeight
            };
            AssetDatabase.AddObjectToAsset(rootTree, anim);
            state.motion = rootTree;

            var keyTrees = CreateKeyTree(animationDir, keyLength, speed, key, decoyCount);
            for (int i = 0; i < keyTrees.Length; ++i)
            {
                rootTree.AddChild(keyTrees[i]);
                AssetDatabase.AddObjectToAsset(keyTrees[i], anim);
            }

            ChildMotion[] children = rootTree.children;
            for (int i = 0; i < children.Length; ++i)
                children[i].directBlendParameter = keyWeight;

            rootTree.children = children;
        }

        // For syncSize >= 2 both mux and demux live in the avatar, so we permute the switch codes per avatar.
        // For syncSize == 1 the OSC app drives encrypt_switch* in binary order, so the mapping stays identity.
        public static int[] GetStepOrder(int steps, int syncSize, UserKey key)
        {
            int[] order = Enumerable.Range(0, steps).ToArray();
            if (ParameterManager.IsOscMultiplexed(syncSize))
                return order;
            return order.OrderBy(i => key.ObfuscateParameter("step_" + i), System.StringComparer.Ordinal).ToArray();
        }

        private static void AddSyncEnabledCondition(AnimatorStateTransition transition)
        {
            transition.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetIsLocalName());
        }

        // VRChat sends synced parameters at most 10 times a second, so each wait must be long enough for remote players
        // to see every lock state.
        private static void AddMuxLayer(AnimatorController anim, int keyLength, int syncSize, float settleTime, float unlockedTime, float interval, float delay, UserKey key, bool broadcastControl, int[] stepOrder)
        {
            // With a sync speed of 1 the OSC app multiplexes the key itself.
            if (ParameterManager.IsOscMultiplexed(syncSize))
                return;

            var stateMachine = new AnimatorStateMachine
            {
                name = anim.MakeUniqueLayerName(GetMuxLayerName(key)),
                hideFlags = HideFlags.HideInHierarchy
            };
            AssetDatabase.AddObjectToAsset(stateMachine, anim);
            anim.AddLayer(new AnimatorControllerLayer { name = stateMachine.name, defaultWeight = 1.0f, stateMachine = stateMachine });
            var layer = anim.layers[anim.layers.Length - 1];
            var idle = layer.stateMachine.AddState(key.ObfuscateParameter("mux_idle"), new Vector3(0, 0));

            int switchCount = ShellProtector.GetRequiredSwitchCount(keyLength, syncSize);
            if (broadcastControl)
            {
                // Keep sync_lock on while idle so remote players keep latched keys while late joiners only see zeros.
                var idleDriver = idle.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                idleDriver.localOnly = true;
                idleDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                {
                    type = VRC_AvatarParameterDriver.ChangeType.Set,
                    name = ParameterManager.GetSyncLockName(syncSize, key),
                    value = 1
                });
                for (var i = 0; i < syncSize; i++)
                {
                    idleDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Set,
                        name = ParameterManager.GetSyncedKeyName(i, syncSize, key),
                        value = 0
                    });
                }
                for (var i = 0; i < switchCount; i++)
                {
                    idleDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Set,
                        name = ParameterManager.GetSyncSwitchName(i, syncSize, key),
                        value = 0
                    });
                }
            }

            var steps = keyLength / syncSize;
            var syncStates = new AnimatorState[steps];
            var lockStates = new AnimatorState[steps];
            var unlockStates = new AnimatorState[steps];
            const int x = 250;
            const int y = 80;
            layer.stateMachine.entryPosition = new Vector3(-x, 0);
            layer.stateMachine.exitPosition = new Vector3(x * 4, y * (steps - 1));
            for (var step = 0; step < steps; step++)
            {
                int chunk = stepOrder[step];
                var lockState = layer.stateMachine.AddState(key.ObfuscateParameter("mux_l_" + step), new Vector3(x * 1, y * step));
                var syncState = layer.stateMachine.AddState(key.ObfuscateParameter("mux_s_" + step), new Vector3(x * 2, y * step));
                var unlockState = layer.stateMachine.AddState(key.ObfuscateParameter("mux_u_" + step), new Vector3(x * 3, y * step));

                // A parameter driver runs when the transition into its state starts, and the next transition waits for that one
                // to finish, so each wait is the duration of the transition into the state whose driver acts before it.
                // The lock stays on after the synced keys change: remote players interpolate synced floats, and the demux
                // layer must not copy them before they settle.
                var lockToSync = lockState.AddTransition(syncState);
                lockToSync.hasExitTime = false;
                lockToSync.duration = settleTime;
                AddSyncEnabledCondition(lockToSync);

                var syncToUnlock = syncState.AddTransition(unlockState);
                syncToUnlock.hasExitTime = false;
                syncToUnlock.duration = unlockedTime;
                AddSyncEnabledCondition(syncToUnlock);

                if (step == 0)
                {
                    var transition = idle.AddTransition(lockState);
                    transition.hasExitTime = false;
                    transition.duration = delay;
                    AddSyncEnabledCondition(transition);
                    if (broadcastControl)
                    {
                        transition.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetBroadcastKeyName(key));

                        var burstTransition = idle.AddTransition(lockState);
                        burstTransition.hasExitTime = false;
                        burstTransition.duration = 0;
                        AddSyncEnabledCondition(burstTransition);
                        burstTransition.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetBurstKeyName(key));
                    }
                }
                else
                {
                    var previousUnlock = unlockStates[step - 1];
                    var transition = previousUnlock.AddTransition(lockState);
                    transition.hasExitTime = false;
                    transition.duration = interval;
                    AddSyncEnabledCondition(transition);
                }

                // Exit goes back to Idle, so the mux keeps cycling and picks up new saved keys.
                if (step == steps - 1)
                {
                    if (broadcastControl)
                    {
                        var clearLock = layer.stateMachine.AddState(key.ObfuscateParameter("mux_cl"), new Vector3(x * 1, y * steps));
                        var clearValues = layer.stateMachine.AddState(key.ObfuscateParameter("mux_cv"), new Vector3(x * 2, y * steps));

                        var toClearLock = unlockState.AddTransition(clearLock);
                        toClearLock.hasExitTime = false;
                        toClearLock.duration = interval;
                        AddSyncEnabledCondition(toClearLock);

                        var toClearValues = clearLock.AddTransition(clearValues);
                        toClearValues.hasExitTime = false;
                        toClearValues.duration = settleTime;
                        AddSyncEnabledCondition(toClearValues);

                        var exit = clearValues.AddExitTransition();
                        exit.hasExitTime = false;
                        exit.duration = 0;
                        AddSyncEnabledCondition(exit);

                        var clearLockDriver = clearLock.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                        clearLockDriver.localOnly = true;
                        clearLockDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                        {
                            type = VRC_AvatarParameterDriver.ChangeType.Set,
                            name = ParameterManager.GetSyncLockName(syncSize, key),
                            value = 1
                        });

                        var clearValuesDriver = clearValues.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                        clearValuesDriver.localOnly = true;
                        for (var i = 0; i < syncSize; i++)
                        {
                            clearValuesDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                            {
                                type = VRC_AvatarParameterDriver.ChangeType.Set,
                                name = ParameterManager.GetSyncedKeyName(i, syncSize, key),
                                value = 0
                            });
                        }
                        for (var i = 0; i < switchCount; i++)
                        {
                            clearValuesDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                            {
                                type = VRC_AvatarParameterDriver.ChangeType.Set,
                                name = ParameterManager.GetSyncSwitchName(i, syncSize, key),
                                value = 0
                            });
                        }
                    }
                    else
                    {
                        var exit = unlockState.AddExitTransition();
                        exit.hasExitTime = false;
                        exit.duration = 0;
                        AddSyncEnabledCondition(exit);
                    }
                }

                var lockDriver = lockState.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                lockDriver.localOnly = true;
                var syncDriver = syncState.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                syncDriver.localOnly = true;
                var unlockDriver = unlockState.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                unlockDriver.localOnly = true;

                lockDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                {
                    type = VRC_AvatarParameterDriver.ChangeType.Set,
                    name = ParameterManager.GetSyncLockName(syncSize, key),
                    value = 1
                });
                if (broadcastControl && step == 0)
                {
                    lockDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Set,
                        name = ParameterManager.GetBurstKeyName(key),
                        value = 0
                    });
                }

                for (var i = 0; i < syncSize; i++)
                {
                    syncDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Copy,
                        name = ParameterManager.GetSyncedKeyName(i, syncSize, key),
                        source = ParameterManager.GetSavedKeyName(chunk * syncSize + i, key)
                    });
                }

                for (var i = 0; i < ShellProtector.GetRequiredSwitchCount(keyLength, syncSize); i++)
                {
                    syncDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Set,
                        name = ParameterManager.GetSyncSwitchName(i, syncSize, key),
                        value = (step & (1 << i)) != 0 ? 1 : 0
                    });
                }

                unlockDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                {
                    type = VRC_AvatarParameterDriver.ChangeType.Set,
                    name = ParameterManager.GetSyncLockName(syncSize, key),
                    value = 0
                });

                syncStates[step] = syncState;
                lockStates[step] = lockState;
                unlockStates[step] = unlockState;
            }
        }

        private static void AddDemuxLayer(AnimatorController anim, int keyLength, int syncSize, UserKey key, bool broadcastControl, int decoyCount, int[] stepOrder)
        {
            var stateMachine = new AnimatorStateMachine
            {
                name = anim.MakeUniqueLayerName(GetDemuxLayerName(key)),
                hideFlags = HideFlags.HideInHierarchy
            };
            AssetDatabase.AddObjectToAsset(stateMachine, anim);
            anim.AddLayer(new AnimatorControllerLayer { name = stateMachine.name, defaultWeight = 1.0f, stateMachine = stateMachine });

            var layer = anim.layers[anim.layers.Length - 1];
            var state = layer.stateMachine.AddState(key.ObfuscateParameter("demux_empty"));

            if (decoyCount > 0)
            {
                // Populate local decoy parameters with realistic [-1, 1] values so parameter dumps cannot tell them apart from real keys.
                var decoyDriver = state.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                for (var d = 0; d < decoyCount; ++d)
                {
                    decoyDriver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Random,
                        name = GetDecoyParamName(d, key),
                        valueMin = -1f,
                        valueMax = 1f
                    });
                }
            }

            if (broadcastControl)
            {
                // Local wearer reads saved_key* directly so their own view stays unlocked even when broadcast is off.
                var localCopy = layer.stateMachine.AddState(key.ObfuscateParameter("demux_lc"));
                var localWait = layer.stateMachine.AddState(key.ObfuscateParameter("demux_lw"));

                var driver = localCopy.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                driver.localOnly = true;
                for (var i = 0; i < keyLength; ++i)
                {
                    driver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Copy,
                        source = ParameterManager.GetSavedKeyName(i, key),
                        name = ParameterManager.GetKeyName(i, key)
                    });
                }
                for (var d = 0; d < decoyCount; ++d)
                {
                    driver.parameters.Add(new VRC_AvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Random,
                        name = GetDecoyParamName(d, key),
                        valueMin = -1f,
                        valueMax = 1f
                    });
                }

                var toLocal = state.AddTransition(localCopy);
                toLocal.hasExitTime = false;
                toLocal.duration = 0;
                toLocal.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetIsLocalName());

                var copyToWait = localCopy.AddTransition(localWait);
                copyToWait.hasExitTime = false;
                copyToWait.duration = 0.25f;
                copyToWait.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetIsLocalName());

                var waitToCopy = localWait.AddTransition(localCopy);
                waitToCopy.hasExitTime = false;
                waitToCopy.duration = 0.25f;
                waitToCopy.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetIsLocalName());
            }

            var transition = layer.stateMachine.AddAnyStateTransition(state);
            transition.canTransitionToSelf = false;
            transition.exitTime = 0;
            transition.duration = 0;
            transition.hasExitTime = false;
            if (broadcastControl)
                transition.AddCondition(AnimatorConditionMode.IfNot, 0, ParameterManager.GetIsLocalName());
            transition.AddCondition(AnimatorConditionMode.If, 0, ParameterManager.GetSyncLockName(syncSize, key));

            for (var i = 0; i < keyLength / syncSize; ++i)
            {
                int chunk = stepOrder[i];
                var keyState = layer.stateMachine.AddState(key.ObfuscateParameter("demux_k_" + i));

                for (var j = 0; j < syncSize; j++)
                {
                    var behaviour = keyState.AddStateMachineBehaviour<VRCAvatarParameterDriver>();
                    behaviour.parameters.Add(new VRCAvatarParameterDriver.Parameter
                    {
                        type = VRC_AvatarParameterDriver.ChangeType.Copy,
                        source = ParameterManager.GetSyncedKeyName(j, syncSize, key),
                        name = ParameterManager.GetKeyName(chunk * syncSize + j, key)
                    });
                }

                transition = layer.stateMachine.AddAnyStateTransition(keyState);
                transition.canTransitionToSelf = false;
                transition.exitTime = 0;
                transition.duration = 0;
                transition.hasExitTime = false;
                AddTransition(transition, keyLength, syncSize, i, key, broadcastControl);
            }
        }

        public static bool IsMaterialInClip(AnimationClip clip, Material originalMaterial)
        {
            foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                if (IsMaterialBinding(binding) && AnimationUtility.GetObjectReferenceCurve(clip, binding).Any(k => k.value == originalMaterial))
                    return true;
            }
            return false;
        }

        static bool IsMaterialBinding(EditorCurveBinding binding)
        {
            return typeof(Renderer).IsAssignableFrom(binding.type) && binding.propertyName.StartsWith("m_Materials");
        }

        public static AnimationClip ReplaceMaterialsInClip(AnimationClip clip, System.Func<Material, Material> resolve,
            System.Func<AnimationClip, AnimationClip> getWritable)
        {
            if (clip == null)
                return null;
            return new MaterialSwapWalk(resolve, getWritable).ReplaceClip(clip);
        }

        // Walks layers/state machines/blend trees directly: AnimatorController.animationClips triggers Unity's
        // parameter validation and logs errors on blend trees with missing parameters.
        internal static HashSet<AnimationClip> CollectClips(AnimatorController controller)
        {
            var clips = new HashSet<AnimationClip>();
            if (controller == null)
                return clips;
            var visitedMachines = new HashSet<AnimatorStateMachine>();
            var visitedTrees = new HashSet<BlendTree>();
            foreach (AnimatorControllerLayer layer in controller.layers)
            {
                if (layer?.stateMachine != null)
                    CollectClipsFromStateMachine(layer.stateMachine, clips, visitedMachines, visitedTrees);
            }
            return clips;
        }

        static void CollectClipsFromStateMachine(AnimatorStateMachine stateMachine, HashSet<AnimationClip> clips,
            HashSet<AnimatorStateMachine> visitedMachines, HashSet<BlendTree> visitedTrees)
        {
            if (stateMachine == null || !visitedMachines.Add(stateMachine))
                return;
            foreach (ChildAnimatorState child in stateMachine.states)
                CollectClipsFromMotion(child.state?.motion, clips, visitedTrees);
            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
                CollectClipsFromStateMachine(child.stateMachine, clips, visitedMachines, visitedTrees);
        }

        static void CollectClipsFromMotion(Motion motion, HashSet<AnimationClip> clips, HashSet<BlendTree> visitedTrees)
        {
            if (motion is AnimationClip clip)
            {
                clips.Add(clip);
            }
            else if (motion is BlendTree tree && visitedTrees.Add(tree))
            {
                foreach (ChildMotion child in tree.children)
                    CollectClipsFromMotion(child.motion, clips, visitedTrees);
            }
        }

        public static bool HasRewritableMaterial(AnimatorController controller, System.Func<Material, Material> resolve)
        {
            foreach (AnimationClip clip in CollectClips(controller))
            {
                foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    if (!IsMaterialBinding(binding))
                        continue;
                    foreach (ObjectReferenceKeyframe key in AnimationUtility.GetObjectReferenceCurve(clip, binding))
                    {
                        if (key.value is Material material && resolve(material) != material)
                            return true;
                    }
                }
            }
            return false;
        }

        // One walk over all states and blend trees, so each clip is read once. getWritable(clip) is the clip itself when
        // the build owns it.
        public static void ReplaceMaterials(IEnumerable<AnimatorController> controllers, System.Func<Material, Material> resolve,
            System.Func<AnimationClip, AnimationClip> getWritable)
        {
            var walk = new MaterialSwapWalk(resolve, getWritable);
            foreach (AnimatorController controller in controllers.Where(c => c != null).Distinct())
            {
                foreach (AnimatorControllerLayer layer in controller.layers)
                {
                    if (IsKeyLayer(layer) || layer.stateMachine == null)
                        continue;
                    walk.StateMachine(layer.stateMachine);
                }
            }
        }

        sealed class MaterialSwapWalk
        {
            readonly System.Func<Material, Material> resolve;
            readonly System.Func<AnimationClip, AnimationClip> getWritable;
            readonly Dictionary<AnimationClip, AnimationClip> clips = new Dictionary<AnimationClip, AnimationClip>();
            readonly HashSet<AnimatorStateMachine> stateMachines = new HashSet<AnimatorStateMachine>();
            readonly HashSet<BlendTree> blendTrees = new HashSet<BlendTree>();

            public MaterialSwapWalk(System.Func<Material, Material> resolve, System.Func<AnimationClip, AnimationClip> getWritable)
            {
                this.resolve = resolve;
                this.getWritable = getWritable;
            }

            public AnimationClip ReplaceClip(AnimationClip clip) => Replace(clip);

            public void StateMachine(AnimatorStateMachine stateMachine)
            {
                if (!stateMachines.Add(stateMachine))
                    return;
                foreach (ChildAnimatorState child in stateMachine.states)
                {
                    AnimatorState state = child.state;
                    Motion motion = Replace(state.motion);
                    if (motion != state.motion)
                    {
                        state.motion = motion;
                        EditorUtility.SetDirty(state);
                    }
                }
                foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
                    StateMachine(child.stateMachine);
            }

            Motion Replace(Motion motion)
            {
                if (motion is AnimationClip clip)
                    return Replace(clip);
                if (motion is BlendTree tree && blendTrees.Add(tree))
                {
                    ChildMotion[] children = tree.children;
                    bool changed = false;
                    for (int i = 0; i < children.Length; ++i)
                    {
                        Motion child = Replace(children[i].motion);
                        if (child == children[i].motion)
                            continue;
                        children[i].motion = child;
                        changed = true;
                    }
                    if (changed)
                    {
                        tree.children = children;
                        EditorUtility.SetDirty(tree);
                    }
                }
                return motion;
            }

            AnimationClip Replace(AnimationClip clip)
            {
                if (clips.TryGetValue(clip, out AnimationClip result))
                    return result;

                var bindings = new List<EditorCurveBinding>();
                var curves = new List<ObjectReferenceKeyframe[]>();
                foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    if (!IsMaterialBinding(binding))
                        continue;
                    ObjectReferenceKeyframe[] keyframes = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    bool changed = false;
                    for (int i = 0; i < keyframes.Length; ++i)
                    {
                        if (!(keyframes[i].value is Material material))
                            continue;
                        Material replacement = resolve(material);
                        if (replacement == material)
                            continue;
                        keyframes[i].value = replacement;
                        changed = true;
                    }
                    if (changed)
                    {
                        bindings.Add(binding);
                        curves.Add(keyframes);
                    }
                }

                result = clip;
                if (bindings.Count > 0)
                {
                    result = getWritable(clip);
                    AnimationUtility.SetObjectReferenceCurves(result, bindings.ToArray(), curves.ToArray());
                }
                clips[clip] = result;
                clips[result] = result;
                return result;
            }
        }
    }
}
#endif
