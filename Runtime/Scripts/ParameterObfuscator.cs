#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using Object = UnityEngine.Object;

namespace Shell.Protector
{
    // Renames the avatar parameters that something in the avatar writes, everywhere they are named. A parameter nothing in
    // the avatar writes gets its value from outside (OSC apps such as face tracking, or VRChat itself), so it keeps its
    // name. It runs at the end of the NDMF build, after Modular Avatar and VRCFury have merged their parameters.
    public sealed class ParameterObfuscator
    {
        // https://creators.vrchat.com/avatars/animator-parameters/
        static readonly HashSet<string> BuiltIns = new HashSet<string>
        {
            "IsLocal", "PreviewMode", "Viseme", "Voice", "GestureLeft", "GestureRight", "GestureLeftWeight", "GestureRightWeight",
            "AngularY", "VelocityX", "VelocityY", "VelocityZ", "VelocityMagnitude", "Upright", "Grounded", "Seated", "AFK",
            "TrackingType", "VRMode", "MuteSelf", "InStation", "Earmuffs", "IsOnFriendsList", "AvatarVersion", "IsAnimatorEnabled",
            "UserEyeTracking", "UserFaceTracking", "ScaleModified", "ScaleFactor", "ScaleFactorInverse", "EyeHeightAsMeters",
            "EyeHeightAsPercent",
        };

        // OSC apps that send or read parameters the avatar also writes: VRCFaceTracking's toggles and bHaptics' contacts.
        public static readonly string[] DefaultExclusions = { "FT/*", "v2/*", "bHapticsOSC_*" };

        const string HashPrefix = "param/";

        readonly UserKey key;
        readonly ClipCopies copies;
        readonly OutputPaths paths;
        readonly AssetWriter writer;
        readonly HashSet<string> own;
        readonly List<string> exactExclusions = new List<string>();
        readonly List<string> prefixExclusions = new List<string>();

        readonly HashSet<string> known = new HashSet<string>();
        readonly HashSet<string> written = new HashSet<string>();
        // PhysBones, Contact Receivers and Raycasts write their parameter and the parameter with these suffixes (the SDK's
        // PARAM_* constants). Only those names follow the component's name, so an OSC parameter like Tail_Wag next to a
        // PhysBone named Tail keeps its own.
        static readonly string[] PhysBoneSuffixes = { "_IsGrabbed", "_IsPosed", "_Angle", "_Stretch", "_Squish" };
        static readonly string[] RaycastSuffixes = { "_Hit", "_Ratio", "_Distance" };
        static readonly string[] ContactSuffixes =
        {
            "_SenderType", "_SenderLocalPositionX", "_SenderLocalPositionY", "_SenderLocalPositionZ", "_SenderLossyScaleX",
            "_SenderLossyScaleY", "_SenderLossyScaleZ", "_SenderVelocityX", "_SenderVelocityY", "_SenderVelocityZ",
            "_SenderVelocityMagnitude", "_PointSeparation", "_ProximitySpeed",
        };
        const string ContactTagPrefix = "_CollisionTag_";

        readonly Dictionary<string, HashSet<string>> prefixes = new Dictionary<string, HashSet<string>>();
        readonly HashSet<string> contactPrefixes = new HashSet<string>();
        readonly HashSet<string> excludedPrefixes = new HashSet<string>();
        readonly Dictionary<string, string> mapped = new Dictionary<string, string>();

        readonly Dictionary<AnimationClip, AnimationClip> clips = new Dictionary<AnimationClip, AnimationClip>();
        readonly HashSet<Motion> visitedTrees = new HashSet<Motion>();
        readonly HashSet<AnimatorStateMachine> visitedMachines = new HashSet<AnimatorStateMachine>();
        readonly Dictionary<VRCExpressionsMenu, VRCExpressionsMenu> menus = new Dictionary<VRCExpressionsMenu, VRCExpressionsMenu>();

        ParameterObfuscator(UserKey key, IEnumerable<string> exclusions, ClipCopies copies, OutputPaths paths, AssetWriter writer)
        {
            this.key = key;
            this.copies = copies;
            this.paths = paths;
            this.writer = writer;
            own = ParameterManager.GetOwnParameterNames(key);
            foreach (string exclusion in DefaultExclusions.Concat(exclusions ?? Enumerable.Empty<string>()))
            {
                if (string.IsNullOrWhiteSpace(exclusion))
                    continue;
                string trimmed = exclusion.Trim();
                if (trimmed.EndsWith("*"))
                    prefixExclusions.Add(trimmed.Substring(0, trimmed.Length - 1));
                else
                    exactExclusions.Add(trimmed);
            }
        }

        // Returns the number of renamed parameters.
        public static int Obfuscate(GameObject avatar, UserKey key, IEnumerable<string> exclusions, ClipCopies copies, OutputPaths paths, AssetWriter writer)
        {
            if (avatar == null || key == null)
                return 0;
            return new ParameterObfuscator(key, exclusions, copies, paths, writer).Run(avatar);
        }

        int Run(GameObject avatar)
        {
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor == null)
                return 0;
            List<AnimatorController> controllers = Controllers(descriptor);
            var physBones = avatar.GetComponentsInChildren<VRCPhysBoneBase>(true);
            var receivers = avatar.GetComponentsInChildren<ContactReceiver>(true);
            var raycasts = avatar.GetComponentsInChildren<VRCRaycast>(true);

            foreach (AnimatorController controller in controllers)
            {
                foreach (AnimatorControllerParameter parameter in controller.parameters)
                    known.Add(parameter.name);
            }
            if (descriptor.expressionParameters != null && descriptor.expressionParameters.parameters != null)
            {
                foreach (var parameter in descriptor.expressionParameters.parameters)
                {
                    if (parameter != null && !string.IsNullOrEmpty(parameter.name))
                        known.Add(parameter.name);
                }
            }

            CollectMenu(descriptor.expressionsMenu, new HashSet<VRCExpressionsMenu>());
            foreach (AnimatorController controller in controllers)
            {
                foreach (AnimatorControllerLayer layer in controller.layers)
                {
                    if (layer.stateMachine != null)
                        CollectStateMachine(layer.stateMachine);
                }
                foreach (AnimationClip clip in controller.animationClips.Distinct())
                {
                    foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(clip))
                    {
                        if (IsParameterBinding(binding))
                            written.Add(binding.propertyName);
                    }
                }
            }
            foreach (var physBone in physBones)
                AddPrefix(physBone.parameter, PhysBoneSuffixes);
            foreach (var receiver in receivers)
            {
                AddPrefix(receiver.parameter, ContactSuffixes);
                if (!string.IsNullOrEmpty(receiver.parameter))
                    contactPrefixes.Add(receiver.parameter);
            }
            foreach (var raycast in raycasts)
                AddPrefix(RaycastParameter(raycast), RaycastSuffixes);
#if SHELL_VRC_FACE_TRACKING
            if (descriptor.faceTrackingParameterBehaviors != null)
            {
                foreach (var behavior in descriptor.faceTrackingParameterBehaviors)
                {
                    if (behavior != null && !string.IsNullOrEmpty(behavior.outputParameterName))
                        written.Add(behavior.outputParameterName);
                }
            }
#endif

            // A component's parameter and the names it derives keep or lose their names together.
            foreach (string prefix in prefixes.Keys)
            {
                if (IsExcluded(prefix) || prefixes[prefix].Any(s => IsExcluded(prefix + s)) || known.Any(n => Derives(prefix, n) && IsExcluded(n)))
                    excludedPrefixes.Add(prefix);
            }

            foreach (string name in known.Concat(written))
                Map(name);
            int renamed = mapped.Count(pair => pair.Key != pair.Value);
            if (renamed == 0)
                return 0;

            foreach (var physBone in physBones)
                physBone.parameter = Map(physBone.parameter);
            foreach (var receiver in receivers)
                receiver.parameter = Map(receiver.parameter);
            foreach (var raycast in raycasts)
            {
                string parameter = RaycastParameter(raycast);
                if (Map(parameter) != parameter)
                {
                    var serialized = new SerializedObject(raycast);
                    serialized.FindProperty(RaycastParameterField).stringValue = Map(parameter);
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
            }
#if SHELL_VRC_FACE_TRACKING
            if (descriptor.faceTrackingParameterBehaviors != null)
            {
                foreach (var behavior in descriptor.faceTrackingParameterBehaviors)
                {
                    if (behavior != null)
                        behavior.outputParameterName = Map(behavior.outputParameterName);
                }
            }
#endif

            // Assets are created before any clip is edited: CreateAsset can discard unsaved edits of a new clip (ClipCopies).
            copies.SaveDirty();
            descriptor.expressionParameters = RewriteExpressionParameters(descriptor.expressionParameters);
            descriptor.expressionsMenu = RewriteMenu(descriptor.expressionsMenu);
            foreach (AnimatorController controller in controllers)
                RewriteController(controller);
            copies.SaveAll(paths, writer);
            EditorUtility.SetDirty(descriptor);
            return renamed;
        }

        // Modular Avatar cloned these in Resolving. The root Animator's controller is left alone: VRChat doesn't play it,
        // and nothing clones it, so it is usually the user's own asset.
        static List<AnimatorController> Controllers(VRCAvatarDescriptor descriptor)
        {
            var controllers = new List<AnimatorController>();
            var layers = (descriptor.baseAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                .Concat(descriptor.specialAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>());
            foreach (var layer in layers)
            {
                if (layer.animatorController is AnimatorController ac && !controllers.Contains(ac))
                    controllers.Add(ac);
            }
            return controllers;
        }

        // VRCRaycast keeps its parameter in a private serialized field.
        const string RaycastParameterField = "parameter";

        static string RaycastParameter(VRCRaycast raycast)
        {
            return new SerializedObject(raycast).FindProperty(RaycastParameterField)?.stringValue;
        }

        void AddPrefix(string prefix, string[] suffixes)
        {
            if (string.IsNullOrEmpty(prefix))
                return;
            if (!prefixes.TryGetValue(prefix, out HashSet<string> set))
                prefixes.Add(prefix, set = new HashSet<string>());
            set.UnionWith(suffixes);
            written.Add(prefix);
        }

        bool Derives(string prefix, string name)
        {
            if (name == prefix)
                return true;
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            string rest = name.Substring(prefix.Length);
            return prefixes[prefix].Contains(rest)
                || (contactPrefixes.Contains(prefix) && rest.StartsWith(ContactTagPrefix, StringComparison.Ordinal) && rest.Length > ContactTagPrefix.Length);
        }

        bool IsParameterBinding(EditorCurveBinding binding)
        {
            return binding.type == typeof(Animator) && string.IsNullOrEmpty(binding.path) && known.Contains(binding.propertyName);
        }

        bool IsExcluded(string name)
        {
            if (BuiltIns.Contains(name) || own.Contains(name) || name.StartsWith(UserKey.SaltParameterPrefix, StringComparison.Ordinal))
                return true;
            foreach (string exact in exactExclusions)
            {
                if (name == exact)
                    return true;
            }
            foreach (string prefix in prefixExclusions)
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        string Map(string name)
        {
            if (string.IsNullOrEmpty(name))
                return name;
            if (mapped.TryGetValue(name, out string result))
                return result;

            result = name;
            string prefix = LongestPrefix(name);
            if (prefix != null)
            {
                if (!excludedPrefixes.Contains(prefix))
                    result = Hash(prefix) + name.Substring(prefix.Length);
            }
            else if (written.Contains(name) && !IsExcluded(name))
            {
                result = Hash(name);
            }
            mapped.Add(name, result);
            return result;
        }

        string LongestPrefix(string name)
        {
            string best = null;
            foreach (string prefix in prefixes.Keys)
            {
                if (Derives(prefix, name) && (best == null || prefix.Length > best.Length))
                    best = prefix;
            }
            return best;
        }

        // Derived from the password like ShellProtector's own names, so a name stays the same across uploads (VRChat keeps
        // saved values by name) and can't be guessed back from a list of likely names.
        string Hash(string name) => key.ObfuscateParameter(HashPrefix + name);

        void CollectMenu(VRCExpressionsMenu menu, HashSet<VRCExpressionsMenu> visited)
        {
            if (menu == null || !visited.Add(menu) || menu.controls == null)
                return;
            foreach (var control in menu.controls)
            {
                if (control == null)
                    continue;
                if (control.parameter != null && !string.IsNullOrEmpty(control.parameter.name))
                    written.Add(control.parameter.name);
                if (control.subParameters != null)
                {
                    foreach (var sub in control.subParameters)
                    {
                        if (sub != null && !string.IsNullOrEmpty(sub.name))
                            written.Add(sub.name);
                    }
                }
                CollectMenu(control.subMenu, visited);
            }
        }

        void CollectStateMachine(AnimatorStateMachine stateMachine)
        {
            CollectBehaviours(stateMachine.behaviours);
            foreach (ChildAnimatorState child in stateMachine.states)
                CollectBehaviours(child.state.behaviours);
            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
                CollectStateMachine(child.stateMachine);
        }

        void CollectBehaviours(StateMachineBehaviour[] behaviours)
        {
            foreach (StateMachineBehaviour behaviour in behaviours)
            {
                if (behaviour is VRCAvatarParameterDriver driver && driver.parameters != null)
                {
                    foreach (var parameter in driver.parameters)
                    {
                        if (parameter != null && !string.IsNullOrEmpty(parameter.name))
                            written.Add(parameter.name);
                    }
                }
            }
        }

        // Only this avatar's own output folder: the output root also holds the assets of other avatars.
        bool IsWritableAsset(Object asset)
        {
            if (!EditorUtility.IsPersistent(asset))
                return true;
            return AssetDatabase.GetAssetPath(asset).StartsWith(paths.Avatar + "/", StringComparison.Ordinal);
        }

        VRCExpressionParameters RewriteExpressionParameters(VRCExpressionParameters parameters)
        {
            if (parameters == null || parameters.parameters == null)
                return parameters;
            if (!parameters.parameters.Any(p => p != null && Map(p.name) != p.name))
                return parameters;

            VRCExpressionParameters target = parameters;
            if (!IsWritableAsset(parameters))
            {
                target = Object.Instantiate(parameters);
                target.name = parameters.name;
                writer.CreateAssetInFolder(target, paths.Folders.AvatarGuid, parameters.name + "_parameters.asset");
            }
            foreach (var parameter in target.parameters)
            {
                if (parameter != null)
                    parameter.name = Map(parameter.name);
            }
            EditorUtility.SetDirty(target);
            return target;
        }

        // A submenu that changes makes its parent change too, so the parent is copied if it is the user's asset.
        VRCExpressionsMenu RewriteMenu(VRCExpressionsMenu menu)
        {
            if (menu == null || menu.controls == null)
                return menu;
            if (menus.TryGetValue(menu, out VRCExpressionsMenu done))
                return done;
            menus.Add(menu, menu);

            bool changes = false;
            var subMenus = new VRCExpressionsMenu[menu.controls.Count];
            for (int i = 0; i < menu.controls.Count; ++i)
            {
                var control = menu.controls[i];
                if (control == null)
                    continue;
                subMenus[i] = RewriteMenu(control.subMenu);
                changes |= subMenus[i] != control.subMenu;
                changes |= control.parameter != null && Map(control.parameter.name) != control.parameter.name;
                changes |= control.subParameters != null && control.subParameters.Any(p => p != null && Map(p.name) != p.name);
            }
            if (!changes)
                return menu;

            VRCExpressionsMenu target = menu;
            if (!IsWritableAsset(menu))
            {
                target = Object.Instantiate(menu);
                target.name = menu.name;
                writer.CreateAssetInFolder(target, paths.Folders.AvatarGuid, menu.name + "_menu.asset");
            }
            menus[menu] = target;
            menus[target] = target;
            for (int i = 0; i < target.controls.Count; ++i)
            {
                var control = target.controls[i];
                if (control == null)
                    continue;
                control.subMenu = subMenus[i];
                if (control.parameter != null)
                    control.parameter.name = Map(control.parameter.name);
                if (control.subParameters != null)
                {
                    foreach (var sub in control.subParameters)
                    {
                        if (sub != null)
                            sub.name = Map(sub.name);
                    }
                }
            }
            EditorUtility.SetDirty(target);
            return target;
        }

        // The build's controllers are copies, so they and their blend trees are changed in place.
        void RewriteController(AnimatorController controller)
        {
            AnimatorControllerParameter[] parameters = controller.parameters;
            foreach (AnimatorControllerParameter parameter in parameters)
                parameter.name = Map(parameter.name);
            controller.parameters = parameters;

            AnimatorControllerLayer[] layers = controller.layers;
            bool layersChanged = false;
            foreach (AnimatorControllerLayer layer in layers)
            {
                if (layer.stateMachine != null)
                    RewriteStateMachine(layer.stateMachine);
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
            if (!visitedMachines.Add(stateMachine))
                return;
            RewriteBehaviours(stateMachine.behaviours);
            foreach (AnimatorStateTransition transition in stateMachine.anyStateTransitions)
                RewriteConditions(transition);
            foreach (AnimatorTransition transition in stateMachine.entryTransitions)
                RewriteConditions(transition);
            foreach (ChildAnimatorState child in stateMachine.states)
            {
                AnimatorState state = child.state;
                state.speedParameter = Map(state.speedParameter);
                state.cycleOffsetParameter = Map(state.cycleOffsetParameter);
                state.mirrorParameter = Map(state.mirrorParameter);
                state.timeParameter = Map(state.timeParameter);
                Motion rewritten = RewriteMotion(state.motion);
                if (rewritten != state.motion)
                    state.motion = rewritten;
                foreach (AnimatorStateTransition transition in state.transitions)
                    RewriteConditions(transition);
                RewriteBehaviours(state.behaviours);
            }
            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
            {
                foreach (AnimatorTransition transition in stateMachine.GetStateMachineTransitions(child.stateMachine))
                    RewriteConditions(transition);
                RewriteStateMachine(child.stateMachine);
            }
        }

        void RewriteConditions(AnimatorTransitionBase transition)
        {
            AnimatorCondition[] conditions = transition.conditions;
            bool changed = false;
            for (int i = 0; i < conditions.Length; ++i)
            {
                string renamed = Map(conditions[i].parameter);
                if (renamed != conditions[i].parameter)
                {
                    conditions[i].parameter = renamed;
                    changed = true;
                }
            }
            if (changed)
                transition.conditions = conditions;
        }

        void RewriteBehaviours(StateMachineBehaviour[] behaviours)
        {
            foreach (StateMachineBehaviour behaviour in behaviours)
            {
                if (behaviour is VRCAvatarParameterDriver driver && driver.parameters != null)
                {
                    foreach (var parameter in driver.parameters)
                    {
                        if (parameter == null)
                            continue;
                        parameter.name = Map(parameter.name);
                        parameter.source = Map(parameter.source);
                    }
                    EditorUtility.SetDirty(driver);
                }
                else if (behaviour is VRCAnimatorPlayAudio playAudio && !string.IsNullOrEmpty(playAudio.ParameterName))
                {
                    playAudio.ParameterName = Map(playAudio.ParameterName);
                    EditorUtility.SetDirty(playAudio);
                }
            }
        }

        Motion RewriteMotion(Motion motion)
        {
            if (motion is AnimationClip clip)
                return RewriteClip(clip);
            if (motion is BlendTree tree)
            {
                if (!visitedTrees.Add(tree))
                    return tree;
                tree.blendParameter = Map(tree.blendParameter);
                tree.blendParameterY = Map(tree.blendParameterY);
                ChildMotion[] children = tree.children;
                for (int i = 0; i < children.Length; ++i)
                {
                    children[i].directBlendParameter = Map(children[i].directBlendParameter);
                    children[i].motion = RewriteMotion(children[i].motion);
                }
                tree.children = children;
                EditorUtility.SetDirty(tree);
            }
            return motion;
        }

        // Animated animator parameters are curves on the Animator at the root, named by the parameter.
        AnimationClip RewriteClip(AnimationClip clip)
        {
            if (clip == null)
                return null;
            if (clips.TryGetValue(clip, out AnimationClip done))
                return done;

            EditorCurveBinding[] bindings = AnimationUtility.GetCurveBindings(clip)
                .Where(b => IsParameterBinding(b) && Map(b.propertyName) != b.propertyName).ToArray();
            if (bindings.Length == 0)
            {
                clips.Add(clip, clip);
                return clip;
            }

            AnimationClip writable = copies.GetWritable(clip, "_parameters", paths);
            AnimationCurve[] curves = bindings.Select(b => AnimationUtility.GetEditorCurve(writable, b)).ToArray();
            AnimationUtility.SetEditorCurves(writable, bindings, new AnimationCurve[bindings.Length]);
            EditorCurveBinding[] renamed = bindings.Select(b =>
            {
                b.propertyName = Map(b.propertyName);
                return b;
            }).ToArray();
            AnimationUtility.SetEditorCurves(writable, renamed, curves);

            clips[clip] = writable;
            clips[writable] = writable;
            return writable;
        }
    }
}
#endif
