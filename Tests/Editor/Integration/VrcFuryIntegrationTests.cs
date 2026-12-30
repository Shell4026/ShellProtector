#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using nadena.dev.ndmf;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using Object = UnityEngine.Object;

namespace Shell.Protector.Tests.Integration
{
    public class VrcFuryIntegrationTests
    {
        readonly List<Object> sceneObjects = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            TestAssetScope.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            TestAssetScope.DestroyObjects(sceneObjects);
            AvatarProcessor.CleanTemporaryAssets();
            TestAssetScope.DeleteGeneratedRoot();
            TestAssetScope.DeleteDefaultGeneratedRoot();
            SaltRegistry.FileOverride = null;
        }

        [Test]
        public void NdmfBuild_WithVrcFuryToggleMaterialSwap_RewritesToEncryptedMaterial()
        {
            AssumeVrcFuryInstalled();
            Fixture fixture = CreateFixture("VfToggle");
            AddVrcFuryMaterialToggle(fixture.Avatar, "SwapBody", fixture.Body, 0, fixture.SwapMaterial, defaultOn: false);

            bool ok = RunPreprocessAvatar(fixture.Avatar);
            Assert.That(ok, Is.True);

            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            Assert.That(fx, Is.Not.Null);
            List<Material> swapped = CollectAnimatedMaterials(fx, "Body");
            string diag = DescribeMaterials(swapped);
            Assert.That(swapped.Any(m => m == fixture.SwapMaterial), Is.False, "Original unencrypted swap material must not remain in FX. Found: " + diag);
            Assert.That(swapped.Any(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name)), Is.True, "FX must swap to the encrypted material. Found: " + diag);
            Assert.That(swapped.Any(m => UsesTexture(m, fixture.SwapMaterial.mainTexture)), Is.False, "Original texture must not leak into FX swaps.");
        }

        [Test]
        public void NdmfBuild_WithVrcFuryToggleAndAao_RewritesClonedSwapMaterialToEncrypted()
        {
            AssumeVrcFuryInstalled();
            Type taoType = FindType("Anatawa12.AvatarOptimizer.TraceAndOptimize");
            Assume.That(taoType, Is.Not.Null, "Avatar Optimizer isn't installed.");

            Fixture fixture = CreateFixture("VfAao");
            fixture.Avatar.AddComponent(taoType);
            AddVrcFuryMaterialToggle(fixture.Avatar, "SwapBody", fixture.Body, 0, fixture.SwapMaterial, defaultOn: false);

            bool ok = RunPreprocessAvatar(fixture.Avatar);
            Assert.That(ok, Is.True);

            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            Assert.That(fx, Is.Not.Null);
            List<Material> swapped = CollectAnimatedMaterials(fx, "Body");
            string diag = DescribeMaterials(swapped);
            Assert.That(swapped.Any(m => m == fixture.SwapMaterial), Is.False, "Original swap material must not remain in FX. Found: " + diag);
            Assert.That(swapped.Any(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name)), Is.True, "AAO-optimized FX must still swap to the encrypted material. Found: " + diag);
            Assert.That(swapped.Any(m => UsesTexture(m, fixture.SwapMaterial.mainTexture)), Is.False, "Original texture must not leak into FX swaps.");
            Assert.That(MeshSecretBinder.ReadFromMesh(fixture.Body.sharedMesh), Is.Not.EqualTo(0u));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void UvAtlas_AfterVrcFuryAndAaoPreservesAnimatedSplitMeshAndSwap(bool native)
        {
            // At minification the encrypted shader and the original sampler can select different mips.
            // Compare against the same encrypted build without splits to isolate errors at the cuts.
            Color32[] control = native ? null : BuildSplitAvatar("VfBase", false, false, null);
            BuildSplitAvatar("VfUv", true, native, control);
        }

        Color32[] BuildSplitAvatar(string folder, bool repack, bool native, Color32[] control)
        {
            AssumeVrcFuryInstalled();
            var tao = FindType("Anatawa12.AvatarOptimizer.TraceAndOptimize");
            Assume.That(tao, Is.Not.Null, "Avatar Optimizer isn't installed.");

            var fixture = CreateFixture(folder);
            fixture.Avatar.AddComponent(tao);
            var mesh = fixture.Body.sharedMesh;
            Unit.UvAtlasSplitTests.MakeStrip(mesh);
            mesh.uv = mesh.uv.Select(v => native ? new Vector2(.25f + .25f * v.x, v.y)
                : v * .5f + Vector2.one * .25f).ToArray();
            int count = mesh.vertexCount;
            mesh.bindposes = new[] { Matrix4x4.identity };
            mesh.boneWeights = Enumerable.Repeat(new BoneWeight { weight0 = 1 }, count).ToArray();
            fixture.Body.bones = new[] { fixture.Avatar.transform };
            fixture.Body.rootBone = fixture.Avatar.transform;
            mesh.AddBlendShapeFrame("Smile", 100, mesh.vertices.Select(v => Vector3.up * v.x * .04f).ToArray(), null, null);
            EditorUtility.SetDirty(mesh);

            // AAO can legitimately freeze a shape that no clip animates.
            var smile = new AnimationClip();
            smile.SetCurve("Body", typeof(SkinnedMeshRenderer), "blendShape.Smile", AnimationCurve.Linear(0, 0, 1, 100));
            TestAssetScope.CreateAsset(smile, folder + "/Smile.anim");
            Pipeline.GetFx(fixture.Avatar).layers[0].stateMachine.AddState("Smile").motion = smile;
            var texture = SupportedShaderRenderingTests.CreateSrgbPatternTexture(512, 512, true);
            TestAssetScope.CreateAsset(texture, folder + "/Shared.asset");
            fixture.BodyMaterial.mainTexture = fixture.SwapMaterial.mainTexture = texture;
            EditorUtility.SetDirty(fixture.BodyMaterial);
            EditorUtility.SetDirty(fixture.SwapMaterial);
            AssetDatabase.SaveAssets();
            AddVrcFuryMaterialToggle(fixture.Avatar, "SwapBody", fixture.Body, 0, fixture.SwapMaterial, defaultOn: false);
            SetSerializedField(fixture.Protector, "repackUv", repack);
            SetSerializedField(fixture.Protector, "encryptVertices", true);
            SetSerializedField(fixture.Protector, "filter", (int)ShellProtectorTextureFilter.Bilinear);
            var reference = native ? SupportedShaderRenderingTests.RenderMaterial(fixture.BodyMaterial, geometry: mesh) : control;
            var key = fixture.Protector.GetKeyBytes();

            Assert.IsTrue(RunPreprocessAvatar(fixture.Avatar));

            var split = fixture.Body.sharedMesh;
            if (repack) Assert.That(split.vertexCount, Is.InRange(count + 1, count + count * 15 / 100));
            else Assert.That(split.vertexCount, Is.EqualTo(count));
            Assert.That(split.uv7.Length, Is.EqualTo(split.vertexCount));
            Assert.That(split.blendShapeCount, Is.EqualTo(1));
            Assert.That(MeshSecretBinder.ReadFromMesh(split), Is.Not.EqualTo(0u));
            var fx = Pipeline.GetFx(fixture.Avatar);
            var swap = CollectAnimatedMaterials(fx, "Body").First(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name));
            var resting = fixture.Body.sharedMaterial;
            Assert.AreSame(resting.mainTexture, swap.mainTexture);
            var obf = LilToonShaders.GetObfuscation();
            foreach (var material in new[] { resting, swap })
            {
                var probe = new Material(material);
                sceneObjects.Add(probe);
                for (int i = 0; i < 16; i++)
                    probe.SetFloat(obf.GetKeyProperty(i), obf.EncodeKeyValue(i, key[i]));
                var actual = SupportedShaderRenderingTests.RenderMaterial(probe, geometry: split);
                if (reference == null) reference = actual;
                else SupportedShaderRenderingTests.AssertRenderedRgbClose(reference, actual, material.name);
            }
            return reference;
        }

        [Test]
        public void NdmfBuild_WithVrcFuryDefaultOnToggle_ReplacesRestingStateRendererMaterial()
        {
            AssumeVrcFuryInstalled();
            Fixture fixture = CreateFixture("VfDefaultOn");
            AddVrcFuryMaterialToggle(fixture.Avatar, "SwapDefaultOn", fixture.Body, 0, fixture.SwapMaterial, defaultOn: true);

            bool ok = RunPreprocessAvatar(fixture.Avatar);
            Assert.That(ok, Is.True);

            Material bodyMat = fixture.Body.sharedMaterial;
            string diag = DescribeMaterials(new[] { bodyMat });
            Assert.That(bodyMat, Is.Not.SameAs(fixture.SwapMaterial), "VRCFury Default On resting state must not leave original material on renderer. Found: " + diag);
            Assert.That(IsEncryptedMaterialFor(bodyMat, fixture.SwapMaterial.name), Is.True, "Renderer must hold the encrypted swap material. Found: " + diag);
            Assert.That(UsesTexture(bodyMat, fixture.SwapMaterial.mainTexture), Is.False);
        }

        [Test]
        public void NdmfBuild_WithVrcFurySwapOntoUnencryptedMesh_AddsKeyCurvesAndUv7()
        {
            AssumeVrcFuryInstalled();
            Fixture fixture = CreateFixture("VfSwapOnlyMesh");
            AddVrcFuryMaterialToggle(fixture.Avatar, "SwapHat", fixture.Hat, 0, fixture.SwapMaterial, defaultOn: false);
            UserKey userKey = fixture.Protector.GetUserKey();

            bool ok = RunPreprocessAvatar(fixture.Avatar);
            Assert.That(ok, Is.True);

            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            Assert.That(fx, Is.Not.Null);
            List<Material> hatSwaps = CollectAnimatedMaterials(fx, "Hat");
            string diag = DescribeMaterials(hatSwaps);
            Assert.That(hatSwaps.Any(m => m == fixture.SwapMaterial), Is.False, "Found: " + diag);
            Assert.That(hatSwaps.Any(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name)), Is.True, "Found: " + diag);
            Assert.That(MeshSecretBinder.ReadFromMesh(fixture.Hat.sharedMesh), Is.Not.EqualTo(0u),
                "Swap-only mesh must receive UV7 mesh secret.");
            Assert.That(HasKeyCurveForPath(fx, userKey, "Hat"), Is.True,
                "Swap-only mesh must receive key animation curves so it decrypts when toggled on.");
        }

        [Test]
        public void ManualEncrypt_WithVrcFuryToggleMaterialSwapAndClip_RewritesVrcFuryAndSurvivesUpload()
        {
            AssumeVrcFuryInstalled();
            Fixture fixture = CreateFixture("VfManual");
            AnimationClip userSwapClip = CreateMaterialClip("VfManual", "Body", fixture.SwapMaterial, "userSwap");
            Component matToggle = AddVrcFuryMaterialToggle(fixture.Avatar, "SwapHat", fixture.Hat, 0, fixture.SwapMaterial, defaultOn: false);
            Component clipToggle = AddVrcFuryClipToggle(fixture.Avatar, "SwapBodyClip", userSwapClip);
            UserKey userKey = fixture.Protector.GetUserKey();

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);
            Assert.That(encryptedAvatar, Is.Not.Null);

            // Originals on the source avatar and project clip must stay untouched.
            Assert.That(ReadGuidObjectRef(matToggle, "content.state.actions.Array.data[0].mat"), Is.SameAs(fixture.SwapMaterial));
            Assert.That(ReadGuidObjectRef(clipToggle, "content.state.actions.Array.data[0].clip"), Is.SameAs(userSwapClip));
            Assert.That(AnimatorManager.IsMaterialInClip(userSwapClip, fixture.SwapMaterial), Is.True);

            // Cloned avatar's VRCFury components must point at encrypted material & copied clip (both objRef and id).
            Component[] copiedVrcf = encryptedAvatar.GetComponents(matToggle.GetType());
            Assert.That(copiedVrcf.Length, Is.EqualTo(2));

            Material rewrittenMat = ReadGuidObjectRef(copiedVrcf[0], "content.state.actions.Array.data[0].mat") as Material;
            string rewrittenMatId = ReadGuidId(copiedVrcf[0], "content.state.actions.Array.data[0].mat");
            Assert.That(rewrittenMat, Is.Not.Null.And.Not.SameAs(fixture.SwapMaterial));
            Assert.That(IsEncryptedMaterialFor(rewrittenMat, fixture.SwapMaterial.name), Is.True);
            Assert.That(rewrittenMatId, Is.EqualTo(VrcFuryRewriter.FormatVrcfObjectId(rewrittenMat)));

            AnimationClip rewrittenClip = ReadGuidObjectRef(copiedVrcf[1], "content.state.actions.Array.data[0].clip") as AnimationClip;
            string rewrittenClipId = ReadGuidId(copiedVrcf[1], "content.state.actions.Array.data[0].clip");
            Assert.That(rewrittenClip, Is.Not.Null.And.Not.SameAs(userSwapClip));
            Assert.That(AnimatorManager.IsMaterialInClip(rewrittenClip, rewrittenMat), Is.True);
            Assert.That(AnimatorManager.IsMaterialInClip(rewrittenClip, fixture.SwapMaterial), Is.False);
            Assert.That(rewrittenClipId, Is.EqualTo(VrcFuryRewriter.FormatVrcfObjectId(rewrittenClip)));

            SkinnedMeshRenderer copiedHat = encryptedAvatar.transform.Find("Hat").GetComponent<SkinnedMeshRenderer>();
            Assert.That(MeshSecretBinder.ReadFromMesh(copiedHat.sharedMesh), Is.Not.EqualTo(0u),
                "Manually encrypted copy must bind UV7 on VRCFury material-swap target meshes.");
            Assert.That(HasKeyCurveForPath(Pipeline.GetFx(encryptedAvatar), userKey, "Hat"), Is.True,
                "Manually encrypted copy must animate keys on VRCFury material-swap target meshes.");

            // Simulate uploading the manually encrypted copy: VRCFury runs without ShellProtector present.
            bool ok = RunPreprocessAvatar(encryptedAvatar);
            Assert.That(ok, Is.True);

            AnimatorController finalFx = Pipeline.GetFx(encryptedAvatar);
            List<Material> hatSwaps = CollectAnimatedMaterials(finalFx, "Hat");
            List<Material> bodySwaps = CollectAnimatedMaterials(finalFx, "Body");
            Assert.That(hatSwaps.Any(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name)), Is.True);
            Assert.That(hatSwaps.Any(m => m == fixture.SwapMaterial), Is.False);
            Assert.That(bodySwaps.Any(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name)), Is.True);
            Assert.That(bodySwaps.Any(m => m == fixture.SwapMaterial), Is.False);
        }

        [Test]
        public void DeferredPass_ResolvesOptimizerClonedSwapMaterialViaOriginalLookup()
        {
            Fixture fixture = CreateFixture("ClonedSwap");
            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            Assert.That(deferred, Is.Not.Null);

            using (new ObjectRegistryScope(new ObjectRegistry(fixture.Avatar.transform)))
            {
                // Simulate AAO cloning the original swap material in an FX clip and registering the replacement.
                Material clonedSwap = new Material(fixture.SwapMaterial) { name = fixture.SwapMaterial.name + " (Clone)" };
                sceneObjects.Add(clonedSwap);
                ObjectRegistry.RegisterReplacedObject(fixture.SwapMaterial, clonedSwap);

                AnimationClip clip = CreateMaterialClip("ClonedSwap", "Hat", clonedSwap, "aaoClonedSwap");
                AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
                fx.AddLayer("VrcfSwap");
                fx.layers[fx.layers.Length - 1].stateMachine.AddState("Swap").motion = clip;

                deferred.Run(fixture.Avatar, NdmfPlugin.OriginalOf);

                List<Material> hatSwaps = CollectAnimatedMaterials(fx, "Hat");
                Assert.That(hatSwaps.Any(m => IsEncryptedMaterialFor(m, fixture.SwapMaterial.name)), Is.True,
                    "DeferredPass must map optimizer-cloned swap materials back to their encrypted material via OriginalOf.");
                Assert.That(hatSwaps.Any(m => m == clonedSwap || m == fixture.SwapMaterial), Is.False);
                Assert.That(HasKeyCurveForPath(fx, fixture.Protector.GetUserKey(), "Hat"), Is.True);
            }
        }

        static bool RunPreprocessAvatar(GameObject avatar)
        {
            // This non-humanoid fixture has no head bone for Thry's optional anchor setter.
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                renderer.probeAnchor = avatar.transform;
            Type callbacks = FindType("VRC.SDKBase.Editor.BuildPipeline.VRCBuildPipelineCallbacks");
            Assert.That(callbacks, Is.Not.Null, "VRCBuildPipelineCallbacks not found.");
            MethodInfo method = callbacks.GetMethod("OnPreprocessAvatar", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(GameObject) }, null);
            Assert.That(method, Is.Not.Null, "OnPreprocessAvatar(GameObject) not found.");
            return (bool)method.Invoke(null, new object[] { avatar });
        }

        static void AssumeVrcFuryInstalled()
        {
            Assume.That(FindType("VF.Model.VRCFury"), Is.Not.Null, "VRCFury isn't installed.");
        }

        static Type FindType(string fullName)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(fullName, false);
                if (type != null)
                    return type;
            }
            return null;
        }

        static Component AddVrcFuryMaterialToggle(GameObject avatar, string name, Renderer renderer, int slot, Material mat, bool defaultOn)
        {
            Type vrcfType = FindType("VF.Model.VRCFury");
            Type toggleType = FindType("VF.Model.Feature.Toggle");
            Type materialActionType = FindType("VF.Model.StateAction.MaterialAction");
            Type guidMaterialType = FindType("VF.Model.GuidMaterial");

            Component comp = avatar.AddComponent(vrcfType);
            object toggle = Activator.CreateInstance(toggleType);
            toggleType.GetField("name").SetValue(toggle, name);
            toggleType.GetField("defaultOn").SetValue(toggle, defaultOn);

            object action = Activator.CreateInstance(materialActionType);
            materialActionType.GetField("renderer").SetValue(action, renderer);
            materialActionType.GetField("materialIndex").SetValue(action, slot);
            object guidMat = CreateGuidWrapper(guidMaterialType, mat);
            materialActionType.GetField("mat").SetValue(action, guidMat);

            object state = toggleType.GetField("state").GetValue(toggle);
            var actions = (IList)state.GetType().GetField("actions").GetValue(state);
            actions.Add(action);

            vrcfType.GetField("content").SetValue(comp, toggle);
            return comp;
        }

        static Component AddVrcFuryClipToggle(GameObject avatar, string name, AnimationClip clip)
        {
            Type vrcfType = FindType("VF.Model.VRCFury");
            Type toggleType = FindType("VF.Model.Feature.Toggle");
            Type clipActionType = FindType("VF.Model.StateAction.AnimationClipAction");
            Type guidClipType = FindType("VF.Model.GuidAnimationClip");

            Component comp = avatar.AddComponent(vrcfType);
            object toggle = Activator.CreateInstance(toggleType);
            toggleType.GetField("name").SetValue(toggle, name);

            object action = Activator.CreateInstance(clipActionType);
            clipActionType.GetField("clip").SetValue(action, CreateGuidWrapper(guidClipType, clip));

            object state = toggleType.GetField("state").GetValue(toggle);
            var actions = (IList)state.GetType().GetField("actions").GetValue(state);
            actions.Add(action);

            vrcfType.GetField("content").SetValue(comp, toggle);
            return comp;
        }

        static object CreateGuidWrapper(Type wrapperType, Object asset)
        {
            object wrapper = Activator.CreateInstance(wrapperType);
            wrapperType.GetField("objRef", BindingFlags.Public | BindingFlags.Instance).SetValue(wrapper, asset);
            wrapperType.GetField("id", BindingFlags.Public | BindingFlags.Instance).SetValue(wrapper, VrcFuryRewriter.FormatVrcfObjectId(asset));
            return wrapper;
        }

        static Object ReadGuidObjectRef(Component component, string wrapperPath)
        {
            var so = new SerializedObject(component);
            return so.FindProperty(wrapperPath + ".objRef")?.objectReferenceValue;
        }

        static string ReadGuidId(Component component, string wrapperPath)
        {
            var so = new SerializedObject(component);
            return so.FindProperty(wrapperPath + ".id")?.stringValue;
        }

        static string DescribeMaterials(IEnumerable<Material> materials)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            return "[" + string.Join(", ", materials.Select(m => m == null ? "null" :
                $"{m.name} (shader={m.shader?.name}, path={AssetDatabase.GetAssetPath(m)}, hasEnc={m.HasProperty(obf.EncryptTexture0)}, encTex={m.HasProperty(obf.EncryptTexture0) && m.GetTexture(obf.EncryptTexture0) != null})")) + "]";
        }

        static bool IsEncryptedMaterialFor(Material mat, string originalName)
        {
            if (mat == null)
                return false;
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            return mat.name.Contains(originalName) &&
                mat.HasProperty(obf.EncryptTexture0) &&
                mat.GetTexture(obf.EncryptTexture0) != null;
        }

        static bool UsesTexture(Material mat, Texture texture)
        {
            if (mat == null || texture == null)
                return false;
            foreach (string prop in mat.GetTexturePropertyNames())
            {
                if (mat.GetTexture(prop) == texture)
                    return true;
            }
            return false;
        }

        static List<Material> CollectAnimatedMaterials(AnimatorController controller, string targetPath)
        {
            var result = new List<Material>();
            if (controller == null || controller.animationClips == null)
                return result;
            foreach (AnimationClip clip in controller.animationClips.Distinct())
            {
                if (clip == null)
                    continue;
                foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    if (binding.path != targetPath || !binding.propertyName.StartsWith("m_Materials", StringComparison.Ordinal))
                        continue;
                    foreach (ObjectReferenceKeyframe key in AnimationUtility.GetObjectReferenceCurve(clip, binding))
                    {
                        if (key.value is Material mat)
                            result.Add(mat);
                    }
                }
            }
            return result;
        }

        static bool HasKeyCurveForPath(AnimatorController fx, UserKey userKey, string targetPath)
        {
            if (fx == null)
                return false;
            string keyLayerName = AnimatorManager.GetKeyLayerName(userKey);
            AnimatorControllerLayer keyLayer = fx.layers.FirstOrDefault(l => l.name == keyLayerName);
            if (keyLayer?.stateMachine == null || keyLayer.stateMachine.states.Length == 0)
                return false;
            if (!(keyLayer.stateMachine.states[0].state.motion is BlendTree rootTree))
                return false;

            string key0Prop = "material." + LilToonShaders.GetObfuscation().GetKeyProperty(0);
            foreach (ChildMotion child in rootTree.children)
            {
                if (!(child.motion is BlendTree subTree))
                    continue;
                foreach (ChildMotion leaf in subTree.children)
                {
                    if (!(leaf.motion is AnimationClip clip))
                        continue;
                    foreach (EditorCurveBinding binding in AnimationUtility.GetCurveBindings(clip))
                    {
                        if (binding.path == targetPath && binding.propertyName == key0Prop)
                            return true;
                    }
                }
            }
            return false;
        }

        Fixture CreateFixture(string name)
        {
            Shader lilToon = AssetDatabase.LoadAssetAtPath<Shader>("Packages/jp.lilxyzw.liltoon/Shader/lts.shader");
            Assert.That(lilToon, Is.Not.Null, "lilToon lts.shader is required for the integration fixture.");

            Material bodyMat = CreateLilToonMaterial(name, "BodyMat", lilToon);
            Material swapMat = CreateLilToonMaterial(name, "SwapMat", lilToon);
            Material plainMat = new Material(Shader.Find("Standard")) { name = name + "PlainMat" };
            string plainPath = TestAssetScope.CreateAsset(plainMat, name + "/plain.mat");
            plainMat = AssetDatabase.LoadAssetAtPath<Material>(plainPath);

            Mesh bodyMesh = TestAssetScope.CreateBlendShapeQuadMesh();
            bodyMesh = AssetDatabase.LoadAssetAtPath<Mesh>(TestAssetScope.CreateAsset(bodyMesh, name + "/body_mesh.asset"));
            Mesh hatMesh = TestAssetScope.CreateBlendShapeQuadMesh();
            hatMesh = AssetDatabase.LoadAssetAtPath<Mesh>(TestAssetScope.CreateAsset(hatMesh, name + "/hat_mesh.asset"));

            string fxPath = TestAssetScope.GeneratedRoot + "/" + name + "/fx.controller";
            TestAssetScope.EnsureFolder(TestAssetScope.GeneratedRoot + "/" + name);
            AnimatorController fx = AnimatorController.CreateAnimatorControllerAtPath(fxPath);
            AssetDatabase.SaveAssets();
            fx = AssetDatabase.LoadAssetAtPath<AnimatorController>(fxPath);

            ScriptableObject parameters = VrcExpressionParametersTestUtil.Create(
                name + "Params",
                new VrcExpressionParametersTestUtil.ParameterSpec
                {
                    Name = "existing",
                    Saved = false,
                    NetworkSynced = false,
                    ValueType = "Bool",
                    DefaultValue = 0f
                });
            parameters = AssetDatabase.LoadAssetAtPath<ScriptableObject>(TestAssetScope.CreateAsset(parameters, name + "/params.asset"));

            GameObject avatar = new GameObject(name + "Avatar");
            sceneObjects.Add(avatar);
            avatar.AddComponent<Animator>();

            GameObject bodyGo = new GameObject("Body");
            bodyGo.transform.SetParent(avatar.transform, false);
            SkinnedMeshRenderer body = bodyGo.AddComponent<SkinnedMeshRenderer>();
            body.sharedMesh = bodyMesh;
            body.sharedMaterial = bodyMat;

            GameObject hatGo = new GameObject("Hat");
            hatGo.transform.SetParent(avatar.transform, false);
            SkinnedMeshRenderer hat = hatGo.AddComponent<SkinnedMeshRenderer>();
            hat.sharedMesh = hatMesh;
            hat.sharedMaterial = plainMat;

            VRCAvatarDescriptor descriptor = avatar.AddComponent<VRCAvatarDescriptor>();
            VrcExpressionParametersTestUtil.SetDescriptorParameters(descriptor, parameters);
            descriptor.VisemeBlendShapes = Enumerable.Repeat(string.Empty, (int)VRC_AvatarDescriptor.Viseme.Count).ToArray();
            var eyeSettings = descriptor.customEyeLookSettings;
            eyeSettings.eyelidsBlendshapes = new int[0];
            descriptor.customEyeLookSettings = eyeSettings;
            descriptor.customizeAnimationLayers = true;
            descriptor.baseAnimationLayers = new[]
            {
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Base, isDefault = true },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Additive, isDefault = true },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Gesture, isDefault = true },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Action, isDefault = true },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.FX, isDefault = false, animatorController = fx }
            };
            descriptor.specialAnimationLayers = new[]
            {
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Sitting, isDefault = true },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.TPose, isDefault = true },
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.IKPose, isDefault = true }
            };

            ShellProtector protector = avatar.AddComponent<ShellProtector>();
            protector.Descriptor = descriptor;
            protector.AssetDir = TestAssetScope.GeneratedRoot;
            SetSerializedField(protector, "gameObjectList", new List<GameObject> { bodyGo });
            SetSerializedField(protector, "materialList", new List<Material> { swapMat });
            SetSerializedField(protector, "algorithm", 1);
            SetSerializedField(protector, "filter", 0);
            SetSerializedField(protector, "fallback", 5);
            SetSerializedField(protector, "syncSize", 1);
            SetSerializedField(protector, "enableBroadcastControl", false);
            protector.Init();

            return new Fixture
            {
                Avatar = avatar,
                Protector = protector,
                Body = body,
                Hat = hat,
                BodyMaterial = bodyMat,
                SwapMaterial = swapMat
            };
        }

        static Material CreateLilToonMaterial(string folder, string matName, Shader lilToon)
        {
            Texture2D texture = TestAssetScope.CreatePatternTexture(128, 128, TextureFormat.RGBA32, true);
            texture.name = folder + matName + "Tex";
            texture = AssetDatabase.LoadAssetAtPath<Texture2D>(TestAssetScope.CreateAsset(texture, folder + "/" + matName + "_tex.asset"));

            Material mat = new Material(lilToon) { name = folder + matName, mainTexture = texture };
            return AssetDatabase.LoadAssetAtPath<Material>(TestAssetScope.CreateAsset(mat, folder + "/" + matName + ".mat"));
        }

        static AnimationClip CreateMaterialClip(string folder, string path, Material material, string fileName)
        {
            AnimationClip clip = new AnimationClip { name = folder + "_" + fileName };
            EditorCurveBinding binding = EditorCurveBinding.PPtrCurve(path, typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]");
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[]
            {
                new ObjectReferenceKeyframe { time = 0f, value = material }
            });
            return AssetDatabase.LoadAssetAtPath<AnimationClip>(TestAssetScope.CreateAsset(clip, folder + "/" + fileName + ".anim"));
        }

        static void SetSerializedField<T>(ShellProtector protector, string fieldName, T value)
        {
            FieldInfo field = typeof(ShellProtector).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, fieldName);
            field.SetValue(protector, value);
        }

        class Fixture
        {
            public GameObject Avatar;
            public ShellProtector Protector;
            public SkinnedMeshRenderer Body;
            public SkinnedMeshRenderer Hat;
            public Material BodyMaterial;
            public Material SwapMaterial;
        }
    }
}
#endif
