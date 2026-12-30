#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDKBase;

namespace Shell.Protector
{
    public sealed class BuildValidation
    {
        // The SDK can abort between the two callbacks. Don't retain a failed build or reuse it on another avatar.
        static readonly ConditionalWeakTable<GameObject, BuildValidation> pending = new ConditionalWeakTable<GameObject, BuildValidation>();

        // Only the public parameter layout goes on the tester. The source avatar may be edited or deleted later.
        [Serializable]
        internal sealed class ParameterSnapshot
        {
            public VRCExpressionParameters.Parameter[] expressions;
            public string[] keys, decoys, channels, saved;
            public string weight;
            public bool broadcast;

            internal static ParameterSnapshot Create(BuildSettings settings)
            {
                var key = settings.UserKey;
                int length = settings.KeySize, sync = settings.SyncSize;
                var required = ParameterManager.KeyParameters(length, sync, key);
                bool broadcast = settings.EnableBroadcastControl && !ParameterManager.IsOscMultiplexed(sync);
                if (broadcast) ParameterManager.AddBroadcastControls(required, key);
                return new ParameterSnapshot
                {
                    expressions = required.ToArray(),
                    keys = Enumerable.Range(0, length).Select(i => ParameterManager.GetKeyName(i, key)).ToArray(),
                    decoys = Enumerable.Range(0, LilToonShaders.GetObfuscation().DecoyKeyCount)
                        .Select(i => AnimatorManager.GetDecoyParamName(i, key)).ToArray(),
                    channels = Enumerable.Range(0, sync).Select(i => ParameterManager.GetSyncedKeyName(i, sync, key)).ToArray(),
                    saved = sync == 1 ? Array.Empty<string>() :
                        Enumerable.Range(0, length).Select(i => ParameterManager.GetSavedKeyName(i, key)).ToArray(),
                    weight = AnimatorManager.GetKeyWeightName(key),
                    broadcast = broadcast
                };
            }
        }

        BuildValidation() { }

        string language;
        ParameterSnapshot parameters;
        int length;
        bool finished, manual;
        uint secret;
        ShaderObfuscation props;
        readonly HashSet<string> errors = new HashSet<string>();
        readonly HashSet<string> warnings = new HashSet<string>();
        readonly Dictionary<int, List<MaterialState>> materials = new Dictionary<int, List<MaterialState>>();
        readonly Dictionary<Texture2D, TextureState> textures = new Dictionary<Texture2D, TextureState>();
        readonly HashSet<int> repacked = new HashSet<int>();
        readonly Dictionary<GameObject, HashSet<int>> expected = new Dictionary<GameObject, HashSet<int>>();
        readonly Dictionary<GameObject, Hash128> vertexData = new Dictionary<GameObject, Hash128>();

        string Text(string english) => LanguageManager.GetInstance().GetLang(language ?? "eng", english);

        // A failed inspection cannot prove damage and must not erase errors already confirmed elsewhere.
        void Inspect(Action inspect)
        {
            try { inspect(); }
            catch (Exception ex)
            {
                warnings.Add(Text("Could not complete decryption checks.") + " " + ex.GetType().Name + " — " + ex.Message);
            }
        }

        public static void Begin(GameObject avatar)
        {
            pending.Remove(avatar);
            var owner = avatar.GetComponentInChildren<ShellProtector>(true);
            var tester = avatar.GetComponentInChildren<ShellProtectorTester>(true);
            if (owner == null && tester == null) return;

            var check = new BuildValidation { language = owner != null ? owner.Language : tester.Language };
            pending.Add(avatar, check);
            if (owner == null) check.Inspect(() => check.BeginManual(avatar, tester));
        }

        void BeginManual(GameObject avatar, ShellProtectorTester tester)
        {
            manual = true;
            props = LilToonShaders.GetObfuscation();
            length = tester.UserKeyLength;
            if (tester.buildParameters?.keys?.Length == length && tester.buildParameters.channels?.Length > 0)
                parameters = tester.buildParameters;
            else
                warnings.Add(Text("This manual copy lacks the original parameter layout. Some FX checks were skipped."));

            var targets = Targets(avatar, props);
            var generated = tester.generatedMaterials ?? Array.Empty<Material>();
            foreach (var mat in generated.Concat(targets.Values.SelectMany(m => m)).Where(m => m != null).Distinct())
                Remember(mat);
            if (generated.Any(m => m == null)) warnings.Add(Text("Material encryption failed."));

            // An old clone can contain unrelated UV7 data. Never infer the secret from an unprotected mesh.
            var uv = new List<Vector2>();
            var secrets = new HashSet<uint>();
            foreach (var mesh in targets.Where(p => p.Value.Any(Bound)).Select(p => MeshOf(p.Key)).Distinct())
            {
                if (mesh == null || !mesh.isReadable) continue;
                mesh.GetUVs(MeshSecretBinder.UvChannel, uv);
                secrets.UnionWith(uv.Select(MeshSecretBinder.DecodeUv));
                if (secrets.Count > 1) break;
            }
            if (secrets.Count == 1) secret = secrets.Single();
            if (secrets.Count > 1) warnings.Add(Text("UV7 is missing or changed."));
            Track(targets, true);
            finished = true;
        }

        bool Bound(Material mat) => mat.HasProperty(props.MeshBind) && mat.GetFloat(props.MeshBind) > .5f;

        internal static void Encrypted(GameObject avatar, BuildSettings settings, BuildResult result)
        {
            if (!pending.TryGetValue(avatar, out var check)) return;
            check.Inspect(() =>
            {
                check.props = LilToonShaders.GetObfuscation();
                check.length = settings.KeySize;
                check.parameters = ParameterSnapshot.Create(settings);
                check.secret = result.meshSecret;
                foreach (var mat in result.encryptedMaterials.Values) check.Remember(mat);
                check.Track(Targets(avatar, check.props, result.encryptedMaterials.Values), false);
            });
        }

        internal static void EncryptionFailed(GameObject avatar, Material mat)
        {
            if (pending.TryGetValue(avatar, out var check))
                check.warnings.Add(mat.name + " — " + check.Text("Material encryption failed."));
        }

        internal static void Repacked(GameObject avatar, Material material)
        {
            if (!pending.TryGetValue(avatar, out var check) || check.props == null) return;
            check.Inspect(() =>
            {
                // Atlas copies can have distinct emission domains even when their main data is shared.
                if (check.repacked.Add(check.Id(material))) check.materials.Remove(check.Id(material));
                check.Remember(material);
            });
        }

        internal static void RepairManualBindings(GameObject avatar)
        {
            if (!pending.TryGetValue(avatar, out var check) || !check.manual || check.parameters == null) return;
            check.Inspect(() =>
            {
                var fx = Pipeline.GetFx(avatar);
                if (fx == null || EditorUtility.IsPersistent(fx)) return;
                var targets = Targets(avatar, check.props);
                if (targets.Count == 0) return;
                var clips = new ClipCopies();
                clips.KeepInMemory();
                AnimatorManager.RepairKeyCurves(fx, avatar, targets.Keys.ToArray(), check.parameters.keys,
                    check.parameters.decoys, check.props, clip => clips.GetWritable(clip, "_encrypted", null), inMemoryOnly: true);
            });
        }

        internal static void Finalized(GameObject avatar)
        {
            if (!pending.TryGetValue(avatar, out var check) || check.props == null) return;
            check.Inspect(() => check.Track(Targets(avatar, check.props), true));
            check.finished = true;
        }

        public static string Finish(GameObject avatar)
        {
            var error = Finish(avatar, out var warning);
            if (warning != null) Debug.LogWarning(warning, avatar);
            return error;
        }

        public static string Finish(GameObject avatar, out string warning)
        {
            warning = null;
            if (!pending.TryGetValue(avatar, out var check)) return null;
            pending.Remove(avatar);
            if (!check.finished)
                check.warnings.Add(check.Text("Encryption did not finish. Check NDMF and the original ShellProtector component."));
            if (check.props != null) check.Inspect(() => check.Validate(avatar));

            string Format(string title, HashSet<string> lines) => lines.Count == 0 ? null :
                "[ShellProtector] " + avatar.name + "\n" + check.Text(title) + "\n\n" + string.Join("\n", lines.OrderBy(e => e));
            warning = Format("Decryption warnings", check.warnings);
            return Format("Build cancelled. Decryption validation failed.", check.errors);
        }

        static Mesh MeshOf(GameObject obj) => obj.TryGetComponent<SkinnedMeshRenderer>(out var skin)
            ? skin.sharedMesh : obj.GetComponent<MeshFilter>()?.sharedMesh;

        internal static Dictionary<GameObject, HashSet<Material>> Targets(GameObject avatar, ShaderObfuscation props,
            IEnumerable<Material> generated = null)
        {
            var result = new Dictionary<GameObject, HashSet<Material>>();
            var known = generated == null ? null : new HashSet<Material>(generated);
            void Add(GameObject obj, Material mat)
            {
                if (mat == null || (known?.Contains(mat) != true && !mat.HasProperty(props.HashMagic) &&
                    !mat.HasProperty(props.EncryptTexture0))) return;
                if (!result.TryGetValue(obj, out var set)) result[obj] = set = new HashSet<Material>();
                set.Add(mat);
            }

            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                if (renderer is MeshRenderer || renderer is SkinnedMeshRenderer)
                    foreach (var mat in renderer.sharedMaterials) Add(renderer.gameObject, mat);
            foreach (var swap in MeshSecretBinder.CollectMaterialSwaps(avatar))
                foreach (var mat in swap.Value) Add(swap.Key.target, mat);
            return result;
        }

        int Id(Material mat) => mat.HasProperty(props.HashMagic) ? mat.GetInteger(props.HashMagic) : 0;

        void Remember(Material mat)
        {
            int id = Id(mat);
            if (!materials.TryGetValue(id, out var states)) materials[id] = states = new List<MaterialState>();
            states.Add(new MaterialState(mat, props, Snapshot));
        }

        // A shared main texture and the mip lookup can each be referenced by dozens of materials.
        TextureState Snapshot(Texture2D texture)
        {
            if (texture == null) return default;
            if (!textures.TryGetValue(texture, out var state)) textures[texture] = state = new TextureState(texture);
            return state;
        }

        void Track(Dictionary<GameObject, HashSet<Material>> targets, bool finalMeshes)
        {
            foreach (var pair in targets)
            {
                if (!expected.TryGetValue(pair.Key, out var ids)) expected[pair.Key] = ids = new HashSet<int>();
                ids.UnionWith(pair.Value.Select(Id));
                if (!finalMeshes || !pair.Value.Any(m => m.HasProperty(VertexEncryption.Property) && m.GetFloat(VertexEncryption.Property) > 0)) continue;
                var mesh = MeshOf(pair.Key);
                if (mesh == null || !mesh.isReadable) continue;
                var data = new List<Vector2>();
                mesh.GetUVs(VertexEncryption.UvChannel, data);
                // Vertex encryption can skip a mesh, for example when another feature already owns UV6.
                if (data.Any(VertexEncryption.IsVertexData))
                    vertexData[pair.Key] = Hash128.Compute(data);
            }
        }

        string Label(GameObject avatar, GameObject obj)
        {
            string path = AnimationUtility.CalculateTransformPath(obj.transform, avatar.transform);
            return path.Length == 0 ? avatar.name : path;
        }

        void Validate(GameObject avatar)
        {
            textures.Clear();
            var targets = Targets(avatar, props);
            if (targets.Count == 0)
            {
                if (expected.Count != 0 || materials.Count != 0)
                    warnings.Add(Text("No encrypted material remains on the avatar."));
                return;
            }

            foreach (var pair in expected)
            {
                if (pair.Key == null || !pair.Key.transform.IsChildOf(avatar.transform) || MeshOf(pair.Key) == null) continue;
                if (!targets.TryGetValue(pair.Key, out var actual) || !pair.Value.IsSubsetOf(actual.Select(Id)))
                    warnings.Add(Label(avatar, pair.Key) + " — " + Text("An encrypted material or animation swap was removed."));
            }

            var checkedMaterials = new HashSet<Material>();
            var keyTargets = new List<GameObject>();
            foreach (var pair in targets)
                Inspect(() =>
                {
                    var obj = pair.Key;
                    string label = Label(avatar, obj);
                    var mesh = MeshOf(obj);
                    if (mesh == null || mesh.vertexCount == 0)
                    {
                        warnings.Add(label + " — " + Text("Mesh is missing or empty."));
                        return;
                    }
                    bool known = false, bound = false;
                    foreach (var mat in pair.Value)
                    {
                        // A replacement shader may bake uniforms or use different bindings.
                        if (!materials.TryGetValue(Id(mat), out var states) || !states.Any(s => s.Shader == mat.shader))
                        {
                            warnings.Add(label + " / " + mat.name + " — " + Text("Encrypted shader, properties or keywords changed."));
                            continue;
                        }
                        known = true;
                        bound |= Bound(mat);
                        if (checkedMaterials.Add(mat))
                            Inspect(() => ValidateMaterial(label, mat, states));
                    }
                    if (!known) return;
                    if (obj == avatar || avatar.transform.Find(label) == obj.transform) keyTargets.Add(obj);
                    else warnings.Add(label + " — " + Text("FX key animation or renderer binding is missing."));
                    ValidateMesh(label, obj, mesh, bound);
                });

            if (keyTargets.Count == 0) return;
            var fx = Pipeline.GetFx(avatar);
            if (fx == null) warnings.Add(Text("FX controller is missing."));
            else if (parameters != null) Inspect(() => ValidateParameters(avatar, fx));
            Inspect(() => ValidateBindings(avatar, fx, keyTargets));
        }

        void ValidateMesh(string label, GameObject obj, Mesh mesh, bool bound)
        {
            if (!mesh.isReadable)
            {
                if (bound || vertexData.ContainsKey(obj)) warnings.Add(label + " — " + Text("Could not read mesh data."));
                return;
            }
            var uv = new List<Vector2>();
            if (bound)
            {
                mesh.GetUVs(MeshSecretBinder.UvChannel, uv);
                // ShellPackMeshSecret rounds each component before packing. A merged mesh may also
                // contain vertices used exclusively by unprotected submeshes.
                int matches = secret == 0 ? 0 : uv.Count(v => MeshSecretBinder.DecodeUv(v) == secret);
                if (uv.Count == 0 || matches != mesh.vertexCount)
                {
                    bool lost = uv.Count == 0 || (secret != 0 && matches == 0);
                    (lost ? errors : warnings).Add(label + " — " + Text("UV7 is missing or changed."));
                }
            }
            if (vertexData.TryGetValue(obj, out var hash))
            {
                mesh.GetUVs(VertexEncryption.UvChannel, uv);
                // Vertex reordering also changes this hash, even when the UVs moved with their vertices.
                if (uv.Count != mesh.vertexCount || Hash128.Compute(uv) != hash)
                    warnings.Add(label + " — " + Text("Encrypted UV6 data was changed."));
            }
        }

        void ValidateBindings(GameObject avatar, AnimatorController fx, List<GameObject> targets)
        {
            var trees = fx != null ? AnimatorManager.KeyTrees(fx).ToLookup(t => t.blendParameter) : null;
            var unresolved = new HashSet<(GameObject obj, string path, Type type, string property)>();
            for (int i = 0; i < length; i++)
            {
                string property = "material." + props.GetKeyProperty(ShaderObfuscation.KeyCount - length + i);
                var group = parameters != null && trees != null ? trees[parameters.keys[i]].ToArray() : Array.Empty<BlendTree>();
                var children = group.Length == 1 ? group[0].children : Array.Empty<ChildMotion>();
                var covered = new HashSet<(string, Type)>();
                if (AnimatorManager.IsKeyPair(children))
                {
                    IEnumerable<(string, Type)> Bindings(int index) => AnimationUtility
                        .GetCurveBindings((AnimationClip)children[index].motion)
                        .Where(b => b.propertyName == property).Select(b => (b.path, b.type));
                    covered.UnionWith(Bindings(0));
                    covered.IntersectWith(Bindings(1));
                }
                foreach (var obj in targets)
                {
                    var type = obj.GetComponent<SkinnedMeshRenderer>() != null ? typeof(SkinnedMeshRenderer) : typeof(MeshRenderer);
                    string path = AnimationUtility.CalculateTransformPath(obj.transform, avatar.transform);
                    if (!covered.Contains((path, type)) && !covered.Contains((path, typeof(Renderer))))
                        unresolved.Add((obj, path, type, property));
                }
            }
            if (unresolved.Count == 0) return;

            // Split trees, controller overrides and other playable layers can supply the same property.
            // Only the complete absence of a binding is conclusive.
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            var layers = (descriptor.baseAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                .Concat(descriptor.specialAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>());
            var clips = MeshSecretBinder.CollectAvatarClips(avatar);
            foreach (var controller in layers.Select(l => l.animatorController).Where(c => c != null).Distinct())
            {
                if (controller is AnimatorController ac && ac.layers.All(l => l.syncedLayerIndex < 0)) continue;
                clips.UnionWith(controller.animationClips);
            }

            var all = new HashSet<(string, Type, string)>();
            foreach (var clip in clips.Where(c => c != null))
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
                if (typeof(Renderer).IsAssignableFrom(b.type)) all.Add((b.path, b.type, b.propertyName));

            foreach (var group in unresolved.GroupBy(b => b.obj))
            {
                string label = Label(avatar, group.Key);
                if (group.Any(b => !all.Contains((b.path, b.type, b.property)) &&
                    !all.Contains((b.path, typeof(Renderer), b.property))))
                    errors.Add(label + " — " + Text("FX key animation or renderer binding is missing."));
                else
                    warnings.Add(label + " — " + Text("Key bindings exist, but the FX layout changed. Check the animation in Play mode."));
            }
        }

        void ValidateParameters(GameObject avatar, AnimatorController fx)
        {
            var asset = avatar.GetComponent<VRCAvatarDescriptor>().expressionParameters;
            var expressions = (asset?.parameters ?? Array.Empty<VRCExpressionParameters.Parameter>()).ToLookup(p => p.name);
            var controller = fx.parameters.ToLookup(p => p.name);
            var copies = new HashSet<(string source, string destination)>();
            foreach (var layer in fx.layers)
            {
                if (layer.stateMachine == null) continue;
                foreach (var state in AnimatorManager.AllStates(layer.stateMachine))
                foreach (var driver in state.behaviours.OfType<VRC_AvatarParameterDriver>())
                foreach (var op in driver.parameters)
                    if (op.type == VRC_AvatarParameterDriver.ChangeType.Copy) copies.Add((op.source, op.name));
            }

            foreach (var spec in parameters.expressions)
            {
                var matches = expressions[spec.name];
                bool salt = spec.name.StartsWith(UserKey.SaltParameterPrefix, StringComparison.Ordinal);
                bool validType = matches.Any(p => p.valueType == spec.valueType);
                if (!validType || matches.Count() != 1 || matches.Any(p => p.networkSynced != spec.networkSynced || p.saved != spec.saved))
                {
                    // A compressor can carry a local parameter on other channels. The original OSC inputs
                    // must still exist when the controller reads them directly.
                    string[] inputs = parameters.channels.Length == 1 ? parameters.channels : parameters.saved;
                    bool lost = !validType && inputs.Contains(spec.name) && controller.Contains(spec.name) &&
                        copies.Any(copy => copy.source == spec.name);
                    (lost ? errors : warnings).Add(Text("Expression parameter missing or changed. Check parameter compression and renaming.") +
                        " " + (salt ? "SP_SALT_*" : spec.name));
                }
                if (salt) continue;
                var type = spec.valueType == VRCExpressionParameters.ValueType.Float
                    ? AnimatorControllerParameterType.Float : AnimatorControllerParameterType.Bool;
                if (!controller[spec.name].Any(p => p.type == type))
                    warnings.Add(Text("FX parameter missing or changed.") + " " + spec.name);
            }

            string weight = parameters.weight;
            if (controller[weight].Any(p => p.type != AnimatorControllerParameterType.Float || p.defaultFloat != 1f))
                warnings.Add(Text("FX parameter missing or changed.") + " " + weight);

            for (int i = 0; i < length; i++)
            {
                string local = parameters.keys[i];
                string channel = parameters.channels[i % parameters.channels.Length];
                if (!copies.Contains((channel, local)) ||
                    (parameters.channels.Length != 1 && !copies.Contains((parameters.saved[i], channel))) ||
                    (parameters.broadcast && !copies.Contains((parameters.saved[i], local))))
                    warnings.Add(Text("FX key transfer driver is missing or changed."));
            }
        }

        enum Status { Valid, Uncertain, Broken }

        void ValidateMaterial(string label, Material mat, List<MaterialState> states)
        {
            // Copies can share a material ID. Use the best complete match, never combine different copies.
            var candidates = states.Where(s => s.Shader == mat.shader).ToArray();
            var properties = candidates.Select(s => s.CompareProperties(mat, props)).ToArray();
            string prefix = label + " / " + mat.name + " — ";
            if (!properties.Contains(Status.Valid))
                (properties.All(p => p == Status.Broken) ? errors : warnings)
                    .Add(prefix + Text("Encrypted shader, properties or keywords changed."));

            var data = candidates.Where((s, i) => properties[i] != Status.Broken)
                .Select(s => s.CompareTextures(mat, props, Snapshot)).ToArray();
            if (data.Length == 0 || data.Contains(Status.Valid)) return;
            if (data.All(t => t == Status.Broken))
                errors.Add(prefix + Text("Encrypted texture is missing, resized or modified."));
            else
                warnings.Add(prefix + Text("Could not confirm that the encrypted textures are unchanged."));
        }

        sealed class MaterialState
        {
            public readonly Shader Shader;
            readonly bool bound;
            readonly HashSet<string> keywords;
            readonly Dictionary<string, int> integers = new Dictionary<string, int>();
            readonly Dictionary<string, Vector4> vectors = new Dictionary<string, Vector4>();
            readonly Dictionary<string, TextureState> textures = new Dictionary<string, TextureState>();
            readonly float vertex;

            public MaterialState(Material mat, ShaderObfuscation props, Func<Texture2D, TextureState> snapshot)
            {
                Shader = mat.shader;
                bound = mat.HasProperty(props.MeshBind) && mat.GetFloat(props.MeshBind) > .5f;
                keywords = Keywords(mat);
                vertex = mat.HasProperty(VertexEncryption.Property) ? mat.GetFloat(VertexEncryption.Property) : 0;
                foreach (string name in new[] { props.HashMagic, props.PasswordHash, ShaderProperties.Noise, props.WidthOffset, props.HeightOffset,
                    props.Nonce0, props.Nonce1, props.Nonce2, props.Rounds })
                    if (mat.HasProperty(name)) integers[name] = mat.GetInteger(name);

                void Texture(string name)
                {
                    var texture = mat.HasProperty(name) ? mat.GetTexture(name) as Texture2D : null;
                    textures[name] = snapshot(texture);
                }
                Texture(props.EncryptTexture0);
                Texture(props.MipTexture);
                // DXT (neither flag) and BC7 (both flags) also need the endpoint texture.
                if (keywords.Contains(ShaderProperties.Format0Keyword) == keywords.Contains(ShaderProperties.Format1Keyword))
                    Texture(props.EncryptTexture1);
                if (keywords.Contains(ShaderProperties.Format0Keyword) && keywords.Contains(ShaderProperties.Format1Keyword))
                {
                    foreach (string name in new[] { ShaderProperties.SourceTexelSize, ShaderProperties.SourceSampling })
                        vectors[name] = mat.GetVector(name);
                    for (int i = 0; i < 4; i++)
                        vectors[ShaderProperties.MipOffsetsPrefix + i] = mat.GetVector(ShaderProperties.MipOffsetsPrefix + i);
                }
                for (int i = 0; i < EmissionEncryption.PoiyomiMaps.Length; i++)
                {
                    string name = EmissionEncryption.SettingsProperty(i);
                    if (!mat.HasProperty(name) || mat.GetVector(name).x == 0) continue;
                    vectors[name] = mat.GetVector(name);
                    if (vectors[name].x == EmissionEncryption.ReusedMainTexture) continue;
                    string wrap = EmissionEncryption.WrapProperty(i);
                    vectors[wrap] = mat.GetVector(wrap);
                    Texture(EmissionEncryption.TextureProperty(i));
                    Texture(EmissionEncryption.BlocksProperty(i));
                }
            }

            static HashSet<string> Keywords(Material mat) => new HashSet<string>(mat.shaderKeywords
                .Where(k => k.StartsWith(ShaderProperties.KeywordPrefix, StringComparison.Ordinal)));

            static bool Bc7(HashSet<string> flags) => flags.Contains(ShaderProperties.Format0Keyword) &&
                flags.Contains(ShaderProperties.Format1Keyword);

            // Protector.cginc defaults to ChaCha with no cipher flag and always uses it for BC7.
            static bool Tea(HashSet<string> flags) => !Bc7(flags) && flags.Contains(ShaderProperties.XXTEAKeyword);

            public Status CompareProperties(Material mat, ShaderObfuscation props)
            {
                var current = Keywords(mat);
                if (!mat.HasProperty(props.PasswordHash) || !mat.HasProperty(props.MeshBind) ||
                    (mat.GetFloat(props.MeshBind) > .5f) != bound ||
                    keywords.Contains(ShaderProperties.Format0Keyword) != current.Contains(ShaderProperties.Format0Keyword) ||
                    keywords.Contains(ShaderProperties.Format1Keyword) != current.Contains(ShaderProperties.Format1Keyword) ||
                    Tea(keywords) != Tea(current))
                    return Status.Broken;
                for (int i = 0; i < ShaderObfuscation.KeyCount; i++)
                    if (!mat.HasProperty(props.GetKeyProperty(i))) return Status.Broken;

                bool changed = !keywords.SetEquals(current) ||
                    (mat.HasProperty(VertexEncryption.Property) ? mat.GetFloat(VertexEncryption.Property) : 0) != vertex;
                foreach (var pair in integers)
                {
                    string name = pair.Key;
                    if (mat.HasProperty(name) && mat.GetInteger(name) == pair.Value) continue;
                    bool nonce = name == props.Nonce0 || name == props.Nonce1 || name == props.Nonce2;
                    bool offset = name == props.WidthOffset || name == props.HeightOffset;
                    bool unused = (name == props.Rounds && !Tea(keywords)) || (nonce && Tea(keywords)) || (offset && Bc7(keywords));
                    if (!unused) return Status.Broken;
                    changed = true;
                }
                if (vectors.Any(p => !mat.HasProperty(p.Key) || !mat.GetVector(p.Key).Equals(p.Value))) changed = true;
                return changed ? Status.Uncertain : Status.Valid;
            }

            public Status CompareTextures(Material mat, ShaderObfuscation props, Func<Texture2D, TextureState> snapshot)
            {
                var result = Status.Valid;
                foreach (var pair in textures)
                {
                    var texture = mat.HasProperty(pair.Key) ? mat.GetTexture(pair.Key) : null;
                    var status = texture != null && !(texture is Texture2D) ? Status.Uncertain :
                        pair.Value.Compare(snapshot(texture as Texture2D));
                    if (status == Status.Valid) continue;
                    // An unused emission slot or a changed mip lookup need not break the main image.
                    if (status == Status.Broken && (pair.Key == props.EncryptTexture0 || pair.Key == props.EncryptTexture1))
                        return Status.Broken;
                    result = Status.Uncertain;
                }
                return result;
            }
        }

        readonly struct TextureState
        {
            readonly int width, height, mips;
            readonly TextureFormat format;
            readonly bool srgb;
            readonly Hash128 hash, pixels, baseLevel;

            public TextureState(Texture2D texture)
            {
                width = texture.width;
                height = texture.height;
                mips = texture.mipmapCount;
                format = texture.format;
                srgb = texture.isDataSRGB;
                hash = texture.imageContentsHash;
                baseLevel = texture.isReadable ? Hash128.Compute(texture.GetPixelData<byte>(0)) : default;
                var combined = baseLevel;
                if (texture.isReadable)
                    for (int i = 1; i < mips; ++i) combined.Append(texture.GetPixelData<byte>(i));
                pixels = combined;
            }

            public Status Compare(TextureState other)
            {
                if (other.width == 0) return Status.Broken;
                if (width == 0) return Status.Uncertain;
                if (other.width != width || other.height != height) return Status.Broken;
                if (other.format != format) return Status.Uncertain;
                if (baseLevel.isValid && other.baseLevel.isValid && baseLevel != other.baseLevel) return Status.Broken;
                if (other.mips != mips || other.srgb != srgb) return Status.Uncertain;
                if (pixels.isValid && other.pixels.isValid) return pixels == other.pixels ? Status.Valid : Status.Uncertain;
                return hash.isValid && other.hash == hash ? Status.Valid : Status.Uncertain;
            }
        }
    }
}
#endif
