#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Shell.Protector
{
    public sealed partial class Pipeline
    {
        sealed class AtlasGroup
        {
            public readonly HashSet<Material> materials = new HashSet<Material>();
            public readonly Dictionary<Renderer, List<int>> submeshes = new Dictionary<Renderer, List<int>>();
            public bool blocked;
        }

        static Mesh AtlasMesh(Renderer renderer) => renderer is SkinnedMeshRenderer skinned
            ? skinned.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;

        static bool IsAtlasBuildMaterial(Material material)
        {
            if (!EditorUtility.IsPersistent(material)) return true;
            string path = AssetDatabase.GetAssetPath(material);
            return AssetNameObfuscator.IsNdmfAsset(path) ||
                path.StartsWith("Packages/com.vrcfury.temp/Builds/", StringComparison.Ordinal) && AssetDatabase.IsSubAsset(material);
        }

        // VRCFury saves deep copies of generated textures next to its material subassets.
        // Imported normal maps and other user textures usually retain their original reference.
        static bool SameAtlasTexture(Texture a, Texture b)
        {
            if (a == b) return true;
            return a is Texture2D x && b is Texture2D y && x.width == y.width && x.height == y.height &&
                x.graphicsFormat == y.graphicsFormat && x.mipmapCount == y.mipmapCount &&
                x.imageContentsHash.isValid && x.imageContentsHash == y.imageContentsHash;
        }

        static bool MatchesAtlasMaterial(Material target, Material generated, ShaderObfuscation obf)
        {
            return target.shader == generated.shader && target.GetInteger(obf.HashMagic) == generated.GetInteger(obf.HashMagic) &&
                SameAtlasTexture(target.GetTexture(obf.EncryptTexture0), generated.GetTexture(obf.EncryptTexture0)) &&
                SameAtlasTexture(target.mainTexture, generated.mainTexture);
        }

        // The last pass sees merged meshes and late material swaps. Earlier passes must still produce
        // working materials for optimizers and for groups which cannot be moved as a whole.
        void RepackUv(Func<Material, Material> originalOf = null)
        {
            if (Result.atlasSecrets.Count == 0) return;
            using var timing = timings.Measure("uvAtlas");
            var sources = new Dictionary<Material, Material>();
            foreach (var pair in Result.encryptedMaterials)
            {
                sources[pair.Value] = pair.Key;
                if (Result.fallbackMaterials.TryGetValue(pair.Value, out var copy) && copy != null)
                    sources[copy] = pair.Key;
            }
            // AAO registers replacements in NDMF, while VRCFury can copy the entire material
            // without registering it. Only accept a unique match from this build.
            var obf = LilToonShaders.GetObfuscation();
            var byId = Result.encryptedMaterials.ToLookup(pair => pair.Value.GetInteger(obf.HashMagic));

            int clones = 0;
            bool Resolve(Material mat)
            {
                if (mat == null) return false;
                if (sources.ContainsKey(mat)) return true;
                if (request.Clone || !mat.HasProperty(obf.EncryptTexture0) || !mat.HasProperty(obf.HashMagic)) return false;
                if (!IsAtlasBuildMaterial(mat) || mat.GetTexture(obf.EncryptTexture0) == null) return false;
                Material original = originalOf?.Invoke(mat);
                if (original == null || !sources.TryGetValue(original, out var source) || !MatchesAtlasMaterial(mat, original, obf))
                {
                    source = null;
                    foreach (var pair in byId[mat.GetInteger(obf.HashMagic)])
                    {
                        if (!MatchesAtlasMaterial(mat, pair.Value, obf)) continue;
                        if (source != null) return false;
                        source = pair.Key;
                    }
                    if (source == null) return false;
                }
                sources[mat] = source;
                clones++;
                return true;
            }

            var groups = new Dictionary<Texture2D, AtlasGroup>();
            var swaps = MeshSecretBinder.CollectMaterialSwaps(Avatar);
            var swapTargets = new HashSet<GameObject>(swaps.Keys.Select(k => k.target));
            var animated = AnimatedUvTargets();
            foreach (var renderer in Avatar.GetComponentsInChildren<Renderer>(true))
            {
                var slots = renderer.sharedMaterials;
                if (!slots.Any(Resolve) && !swapTargets.Contains(renderer.gameObject)) continue;
                var mesh = AtlasMesh(renderer);
                int count = mesh != null ? mesh.subMeshCount : 0;
                var owners = new Dictionary<int, AtlasGroup>();
                for (int sub = 0; sub < Math.Max(count, 1); sub++)
                {
                    var choices = new HashSet<Material>();
                    int end = sub == count - 1 || count == 0 ? slots.Length : sub + 1;
                    for (int i = sub; i < end; i++)
                    {
                        if (i < slots.Length) choices.Add(slots[i]);
                        if (swaps.TryGetValue((renderer.gameObject, i), out var alternatives)) choices.UnionWith(alternatives);
                    }
                    choices.Remove(null);
                    var users = new HashSet<AtlasGroup>();
                    bool incompatible = false;
                    foreach (var mat in choices)
                    {
                        if (!Resolve(mat) || !(sources[mat].mainTexture is Texture2D main))
                        {
                            incompatible = true;
                            continue;
                        }
                        if (!groups.TryGetValue(main, out var group)) groups[main] = group = new AtlasGroup();
                        group.materials.Add(mat);
                        // The generated .mat should preview the same atlas as the final optimizer copy.
                        group.materials.Add(Result.encryptedMaterials[sources[mat]]);
                        users.Add(group);
                    }
                    if (incompatible || users.Count != 1 || count == 0 || animated.Contains(renderer.gameObject) ||
                        !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer) ||
                        renderer is MeshRenderer mr && mr.additionalVertexStreams != null ||
                        mesh.GetTopology(sub) != MeshTopology.Triangles || !mesh.HasVertexAttribute(VertexAttribute.TexCoord0) ||
                        mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) != 2)
                        foreach (var group in users) group.blocked = true;
                    if (count == 0) continue;
                    var owner = users.Count == 1 ? users.First() : null;
                    int[] indices = mesh.GetIndices(sub);
                    // A vertex cannot take different UVs in two submeshes without splitting it.
                    foreach (int index in indices)
                    {
                        if (owners.TryGetValue(index, out var other) && owner != other)
                        {
                            if (owner != null) owner.blocked = true;
                            if (other != null) other.blocked = true;
                        }
                        owners[index] = owner;
                    }
                    if (owner == null || owner.blocked) continue;
                    if (!owner.submeshes.TryGetValue(renderer, out var list))
                        owner.submeshes[renderer] = list = new List<int>();
                    list.Add(sub);
                }
            }

            int updated = 0;
            var copies = new Dictionary<Renderer, Mesh>();
            foreach (var pair in groups)
            {
                var group = pair.Value;
                if (group.blocked)
                {
                    SkipAtlas(pair.Key, "incompatible mesh, shared vertices, animation or material swap");
                    continue;
                }
                if (!RepackGroup(pair.Key, group, sources, copies)) continue;
                updated++;
            }
            if (request.Clone)
                foreach (var mesh in copies.Values)
                    writer.CreateAssetInFolder(mesh, paths.Folders.MeshGuid, paths.MeshAssetName(mesh));
            Debug.LogFormat("[ShellProtector] UV0 atlas: {0} of {1} texture groups repacked, {2} material clones matched.", updated, groups.Count, clones);
            if (groups.Count == 0)
                Debug.LogWarning("[ShellProtector] UV0 atlas: no encrypted material matched the final renderers or their material swaps.");
        }

        static bool SkipAtlas(Texture2D main, string reason)
        {
            Debug.LogFormat("[ShellProtector] UV0 atlas skipped for {0}: {1}.", main.name, reason);
            return false;
        }

        HashSet<GameObject> AnimatedUvTargets()
        {
            var targets = new HashSet<GameObject>();
            foreach (var clip in MeshSecretBinder.CollectAvatarClips(Avatar))
            {
                foreach (var binding in AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)))
                {
                    string name = binding.propertyName;
                    if (name != "m_Mesh" && !(name.StartsWith("material.", StringComparison.Ordinal) &&
                        (binding.isPPtrCurve || name.Contains("_ST.") || name.Contains("UV") || name.Contains("Pan") ||
                         name.Contains("Scroll") || name.Contains("Angle") || name.Contains("Stochastic") || name.Contains("Decal") || name.Contains("Parallax")))) continue;
                    var target = string.IsNullOrEmpty(binding.path) ? Avatar.transform : Avatar.transform.Find(binding.path);
                    if (target != null) targets.Add(target.gameObject);
                }
            }
            return targets;
        }

        bool RepackGroup(Texture2D main, AtlasGroup group, Dictionary<Material, Material> sources, Dictionary<Renderer, Mesh> copies)
        {
            var maps = new HashSet<Texture2D> { main };
            var properties = new Dictionary<Material, List<string>>();
            foreach (var target in group.materials)
            {
                Material source = sources[target];
                var names = new List<string>();
                if (!CollectAtlasMaps(source, target, maps, names)) return SkipAtlas(main, "unsupported UV settings or map on " + source.name);
                properties[target] = names;
            }
            foreach (var map in maps)
                if (!UvAtlasTexture.Supports(map)) return SkipAtlas(main, "unsupported texture size or format on " + map.name);
            int grid = Math.Min(128, maps.Min(t => Math.Min(t.width, t.height)) / 4);
            var atlas = new UvAtlas(grid, Math.Min(main.width, main.height));
            var plans = new Dictionary<Renderer, UvAtlasMesh>();
            foreach (var pair in group.submeshes)
            {
                var mesh = AtlasMesh(pair.Key);
                // Cloth constraints refer to vertex indices and cannot be extended by copying mesh attributes.
                var plan = new UvAtlasMesh(mesh, pair.Value, pair.Key.GetComponent<Cloth>() == null);
                if (plan.Uv.Length != mesh.vertexCount || !atlas.Add(plan)) return SkipAtlas(main, "missing or out-of-range UV0");
                plans.Add(pair.Key, plan);
            }
            if (!atlas.Pack()) return SkipAtlas(main, "no safe placement");

            var packed = new Dictionary<Texture2D, Texture2D>();
            var staged = new Dictionary<Renderer, Mesh>();
            try
            {
                try
                {
                    foreach (var pair in plans) staged.Add(pair.Key, pair.Value.CreateMesh());
                    foreach (var map in maps) packed.Add(map, UvAtlasTexture.Repack(map, atlas, grid));
                }
                catch (Exception e) when (e is UnityException || e is InvalidOperationException || e is ArgumentException)
                {
                    Debug.LogWarning("[ShellProtector] UV0 atlas skipped for " + main.name + ": " + e.Message);
                    return false;
                }

                ApplyAtlasMaterials(main, packed, sources, properties);
                foreach (var pair in staged)
                {
                    Renderer renderer = pair.Key;
                    if (renderer is SkinnedMeshRenderer skinned)
                    {
                        var weights = new float[pair.Value.blendShapeCount];
                        for (int i = 0; i < weights.Length; i++) weights[i] = skinned.GetBlendShapeWeight(i);
                        skinned.sharedMesh = pair.Value;
                        for (int i = 0; i < weights.Length; i++) skinned.SetBlendShapeWeight(i, weights[i]);
                    }
                    else renderer.GetComponent<MeshFilter>().sharedMesh = pair.Value;
                    if (copies.TryGetValue(renderer, out var previous)) Object.DestroyImmediate(previous);
                    copies[renderer] = pair.Value;
                    EditorUtility.SetDirty(pair.Value);
                }
                staged.Clear();
                return true;
            }
            finally
            {
                foreach (var mesh in staged.Values) Object.DestroyImmediate(mesh);
                foreach (var texture in packed.Values)
                    if (!EditorUtility.IsPersistent(texture)) Object.DestroyImmediate(texture);
            }
        }

        static bool Enabled(Material mat, string property) => mat.HasProperty(property) && mat.GetFloat(property) != 0;
        static bool Moving(Material mat, string property) => mat.HasProperty(property) && mat.GetVector(property) != Vector4.zero;

        bool CollectAtlasMaps(Material source, Material target, HashSet<Texture2D> maps, List<string> names)
        {
            if (Enabled(source, "_PoiParallax") || Enabled(source, "_PoiInternalParallax") ||
                Enabled(source, "_Main2ndTexAngle") || Enabled(source, "_Main3rdTexAngle") ||
                Enabled(source, "_MainTexUV") || Enabled(source, "_UseParallax") || Enabled(source, "_ParallaxEnabled") ||
                Enabled(source, "_MainPixelMode") || Enabled(source, "_ShiftBackfaceUV") || Enabled(source, "_MainTexStochastic") ||
                Enabled(source, "_Main2ndTexIsDecal") || Enabled(source, "_Main3rdTexIsDecal") ||
                source.mainTextureScale != Vector2.one || source.mainTextureOffset != Vector2.zero ||
                Moving(source, "_MainTexPan") || Moving(source, "_MainTex_ScrollRotate")) return false;
            for (int i = 0; i < 4; i++)
                if (Enabled(source, "_DecalEnabled" + (i == 0 ? "" : i.ToString()))) return false;

            int mask = AtlasEmissionMask(source);
            var emission = shaderManager.IsPoiyomi(source.shader) ? EmissionEncryption.PoiyomiMaps : EmissionEncryption.LilToonMaps;
            foreach (string name in source.GetTexturePropertyNames())
            {
                if (name == "_MainTex" || !(source.GetTexture(name) is Texture2D map) || map.width == 1 && map.height == 1) continue;
                int slot = Array.IndexOf(emission, name);
                bool encrypt = slot >= 0 && (mask & (1 << slot)) != 0;
                if (!encrypt && (!target.HasProperty(name) || target.GetTexture(name) == null)) continue;
                if ((name == "_BaseMap" || name == "_BaseColorMap") && map == source.mainTexture && target.GetTexture(name) != map) continue;
                // Poiyomi samples these lookup tables by lighting and view angle, independently of UV0.
                if (name == "_PoiCalibratedDFG" || name == "_Realism2DViewRamp") continue;
                if (name == "_MatCapTex" || name == "_MatCap2ndTex" || name == "_Matcap" || name == "_Matcap2" ||
                    name == "_ShadowColorTexLUT" || name == "_MainGradationTex" || name == "_ToonRamp") continue;
                if (Enabled(source, name + "UV") || Enabled(source, name + "_UVMode"))
                {
                    // Polar and distorted UVs are calculated from UV0, unlike UV1-3 or screen coordinates.
                    if (source.HasProperty(name + "UV"))
                    {
                        float mode = source.GetFloat(name + "UV");
                        if (mode == 6 || mode == 7) return false;
                    }
                    continue;
                }
                if (slot >= 0 && (Enabled(source, "_EmissionCenterOutEnabled" + (slot == 0 ? "" : slot.ToString())) ||
                    Enabled(source, slot == 0 ? "_EmissionParallaxDepth" : "_Emission2ndParallaxDepth"))) return false;
                if (Moving(source, name + "Pan") || Moving(source, name + "_ScrollRotate") ||
                    Enabled(source, name + "Stochastic") || source.GetTextureScale(name) != Vector2.one ||
                    source.GetTextureOffset(name) != Vector2.zero) return false;
                if (slot < 0 && !name.Contains("Mask") && !name.Contains("Bump") && !name.Contains("Normal") &&
                    !name.Contains("Rim") && !name.Contains("Outline") && !name.Contains("Shadow") &&
                    name != "_Main2ndTex" && name != "_Main3rdTex" && !source.HasProperty(name + "UV")) return false;
                // Never put an unencrypted copy of a protected image in an auxiliary slot.
                if (!encrypt && !SameAtlasTexture(target.GetTexture(name), map)) continue;
                if (!encrypt && (Result.processedTextures.ContainsKey(map) || Result.encryptedEmissionMaps.Contains(map))) return false;
                maps.Add(map);
                names.Add(name);
            }
            return true;
        }

        int AtlasEmissionMask(Material source) =>
            settings.MaterialOptions.TryGetValue(source, out var option) && option != null ? option.EmissionMask : 0;

        void ApplyAtlasMaterials(Texture2D main, Dictionary<Texture2D, Texture2D> packed, Dictionary<Material, Material> sources,
            Dictionary<Material, List<string>> properties)
        {
            // A different plaintext needs a fresh nonce. Rebuild selected emission slots with it as well.
            var obf = LilToonShaders.GetObfuscation();
            var cipher = CreateEncryptor(Result.keyBytes);
            byte[] key = MeshSecretBinder.MixKey(Result.keyBytes, Result.meshSecret);
            var encrypted = new Dictionary<Texture, EncryptResult>();
            // Capture before changing any generated .mat. Deep copies must share its re-encryption.
            var originals = properties.Keys.ToDictionary(t => t, t => Result.encryptedMaterials[sources[t]].GetTexture(obf.EncryptTexture0));
            var fallbacks = new Dictionary<Texture, Texture2D>();
            var processed = Result.processedTextures[main];
            foreach (var fallback in processed.Fallbacks)
            {
                if (fallback == null || fallback == fallbackBlack || fallback == fallbackWhite || fallback.width <= 1 ||
                    !AssetDatabase.GetAssetPath(fallback).StartsWith(paths.Tex + "/", StringComparison.OrdinalIgnoreCase)) continue;
                var copy = TextureEncryptManager.GenerateFallback(packed[main], fallback.width);
                writer.CreateAssetInFolder(copy, paths.Folders.TexGuid, paths.FallbackTextureName(main));
                fallbacks[fallback] = copy;
            }
            foreach (var pair in properties)
            {
                Material target = pair.Key, source = sources[target];
                var secrets = Result.atlasSecrets[Result.encryptedMaterials[source]];
                Texture old = target.GetTexture(obf.EncryptTexture0);
                if (!encrypted.TryGetValue(originals[target], out var data))
                {
                    data = TextureEncryptManager.EncryptTexture(packed[main], key, cipher, secrets);
                    writer.CreateAssetInFolder(data.Texture1, paths.Folders.TexGuid, paths.EncryptedTextureName(main, 0));
                    if (data.Texture2 != null) writer.CreateAssetInFolder(data.Texture2, paths.Folders.TexGuid, paths.EncryptedTextureName(main, 2));
                    encrypted[originals[target]] = data;
                }
                foreach (string name in target.GetTexturePropertyNames())
                {
                    Texture texture = target.GetTexture(name);
                    if (texture == null) continue;
                    if (SameAtlasTexture(texture, old)) target.SetTexture(name, data.Texture1);
                    else
                    {
                        foreach (var fallback in fallbacks)
                        {
                            if (!SameAtlasTexture(texture, fallback.Key)) continue;
                            target.SetTexture(name, fallback.Value);
                            break;
                        }
                    }
                }
                if (data.Texture2 != null) target.SetTexture(obf.EncryptTexture1, data.Texture2);
                if (cipher is Chacha20 chacha)
                {
                    var nonce = chacha.GetNonceUint3();
                    target.SetInteger(obf.Nonce0, (int)nonce[0]);
                    target.SetInteger(obf.Nonce1, (int)nonce[1]);
                    target.SetInteger(obf.Nonce2, (int)nonce[2]);
                }

                int mask = AtlasEmissionMask(source);
                var temp = new Material(source);
                try
                {
                    temp.mainTexture = packed[main];
                    foreach (string name in pair.Value)
                    {
                        var map = packed[(Texture2D)source.GetTexture(name)];
                        temp.SetTexture(name, map);
                        if (map == packed[main] || !SameAtlasTexture(target.GetTexture(name), source.GetTexture(name))) continue;
                        if (!EditorUtility.IsPersistent(map)) writer.CreateAssetInFolder(map, paths.Folders.TexGuid, map.name + ".asset");
                        target.SetTexture(name, map);
                    }
                    EmissionEncryption.Apply(temp, target, key, cipher, secrets, writer, paths.Folders.TexGuid, mask);
                }
                finally { Object.DestroyImmediate(temp); }
                EditorUtility.SetDirty(target);
            }
        }
    }
}
#endif
