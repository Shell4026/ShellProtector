#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

#if MODULAR_AVATAR
using nadena.dev.modular_avatar.core;
using nadena.dev.ndmf;
#endif

namespace Shell.Protector
{
    public sealed partial class Pipeline
    {
        void ProcessAvatar()
        {
            bool clone = request.Clone;
            using (timings.Measure("avatar"))
            {
                ReplaceMaterials();
                ReplaceProtectedTextures();
                if (clone)
                {
                    request.Avatar.SetActive(false);
                    AddTester();
                    ExcludeFromTextureCompressors();
                }
            }
            using (timings.Measure("animations"))
            {
                ReplaceMaterialsInAnimations(clone);
                RewriteVrcFuryComponents();
                CollectAnimatedSwapTargets();
                AddKeyAnimations();
            }
            if (settings.EnableBroadcastControl && !ParameterManager.IsOscMultiplexed(settings.SyncSize) && !request.MenuInstalled)
                KeyBroadcastMenu.Install(Avatar, settings.UserKey, paths, writer, saveAsAsset: true, useModularAvatar: true, settings.BroadcastMenuTarget);
            if (!request.DeferObfuscation) FinishMeshes();

            Object.DestroyImmediate(Avatar.GetComponentInChildren<ShellProtector>(true));
        }

        public static AnimatorController GetFx(GameObject avatar, int playableLayer = 4)
        {
            var av3 = avatar.GetComponent<VRCAvatarDescriptor>();
            if (av3 == null || av3.baseAnimationLayers == null)
                return null;
            if (playableLayer == 4)
            {
                for (int i = 0; i < av3.baseAnimationLayers.Length; ++i)
                {
                    if (av3.baseAnimationLayers[i].type == VRCAvatarDescriptor.AnimLayerType.FX)
                        return av3.baseAnimationLayers[i].animatorController as AnimatorController;
                }
            }
            if (playableLayer < 0 || playableLayer >= av3.baseAnimationLayers.Length)
                return null;
            return av3.baseAnimationLayers[playableLayer].animatorController as AnimatorController;
        }

        void ReplaceMaterials(System.Func<Material, Material> originalOf = null)
        {
            ReplaceRendererMaterials(Avatar.GetComponentsInChildren<MeshRenderer>(true), originalOf);
            ReplaceRendererMaterials(Avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true), originalOf);
        }

        void ReplaceRendererMaterials<T>(IEnumerable<T> renderers, System.Func<Material, Material> originalOf) where T : Renderer
        {
            foreach (T renderer in renderers)
            {
                Material[] materials = renderer.sharedMaterials;
                if (materials == null)
                    continue;

                bool changed = false;
                for (int i = 0; i < materials.Length; ++i)
                {
                    Material encrypted = ResolveEncryptedMaterial(materials[i], originalOf);
                    if (encrypted == null)
                        continue;

                    materials[i] = encrypted;
                    Result.meshes.Add(renderer.gameObject);
                    changed = true;
                }

                if (changed)
                    renderer.sharedMaterials = materials;
            }
        }

        Material ResolveEncryptedMaterial(Material material, System.Func<Material, Material> originalOf)
        {
            if (material == null)
                return null;
            if (Result.encryptedMaterials.TryGetValue(material, out Material encrypted))
                return encrypted;
            if (originalOf != null)
            {
                // Optimizers (such as AAO) clone materials and register the replacement in NDMF's ObjectRegistry.
                Material original = originalOf(material);
                if (original != null && original != material && Result.encryptedMaterials.TryGetValue(original, out encrypted))
                    return encrypted;
            }
            return null;
        }

        // The encrypted materials are changed in place, because material swaps in animations point at them.
        public void ReplaceProtectedTextures()
        {
            EnsureOutputs();

            foreach (KeyValuePair<Material, Material> pair in Result.encryptedMaterials)
            {
                Material mat = pair.Value;
                bool changed = false;
                foreach (string name in mat.GetTexturePropertyNames())
                {
                    if (!(mat.GetTexture(name) is Texture2D texture))
                        continue;
                    Texture replacement = GetEncryptedMaterialSlot(mat, name, texture, pair.Key);
                    if (replacement == null)
                        continue;
                    mat.SetTexture(name, replacement);
                    changed = true;
                }
                if (changed)
                    EditorUtility.SetDirty(mat);
            }

            ReplaceProcessedTexturesWithFallbacks(Avatar.GetComponentsInChildren<MeshRenderer>(true));
            ReplaceProcessedTexturesWithFallbacks(Avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true));
        }

        // Avatar Compressor can bake colors into one slot's texture only, so slots that shared a texture get different copies.
        bool TryGetProcessedTexture(Texture2D texture, out ProcessedTexture processed)
        {
            if (Result.processedTextures.TryGetValue(texture, out processed))
                return true;
            Texture2D main = Result.processedTextures.Keys.FirstOrDefault(t => HasSameOriginal(texture, t));
            return main != null && Result.processedTextures.TryGetValue(main, out processed);
        }

        bool IsEncryptedEmissionMap(Texture2D texture)
        {
            return Result.encryptedEmissionMaps.Any(t => HasSameOriginal(texture, t));
        }

        static bool HasSameOriginal(Texture a, Texture b)
        {
#if MODULAR_AVATAR
            return Equals(ObjectRegistry.GetReference(a), ObjectRegistry.GetReference(b));
#else
            return a == b;
#endif
        }

        // null leaves the slot to the copy from GetFallbackMaterial.
        Texture GetEncryptedMaterialSlot(Material mat, string name, Texture2D texture, Material source)
        {
            if (!TryGetProcessedTexture(texture, out ProcessedTexture processed))
            {
                // Nothing reuses an emission map's decrypted color. The selected slot already holds black.
                return IsEncryptedEmissionMap(texture) ? EncryptionFallback : null;
            }

            // An unselected emission slot. A selected one already holds black.
            if (EmissionEncryption.IsEmissionMap(mat, name))
                return GetLargestFallback(processed);

            // Hidden lilToon variants lose the shader family name when injected.
            bool poiyomi = shaderManager.IsPoiyomi(source.shader);
            bool lilToon = shaderManager.IsLilToon(source.shader);
            bool isMain = HasSameOriginal(texture, source.mainTexture);
            // The injected shader draws the rim with the decrypted main color, so a rim slot holding the main texture takes
            // the material's encrypted texture. Any other protected texture there gets the encryption fallback.
            if (poiyomi && (name == "_RimTex" || name == "_Rim2Tex") || lilToon && name == "_RimColorTex")
                return isMain ? mat.GetTexture(LilToonShaders.GetObfuscation().EncryptTexture0) : EncryptionFallback;
            if (lilToon && name == "_RimShadeMask")
                return isMain ? GetLargestFallback(processed) : EncryptionFallback;
            if (poiyomi && name == "_OutlineTexture" || lilToon && name == "_OutlineTex")
                return GetLargestFallback(processed);
            return null;
        }

        void ReplaceProcessedTexturesWithFallbacks<T>(IEnumerable<T> renderers) where T : Renderer
        {
            foreach (T renderer in renderers)
            {
                Material[] mats = renderer.sharedMaterials;
                if (mats == null)
                    continue;

                bool rendererChanged = false;
                for (int i = 0; i < mats.Length; ++i)
                {
                    Material fallbackMaterial = mats[i] != null ? GetFallbackMaterial(mats[i]) : null;
                    if (fallbackMaterial == null)
                        continue;
                    mats[i] = fallbackMaterial;
                    rendererChanged = true;
                }

                if (rendererChanged)
                    renderer.sharedMaterials = mats;
            }
        }

        Material GetFallbackMaterial(Material source)
        {
            if (Result.fallbackMaterials.TryGetValue(source, out Material copy))
                return copy;

            foreach (string name in source.GetTexturePropertyNames())
            {
                if (!(source.GetTexture(name) is Texture2D texture))
                    continue;
                Texture2D fallback;
                if (TryGetProcessedTexture(texture, out ProcessedTexture processedTexture))
                    fallback = GetLargestFallback(processedTexture);
                else if (IsEncryptedEmissionMap(texture))
                    fallback = EncryptionFallback;
                else
                    continue;

                if (copy == null)
                {
                    // Always a new copy: a file with this name can be an earlier build's copy, or the copy of another material
                    // with the same name, and its other properties would be wrong.
                    copy = Object.Instantiate(source);
                    writer.CreateAssetInFolder(copy, paths.Folders.MatGuid, paths.DuplicatedMaterialName(source));
                }
                copy.SetTexture(name, fallback);
            }

            if (copy != null)
                EditorUtility.SetDirty(copy);
            Result.fallbackMaterials[source] = copy;
            return copy;
        }

        // Noise and textures smaller than 128 pixels can leave the preview list empty.
        Texture2D GetLargestFallback(ProcessedTexture processedTexture)
        {
            if (processedTexture.FallbackOptions.Count == 0)
                return EncryptionFallback;
            int idx = processedTexture.FallbackOptions.IndexOf(processedTexture.FallbackOptions.Max());
            return processedTexture.Fallbacks[idx];
        }

        void AddTester()
        {
            GameObject protectorObject = Avatar.GetComponentInChildren<ShellProtector>(true).gameObject;
            var tester = protectorObject.AddComponent<ShellProtectorTester>();
            tester.Language = settings.Language;
            tester.LanguageIndex = settings.LanguageIndex;
            tester.Protector = request.Owner;
            tester.UserKeyLength = settings.KeySize;
            tester.generatedMaterials = Result.encryptedMaterials.Values.ToArray();
            tester.buildSyncSize = settings.SyncSize;
            tester.buildBroadcastControl = settings.EnableBroadcastControl;
            tester.buildParameters = BuildValidation.ParameterSnapshot.Create(settings);
        }

        // The encrypted copy is built later without this pipeline, so Avatar Compressor has to skip its textures.
        void ExcludeFromTextureCompressors()
        {
            foreach (MonoBehaviour compressor in FindTextureCompressors(Avatar))
            {
                var serialized = new SerializedObject(compressor);
                SerializedProperty excludedPaths = serialized.FindProperty("ExcludedPaths");
                if (excludedPaths == null)
                    continue;
                // VRCFury runs first and copies the generated textures into its own folder.
                foreach (string path in new[] { paths.Avatar + "/", "Packages/com.vrcfury.temp/" })
                {
                    excludedPaths.arraySize++;
                    excludedPaths.GetArrayElementAtIndex(excludedPaths.arraySize - 1).stringValue = path;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
        }

        public static IEnumerable<MonoBehaviour> FindTextureCompressors(GameObject avatar)
        {
            return avatar.GetComponentsInChildren<MonoBehaviour>(true)
                .Where(c => c != null && c.GetType().FullName == "dev.limitex.avatar.compressor.TextureCompressor");
        }

        // Runs before anything changes, so the copy never edits the original's controllers.
        bool DuplicateAnimators()
        {
            var av3 = Avatar.GetComponent<VRCAvatarDescriptor>();
            VRCAvatarDescriptor.CustomAnimLayer[] layers = av3.baseAnimationLayers ?? new VRCAvatarDescriptor.CustomAnimLayer[0];
            var special = av3.specialAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>();
            AnimatorController[] layerCopies = AnimatorManager.DuplicateAnimators(layers.Concat(special).Select(l => l.animatorController).ToArray(), paths, writer);
            if (layerCopies == null)
                return false;

#if MODULAR_AVATAR
            // Copied separately from the layers: a merged animator that is also a layer must not get the key layers.
            var mergeAnimators = Avatar.GetComponentsInChildren<ModularAvatarMergeAnimator>(true);
            AnimatorController[] mergeCopies = AnimatorManager.DuplicateAnimators(mergeAnimators.Select(m => m.animator).ToArray(), paths, writer);
            if (mergeCopies == null)
                return false;

            for (int i = 0; i < mergeCopies.Length; ++i)
            {
                if (mergeCopies[i] != null)
                    mergeAnimators[i].animator = mergeCopies[i];
            }
#endif
            for (int i = 0; i < layerCopies.Length; ++i)
            {
                if (layerCopies[i] == null)
                    continue;
                if (i < layers.Length)
                    layers[i].animatorController = layerCopies[i];
                else
                    special[i - layers.Length].animatorController = layerCopies[i];
            }
            return true;
        }

        void AddKeyAnimations()
        {
            AnimatorController fx = GetFx(Avatar);

            string animationDir = writer.ResolveFolderPath(paths.Folders.AnimGuid);
            ShaderObfuscation obfuscation = LilToonShaders.GetObfuscation();
            GameObject[] targets = Result.meshes.Where(m => m != null).ToArray();
            AnimatorManager.CreateKeyAnimations(OutputPaths.Combine(settings.RuntimeDir, "Animations"), paths, writer, targets, settings.UserKey, obfuscation, Avatar.transform);
            AnimatorManager.AddKeyLayer(fx, animationDir, settings.KeySize, settings.SyncSize, 3.0f, settings.UserKey, settings.EnableBroadcastControl, obfuscation.DecoyKeyCount);
        }

        void CollectAnimatedSwapTargets()
        {
            if (Result.encryptedMaterials.Count == 0)
                return;
            string meshBindProperty = LilToonShaders.GetObfuscation().MeshBind;
            HashSet<GameObject> animated = MeshSecretBinder.CollectAnimatedEncryptedTargets(
                Avatar, new HashSet<Material>(Result.encryptedMaterials.Values), meshBindProperty);
            Result.meshes.UnionWith(animated);
        }

        void SyncKeyAnimations()
        {
            if (Result.encryptedMaterials.Count == 0)
                return;
            var targets = BuildValidation.Targets(Avatar, LilToonShaders.GetObfuscation(), Result.encryptedMaterials.Values);
            if (targets.Count == 0) return;
            Result.meshes.UnionWith(targets.Keys);

            AnimatorController fx = GetFx(Avatar);
            if (fx == null)
                return;

            AnimatorManager.AddKeyCurvesToController(
                fx, Avatar, targets.Keys.ToArray(), settings.KeySize, settings.UserKey, LilToonShaders.GetObfuscation(),
                clip => Result.clipCopies.GetWritable(clip, "_encrypted", paths));
            Result.clipCopies.SaveAll(paths, writer);
        }

        void RewriteVrcFuryComponents()
        {
            if (Result.encryptedMaterials.Count == 0 && Result.processedTextures.Count == 0)
                return;
            var encryptedValues = new HashSet<Material>(Result.encryptedMaterials.Values);
            VrcFuryRewriter.Rewrite(
                Avatar,
                material => ResolveAnimatedMaterial(material, null),
                material => material != null && encryptedValues.Contains(material),
                clip => Result.clipCopies.GetWritable(clip, "_encrypted", paths),
                () => Result.clipCopies.SaveAll(paths, writer),
                paths,
                writer,
                Result.meshes);
        }

        // Runs after VRCFury and before Avatar Optimizer so AAO sees the encrypted materials and key targets.
        public static void RunDeferredMaterialRewrites(GameObject avatar, BuildSettings settings, BuildResult result, System.Func<Material, Material> originalOf = null)
        {
            var pipeline = new Pipeline(new BuildRequest(avatar, false), settings, result);
            using (pipeline.timings.Measure("avatar"))
            {
                pipeline.EnsureOutputs();
                pipeline.ReplaceMaterials(originalOf);
                pipeline.ReplaceProtectedTextures();
            }
            using (pipeline.timings.Measure("animations"))
            {
                pipeline.ReplaceMaterialsInAnimations(true, originalOf);
                pipeline.SyncKeyAnimations();
            }
            using (pipeline.timings.Measure("save"))
                AssetDatabase.SaveAssets();
            Debug.LogFormat("[ShellProtector] Deferred material pass {0}: {1}", avatar.name, pipeline.timings);
        }

        // Runs after optimizers and tools that validate blendshapes by their original names.
        public static void RunDeferredPass(GameObject avatar, BuildSettings settings, BuildResult result, System.Func<Material, Material> originalOf = null)
        {
            // A plugin may have restored the controller since Transforming.
            ClearRootController(avatar);
            result.clipCopies.KeepInMemory();
            var pipeline = new Pipeline(new BuildRequest(avatar, false), settings, result);
            using (pipeline.timings.Measure("avatar"))
            {
                pipeline.EnsureOutputs();
                pipeline.ReplaceMaterials(originalOf);
                pipeline.ReplaceProtectedTextures();
            }
            using (pipeline.timings.Measure("animations"))
            {
                pipeline.ReplaceMaterialsInAnimations(true, originalOf);
                pipeline.SyncKeyAnimations();
            }
            pipeline.FinishMeshes(originalOf);
            if (settings.ObfuscateParameters)
            {
                using (pipeline.timings.Measure("parameters"))
                {
                    int renamed = ParameterObfuscator.Obfuscate(avatar, settings.UserKey, settings.ParameterExclusions, result.clipCopies, pipeline.paths, pipeline.writer);
                    Debug.LogFormat("[ShellProtector] Renamed {0} parameter(s).", renamed);
                }
            }
            // Last: every step before it finds the renderers and writes animation paths by their original names.
            if (settings.ObfuscateHierarchy)
            {
                using (pipeline.timings.Measure("hierarchy"))
                {
                    int renamed = HierarchyObfuscator.Obfuscate(avatar, settings.PreserveMMD, result.clipCopies, pipeline.paths, pipeline.writer);
                    Debug.LogFormat("[ShellProtector] Renamed {0} object(s) in the hierarchy.", renamed);
                }
            }
            // After the hierarchy: its clip and mask copies are renamed too.
            if (settings.ObfuscateAssets)
            {
                using (pipeline.timings.Measure("assets"))
                {
                    int renamed = AssetNameObfuscator.Obfuscate(avatar, pipeline.paths);
                    Debug.LogFormat("[ShellProtector] Renamed {0} asset(s).", renamed);
                }
            }
            using (pipeline.timings.Measure("save"))
                AssetDatabase.SaveAssets();
            BuildValidation.Finalized(avatar);
            Debug.LogFormat("[ShellProtector] Deferred pass {0}: {1}", avatar.name, pipeline.timings);
        }

        void FinishMeshes(System.Func<Material, Material> originalOf = null)
        {
            using (timings.Measure("blendshapes"))
                ObfuscateBlendShapes(request.Clone);
            if (settings.RepackUv) RepackUv(originalOf);
            if (settings.ReorderVertices)
                using (timings.Measure("reorder"))
                    ReorderVertices();
            using (timings.Measure("meshsecret"))
                BindMeshSecrets();
            // Vertex encryption needs the final mesh and the secret mixed into its key.
            using (timings.Measure("vertices"))
                EncryptVertices();
        }

        void ReorderVertices()
        {
            var copies = new Dictionary<Mesh, Mesh>();
            foreach (var obj in Result.meshes)
            {
                if (obj == null || !obj.transform.IsChildOf(Avatar.transform)) continue;
                var renderer = obj.GetComponent<Renderer>();
                if (!(renderer is SkinnedMeshRenderer || renderer is MeshRenderer)) continue;
                // Cloth coefficients and additional streams address the original vertex indices.
                if (obj.GetComponent<Cloth>() != null ||
                    renderer is MeshRenderer mr && mr.additionalVertexStreams != null) continue;
                var source = RendererMesh(renderer);
                if (source == null || source.vertexCount < 2 || !source.isReadable) continue;
                if (!copies.TryGetValue(source, out var mesh))
                {
                    mesh = VertexReorder.CreateMesh(source);
                    if (request.Clone)
                        writer.CreateAssetInFolder(mesh, paths.Folders.MeshGuid, paths.MeshAssetName(source));
                    copies.Add(source, mesh);
                }
                AssignMesh(renderer, mesh);
            }
            Debug.LogFormat("[ShellProtector] Reordered vertices on {0} mesh(es).", copies.Count);
        }

        static Mesh RendererMesh(Renderer renderer) => renderer is SkinnedMeshRenderer skinned
            ? skinned.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;

        static void AssignMesh(Renderer renderer, Mesh mesh)
        {
            if (renderer is SkinnedMeshRenderer skinned)
            {
                var weights = new float[mesh.blendShapeCount];
                for (int i = 0; i < weights.Length; i++) weights[i] = skinned.GetBlendShapeWeight(i);
                skinned.sharedMesh = mesh;
                for (int i = 0; i < weights.Length; i++) skinned.SetBlendShapeWeight(i, weights[i]);
            }
            else renderer.GetComponent<MeshFilter>().sharedMesh = mesh;
        }

        public void BindMeshSecrets()
        {
            if (Result.meshSecret == 0u || Result.encryptedMaterials.Count == 0)
                return;
            EnsureOutputs();
            string meshBindProperty = LilToonShaders.GetObfuscation().MeshBind;
            int updated = MeshSecretBinder.BindAvatarMeshes(Avatar, new HashSet<Material>(Result.encryptedMaterials.Values), Result.meshSecret, paths, writer, meshBindProperty, !request.Clone, Result.meshes);
            Debug.LogFormat("[ShellProtector] Bound UV7 mesh secret to {0} mesh(es).", updated);
        }

        public void EncryptVertices()
        {
            if (!settings.EncryptVertices || Result.encryptedMaterials.Count == 0)
                return;
            EnsureOutputs();
            int updated = VertexEncryption.EncryptAvatarMeshes(Avatar, Result.keyBytes, Result.meshSecret, settings.VertexStrength, paths, writer, !request.Clone);
            Debug.LogFormat("[ShellProtector] Encrypted the vertices of {0} mesh(es).", updated);
        }

        public void ObfuscateBlendShapes(bool clone)
        {
            EnsureOutputs();
            var av3 = Avatar.GetComponent<VRCAvatarDescriptor>();

            Obfuscator obfuscator = ScriptableObject.CreateInstance<Obfuscator>();
            obfuscator.PreserveMmd = settings.PreserveMMD;
            obfuscator.Copies = Result.clipCopies;

            // The original and its clone have the same component order, even when several renderers share one mesh.
            var originals = clone ? request.Avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true) : null;
            var childRenderers = clone ? Avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true) : null;
            var controllers = (av3.baseAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                .Concat(av3.specialAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                .Select(layer => layer.animatorController).OfType<AnimatorController>().Distinct().ToArray();
            var obfuscatedRenderers = new HashSet<SkinnedMeshRenderer>();

#if MODULAR_AVATAR
            //Check localblendshape is empty in MA Blendshape Sync
            var maBlendshapeSyncs = Avatar.GetComponentsInChildren<ModularAvatarBlendshapeSync>(true);
            foreach (var maBlendshapeSync in maBlendshapeSyncs)
            {
                for (int i = 0; i < maBlendshapeSync.Bindings.Count; ++i)
                {
                    var binding = maBlendshapeSync.Bindings[i];
                    if (binding.LocalBlendshape == null || binding.LocalBlendshape == "")
                        binding.LocalBlendshape = string.Copy(binding.Blendshape);

                    maBlendshapeSync.Bindings[i] = binding;
                }
            }
#endif
            foreach (var renderer in settings.ObfuscationRenderers)
            {
                if (renderer == null)
                    continue;
                SkinnedMeshRenderer selectRenderer = renderer;
                if (clone)
                {
                    int index = System.Array.IndexOf(originals, renderer);
                    if (index < 0 || index >= childRenderers.Length)
                        continue;
                    selectRenderer = childRenderers[index];
                }
                else if (!renderer.transform.IsChildOf(Avatar.transform))
                    continue;
                if (!obfuscatedRenderers.Add(selectRenderer))
                    continue;

                Mesh mesh = selectRenderer.sharedMesh;
                if (mesh == null)
                {
                    Debug.LogErrorFormat("{0} haven't mesh", renderer.transform.name);
                    continue;
                }
                bool faceTracking = Obfuscator.IsFaceTrackingMesh(av3, selectRenderer);
                var keepWhole = settings.SplitBlendShapes ? Obfuscator.DirectlyDrivenShapes(av3, selectRenderer) : null;
#if MODULAR_AVATAR
                if (keepWhole != null)
                {
                    foreach (var sync in maBlendshapeSyncs)
                    {
                        foreach (var binding in sync.Bindings)
                        {
                            if (binding.ReferenceMesh?.Get(sync) == selectRenderer.gameObject)
                                keepWhole.Add(binding.Blendshape);
                            if (sync.gameObject == selectRenderer.gameObject)
                                keepWhole.Add(binding.LocalBlendshape);
                        }
                    }
                }
#endif
                var weights = new float[mesh.blendShapeCount];
                for (int i = 0; i < weights.Length; ++i)
                    weights[i] = selectRenderer.GetBlendShapeWeight(i);
                Mesh newMesh = obfuscator.ObfuscateBlendShapeMesh(mesh, paths, writer, faceTracking, keepWhole);
                selectRenderer.sharedMesh = newMesh;
                obfuscator.ApplyWeights(selectRenderer, weights);
#if MODULAR_AVATAR
                //Change MA Blendshape Sync component
                foreach (var maBlendshapeSync in maBlendshapeSyncs)
                {
                    for (int i = 0; i < maBlendshapeSync.Bindings.Count; ++i)
                    {
                        var binding = maBlendshapeSync.Bindings[i];

                        GameObject targetObject = binding.ReferenceMesh?.Get(maBlendshapeSync);
                        if (targetObject == null)
                            continue;
                        SkinnedMeshRenderer targetRenderer = targetObject.GetComponent<SkinnedMeshRenderer>();
                        SkinnedMeshRenderer syncRenderer = maBlendshapeSync.GetComponent<SkinnedMeshRenderer>();

                        if (targetRenderer != null && targetRenderer == selectRenderer)
                        {
                            string obfuscatedShape = obfuscator.GetOriginalBlendShapeName(binding.Blendshape);
                            if (obfuscatedShape != null)
                                binding.Blendshape = obfuscatedShape;
                        }

                        if (syncRenderer != null && syncRenderer == selectRenderer)
                        {
                            string obfuscatedShape = obfuscator.GetOriginalBlendShapeName(binding.LocalBlendshape);
                            if (obfuscatedShape != null)
                                binding.LocalBlendshape = obfuscatedShape;
                        }

                        maBlendshapeSync.Bindings[i] = binding;
                    }
                }

                if (clone)
                {
                    var maMergeAnims = Avatar.GetComponentsInChildren<ModularAvatarMergeAnimator>(true);
                    foreach (var maMergeAnim in maMergeAnims)
                    {
                        Transform root = Avatar.transform;
                        if (maMergeAnim.pathMode == MergeAnimatorPathMode.Relative)
                            root = maMergeAnim.relativePathRoot?.Get(maMergeAnim)?.transform ?? maMergeAnim.transform;
                        if (selectRenderer.transform.IsChildOf(root))
                            obfuscator.ObfuscateBlendshapeInAnim(maMergeAnim.animator as AnimatorController, selectRenderer.gameObject, paths, writer, root);
                    }
                }
#endif
                foreach (var controller in controllers)
                    obfuscator.ObfuscateBlendshapeInAnim(controller, selectRenderer.gameObject, paths, writer);
                obfuscator.ChangeObfuscatedBlendShapeInDescriptor(av3, selectRenderer);
                obfuscator.Clean();
                Result.clipCopies.SaveDirty();
            }
            obfuscator.ChangeFaceTrackingNamesInDescriptor(av3, obfuscatedRenderers);
            Object.DestroyImmediate(obfuscator);
            Result.clipCopies.SaveAll(paths, writer);
        }

        // With copyClips a clip is copied before it changes: the manual copy shares the original's clips, and the deferred
        // pass also sees the user's own clips that VRCFury puts back.
        void ReplaceMaterialsInAnimations(bool copyClips, System.Func<Material, Material> originalOf = null)
        {
            EnsureOutputs();
            if (Result.encryptedMaterials.Count == 0 && Result.processedTextures.Count == 0)
                return;

            var controllers = new List<AnimatorController>();
            var descriptor = Avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor != null)
            {
                var layers = (descriptor.baseAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                    .Concat(descriptor.specialAnimationLayers ?? System.Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>());
                foreach (var layer in layers)
                {
                    if (layer.animatorController is AnimatorController ac)
                        controllers.Add(ac);
                }
            }
#if MODULAR_AVATAR
            if (request.Clone)
            {
                foreach (var maMergeAnim in Avatar.GetComponentsInChildren<ModularAvatarMergeAnimator>(true))
                    controllers.Add(maMergeAnim.animator as AnimatorController);
            }
#endif
            System.Func<AnimationClip, AnimationClip> getWritable = clip => clip;
            if (copyClips)
                getWritable = clip => Result.clipCopies.GetWritable(clip, "_encrypted", paths);
            AnimatorManager.ReplaceMaterials(controllers, material => ResolveAnimatedMaterial(material, originalOf), getWritable);
            Result.clipCopies.SaveAll(paths, writer);
        }

        Material ResolveAnimatedMaterial(Material material, System.Func<Material, Material> originalOf)
        {
            Material encrypted = ResolveEncryptedMaterial(material, originalOf);
            if (encrypted != null)
                material = encrypted;
            return GetFallbackMaterial(material) ?? material;
        }
    }
}
#endif
