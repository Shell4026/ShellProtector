#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Serialization;
using VRC.SDK3.Avatars.Components;

namespace Shell.Protector
{
    public class Obfuscator : ScriptableObject
    {
        OutputPaths outputPaths;

        readonly List<int> obfuscatedBlendShapeIndex = new List<int>();
        readonly List<float> weightScales = new List<float>();
        readonly Dictionary<string, Part[]> shapeParts = new Dictionary<string, Part[]>();

        readonly struct Part
        {
            public readonly string Name;
            public readonly float Scale;
            public readonly float Mix;

            public Part(string name, float scale = 1f, float mix = 0f)
            {
                Name = name;
                Scale = scale;
                Mix = mix;
            }
        }

        readonly System.Random random = new System.Random();
        // Names given to the shapes of the face tracking meshes, for the whole run. The descriptor's face tracking
        // settings name a shape once for all of those meshes, so a shape name gets the same new name on each of them.
        readonly Dictionary<string, string> sharedBlendShapeNames = new Dictionary<string, string>(); // before, after
        readonly HashSet<string> mmdShapes = new HashSet<string>();

        [FormerlySerializedAs("bPreserveMMD")]
        public bool PreserveMmd = true;
        // The build's clip copies: a clip with obfuscated shapes is copied before they are renamed.
        public ClipCopies Copies;

        public Obfuscator()
        {
            string[] shapes =
            {
                "まばたき", "笑い", "ウィンク", "ウィンク右", "ウィンク２", 
                "ｳｨﾝｸ２右", "なごみ", "はぅ", "びっくり", "じと目", "ｷﾘｯ", 
                "はちゅ目", "星目", "はぁと", "瞳小", "瞳大", "恐ろしい子！", 
                "ハイライト消し", "あ", "い", "えー", "う", "え", "お", "ワ", 
                "ω", "ω□", "∧", "▲", "はんっ！", "にやり", "にっこり", 
                "ぺろっ", "てへぺろ", "てへぺろ２", "口角上げ", "口角下げ", 
                "口横広げ", "真面目", "困る", "にこり", "怒り", "上", "下", 
                "頬染め", "がーん", "青ざめ", "涙", "ジト目", "△", "Λ", 
                "□", "にやり２", "照れ", "ん", "あ2", "白目", "あ２", "口角広げ"
            };
            foreach (string str in shapes) 
            {
                mmdShapes.Add(str);
            }
        }
        // Resets the per-renderer state. PreserveMmd, Copies and the shared names belong to the whole run and stay as they are.
        public void Clean()
        {
            outputPaths = null;
            shapeParts.Clear();
            weightScales.Clear();
            obfuscatedBlendShapeIndex.Clear();
        }

        // Clip paths start at the avatar, which can sit under other objects in the scene.
        static string GetAnimationPath(Transform transform)
        {
            var descriptor = transform.GetComponentInParent<VRCAvatarDescriptor>(true);
            return AnimationUtility.CalculateTransformPath(transform, descriptor != null ? descriptor.transform : transform.root);
        }

        // VRChat and unmerged sync components address a single shape by name or index.
        public static HashSet<string> DirectlyDrivenShapes(VRCAvatarDescriptor descriptor, SkinnedMeshRenderer renderer)
        {
            var names = new HashSet<string>();
            if (descriptor.VisemeSkinnedMesh == renderer)
            {
                if (descriptor.VisemeBlendShapes != null)
                    names.UnionWith(descriptor.VisemeBlendShapes);
                names.Add(descriptor.MouthOpenBlendShapeName);
            }
            var eyes = descriptor.customEyeLookSettings;
            if (eyes.eyelidsSkinnedMesh == renderer && eyes.eyelidsBlendshapes != null)
            {
                foreach (int index in eyes.eyelidsBlendshapes)
                    if (index >= 0 && index < renderer.sharedMesh.blendShapeCount)
                        names.Add(renderer.sharedMesh.GetBlendShapeName(index));
            }
#if SHELL_VRC_FACE_TRACKING
            if (IsFaceTrackingMesh(descriptor, renderer))
            {
                if (descriptor.faceTrackingBlendshapesSetList != null)
                {
                    foreach (var set in descriptor.faceTrackingBlendshapesSetList)
                    {
                        if (set?.faceTrackingBlendshapeNames != null)
                            names.UnionWith(set.faceTrackingBlendshapeNames);
                        if (set?.visemeBlendshapeNames != null)
                            names.UnionWith(set.visemeBlendshapeNames);
                    }
                }
                if (descriptor.faceTrackingParameterBehaviors != null)
                    foreach (var behavior in descriptor.faceTrackingParameterBehaviors)
                        if (behavior != null)
                            names.Add(behavior.targetBlendshapeName);
            }
#endif
            return names;
        }

        void Shuffle<T>(List<T> values)
        {
            for (int i = values.Count - 1; i > 0; --i)
            {
                int j = random.Next(i + 1);
                (values[i], values[j]) = (values[j], values[i]);
            }
        }

        public Mesh ObfuscateBlendShapeMesh(Mesh mesh, OutputPaths paths, AssetWriter writer, bool shareNames = false,
            HashSet<string> keepWhole = null)
        {
            Mesh obfuscatedMesh = Instantiate(mesh);
            obfuscatedMesh.ClearBlendShapes();
            var vertices = new Vector3[mesh.vertexCount];
            var normals = new Vector3[mesh.vertexCount];
            var tangents = new Vector3[mesh.vertexCount];
            var parts = new List<(int source, Part part, List<int>[] groups, int index)>();
            var flags = keepWhole == null ? null : new byte[mesh.vertexCount];
            var factors = keepWhole == null ? null : new float[mesh.vertexCount];

            for (int shape = 0; shape < mesh.blendShapeCount; ++shape)
            {
                string name = mesh.GetBlendShapeName(shape);
                if (PreserveMmd && mmdShapes.Contains(name))
                {
                    parts.Add((shape, new Part(name), null, 0));
                    continue;
                }

                var groups = keepWhole != null && !keepWhole.Contains(name)
                    ? Partition(mesh, shape, vertices, normals, tangents, flags) : null;
                var outputs = new Part[groups?.Length ?? 1];
                if (groups == null)
                {
                    if (!shareNames || !sharedBlendShapeNames.TryGetValue(name, out string shared))
                    {
                        shared = GUID.Generate().ToString();
                        if (shareNames)
                            sharedBlendShapeNames.Add(name, shared);
                    }
                    outputs[0] = new Part(shared);
                }
                else
                {
                    // Separate bands keep the scales distinct and leave headroom below 100 for the extra curve.
                    bool mix = outputs.Length == 3 && mesh.GetBlendShapeFrameCount(shape) == 1;
                    float middle = RandomRange(0.22f, 0.38f);
                    for (int i = 0; i < outputs.Length; ++i)
                    {
                        float scale = RandomRange(0.41f, 0.49f) + 0.32f * i / (outputs.Length - 1);
                        float coefficient = !mix ? 0f : i == 0 ? -1f : i == 1 ? middle : 1f;
                        outputs[i] = new Part(GUID.Generate().ToString(), scale, coefficient);
                    }
                }
                shapeParts.Add(name, outputs);
                for (int i = 0; i < outputs.Length; ++i)
                    parts.Add((shape, outputs[i], groups, i));
            }

            // Shuffle individual parts across expressions. Unity needs the frames of each part to be consecutive.
            Shuffle(parts);
            foreach (var (source, part, groups, index) in parts)
            {
                obfuscatedBlendShapeIndex.Add(source);
                weightScales.Add(part.Scale);
                int frameCount = mesh.GetBlendShapeFrameCount(source);
                if (groups != null)
                {
                    System.Array.Clear(factors, 0, factors.Length);
                    if (part.Mix == 0)
                    {
                        foreach (int v in groups[index])
                            factors[v] = frameCount == 1 ? 1f / part.Scale : 1f;
                    }
                    else
                    {
                        // Group j is omitted from part j. Its other two parts receive weights s*(w + m*n).
                        // Their delta factors cancel n for any curve or linear blend of curves, leaving w.
                        var outputs = shapeParts[mesh.GetBlendShapeName(source)];
                        for (int j = 0; j < 3; ++j)
                        {
                            if (j == index)
                                continue;
                            float other = outputs[3 - index - j].Mix;
                            float factor = other / ((other - part.Mix) * part.Scale);
                            foreach (int v in groups[j])
                                factors[v] = factor;
                        }
                    }
                }
                for (int frame = 0; frame < frameCount; ++frame)
                {
                    mesh.GetBlendShapeFrameVertices(source, frame, vertices, normals, tangents);
                    if (groups != null)
                    {
                        for (int v = 0; v < factors.Length; ++v)
                        {
                            vertices[v] *= factors[v];
                            normals[v] *= factors[v];
                            tangents[v] *= factors[v];
                        }
                    }
                    // Multiple frames are piecewise linear. Move every breakpoint with the weight.
                    float weight = mesh.GetBlendShapeFrameWeight(source, frame);
                    if (frameCount > 1)
                        weight *= part.Scale;
                    obfuscatedMesh.AddBlendShapeFrame(part.Name, weight, vertices, normals, tangents);
                }
            }

            writer.CreateAssetInFolder(obfuscatedMesh, paths.Folders.MeshGuid, paths.MeshAssetName(mesh));
            return obfuscatedMesh;
        }

        List<int>[] Partition(Mesh mesh, int shape, Vector3[] vertices, Vector3[] normals, Vector3[] tangents, byte[] flags)
        {
            // One vertex belongs to the same part in every frame, including its normal and tangent deltas.
            System.Array.Clear(flags, 0, flags.Length);
            for (int frame = 0; frame < mesh.GetBlendShapeFrameCount(shape); ++frame)
            {
                mesh.GetBlendShapeFrameVertices(shape, frame, vertices, normals, tangents);
                for (int v = 0; v < flags.Length; ++v)
                {
                    if (!vertices[v].Equals(Vector3.zero))
                        flags[v] = 2;
                    else if (flags[v] == 0 && (!normals[v].Equals(Vector3.zero) || !tangents[v].Equals(Vector3.zero)))
                        flags[v] = 1;
                }
            }

            // Distribute moving vertices first so a part cannot contain all the motion while others only change shading.
            var moving = new List<int>();
            var shading = new List<int>();
            for (int v = 0; v < flags.Length; ++v)
            {
                if (flags[v] == 2) moving.Add(v);
                if (flags[v] == 1) shading.Add(v);
            }
            int limit = mesh.GetBlendShapeFrameCount(shape) == 1 ? 3 : random.Next(2, 4);
            int count = System.Math.Min(limit, moving.Count == 0 ? shading.Count : moving.Count);
            if (count < 2)
                return null;

            Shuffle(moving);
            Shuffle(shading);
            var groups = new List<int>[count];
            for (int i = 0; i < count; ++i)
                groups[i] = new List<int>();
            for (int i = 0; i < moving.Count; ++i)
                groups[i % count].Add(moving[i]);
            for (int i = 0; i < shading.Count; ++i)
                groups[i % count].Add(shading[i]);
            return groups;
        }

        // Only the descriptor settings that point at the obfuscated renderer may be remapped:
        // other renderers have their own shape order, and their indices must stay as they are.
        public void ChangeObfuscatedBlendShapeInDescriptor(VRCAvatarDescriptor descriptor, SkinnedMeshRenderer renderer)
        {
            if (descriptor.VisemeSkinnedMesh == renderer)
            {
                if (descriptor.VisemeBlendShapes != null)
                {
                    for (int i = 0; i < descriptor.VisemeBlendShapes.Length; i++)
                    {
                        string viseme = descriptor.VisemeBlendShapes[i];
                        descriptor.VisemeBlendShapes[i] = GetOriginalBlendShapeName(viseme) ?? viseme;
                    }
                }
                string mouthOpen = descriptor.MouthOpenBlendShapeName;
                descriptor.MouthOpenBlendShapeName = GetOriginalBlendShapeName(mouthOpen) ?? mouthOpen;
            }

            var eyeSettings = descriptor.customEyeLookSettings;
            if (eyeSettings.eyelidsSkinnedMesh == renderer && eyeSettings.eyelidsBlendshapes != null)
            {
                // The new mesh holds the shapes in shuffled order, so shape idx moves to its position in the list.
                // -1 (no shape) stays -1.
                for (int i = 0; i < eyeSettings.eyelidsBlendshapes.Length; i++)
                    eyeSettings.eyelidsBlendshapes[i] = obfuscatedBlendShapeIndex.IndexOf(eyeSettings.eyelidsBlendshapes[i]);
            }
        }

        public static bool IsFaceTrackingMesh(VRCAvatarDescriptor descriptor, SkinnedMeshRenderer renderer)
        {
#if SHELL_VRC_FACE_TRACKING // Define in .asmdef. Enabled for VRC SDK 3.10.6+
            return descriptor != null && renderer != null && descriptor.faceTrackingMeshes != null && descriptor.faceTrackingMeshes.Contains(renderer);
#else
            return false;
#endif
        }

        // Renames the shapes in the descriptor's face tracking settings (SDK 3.10.6 and later). They name a shape once for
        // all face tracking meshes, so this runs after every renderer, with the names the face tracking meshes shared.
        // A face tracking mesh that wasn't obfuscated keeps the old names, so a shape named for both loses one of them.
        public void ChangeFaceTrackingNamesInDescriptor(VRCAvatarDescriptor descriptor, ICollection<SkinnedMeshRenderer> obfuscatedRenderers)
        {
#if SHELL_VRC_FACE_TRACKING
            if (descriptor == null || sharedBlendShapeNames.Count == 0)
                return;

            var unobfuscatedShapes = new HashSet<string>();
            if (descriptor.faceTrackingMeshes != null)
            {
                foreach (SkinnedMeshRenderer renderer in descriptor.faceTrackingMeshes)
                {
                    if (renderer == null || renderer.sharedMesh == null || obfuscatedRenderers.Contains(renderer))
                        continue;
                    for (int i = 0; i < renderer.sharedMesh.blendShapeCount; i++)
                        unobfuscatedShapes.Add(renderer.sharedMesh.GetBlendShapeName(i));
                }
            }

            var conflicts = new SortedSet<string>();
            string Rename(string name)
            {
                if (string.IsNullOrEmpty(name) || !sharedBlendShapeNames.TryGetValue(name, out string renamed))
                    return name;
                if (unobfuscatedShapes.Contains(name))
                    conflicts.Add(name);
                return renamed;
            }

            if (descriptor.faceTrackingBlendshapesSetList != null)
            {
                foreach (var set in descriptor.faceTrackingBlendshapesSetList)
                {
                    if (set == null)
                        continue;
                    if (set.faceTrackingBlendshapeNames != null)
                    {
                        for (int i = 0; i < set.faceTrackingBlendshapeNames.Length; i++)
                            set.faceTrackingBlendshapeNames[i] = Rename(set.faceTrackingBlendshapeNames[i]);
                    }
                    if (set.visemeBlendshapeNames != null)
                    {
                        for (int i = 0; i < set.visemeBlendshapeNames.Length; i++)
                            set.visemeBlendshapeNames[i] = Rename(set.visemeBlendshapeNames[i]);
                    }
                }
            }
            if (descriptor.faceTrackingParameterBehaviors != null)
            {
                foreach (var behavior in descriptor.faceTrackingParameterBehaviors)
                {
                    if (behavior != null)
                        behavior.targetBlendshapeName = Rename(behavior.targetBlendshapeName);
                }
            }

            if (conflicts.Count > 0)
            {
                Debug.LogWarningFormat(descriptor,
                    "[ShellProtector] Face tracking names blendshapes that are on both obfuscated and non-obfuscated face tracking meshes, so they only move on the obfuscated ones: {0}. Obfuscate all face tracking meshes or none of them.",
                    string.Join(", ", conflicts));
            }
#endif
        }

        public void ObfuscateBlendshapeInAnim(AnimatorController anim, GameObject obj, OutputPaths paths, AssetWriter writer,
            Transform relativeRoot = null)
        {
            if (anim == null)
                return;

            outputPaths = paths;
            string path = relativeRoot == null ? GetAnimationPath(obj.transform)
                : AnimationUtility.CalculateTransformPath(obj.transform, relativeRoot);
            AnimatorManager.RewriteLayerMotions(anim, motion => RewriteMotion(motion, path), skipKeyLayers: true);
        }

        Motion RewriteMotion(Motion motion, string path)
        {
            if (motion is AnimationClip clip)
                return ChangeBlendShapeInClip(clip, path);
            if (motion is BlendTree tree)
            {
                var children = tree.children;
                bool changed = false;
                for (int i = 0; i < children.Length; ++i)
                {
                    Motion updated = RewriteMotion(children[i].motion, path);
                    if (updated == children[i].motion)
                        continue;
                    children[i].motion = updated;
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

        public AnimationClip ChangeBlendShapeInClip(AnimationClip clip, GameObject obj)
            => ChangeBlendShapeInClip(clip, GetAnimationPath(obj.transform));

        AnimationClip ChangeBlendShapeInClip(AnimationClip clip, string path)
        {
            const string prefix = "blendShape.";
            var removed = new List<EditorCurveBinding>();
            var bindings = new List<EditorCurveBinding>();
            var curves = new List<AnimationCurve>();
            foreach (var binding in AnimationUtility.GetCurveBindings(clip))
            {
                if (binding.type != typeof(SkinnedMeshRenderer) || binding.path != path ||
                    !binding.propertyName.StartsWith(prefix) ||
                    !shapeParts.TryGetValue(binding.propertyName.Substring(prefix.Length), out var outputs))
                    continue;

                var curve = AnimationUtility.GetEditorCurve(clip, binding);
                removed.Add(binding);
                if (outputs.Length == 1)
                {
                    bindings.Add(EditorCurveBinding.FloatCurve(path, binding.type, prefix + outputs[0].Name));
                    curves.Add(curve);
                    continue;
                }

                Keyframe[] keys = curve.keys;
                var variation = outputs[0].Mix == 0 ? null : CreateVariation(keys);
                foreach (Part part in outputs)
                {
                    bindings.Add(EditorCurveBinding.FloatCurve(path, binding.type, prefix + part.Name));
                    curves.Add(TransformCurve(curve, keys, variation, part));
                }
            }
            if (bindings.Count == 0)
                return clip;

            // VRCFury can put the user's own clips back into an NDMF controller.
            AnimationClip writable = Copies.GetWritable(clip, "_obfuscated", outputPaths);
            // Unity can keep the old binding on single-curve clips if removals and additions share a batch.
            AnimationUtility.SetEditorCurves(writable, removed.ToArray(), new AnimationCurve[removed.Count]);
            AnimationUtility.SetEditorCurves(writable, bindings.ToArray(), curves.ToArray());
            return writable;
        }

        float RandomRange(float min, float max) => min + (max - min) * (float)random.NextDouble();

        // All three parts use the same variation, with their own coefficients. Keep the time handles
        // identical so weighted Hermite interpolation also cancels between keys.
        Keyframe[] CreateVariation(Keyframe[] keys)
        {
            var variation = new Keyframe[keys.Length];
            float bias = 0f;
            for (int i = 0; i < keys.Length; ++i)
            {
                var key = keys[i];
                // Change the ratio across keys, but keep holds flat and zero weights inactive.
                if (i == 0 || key.value != keys[i - 1].value)
                {
                    float previous = bias;
                    do
                        bias = RandomRange(-0.06f, 0.06f);
                    while (Mathf.Abs(bias - previous) < 0.01f);
                }
                variation[i].value = key.value * bias;
                if (!float.IsInfinity(key.inTangent))
                    variation[i].inTangent = key.inTangent * bias;
                if (!float.IsInfinity(key.outTangent))
                    variation[i].outTangent = key.outTangent * bias;
            }
            for (int i = 1; i < keys.Length; ++i)
            {
                var a = keys[i - 1];
                var b = keys[i];
                float duration = b.time - a.time;
                if (duration <= 0f || float.IsInfinity(a.outTangent) || float.IsInfinity(b.inTangent))
                    continue;
                // Vary a Bezier control value in proportion to its magnitude, so a control polygon
                // inside [0,100] stays there even with weighted tangents or a zero endpoint.
                if (a.value == b.value && a.outTangent == 0f && b.inTangent == 0f)
                    continue;
                float left = (a.weightedMode & WeightedMode.Out) != 0 ? a.outWeight : 1f / 3f;
                float right = (b.weightedMode & WeightedMode.In) != 0 ? b.inWeight : 1f / 3f;
                float x = left * duration;
                float y = right * duration;
                float start = a.value + x * a.outTangent;
                float end = b.value - y * b.inTangent;
                float change = RandomRange(0.09f, 0.15f) * (random.Next(2) == 0 ? -1f : 1f);
                if (Mathf.Abs(start) * x > Mathf.Abs(end) * y && x > 0f)
                    variation[i - 1].outTangent += change * start / x;
                else if (y > 0f)
                    variation[i].inTangent -= change * end / y;
            }
            return variation;
        }

        static AnimationCurve TransformCurve(AnimationCurve source, Keyframe[] keys, Keyframe[] variation, Part part)
        {
            var result = (Keyframe[])keys.Clone();
            for (int i = 0; i < result.Length; ++i)
            {
                Keyframe key = result[i];
                Keyframe extra = variation == null ? default : variation[i];
                key.value = part.Scale * (key.value + part.Mix * extra.value);
                if (!float.IsInfinity(key.inTangent))
                    key.inTangent = part.Scale * (key.inTangent + part.Mix * extra.inTangent);
                if (!float.IsInfinity(key.outTangent))
                    key.outTangent = part.Scale * (key.outTangent + part.Mix * extra.outTangent);
                result[i] = key;
            }
            return new AnimationCurve(result) { preWrapMode = source.preWrapMode, postWrapMode = source.postWrapMode };
        }

        public void ApplyWeights(SkinnedMeshRenderer renderer, float[] weights)
        {
            for (int i = 0; i < obfuscatedBlendShapeIndex.Count; ++i)
                renderer.SetBlendShapeWeight(i, weights[obfuscatedBlendShapeIndex[i]] * weightScales[i]);
        }

        public IList<int> GetObfuscatedBlendShapeIndex()
        {
            return obfuscatedBlendShapeIndex.AsReadOnly();
        }

        public string GetOriginalBlendShapeName(string obfuscatedBlendShape)
        {
            return obfuscatedBlendShape != null && shapeParts.TryGetValue(obfuscatedBlendShape, out var outputs)
                ? outputs[0].Name : null;
        }
    }
}
#endif
