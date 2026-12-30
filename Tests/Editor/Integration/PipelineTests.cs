#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Shell.Protector;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.TestTools;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;

namespace Shell.Protector.Tests.Integration
{
    public class PipelineTests
    {
        private readonly List<Object> sceneObjects = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            TestAssetScope.Reset(resetDefaultOutput: false);
        }

        [TearDown]
        public void TearDown()
        {
            TestAssetScope.DestroyObjects(sceneObjects);
            TestAssetScope.DeleteGeneratedRoot();
            SaltRegistry.FileOverride = null;
        }

        [Test]
        public void ManualEncrypt_CreatesEncryptedAvatarAndRewritesProtectionAssets()
        {
            Fixture fixture = CreateFixture("Manual");
            UserKey key = fixture.Protector.GetUserKey();
            AnimatorController originalFx = Pipeline.GetFx(fixture.Avatar);
            Animator root = fixture.Avatar.AddComponent<Animator>();
            root.runtimeAnimatorController = originalFx;

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Assert.That(encryptedAvatar, Is.Not.Null);
            Assert.That(encryptedAvatar, Is.Not.SameAs(fixture.Avatar));
            Assert.That(encryptedAvatar.name, Does.Contain("_encrypted"));
            Assert.That(fixture.Avatar.activeSelf, Is.False);
            Assert.That(root.runtimeAnimatorController, Is.SameAs(originalFx));
            Assert.That(encryptedAvatar.GetComponent<Animator>().runtimeAnimatorController, Is.Null);
            Assert.That(encryptedAvatar.GetComponentInChildren<ShellProtector>(true), Is.Null);
            Assert.That(encryptedAvatar.GetComponentInChildren<ShellProtectorTester>(true), Is.Not.Null);

            AssertEncryptedRenderer(encryptedAvatar, fixture.Material);
            AssertGeneratedPaths(encryptedAvatar, fixture.Material, TestAssetScope.GeneratedRoot);
            AssertFxController(encryptedAvatar, key);
            AssertExpressionParameters(encryptedAvatar, key);
            AssertBlendShapeWasObfuscated(encryptedAvatar);
            AssertAnimationMaterialWasRewritten(encryptedAvatar, fixture.Material);
        }

        [Test]
        public void ManualEncrypt_DuplicatesNonFxControllerBeforeObfuscatingBlendShapes()
        {
            Fixture fixture = CreateFixture("ControllerIsolation");
            VRCAvatarDescriptor originalDescriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
            AnimationClip originalClip = CreateBlendShapeClip("ControllerIsolation");
            AnimatorController originalController = CreateBlendShapeController("ControllerIsolation", originalClip);
            originalDescriptor.baseAnimationLayers[0] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.Base,
                isDefault = false,
                animatorController = originalController
            };

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            AnimatorController sourceController = originalDescriptor.baseAnimationLayers[0].animatorController as AnimatorController;
            AnimatorController encryptedController = encryptedAvatar.GetComponent<VRCAvatarDescriptor>()
                .baseAnimationLayers[0].animatorController as AnimatorController;
            AnimationClip sourceClip = GetFirstClip(sourceController);
            AnimationClip encryptedClip = GetFirstClip(encryptedController);

            Assert.That(sourceController, Is.SameAs(originalController));
            Assert.That(encryptedController, Is.Not.SameAs(originalController));
            Assert.That(sourceClip, Is.SameAs(originalClip));
            Assert.That(encryptedClip, Is.Not.SameAs(originalClip));
            Assert.That(AnimationUtility.GetCurveBindings(sourceClip).Single().propertyName, Is.EqualTo("blendShape.Smile"));
            Mesh mesh = encryptedAvatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh;
            Assert.That(mesh.blendShapeCount, Is.EqualTo(1));
            Assert.That(mesh.GetBlendShapeName(0), Is.Not.EqualTo("Smile"));
            Assert.That(AnimationUtility.GetCurveBindings(encryptedClip).Select(b => b.propertyName),
                Is.EqualTo(new[] { "blendShape." + mesh.GetBlendShapeName(0) }));
        }

        // Blend trees saved in their own asset (locomotion trees, CGE's generated trees) aren't part of the controller file,
        // so the copy has to get its own before its clips are replaced.
        [Test]
        public void ManualEncrypt_LeavesExternalBlendTreesOfTheOriginalAsTheyAre()
        {
            const string name = "ExternalTree";
            Fixture fixture = CreateFixture(name);
            AnimatorController originalFx = Pipeline.GetFx(fixture.Avatar);
            AnimatorState originalState = originalFx.layers[0].stateMachine.states[0].state;
            AnimationClip materialClip = (AnimationClip)originalState.motion;
            AnimationClip blendShapeClip = CreateBlendShapeClip(name);

            // The build can reload the trees from disk. AddChild on a saved tree doesn't mark it dirty right away, so its
            // children would be lost, and a reloaded tree can have a new C# wrapper, so the checks don't use SameAs.
            BlendTree inner = new BlendTree { name = "Inner" };
            inner.AddChild(blendShapeClip);
            TestAssetScope.CreateAsset(inner, name + "/inner.asset");
            BlendTree outer = new BlendTree { name = "Outer" };
            outer.AddChild(materialClip);
            outer.AddChild(inner);
            TestAssetScope.CreateAsset(outer, name + "/outer.asset");
            originalState.motion = outer;
            AssetDatabase.SaveAssets();

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Assert.That(originalState.motion, Is.EqualTo(outer));
            Assert.That(outer.children.Select(c => c.motion), Is.EqualTo(new Motion[] { materialClip, inner }));
            Assert.That(inner.children.Single().motion, Is.EqualTo(blendShapeClip));
            Assert.That(AnimatorManager.IsMaterialInClip(materialClip, fixture.Material), Is.True);
            Assert.That(AnimationUtility.GetCurveBindings(blendShapeClip).Single().propertyName, Is.EqualTo("blendShape.Smile"));

            AnimatorController encryptedFx = Pipeline.GetFx(encryptedAvatar);
            BlendTree encryptedOuter = encryptedFx.layers[0].stateMachine.states[0].state.motion as BlendTree;
            Assert.That(encryptedOuter, Is.Not.Null.And.Not.EqualTo(outer));
            Assert.That(AssetDatabase.GetAssetPath(encryptedOuter), Is.EqualTo(AssetDatabase.GetAssetPath(encryptedFx)));
            BlendTree encryptedInner = encryptedOuter.children[1].motion as BlendTree;
            Assert.That(encryptedInner, Is.Not.Null.And.Not.EqualTo(inner));
            Assert.That(AssetDatabase.GetAssetPath(encryptedInner), Is.EqualTo(AssetDatabase.GetAssetPath(encryptedFx)));

            Material encryptedMaterial = encryptedAvatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            Assert.That(AnimatorManager.IsMaterialInClip((AnimationClip)encryptedOuter.children[0].motion, encryptedMaterial), Is.True);
            Assert.That(AnimationUtility.GetCurveBindings((AnimationClip)encryptedInner.children.Single().motion).Single().propertyName,
                Is.Not.EqualTo("blendShape.Smile"));
        }

        // A controller that can't be copied would be edited in place, so the build stops before changing anything.
        [Test]
        public void ManualEncrypt_StopsWhenAnAnimatorCannotBeCopied()
        {
            const string name = "UnsavedController";
            Fixture fixture = CreateFixture(name);
            AnimationClip clip = CreateBlendShapeClip(name);
            AnimatorController unsaved = new AnimatorController { name = "Unsaved" };
            sceneObjects.Add(unsaved);
            unsaved.AddLayer("Base");
            AnimatorState state = unsaved.layers[0].stateMachine.AddState("BlendShape");
            state.motion = clip;
            fixture.Avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers[0] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.Base,
                isDefault = false,
                animatorController = unsaved
            };

            LogAssert.Expect(LogType.Error, new Regex("isn't saved as an asset"));
            LogAssert.Expect(LogType.Error, new Regex("Encryption stopped"));
            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);

            Assert.That(encryptedAvatar, Is.Null);
            Assert.That(fixture.Avatar.activeSelf, Is.True);
            Assert.That(GameObject.Find(fixture.Avatar.name + "_encrypted"), Is.Null);
            Assert.That(fixture.Avatar.GetComponentInChildren<ShellProtector>(true), Is.Not.Null);
            Assert.That(state.motion, Is.SameAs(clip));
            Assert.That(AnimationUtility.GetCurveBindings(clip).Single().propertyName, Is.EqualTo("blendShape.Smile"));
        }

        [Test]
        public void NdmfEncrypt_ClearsOnlyTheRootControllerEvenIfRestoredBeforeTheDeferredPass()
        {
            Fixture fixture = CreateFixture("RootController");
            GameObject avatar = fixture.Avatar;
            Animator root = avatar.AddComponent<Animator>();
            var child = new GameObject("Accessory");
            child.transform.SetParent(avatar.transform, false);
            Animator nested = child.AddComponent<Animator>();
            AnimatorController fx = Pipeline.GetFx(avatar);
            root.runtimeAnimatorController = fx;
            nested.runtimeAnimatorController = fx;

            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();

            Assert.That(root.runtimeAnimatorController, Is.Null);
            root.runtimeAnimatorController = fx;
            deferred.Run(avatar);

            Assert.That(avatar.GetComponent<Animator>(), Is.SameAs(root));
            Assert.That(root.runtimeAnimatorController, Is.Null);
            Assert.That(nested.runtimeAnimatorController, Is.SameAs(fx));
            Assert.That(Pipeline.GetFx(avatar), Is.SameAs(fx));
        }

        [Test]
        public void InPlaceEncrypt_RewritesOriginalAvatarAsTheNdmfPassDoes()
        {
            Fixture fixture = CreateFixture("InPlace");
            UserKey key = fixture.Protector.GetUserKey();

            GameObject avatar = fixture.Protector.Encrypt(true);

            Assert.That(avatar, Is.SameAs(fixture.Avatar));
            Assert.That(avatar.activeSelf, Is.True);
            Assert.That(avatar.GetComponentInChildren<ShellProtector>(true), Is.Null);
            Assert.That(avatar.GetComponentInChildren<ShellProtectorTester>(true), Is.Null);

            AssertEncryptedRenderer(avatar, fixture.Material);
            AssertGeneratedPaths(avatar, fixture.Material, TestAssetScope.GeneratedRoot);
            AssertFxController(avatar, key);
            AssertExpressionParameters(avatar, key);
            AssertBlendShapeWasObfuscated(avatar);
            AssertAnimationMaterialWasRewritten(avatar, fixture.Material);
        }

        // The NDMF build obfuscates in the PlatformFinish phase, after tools such as FermataFT have patched and validated
        // the face mesh by its original shape names, so the obfuscation has to take the patched mesh and the shapes it added.
        [Test]
        public void NdmfEncrypt_ObfuscatesTheMeshALaterToolPatched()
        {
            Fixture fixture = CreateFixture("Deferred");
            SkinnedMeshRenderer renderer = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Mesh originalMesh = renderer.sharedMesh;

            DeferredPass obfuscation = fixture.Protector.EncryptWithoutObfuscation();

            Assert.That(obfuscation, Is.Not.Null);
            Assert.That(fixture.Avatar.GetComponentInChildren<ShellProtector>(true), Is.Null);
            AssertEncryptedRenderer(fixture.Avatar, fixture.Material);
            Assert.That(renderer.sharedMesh, Is.SameAs(originalMesh));

            Mesh patched = Object.Instantiate(originalMesh);
            patched.name = "Patched";
            Vector3[] deltas = Enumerable.Repeat(Vector3.up, patched.vertexCount).ToArray();
            patched.AddBlendShapeFrame("EyeBlink", 100f, deltas, null, null);
            TestAssetScope.CreateAsset(patched, "Deferred/patched.asset");
            renderer.sharedMesh = patched;

            obfuscation.Run(fixture.Avatar);

            Mesh obfuscated = renderer.sharedMesh;
            Assert.That(obfuscated, Is.Not.SameAs(patched));
            Assert.That(AssetDatabase.GetAssetPath(obfuscated), Does.StartWith(TestAssetScope.GeneratedRoot));
            Assert.That(obfuscated.blendShapeCount, Is.EqualTo(2));
            string[] names = Enumerable.Range(0, obfuscated.blendShapeCount).Select(obfuscated.GetBlendShapeName).ToArray();
            Assert.That(names, Does.Not.Contain("Smile"));
            Assert.That(names, Does.Not.Contain("EyeBlink"));
        }

        static BlendTree FirstKeyTree(AnimatorController fx, UserKey key)
        {
            var layer = fx.layers.Single(l => l.name == AnimatorManager.GetKeyLayerName(key));
            var root = (BlendTree)layer.stateMachine.states.Single().state.motion;
            return root.children.Select(c => (BlendTree)c.motion).Single(t => t.blendParameter == ParameterManager.GetKeyName(0, key));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Validation_RepairsMissingEndpointAndNewRendererAfterLayerMerge(bool meshBinding)
        {
            var fixture = CreateFixture("RepairBindings");
            var avatar = fixture.Avatar;
            var key = fixture.Protector.GetUserKey();
            SetSerializedField(fixture.Protector, "bindMeshSecret", meshBinding);
            BuildValidation.Begin(avatar);
            var deferred = fixture.Protector.EncryptWithoutObfuscation();
            var fx = Pipeline.GetFx(avatar);
            var tree = FirstKeyTree(fx, key);
            var clip = (AnimationClip)tree.children[1].motion;
            var binding = AnimationUtility.GetCurveBindings(clip).Single(b => b.path == "Body");
            AnimationUtility.SetEditorCurve(clip, binding, null);
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssetIfDirty(clip);

            var layers = fx.layers;
            var layer = layers.Single(l => l.name == AnimatorManager.GetKeyLayerName(key));
            layer.name = "Merged";
            var state = layer.stateMachine.states.Single().state;
            var parent = new BlendTree { blendType = BlendTreeType.Direct };
            AssetDatabase.AddObjectToAsset(parent, fx);
            parent.AddChild(state.motion);
            state.motion = parent;
            fx.layers = layers;
            var body = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            var merged = new GameObject("CombinedMesh");
            merged.transform.SetParent(avatar.transform, false);
            merged.AddComponent<MeshFilter>().sharedMesh = body.sharedMesh;
            var copy = new Material(body.sharedMaterial);
            sceneObjects.Add(copy);
            merged.AddComponent<MeshRenderer>().sharedMaterial = copy;

            deferred.Run(avatar);

            var repaired = (AnimationClip)tree.children[1].motion;
            Assert.That(repaired, Is.Not.EqualTo(clip));
            Assert.That(AnimationUtility.GetEditorCurve(clip, binding), Is.Null);
            Assert.That(AnimationUtility.GetEditorCurve(repaired, binding), Is.Not.Null);
            Assert.That(AnimationUtility.GetCurveBindings(repaired).Any(b =>
                b.type == typeof(MeshRenderer) && b.path == "CombinedMesh" && b.propertyName == binding.propertyName), Is.True);
            Assert.That(BuildValidation.Finish(avatar), Is.Null);
        }

        [Test]
        public void Validation_RetriesWhenKeyLayerWasTemporarilyMissing()
        {
            var fixture = CreateFixture("RetryBindings");
            var avatar = fixture.Avatar;
            var key = fixture.Protector.GetUserKey();
            BuildValidation.Begin(avatar);
            var deferred = fixture.Protector.EncryptWithoutObfuscation();
            var fx = Pipeline.GetFx(avatar);
            var layers = fx.layers;
            fx.layers = layers.Where(l => l.name != AnimatorManager.GetKeyLayerName(key)).ToArray();
            var body = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            var late = new GameObject("Late");
            late.transform.SetParent(avatar.transform, false);
            var renderer = late.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = body.sharedMesh;
            renderer.sharedMaterial = fixture.Material;
            deferred.RunMaterialRewrites(avatar);
            Assert.That(renderer.sharedMaterial, Is.EqualTo(body.sharedMaterial));
            fx.layers = layers;
            deferred.Run(avatar);
            Assert.That(BuildValidation.Finish(avatar), Is.Null);
        }

        [TestCase(1)]
        [TestCase(2)]
        [TestCase(4)]
        public void Validation_AcceptsObfuscatedBuild(int sync)
        {
            var fixture = CreateFixture("ValidBuild");
            var avatar = fixture.Avatar;
            fixture.Protector.SyncSize = sync;
            SetSerializedField(fixture.Protector, "obfuscateParameters", true);
            SetSerializedField(fixture.Protector, "obfuscateHierarchy", true);
            SetSerializedField(fixture.Protector, "preserveMmd", false);
            BuildValidation.Begin(avatar);
            fixture.Protector.EncryptWithoutObfuscation().Run(avatar);
            Assert.That(BuildValidation.Finish(avatar), Is.Null);
        }

        [Test]
        public void Validation_ReportsLateDamageAndDoesNotReuseState()
        {
            var fixture = CreateFixture("DamagedBuild");
            var avatar = fixture.Avatar;
            var key = fixture.Protector.GetUserKey();
            fixture.Protector.Language = "eng";
            BuildValidation.Begin(avatar);
            fixture.Protector.EncryptWithoutObfuscation().Run(avatar);
            var fx = Pipeline.GetFx(avatar);
            foreach (var child in FirstKeyTree(fx, key).children)
            {
                var clip = (AnimationClip)child.motion;
                AnimationUtility.SetEditorCurve(clip, AnimationUtility.GetCurveBindings(clip).Single(b => b.path == "Body"), null);
            }
            var body = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            var uv = new List<Vector2>();
            body.sharedMesh.GetUVs(7, uv);
            for (int i = 0; i < uv.Count; i++) uv[i] = Vector2.zero;
            body.sharedMesh.SetUVs(7, uv);
            body.sharedMaterial.SetTexture(LilToonShaders.GetObfuscation().EncryptTexture0, Texture2D.blackTexture);
            var parameters = avatar.GetComponent<VRCAvatarDescriptor>().expressionParameters.parameters;
            parameters.Single(p => p.name == ParameterManager.GetSyncedKeyName(0, 1, key)).networkSynced = false;
            fx.layers = fx.layers.Where(l => l.name != AnimatorManager.GetDemuxLayerName(key)).ToArray();

            string message = BuildValidation.Finish(avatar, out string warnings);
            Assert.That(message, Does.Contain("Build cancelled").And.Contain("Body").And.Contain("binding"));
            Assert.That(message, Does.Contain("UV7").And.Contain("Encrypted texture"));
            Assert.That(warnings, Does.Contain("Expression parameter").And.Contain("driver"));
            Assert.That(message + warnings, Does.Not.Contain(key.Salt));
            Assert.That(BuildValidation.Finish(avatar), Is.Null);
        }

        [Test]
        public void Validation_ManualCloneDetectsMaterialDamageAfterTesterIsStripped()
        {
            var fixture = CreateFixture("ManualValidation");
            var avatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(avatar);
            var tester = avatar.GetComponentInChildren<ShellProtectorTester>(true);
            tester.Language = "eng";
            BuildValidation.Begin(avatar);
            Object.DestroyImmediate(tester);
            var mat = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            var props = LilToonShaders.GetObfuscation();
            mat.SetInteger(props.PasswordHash, mat.GetInteger(props.PasswordHash) ^ 1);
            Assert.That(BuildValidation.Finish(avatar), Does.Contain("Encrypted shader"));
        }

        [Test]
        public void Validation_SkipsUnprotectedAvatarsAndWarnsForIncompleteInspection()
        {
            var avatar = new GameObject("Callback");
            sceneObjects.Add(avatar);
            BuildValidation.Begin(avatar);
            Assert.That(BuildValidation.Finish(avatar), Is.Null);
            var component = avatar.AddComponent<ShellProtector>();
            component.Language = "kor";
            BuildValidation.Begin(avatar);
            Object.DestroyImmediate(component);
            Assert.That(BuildValidation.Finish(avatar, out var warning), Is.Null);
            Assert.That(warning, Does.Contain("복호화 검증 경고").And.Not.Contain("빌드를 중단했습니다"));
        }

        [Test]
        public void Validation_WarnsForChangedTreeAndInternalParametersButAcceptsRoundedUv7()
        {
            var fixture = CreateFixture("ChangedLayout");
            var avatar = fixture.Avatar;
            fixture.Protector.Language = "eng";
            fixture.Protector.SyncSize = 2;
            var key = fixture.Protector.GetUserKey();
            BuildValidation.Begin(avatar);
            var pass = fixture.Protector.EncryptWithoutObfuscation();
            var fx = Pipeline.GetFx(avatar);
            var tree = FirstKeyTree(fx, key);
            var middle = Object.Instantiate((AnimationClip)tree.children[0].motion);
            TestAssetScope.CreateAsset(middle, "ChangedLayout/Middle.anim");
            tree.AddChild(middle, 0f);
            EditorUtility.SetDirty(tree);
            pass.Run(avatar);

            var asset = avatar.GetComponent<VRCAvatarDescriptor>().expressionParameters;
            asset.parameters = asset.parameters.Where(p => p.name != ParameterManager.GetKeyName(0, key)).ToArray();
            var channel = asset.parameters.Single(p => p.name == ParameterManager.GetSyncedKeyName(0, 2, key));
            channel.networkSynced = false;
            channel.saved = false;
            var body = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            var uv = new List<Vector2>();
            body.sharedMesh.GetUVs(7, uv);
            Assert.That(uv, Is.Not.Empty);
            body.sharedMesh.SetUVs(7, uv.Select(v => v + new Vector2(.125f, -.125f)).ToList());
            body.sharedMaterial.DisableKeyword(ShaderProperties.ChachaKeyword);

            Assert.That(BuildValidation.Finish(avatar, out var warnings), Is.Null);
            Assert.That(warnings, Does.Contain("FX layout").And.Contain("Expression parameter"));
            Assert.That(warnings, Does.Contain("keywords").And.Not.Contain("UV7"));
        }

        [Test]
        public void Validation_ManualCopyUsesItsOwnLayoutAfterPasswordChangeAndSourceRemoval()
        {
            var fixture = CreateFixture("IndependentManual");
            fixture.Protector.SyncSize = 2;
            var avatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(avatar);
            var tester = avatar.GetComponentInChildren<ShellProtectorTester>(true);
            tester.Language = "eng";
            fixture.Protector.UserPassword = "new password";
            fixture.Protector.SyncSize = 1;
            BuildValidation.Begin(avatar);
            Assert.That(BuildValidation.Finish(avatar, out var warnings), Is.Null);
            Assert.That(warnings, Is.Null);
            Object.DestroyImmediate(fixture.Protector);
            BuildValidation.Begin(avatar);
            Assert.That(BuildValidation.Finish(avatar, out warnings), Is.Null);
            Assert.That(warnings, Is.Null);
        }

        [Test]
        public void Validation_WarnsForPartialCurveAndUvChangesWithoutBlocking()
        {
            var fixture = CreateFixture("PartialDamage");
            var avatar = fixture.Avatar;
            var key = fixture.Protector.GetUserKey();
            fixture.Protector.Language = "eng";
            SetSerializedField(fixture.Protector, "encryptVertices", true);
            BuildValidation.Begin(avatar);
            fixture.Protector.EncryptWithoutObfuscation().Run(avatar);
            var clip = (AnimationClip)FirstKeyTree(Pipeline.GetFx(avatar), key).children[0].motion;
            AnimationUtility.SetEditorCurve(clip, AnimationUtility.GetCurveBindings(clip).Single(b => b.path == "Body"), null);
            var mesh = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh;
            var uv = new List<Vector2>();
            mesh.GetUVs(6, uv);
            Assert.That(uv, Is.Not.Empty);
            uv.Reverse();
            mesh.SetUVs(6, uv);
            mesh.GetUVs(7, uv);
            uv[0] = Vector2.zero;
            mesh.SetUVs(7, uv);
            Assert.That(BuildValidation.Finish(avatar, out var warnings), Is.Null);
            Assert.That(warnings, Does.Contain("UV6").And.Contain("UV7").And.Contain("FX layout"));
        }

        [Test]
        public void Validation_WarnsWhenOptimizerRemovesUnusedMaterial()
        {
            var fixture = CreateFixture("Pruned");
            var avatar = fixture.Avatar;
            fixture.Protector.Language = "eng";
            var body = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            var extra = new Material(fixture.Material);
            TestAssetScope.CreateAsset(extra, "Pruned/Unused.mat");
            body.sharedMaterials = new[] { fixture.Material, extra };
            BuildValidation.Begin(avatar);
            var pass = fixture.Protector.EncryptWithoutObfuscation();
            Assert.That(body.sharedMaterials[1], Is.Not.EqualTo(extra));
            body.sharedMaterials = new[] { body.sharedMaterials[0] };
            pass.Run(avatar);
            Assert.That(BuildValidation.Finish(avatar, out var warnings), Is.Null);
            Assert.That(warnings, Does.Contain("swap was removed"));
        }

        [Test]
        public void Validation_RejectsMissingOscInputWhileFxStillUsesIt()
        {
            var fixture = CreateFixture("MissingInput");
            var avatar = fixture.Avatar;
            fixture.Protector.Language = "eng";
            fixture.Protector.SyncSize = 2;
            var key = fixture.Protector.GetUserKey();
            BuildValidation.Begin(avatar);
            fixture.Protector.EncryptWithoutObfuscation().Run(avatar);
            var asset = avatar.GetComponent<VRCAvatarDescriptor>().expressionParameters;
            string input = ParameterManager.GetSavedKeyName(0, key);
            asset.parameters = asset.parameters.Where(p => p.name != input).ToArray();
            Assert.That(BuildValidation.Finish(avatar, out _), Does.Contain("Expression parameter").And.Contain(input));
        }

        // The hierarchy is renamed last, so the key animations and every other path the build wrote still resolve.
        [Test]
        public void NdmfEncrypt_RenamesTheHierarchyAndKeepsEveryAnimationPathResolvable()
        {
            Fixture fixture = CreateFixture("DeferredHierarchy");
            SetSerializedField(fixture.Protector, "obfuscateHierarchy", true);
            SetSerializedField(fixture.Protector, "preserveMmd", false);
            Transform body = fixture.Avatar.transform.Find("Body");
            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            int Resolved() => fx.animationClips.Distinct()
                .SelectMany(c => AnimationUtility.GetCurveBindings(c).Concat(AnimationUtility.GetObjectReferenceCurveBindings(c)))
                .Count(b => AnimationUtility.GetAnimatedObject(fixture.Avatar, b) != null);
            int resolvedBefore = Resolved();

            deferred.Run(fixture.Avatar);

            Assert.That(body.name, Is.Not.EqualTo("Body"));
            Assert.That(resolvedBefore, Is.GreaterThan(0));
            Assert.That(Resolved(), Is.EqualTo(resolvedBefore));
            Assert.That(fx.animationClips.SelectMany(AnimationUtility.GetCurveBindings).Any(b => b.path == "Body"), Is.False);
        }

        // ShellProtector's own key parameters and salt are sent by the OSC app by name, so the parameter obfuscation keeps them.
        [Test]
        public void NdmfEncrypt_ObfuscatesUserParametersAndKeepsTheKeyParameters()
        {
            Fixture fixture = CreateFixture("DeferredParameters");
            SetSerializedField(fixture.Protector, "obfuscateParameters", true);
            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            fx.AddParameter("UserToggle", AnimatorControllerParameterType.Bool);
            var driver = fx.layers[0].stateMachine.AddState("Driver").AddStateMachineBehaviour<VRC.SDK3.Avatars.Components.VRCAvatarParameterDriver>();
            driver.parameters = new List<VRC_AvatarParameterDriver.Parameter>
            {
                new VRC_AvatarParameterDriver.Parameter { type = VRC_AvatarParameterDriver.ChangeType.Set, name = "UserToggle", value = 1 }
            };
            var descriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
            string[] expressionBefore = descriptor.expressionParameters.parameters.Select(p => p.name).ToArray();
            string[] fxBefore = fx.parameters.Select(p => p.name).Where(n => n != "UserToggle").ToArray();

            deferred.Run(fixture.Avatar);

            Assert.That(descriptor.expressionParameters.parameters.Select(p => p.name), Is.EqualTo(expressionBefore));
            Assert.That(fx.parameters.Select(p => p.name), Is.SupersetOf(fxBefore));
            Assert.That(fx.parameters.Select(p => p.name), Does.Not.Contain("UserToggle"));
            Assert.That(driver.parameters[0].name, Is.Not.EqualTo("UserToggle"));
            Assert.That(fx.parameters.Select(p => p.name), Does.Contain(driver.parameters[0].name));
        }

        // Avatar Optimizer's automatic mesh merging replaces the renderers it merges before the obfuscation runs.
        [Test]
        public void NdmfEncrypt_WarnsWhenARendererIsGoneBeforeTheObfuscation()
        {
            Fixture fixture = CreateFixture("DeferredGone");
            GameObject body = fixture.Avatar.transform.Find("Body").gameObject;
            DeferredPass obfuscation = fixture.Protector.EncryptWithoutObfuscation();
            Object.DestroyImmediate(body.GetComponent<SkinnedMeshRenderer>());

            LogAssert.Expect(LogType.Warning, new Regex("^\\[ShellProtector\\] Body was removed during the build"));
            obfuscation.Run(fixture.Avatar);
        }

        // VRCFury puts the user's own clip back into its controller when it didn't change it, so the Optimizing pass can
        // find clips that are the user's assets. It copies those with obfuscated shapes and leaves the others alone.
        [Test]
        public void NdmfEncrypt_CopiesOnlyTheClipsWithObfuscatedShapes()
        {
            const string name = "DeferredClips";
            Fixture fixture = CreateFixture(name);
            DeferredPass obfuscation = fixture.Protector.EncryptWithoutObfuscation();

            AnimationClip blendShapeClip = CreateBlendShapeClip(name);
            AnimatorController controller = CreateBlendShapeController(name, blendShapeClip);
            AnimationClip toggleClip = new AnimationClip { name = name + "Toggle" };
            AnimationUtility.SetEditorCurve(toggleClip, EditorCurveBinding.FloatCurve("Body", typeof(GameObject), "m_IsActive"),
                AnimationCurve.Constant(0f, 1f, 1f));
            toggleClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(TestAssetScope.CreateAsset(toggleClip, name + "/toggle.anim"));
            controller.layers[0].stateMachine.AddState("Toggle").motion = toggleClip;
            fixture.Avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers[0] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.Base,
                isDefault = false,
                animatorController = controller
            };

            obfuscation.Run(fixture.Avatar);

            ChildAnimatorState[] states = controller.layers[0].stateMachine.states;
            AnimationClip copy = (AnimationClip)states[0].state.motion;
            string shapeName = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh.GetBlendShapeName(0);
            Assert.That(copy, Is.Not.SameAs(blendShapeClip));
            Assert.That(AssetDatabase.GetAssetPath(copy), Is.Not.EqualTo(AssetDatabase.GetAssetPath(blendShapeClip)));
            Assert.That(AnimationUtility.GetCurveBindings(copy).Single().propertyName, Is.EqualTo("blendShape." + shapeName));
            Assert.That(AnimationUtility.GetCurveBindings(blendShapeClip).Single().propertyName, Is.EqualTo("blendShape.Smile"));
            Assert.That(states[1].state.motion, Is.SameAs(toggleClip));
        }

        [Test]
        public void NdmfEncrypt_KeepsEveryObfuscatedClipCopyInMemory()
        {
            const string name = "DeferredMultiClips";
            Fixture fixture = CreateFixture(name);
            DeferredPass obfuscation = fixture.Protector.EncryptWithoutObfuscation();

            AnimationClip[] originals =
            {
                CreateBlendShapeClip(name, "clip0"),
                CreateBlendShapeClip(name, "clip1"),
                CreateBlendShapeClip(name, "clip2")
            };
            AnimatorController controller = CreateBlendShapeController(name, originals[0]);
            controller.layers[0].stateMachine.AddState("Clip1").motion = originals[1];
            controller.layers[0].stateMachine.AddState("Clip2").motion = originals[2];
            fixture.Avatar.GetComponent<VRCAvatarDescriptor>().baseAnimationLayers[0] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.Base,
                isDefault = false,
                animatorController = controller
            };

            obfuscation.Run(fixture.Avatar);

            string shapeName = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh.GetBlendShapeName(0);
            ChildAnimatorState[] states = controller.layers[0].stateMachine.states;
            for (int i = 0; i < originals.Length; ++i)
            {
                AnimationClip copy = (AnimationClip)states[i].state.motion;
                Assert.That(copy, Is.Not.SameAs(originals[i]));
                Assert.That(EditorUtility.IsPersistent(copy), Is.False);
                Assert.That(AnimationUtility.GetCurveBindings(copy).Single().propertyName, Is.EqualTo("blendShape." + shapeName));
                Assert.That(AnimationUtility.GetCurveBindings(originals[i]).Single().propertyName, Is.EqualTo("blendShape.Smile"));
            }
        }

        // Avatar Optimizer swaps in in-memory material copies before the deferred pass. A clip copy saved as an asset stored
        // them as null, and the next import reloaded it, so the toggle set the slot to None.
        [Test]
        public void NdmfEncrypt_KeepsSwapsToInMemoryMaterialsInClipCopies()
        {
            const string name = "DeferredInMemorySwap";
            Fixture fixture = CreateFixture(name);
            SetSerializedField(fixture.Protector, "obfuscateHierarchy", true);
            SetSerializedField(fixture.Protector, "preserveMmd", false);
            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            Material encrypted = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            Material optimized = new Material(encrypted) { name = encrypted.name + " (Clone)" };
            sceneObjects.Add(optimized);
            AnimationClip swap = CreateMaterialClip(name, optimized, "toggle");
            AnimatorState toggle = fx.layers[0].stateMachine.AddState("Toggle");
            toggle.motion = swap;

            deferred.Run(fixture.Avatar);

            var copy = (AnimationClip)toggle.motion;
            EditorCurveBinding binding = AnimationUtility.GetObjectReferenceCurveBindings(copy).Single();
            Assert.That(copy, Is.Not.SameAs(swap));
            Assert.That(EditorUtility.IsPersistent(copy), Is.False);
            Assert.That(binding.path, Is.Not.EqualTo("Body"));
            Object swapped = AnimationUtility.GetObjectReferenceCurve(copy, binding).Single().value;
            Assert.That(swapped, Is.Not.Null);
            Assert.That(swapped == optimized || EditorUtility.IsPersistent(swapped), Is.True);
        }

        // VRCFury adds its toggles to the FX after the encryption, with the original materials and sometimes the user's own
        // clips. The deferred pass points them at the encrypted material through a copy and leaves the clip itself alone.
        [Test]
        public void NdmfEncrypt_RewritesMaterialSwapsAddedAfterTheEncryption()
        {
            const string name = "DeferredSwap";
            Fixture fixture = CreateFixture(name);
            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            AnimationClip rewrittenByEncryption = GetFirstClip(fx);

            AnimationClip userClip = CreateMaterialClip(name, fixture.Material, "toggle");
            AnimatorState toggle = fx.layers[0].stateMachine.AddState("Toggle");
            toggle.motion = userClip;

            deferred.Run(fixture.Avatar);

            Material encrypted = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            AnimationClip copy = (AnimationClip)toggle.motion;
            Assert.That(copy, Is.Not.SameAs(userClip));
            Assert.That(AnimatorManager.IsMaterialInClip(copy, encrypted), Is.True);
            Assert.That(AnimatorManager.IsMaterialInClip(userClip, fixture.Material), Is.True);
            Assert.That(GetFirstClip(fx), Is.SameAs(rewrittenByEncryption));
        }

        // A toggle can swap in a material the build doesn't encrypt but that uses a protected texture. The swap gets the
        // copy with fallbacks that a renderer with that material gets, so the original texture isn't uploaded.
        [Test]
        public void ManualEncrypt_PointsSwapsToMaterialsWithAProtectedTextureAtTheirFallbackCopy()
        {
            const string name = "FallbackSwap";
            Fixture fixture = CreateFixture(name);
            Texture protectedTexture = fixture.Material.mainTexture;
            Material other = new Material(fixture.Material) { name = name + "Other" };
            other = AssetDatabase.LoadAssetAtPath<Material>(TestAssetScope.CreateAsset(other, name + "/other.mat"));
            AnimationClip otherClip = CreateMaterialClip(name, other, "other");
            Pipeline.GetFx(fixture.Avatar).layers[0].stateMachine.AddState("Other").motion = otherClip;
            AssetDatabase.SaveAssets();

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            AnimatorStateMachine stateMachine = Pipeline.GetFx(encryptedAvatar).layers[0].stateMachine;
            var clip = (AnimationClip)stateMachine.states.Single(s => s.state.name == "Other").state.motion;
            EditorCurveBinding binding = AnimationUtility.GetObjectReferenceCurveBindings(clip).Single();
            var swapped = (Material)AnimationUtility.GetObjectReferenceCurve(clip, binding).Single().value;
            Assert.That(clip, Is.Not.SameAs(otherClip));
            Assert.That(swapped, Is.Not.SameAs(other));
            Assert.That(swapped.mainTexture, Is.Not.Null.And.Not.SameAs(protectedTexture));
            Assert.That(other.mainTexture, Is.SameAs(protectedTexture));
            Assert.That(AnimatorManager.IsMaterialInClip(otherClip, other), Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Encrypt_GivesParticlesAndTrailsTheFallbacksOfASelectedMaterial(bool inPlace)
        {
            Fixture fixture = CreateFixture(inPlace ? "ParticlesInPlace" : "ParticlesCopy");
            Texture protectedTexture = fixture.Material.mainTexture;
            GameObject effects = new GameObject("Effects");
            effects.transform.SetParent(fixture.Avatar.transform, false);
            effects.AddComponent<ParticleSystem>();
            var particles = effects.GetComponent<ParticleSystemRenderer>();
            particles.sharedMaterial = fixture.Material;
            particles.trailMaterial = fixture.Material;
            GameObject trail = new GameObject("Trail");
            trail.transform.SetParent(fixture.Avatar.transform, false);
            trail.AddComponent<TrailRenderer>().sharedMaterial = fixture.Material;

            GameObject avatar = fixture.Protector.Encrypt(inPlace);
            if (!inPlace)
                sceneObjects.Add(avatar);

            List<Material> materials = avatar.GetComponentsInChildren<Renderer>(true)
                .Where(r => r is ParticleSystemRenderer || r is TrailRenderer)
                .SelectMany(r => r.sharedMaterials)
                .ToList();
            Assert.That(materials, Has.Count.EqualTo(3).And.None.Null);
            Assert.That(materials.SelectMany(m => m.GetTexturePropertyNames().Select(m.GetTexture)), Has.None.SameAs(protectedTexture));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SplitBlendShapes_ReconstructsEveryFrameAndAnimatedWeight(bool deferred)
        {
            string name = deferred ? "SplitDeferred" : "SplitManual";
            Fixture fixture = CreateFixture(name);
            SetSerializedField(fixture.Protector, "splitBlendShapes", true);
            var body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            var descriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
            var pass = deferred ? fixture.Protector.EncryptWithoutObfuscation() : null;

            // On upload both the replacement mesh and the controller arrive after Transforming.
            Mesh source = TestAssetScope.CreateBlendShapeQuadMesh();
            source.ClearBlendShapes();
            source.RecalculateTangents();
            var positions = new[] { Vector3.up, Vector3.down, Vector3.left, Vector3.right };
            var normals = new[] { Vector3.left, Vector3.up, Vector3.right, Vector3.down };
            var tangents = new[] { Vector3.down, Vector3.left, Vector3.up, Vector3.right };
            source.AddBlendShapeFrame("Smile", 40, positions, normals, tangents);
            source.AddBlendShapeFrame("Smile", 100, tangents, positions, normals);
            source.AddBlendShapeFrame("笑い", 100, normals, null, null);
            source.AddBlendShapeFrame("Tiny", 100, new[] { Vector3.zero, Vector3.up, Vector3.zero, Vector3.zero }, null, null);
            TestAssetScope.CreateAsset(source, name + "/patched.asset");
            body.sharedMesh = source;
            body.SetBlendShapeWeight(0, 37);
            body.SetBlendShapeWeight(1, 11);
            body.SetBlendShapeWeight(2, 19);

            var original = CreateBlendShapeClip(name);
            var binding = AnimationUtility.GetCurveBindings(original).Single();
            var curve = AnimationCurve.EaseInOut(0, 0, 1, 100);
            AnimationUtility.SetEditorCurve(original, binding, curve);
            var other = EditorCurveBinding.FloatCurve("Other", typeof(SkinnedMeshRenderer), "blendShape.Smile");
            AnimationUtility.SetEditorCurve(original, other, AnimationCurve.Constant(0, 1, 23));
            var controller = CreateBlendShapeController(name, original);
            descriptor.specialAnimationLayers = new[]
            {
                new VRCAvatarDescriptor.CustomAnimLayer { type = VRCAvatarDescriptor.AnimLayerType.Sitting, animatorController = controller }
            };
            GameObject output = fixture.Avatar;
            if (deferred)
                pass.Run(output);
            else
            {
                output = fixture.Protector.Encrypt(false);
                sceneObjects.Add(output);
                Assert.That(body.sharedMesh, Is.SameAs(source));
                Assert.That(GetFirstClip(controller), Is.SameAs(original));
            }

            var renderer = output.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Mesh mesh = renderer.sharedMesh;
            var updated = output.GetComponent<VRCAvatarDescriptor>().specialAnimationLayers[0].animatorController;
            AnimationClip copy = GetFirstClip((AnimatorController)updated);
            Assert.That(copy, Is.Not.SameAs(original));
            Assert.That(AnimationUtility.GetCurveBindings(original), Has.Length.EqualTo(2));
            Assert.That(AnimationUtility.GetEditorCurve(original, binding), Is.Not.Null);
            Assert.That(AnimationUtility.GetEditorCurve(copy, other).Evaluate(0.5f), Is.EqualTo(23));
            var bindings = AnimationUtility.GetCurveBindings(copy).Where(b => b.path == "Body").ToArray();
            Assert.That(bindings.Length, Is.InRange(2, 3));
            Assert.That(mesh.blendShapeCount, Is.EqualTo(bindings.Length + 2));
            Assert.That(mesh.GetBlendShapeIndex("Smile"), Is.EqualTo(-1));
            Assert.That(renderer.GetBlendShapeWeight(mesh.GetBlendShapeIndex("笑い")), Is.EqualTo(11));
            var parts = bindings.Select(b => mesh.GetBlendShapeIndex(b.propertyName.Substring("blendShape.".Length))).ToArray();
            Assert.That(parts, Is.Unique);
            Assert.That(parts, Has.None.EqualTo(-1));
            int tiny = Enumerable.Range(0, mesh.blendShapeCount).Single(i => !parts.Contains(i) && mesh.GetBlendShapeName(i) != "笑い");
            Assert.That(renderer.GetBlendShapeWeight(tiny), Is.EqualTo(19));

            var scales = parts.ToDictionary(i => i, i => renderer.GetBlendShapeWeight(i) / 37f);
            Assert.That(scales.Values, Is.Unique);
            Assert.That(scales.Values, Has.All.InRange(0.4f, 0.82f));
            for (int frame = 0; frame < 2; ++frame)
            {
                var sums = new[] { new Vector3[4], new Vector3[4], new Vector3[4] };
                foreach (int part in parts)
                {
                    Assert.That(mesh.GetBlendShapeFrameCount(part), Is.EqualTo(2));
                    Assert.That(mesh.GetBlendShapeFrameWeight(part, frame), Is.EqualTo(source.GetBlendShapeFrameWeight(0, frame) * scales[part]).Within(0.0001f));
                    var data = new[] { new Vector3[4], new Vector3[4], new Vector3[4] };
                    mesh.GetBlendShapeFrameVertices(part, frame, data[0], data[1], data[2]);
                    Assert.That(data[0].Count(v => v != Vector3.zero), Is.InRange(1, 3));
                    for (int channel = 0; channel < 3; ++channel)
                        for (int v = 0; v < 4; ++v)
                            sums[channel][v] += data[channel][v];
                }
                Assert.That(sums[0], Is.EqualTo(frame == 0 ? positions : tangents));
                Assert.That(sums[1], Is.EqualTo(frame == 0 ? normals : positions));
                Assert.That(sums[2], Is.EqualTo(frame == 0 ? tangents : normals));
            }

            var reference = new GameObject("Reference").AddComponent<SkinnedMeshRenderer>();
            sceneObjects.Add(reference.gameObject);
            reference.sharedMesh = source;
            reference.SetBlendShapeWeight(1, 11);
            reference.SetBlendShapeWeight(2, 19);
            var expected = new Mesh();
            var actual = new Mesh();
            sceneObjects.Add(expected);
            sceneObjects.Add(actual);
            foreach (float time in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
            {
                copy.SampleAnimation(output, time);
                foreach (int part in parts)
                    Assert.That(renderer.GetBlendShapeWeight(part), Is.EqualTo(curve.Evaluate(time) * scales[part]).Within(0.001f));
                reference.SetBlendShapeWeight(0, curve.Evaluate(time));
                reference.BakeMesh(expected);
                renderer.BakeMesh(actual);
                for (int i = 0; i < 4; ++i)
                    Assert.That(Vector3.Distance(actual.vertices[i], expected.vertices[i]), Is.LessThan(1e-5f));
            }
        }

        [Test]
        public void SplitBlendShapes_WeightedCurvesDifferAfterNormalizationAndCancelOnEveryChannel()
        {
            const string name = "SplitWeighted";
            var fixture = CreateFixture(name);
            var body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Mesh source = body.sharedMesh;
            source.ClearBlendShapes();
            source.RecalculateTangents();
            var delta = new[] { Vector3.up, Vector3.right, Vector3.forward, Vector3.left };
            source.AddBlendShapeFrame("Smile", 100f, delta, delta, delta);
            EditorUtility.SetDirty(source);
            body.SetBlendShapeWeight(0, 61f);

            var clip = CreateBlendShapeClip(name);
            var binding = AnimationUtility.GetCurveBindings(clip).Single();
            var original = new AnimationCurve(
                new Keyframe(0, 0, 0, 32, 0, 0.2f) { weightedMode = WeightedMode.Out },
                new Keyframe(1, 100, 17, float.PositiveInfinity, 0.6f, 0) { weightedMode = WeightedMode.In },
                new Keyframe(2, 40, float.PositiveInfinity, 0));
            AnimationUtility.SetEditorCurve(clip, binding, original);
            var state = Pipeline.GetFx(fixture.Avatar).layers[0].stateMachine.AddState("Expressions");
            state.motion = clip;
            AssetDatabase.SaveAssets();
            BuildSettings settings = fixture.Protector.CreateSettings();
            settings.SplitBlendShapes = true;
            new Pipeline(new BuildRequest(fixture.Avatar, false), settings).ObfuscateBlendShapes(false);

            Mesh mesh = body.sharedMesh;
            var copy = (AnimationClip)state.motion;
            Assert.That(mesh.blendShapeCount, Is.EqualTo(3));
            Assert.That(AnimationUtility.GetCurveBindings(copy), Has.Length.EqualTo(3));
            var curves = new AnimationCurve[3];
            var data = new Vector3[3][][];
            for (int i = 0; i < 3; ++i)
            {
                binding.propertyName = "blendShape." + mesh.GetBlendShapeName(i);
                curves[i] = AnimationUtility.GetEditorCurve(copy, binding);
                Assert.That(curves[i].keys[1].inWeight, Is.EqualTo(0.6f));
                Assert.That(curves[i].keys[1].weightedMode, Is.EqualTo(WeightedMode.In));
                data[i] = new[] { new Vector3[4], new Vector3[4], new Vector3[4] };
                mesh.GetBlendShapeFrameVertices(i, 0, data[i][0], data[i][1], data[i][2]);
                Assert.That(data[i][0].Count(v => v != Vector3.zero), Is.InRange(1, 3));
            }
            Assert.That(curves.Select(c => c.Evaluate(1)), Is.Unique);
            Assert.That(curves.Select(c => c.Evaluate(0.5f) / c.Evaluate(1)), Is.Unique);
            Assert.That(curves.Select(c => c.Evaluate(2) / c.Evaluate(1)), Is.Unique);
            Assert.That(Enumerable.Range(0, 3).Select(body.GetBlendShapeWeight), Is.Unique);
            foreach (float time in new[] { -1f, 0f, 0.2f, 0.5f, 0.85f, 1f, 1.5f, 2f })
            {
                if (time >= 0f)
                    copy.SampleAnimation(fixture.Avatar, time);
                float target = time < 0f ? 61f : original.Evaluate(time);
                for (int channel = 0; channel < 3; ++channel)
                {
                    for (int v = 0; v < 4; ++v)
                    {
                        Vector3 sum = Vector3.zero;
                        for (int i = 0; i < 3; ++i)
                            sum += data[i][channel][v] * (body.GetBlendShapeWeight(i) / 100f);
                        Assert.That(Vector3.Distance(sum, delta[v] * (target / 100f)), Is.LessThan(1e-5f), $"time {time}, channel {channel}, vertex {v}");
                    }
                }
            }
        }

        [Test]
        public void SplitBlendShapes_TwoMovingVerticesKeepTheirOwnDeltasAcrossClips()
        {
            const string name = "SplitPair";
            var fixture = CreateFixture(name);
            var body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Mesh source = body.sharedMesh;
            var delta = new[] { Vector3.zero, Vector3.up, Vector3.zero, Vector3.left };
            source.ClearBlendShapes();
            source.AddBlendShapeFrame("Smile", 100f, delta, null, null);
            EditorUtility.SetDirty(source);
            body.SetBlendShapeWeight(0, 40f);

            var machine = Pipeline.GetFx(fixture.Avatar).layers[0].stateMachine;
            var full = machine.AddState("Full");
            full.motion = CreateBlendShapeClip(name);
            var half = machine.AddState("Half");
            var halfClip = CreateBlendShapeClip(name, "half");
            var binding = AnimationUtility.GetCurveBindings(halfClip).Single();
            AnimationUtility.SetEditorCurve(halfClip, binding, AnimationCurve.Constant(0, 1, 50));
            half.motion = halfClip;
            AssetDatabase.SaveAssets();

            BuildSettings settings = fixture.Protector.CreateSettings();
            settings.SplitBlendShapes = true;
            new Pipeline(new BuildRequest(fixture.Avatar, false), settings).ObfuscateBlendShapes(false);

            Assert.That(body.sharedMesh.blendShapeCount, Is.EqualTo(2));
            var scales = Enumerable.Range(0, 2).Select(i => body.GetBlendShapeWeight(i) / 40f).ToArray();
            Assert.That(scales, Is.Unique);
            for (int i = 0; i < 2; ++i)
            {
                var part = new Vector3[4];
                body.sharedMesh.GetBlendShapeFrameVertices(i, 0, part, null, null);
                Assert.That(part.Count(v => v != Vector3.zero), Is.EqualTo(1));
            }
            var baked = new Mesh();
            sceneObjects.Add(baked);
            foreach (var (state, weight) in new[] { (full, 100f), (half, 50f) })
            {
                ((AnimationClip)state.motion).SampleAnimation(fixture.Avatar, 0.5f);
                for (int i = 0; i < 2; ++i)
                    Assert.That(body.GetBlendShapeWeight(i), Is.EqualTo(weight * scales[i]).Within(0.001f));
                body.BakeMesh(baked);
                for (int v = 0; v < 4; ++v)
                    Assert.That(Vector3.Distance(baked.vertices[v], source.vertices[v] + delta[v] * (weight / 100f)), Is.LessThan(1e-5f));
            }
        }

        [Test]
        public void SplitBlendShapes_CombinesIndependentExpressionsInASyncedLayer()
        {
            const string name = "SplitSynced";
            Fixture fixture = CreateFixture(name);
            var body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Mesh source = CreateShapesMesh(name + "/expressions.asset", 2);
            body.sharedMesh = source;
            var reference = new GameObject("Reference").AddComponent<SkinnedMeshRenderer>();
            reference.transform.SetParent(fixture.Avatar.transform, false);
            reference.sharedMesh = source;
            reference.transform.SetAsFirstSibling();

            var clip = new AnimationClip { name = "Expressions" };
            var first = AnimationCurve.Linear(0, 100, 1, 0);
            var second = AnimationCurve.EaseInOut(0, 0, 1, 100);
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(SkinnedMeshRenderer), "blendShape.Shape0"), first);
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("Body", typeof(SkinnedMeshRenderer), "blendShape.Shape1"), second);
            TestAssetScope.CreateAsset(clip, name + "/expressions.anim");
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            fx.AddLayer("Synced");
            var layers = fx.layers;
            var state = layers[0].stateMachine.states[0].state;
            layers[1].syncedLayerIndex = 0;
            layers[1].SetOverrideMotion(state, clip);
            fx.layers = layers;
            AssetDatabase.SaveAssets();

            BuildSettings settings = fixture.Protector.CreateSettings();
            settings.SplitBlendShapes = true;
            new Pipeline(new BuildRequest(fixture.Avatar, false), settings).ObfuscateBlendShapes(false);

            Assert.That(reference.sharedMesh, Is.SameAs(source));
            var copy = (AnimationClip)fx.layers[1].GetOverrideMotion(state);
            Assert.That(copy, Is.Not.SameAs(clip));
            Assert.That(body.sharedMesh.blendShapeCount, Is.InRange(4, 6));
            Assert.That(AnimationUtility.GetCurveBindings(copy).Length, Is.EqualTo(body.sharedMesh.blendShapeCount));
            var expected = new Mesh();
            var actual = new Mesh();
            sceneObjects.Add(expected);
            sceneObjects.Add(actual);
            foreach (float t in new[] { 0f, 0.2f, 0.6f, 1f })
            {
                reference.SetBlendShapeWeight(0, first.Evaluate(t));
                reference.SetBlendShapeWeight(1, second.Evaluate(t));
                copy.SampleAnimation(fixture.Avatar, t);
                reference.BakeMesh(expected);
                body.BakeMesh(actual);
                Assert.That(actual.vertexCount, Is.EqualTo(4));
                for (int i = 0; i < 4; ++i)
                    Assert.That(Vector3.Distance(actual.vertices[i], expected.vertices[i]), Is.LessThan(1e-5f));
            }
        }

        // The face is a separate mesh whose shapes share names with the body's. Obfuscating the body must leave the
        // face's eyelid indices and viseme names alone, and obfuscating the face must remap them to the same shapes.
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ObfuscateBlendShape_RemapsDescriptorShapesOnlyForTheirOwnMesh(bool obfuscateFace, bool split)
        {
            const int shapeCount = 16;
            string name = obfuscateFace ? "FaceObfuscated" : "FaceKept";
            Fixture fixture = CreateFixture(name);
            SkinnedMeshRenderer body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            body.sharedMesh = CreateShapesMesh(name + "/body.asset", shapeCount);

            GameObject faceObject = new GameObject("Face");
            faceObject.transform.SetParent(fixture.Avatar.transform, false);
            SkinnedMeshRenderer face = faceObject.AddComponent<SkinnedMeshRenderer>();
            face.sharedMesh = CreateShapesMesh(name + "/face.asset", shapeCount);
            Mesh originalFaceMesh = face.sharedMesh;

            SetSerializedField(fixture.Protector, "splitBlendShapes", split);
            int[] eyelids = { 2, 5, -1 };
            VRCAvatarDescriptor descriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
            descriptor.VisemeSkinnedMesh = face;
            descriptor.VisemeBlendShapes[0] = "Shape3";
            descriptor.VisemeBlendShapes[1] = "Shape7";
            descriptor.MouthOpenBlendShapeName = "Shape9";
            var eyeSettings = descriptor.customEyeLookSettings;
            eyeSettings.eyelidType = VRCAvatarDescriptor.EyelidType.Blendshapes;
            eyeSettings.eyelidsSkinnedMesh = face;
            eyeSettings.eyelidsBlendshapes = (int[])eyelids.Clone();
            descriptor.customEyeLookSettings = eyeSettings;

            // The face goes first, so the body's pass runs after the face's indices were already remapped.
            var renderers = obfuscateFace ? new List<SkinnedMeshRenderer> { face, body } : new List<SkinnedMeshRenderer> { body };
            SetSerializedField(fixture.Protector, "obfuscationRenderers", renderers);

            new Pipeline(new BuildRequest(fixture.Avatar, false), fixture.Protector.CreateSettings()).ObfuscateBlendShapes(false);

            Assert.That(body.sharedMesh.GetBlendShapeName(0), Does.Not.StartWith("Shape"));
            if (obfuscateFace)
                Assert.That(face.sharedMesh, Is.Not.SameAs(originalFaceMesh));
            else
                Assert.That(face.sharedMesh, Is.SameAs(originalFaceMesh));

            if (split)
                Assert.That(face.sharedMesh.blendShapeCount, Is.GreaterThan(shapeCount));
            int[] remapped = descriptor.customEyeLookSettings.eyelidsBlendshapes;
            Assert.That(remapped[2], Is.EqualTo(-1));
            for (int i = 0; i < 2; ++i)
            {
                Assert.That(remapped[i], Is.InRange(0, face.sharedMesh.blendShapeCount - 1));
                Assert.That(GetShapeId(face.sharedMesh, remapped[i]), Is.EqualTo(eyelids[i]), "eyelid " + i);
            }

            Assert.That(GetShapeId(face.sharedMesh, face.sharedMesh.GetBlendShapeIndex(descriptor.VisemeBlendShapes[0])), Is.EqualTo(3));
            Assert.That(GetShapeId(face.sharedMesh, face.sharedMesh.GetBlendShapeIndex(descriptor.VisemeBlendShapes[1])), Is.EqualTo(7));
            Assert.That(GetShapeId(face.sharedMesh, face.sharedMesh.GetBlendShapeIndex(descriptor.MouthOpenBlendShapeName)), Is.EqualTo(9));
        }

#if SHELL_VRC_FACE_TRACKING
        // SDK 3.10.6 face tracking names a shape once for all face tracking meshes. Obfuscating them must give a shape the
        // same new name on each of them and rename it in the descriptor, while the body (not a face tracking mesh) gets its own names.
        // With obfuscateExtra false, only one of the two face tracking meshes is obfuscated, which must be reported.
        [TestCase(true, false)]
        [TestCase(false, false)]
        [TestCase(true, true)]
        public void ObfuscateBlendShape_RenamesFaceTrackingShapesOnAllFaceTrackingMeshes(bool obfuscateExtra, bool split)
        {
            const int shapeCount = 16;
            string name = obfuscateExtra ? "FaceTrackingAll" : "FaceTrackingPartial";
            Fixture fixture = CreateFixture(name);
            SkinnedMeshRenderer body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            body.sharedMesh = CreateShapesMesh(name + "/body.asset", shapeCount);
            SkinnedMeshRenderer face = AddShapesRenderer(fixture.Avatar, "Face", name + "/face.asset", shapeCount);
            SkinnedMeshRenderer extra = AddShapesRenderer(fixture.Avatar, "Teeth", name + "/teeth.asset", shapeCount);
            Mesh originalExtraMesh = extra.sharedMesh;

            VRCAvatarDescriptor descriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
            SetSerializedField(fixture.Protector, "splitBlendShapes", split);
            descriptor.enableFaceTracking = true;
            descriptor.faceTrackingMeshes = new List<SkinnedMeshRenderer> { face, extra };
            var set = new VRCAvatarDescriptor.FaceTrackingBlendshapesSet
            {
                setName = "unnamed1",
                setWeight = 1f,
                faceTrackingBlendshapeNames = new string[(int)VRCAvatarDescriptor.FaceTrackingKey.Max],
                visemeBlendshapeNames = new string[(int)VRC_AvatarDescriptor.Viseme.Count],
            };
            set.faceTrackingBlendshapeNames[0] = "Shape3";
            set.faceTrackingBlendshapeNames[1] = "NotAShape";
            set.visemeBlendshapeNames[0] = "Shape5";
            descriptor.faceTrackingBlendshapesSetList = new List<VRCAvatarDescriptor.FaceTrackingBlendshapesSet> { set };
            var behavior = new VRCAvatarDescriptor.FaceTrackingParameterBehavior
            {
                targetMode = VRCAvatarDescriptor.ParameterBehaviorTargetMode.ApplyToBlendshape,
                targetBlendshapeName = "Shape7",
            };
            descriptor.faceTrackingParameterBehaviors = new List<VRCAvatarDescriptor.FaceTrackingParameterBehavior> { behavior };

            var renderers = obfuscateExtra
                ? new List<SkinnedMeshRenderer> { face, body, extra }
                : new List<SkinnedMeshRenderer> { face, body };
            SetSerializedField(fixture.Protector, "obfuscationRenderers", renderers);
            if (!obfuscateExtra)
                LogAssert.Expect(LogType.Warning, new Regex(@"Face tracking names blendshapes .*Shape3, Shape5, Shape7"));

            new Pipeline(new BuildRequest(fixture.Avatar, false), fixture.Protector.CreateSettings()).ObfuscateBlendShapes(false);

            string shape3 = set.faceTrackingBlendshapeNames[0];
            string shape5 = set.visemeBlendshapeNames[0];
            string shape7 = behavior.targetBlendshapeName;
            Assert.That(shape3, Is.Not.EqualTo("Shape3"));
            Assert.That(shape5, Is.Not.EqualTo("Shape5"));
            Assert.That(shape7, Is.Not.EqualTo("Shape7"));
            Assert.That(set.faceTrackingBlendshapeNames[1], Is.EqualTo("NotAShape"));
            Assert.That(set.faceTrackingBlendshapeNames[2], Is.Null.Or.Empty);

            var faceMeshes = obfuscateExtra ? new[] { face.sharedMesh, extra.sharedMesh } : new[] { face.sharedMesh };
            foreach (Mesh mesh in faceMeshes)
            {
                Assert.That(GetShapeId(mesh, mesh.GetBlendShapeIndex(shape3)), Is.EqualTo(3), mesh.name);
                Assert.That(GetShapeId(mesh, mesh.GetBlendShapeIndex(shape5)), Is.EqualTo(5), mesh.name);
                Assert.That(GetShapeId(mesh, mesh.GetBlendShapeIndex(shape7)), Is.EqualTo(7), mesh.name);
            }
            if (!obfuscateExtra)
                Assert.That(extra.sharedMesh, Is.SameAs(originalExtraMesh));

            // The body isn't a face tracking mesh, so it doesn't share the face's names.
            Assert.That(body.sharedMesh.GetBlendShapeIndex("Shape3"), Is.EqualTo(-1));
            Assert.That(body.sharedMesh.GetBlendShapeIndex(shape3), Is.EqualTo(-1));
        }

        private static SkinnedMeshRenderer AddShapesRenderer(GameObject avatar, string name, string meshPath, int shapeCount)
        {
            GameObject obj = new GameObject(name);
            obj.transform.SetParent(avatar.transform, false);
            SkinnedMeshRenderer renderer = obj.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = CreateShapesMesh(meshPath, shapeCount);
            return renderer;
        }
#endif

        [Test]
        public void DefaultAssetDir_UsesGeneratedRootAndFolderGuids()
        {
            if (AssetDatabase.IsValidFolder(TestAssetScope.DefaultGeneratedRoot))
                Assert.Ignore("The default output folder already contains project assets.");
            try
            {
                Fixture fixture = CreateFixture("Default", null);

                GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
                sceneObjects.Add(encryptedAvatar);

                string avatarName = encryptedAvatar.name.Replace("_encrypted", "");
                AssertGeneratedPaths(encryptedAvatar, fixture.Material, TestAssetScope.DefaultGeneratedRoot);
                AssertOutputFoldersHaveGuids(TestAssetScope.DefaultGeneratedRoot, avatarName);
            }
            finally
            {
                TestAssetScope.DeleteDefaultGeneratedRoot();
            }
        }

        [Test]
        public void Encrypt_DeletesOutputsFromOlderFormatVersion()
        {
            Fixture fixture = CreateFixture("OutdatedFormat");
            // A history saved before the format version existed deserializes as version 0.
            TestAssetScope.CreateAsset(ScriptableObject.CreateInstance<EncryptedHistory>(), "EncryptedHistory.asset");
            string staleFolder = TestAssetScope.GeneratedRoot + "/12345";
            TestAssetScope.EnsureFolder(staleFolder);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Assert.That(AssetDatabase.IsValidFolder(staleFolder), Is.False);
            EncryptedHistory history = AssetDatabase.LoadAssetAtPath<EncryptedHistory>(TestAssetScope.GeneratedRoot + "/EncryptedHistory.asset");
            Assert.That(history, Is.Not.Null);
            Assert.That(history.IsOutdatedFormat, Is.False);
            AssertEncryptedRenderer(encryptedAvatar, fixture.Material);
        }

        [Test]
        public void Encrypt_KeepsOutputsFromCurrentFormatVersion()
        {
            Fixture fixture = CreateFixture("CurrentFormat");
            TestAssetScope.CreateAsset(EncryptedHistory.CreateCurrent(), "EncryptedHistory.asset");
            string previousFolder = TestAssetScope.GeneratedRoot + "/12345";
            TestAssetScope.EnsureFolder(previousFolder);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Assert.That(AssetDatabase.IsValidFolder(previousFolder), Is.True);
        }

        [Test]
        public void AddKeyLayer_DoesNotDuplicateShellProtectorParametersOrLayers()
        {
            string controllerDir = TestAssetScope.GeneratedRoot + "/Repeat";
            TestAssetScope.EnsureFolder(controllerDir);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(controllerDir + "/fx.controller");
            string animationDir = "Assets/ShellProtector/Runtime/Animations";

            UserKey key = TestKeys.UserKey;
            AnimatorManager.AddKeyLayer(controller, animationDir, 4, 1, 3.0f, key);
            AnimatorManager.AddKeyLayer(controller, animationDir, 4, 1, 3.0f, key);

            Assert.That(controller.layers.Count(l => l.name == AnimatorManager.GetKeyLayerName(key)), Is.EqualTo(1));
            Assert.That(controller.layers.Any(l => l.name.Contains("ShellProtector")), Is.False);
            Assert.That(controller.parameters.Count(p => p.name == AnimatorManager.GetKeyWeightName(key)), Is.EqualTo(1));
            Assert.That(controller.parameters.Any(p => p.name == "key_weight"), Is.False);
            Assert.That(controller.parameters.Count(p => p.name == ParameterManager.GetKeyName(0, key)), Is.EqualTo(1));
            Assert.That(controller.parameters.Count(p => p.name == ParameterManager.GetSyncLockName(1, key)), Is.EqualTo(1));
            Assert.That(controller.parameters.Count(p => p.name == ParameterManager.GetSyncSwitchName(0, 1, key)), Is.EqualTo(1));
            Assert.That(controller.parameters.Count(p => p.name == AnimatorManager.GetDecoyParamName(0, key)), Is.EqualTo(1));
        }

        [Test]
        public void AddKeyLayer_RebuildsKeyLayersLeftByAnotherSalt()
        {
            string controllerDir = TestAssetScope.GeneratedRoot + "/Leftover";
            TestAssetScope.EnsureFolder(controllerDir);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(controllerDir + "/fx.controller");
            string animationDir = "Assets/ShellProtector/Runtime/Animations";

            UserKey otherKey = UserKey.Derive(TestKeys.Password, "ffeeddccbbaa99887766554433221100", 12);
            UserKey key = TestKeys.UserKey;
            AnimatorManager.AddKeyLayer(controller, animationDir, 4, 2, 3.0f, otherKey);
            AnimatorManager.AddKeyLayer(controller, animationDir, 4, 2, 3.0f, key);

            foreach (string name in new[] { AnimatorManager.GetKeyLayerName(key), AnimatorManager.GetMuxLayerName(key), AnimatorManager.GetDemuxLayerName(key) })
                Assert.That(controller.layers.Count(l => l.name == name), Is.EqualTo(1), name);
            foreach (string oldName in new[] { AnimatorManager.GetKeyLayerName(otherKey), AnimatorManager.GetMuxLayerName(otherKey), AnimatorManager.GetDemuxLayerName(otherKey) })
                Assert.That(controller.layers.Any(l => l.name == oldName), Is.False, oldName);

            AnimatorStateMachine demux = controller.layers.Single(l => l.name == AnimatorManager.GetDemuxLayerName(key)).stateMachine;
            var demuxCopies = demux.states.SelectMany(s => s.state.behaviours.OfType<VRCAvatarParameterDriver>())
                .SelectMany(d => d.parameters).Where(p => p.type == VRC_AvatarParameterDriver.ChangeType.Copy).ToArray();
            Assert.That(demuxCopies.Select(p => p.name), Is.EquivalentTo(Enumerable.Range(0, 4).Select(i => ParameterManager.GetKeyName(i, key))));
            Assert.That(controller.parameters.Select(p => p.name), Does.Contain(ParameterManager.GetKeyName(0, key)));
        }

        [TestCase(8, 2)]
        [TestCase(4, 4)]
        public void AddKeyLayer_MuxSyncsSavedKeysAndKeepsCycling(int keyLength, int syncSize)
        {
            string controllerDir = TestAssetScope.GeneratedRoot + "/Mux";
            TestAssetScope.EnsureFolder(controllerDir);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(controllerDir + "/fx.controller");
            UserKey key = TestKeys.UserKey;

            AnimatorManager.AddKeyLayer(controller, "Assets/ShellProtector/Runtime/Animations", keyLength, syncSize, 3.0f, key);

            AnimatorStateMachine mux = controller.layers.Single(l => l.name == AnimatorManager.GetMuxLayerName(key)).stateMachine;
            AnimatorState State(string name) => mux.states.Single(s => s.state.name == name).state;
            int steps = keyLength / syncSize;
            int[] stepOrder = AnimatorManager.GetStepOrder(steps, syncSize, key);

            for (int step = 0; step < steps; ++step)
            {
                int chunk = stepOrder[step];
                // The saved keys go into the synced keys, which the demux layer copies into the keys.
                var copies = State(key.ObfuscateParameter("mux_s_" + step)).behaviours.OfType<VRCAvatarParameterDriver>()
                    .SelectMany(d => d.parameters).Where(p => p.type == VRC_AvatarParameterDriver.ChangeType.Copy).ToArray();
                Assert.That(copies.Select(p => p.source),
                    Is.EqualTo(Enumerable.Range(0, syncSize).Select(i => ParameterManager.GetSavedKeyName(chunk * syncSize + i, key))));
                Assert.That(copies.Select(p => p.name),
                    Is.EqualTo(Enumerable.Range(0, syncSize).Select(i => ParameterManager.GetSyncedKeyName(i, syncSize, key))));

                // The lock stays on while remote players' synced floats settle, and then stays off long enough to be synced.
                Assert.That(State(key.ObfuscateParameter("mux_l_" + step)).transitions.Single().duration, Is.GreaterThan(0f));
                Assert.That(State(key.ObfuscateParameter("mux_s_" + step)).transitions.Single().duration, Is.GreaterThan(0f));
            }

            Assert.That(State(key.ObfuscateParameter("mux_u_" + (steps - 1))).transitions.Single().isExit, Is.True);

            AnimatorStateMachine demux = controller.layers.Single(l => l.name == AnimatorManager.GetDemuxLayerName(key)).stateMachine;
            var demuxCopies = demux.states.SelectMany(s => s.state.behaviours.OfType<VRCAvatarParameterDriver>())
                .SelectMany(d => d.parameters).Where(p => p.type == VRC_AvatarParameterDriver.ChangeType.Copy).ToArray();
            Assert.That(demuxCopies.Select(p => p.name), Is.EquivalentTo(Enumerable.Range(0, keyLength).Select(i => ParameterManager.GetKeyName(i, key))));
            Assert.That(controller.parameters.Select(p => p.name), Does.Contain(ParameterManager.GetSyncLockName(syncSize, key)));
            Assert.That(controller.parameters.Select(p => p.name), Does.Not.Contain(ParameterManager.GetSyncLockName(1, key)));
        }

        [TestCase(8, 2)]
        [TestCase(16, 4)]
        public void AddKeyLayer_WithBroadcastControl_AddsPrivacyLockBurstClearAndLocalCopy(int keyLength, int syncSize)
        {
            string controllerDir = TestAssetScope.GeneratedRoot + "/BroadcastControl";
            TestAssetScope.EnsureFolder(controllerDir);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(controllerDir + "/fx.controller");
            UserKey key = TestKeys.UserKey;

            AnimatorManager.AddKeyLayer(controller, "Assets/ShellProtector/Runtime/Animations", keyLength, syncSize, 3.0f, key, enableBroadcastControl: true);

            string broadcastName = ParameterManager.GetBroadcastKeyName(key);
            string burstName = ParameterManager.GetBurstKeyName(key);
            Assert.That(controller.parameters.Select(p => p.name), Does.Contain(broadcastName));
            Assert.That(controller.parameters.Select(p => p.name), Does.Contain(burstName));

            AnimatorStateMachine mux = controller.layers.Single(l => l.name == AnimatorManager.GetMuxLayerName(key)).stateMachine;
            AnimatorState MuxState(string logicalName) => mux.states.Single(s => s.state.name == key.ObfuscateParameter(logicalName)).state;

            AnimatorState idle = MuxState("mux_idle");
            var idleSets = idle.behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(d => d.parameters).ToArray();
            Assert.That(idleSets.Single(p => p.name == ParameterManager.GetSyncLockName(syncSize, key)).value, Is.EqualTo(1f));
            Assert.That(idleSets.Where(p => p.name == ParameterManager.GetSyncedKeyName(0, syncSize, key)).Single().value, Is.EqualTo(0f));

            Assert.That(idle.transitions.Length, Is.EqualTo(2));
            Assert.That(idle.transitions.Any(t => t.conditions.Any(c => c.parameter == broadcastName && c.mode == AnimatorConditionMode.If)), Is.True);
            Assert.That(idle.transitions.Any(t => t.conditions.Any(c => c.parameter == burstName && c.mode == AnimatorConditionMode.If)), Is.True);

            var lock0Sets = MuxState("mux_l_0").behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(d => d.parameters).ToArray();
            Assert.That(lock0Sets.Single(p => p.name == burstName).value, Is.EqualTo(0f));

            AnimatorState clearLock = MuxState("mux_cl");
            AnimatorState clearValues = MuxState("mux_cv");
            Assert.That(clearLock.behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(d => d.parameters)
                .Single(p => p.name == ParameterManager.GetSyncLockName(syncSize, key)).value, Is.EqualTo(1f));
            Assert.That(clearValues.behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(d => d.parameters)
                .Count(p => p.type == VRC_AvatarParameterDriver.ChangeType.Set && p.value == 0f),
                Is.EqualTo(syncSize + ShellProtector.GetRequiredSwitchCount(keyLength, syncSize)));
            Assert.That(clearValues.transitions.Single().isExit, Is.True);

            AnimatorStateMachine demux = controller.layers.Single(l => l.name == AnimatorManager.GetDemuxLayerName(key)).stateMachine;
            AnimatorState localCopy = demux.states.Single(s => s.state.name == key.ObfuscateParameter("demux_lc")).state;
            var localCopies = localCopy.behaviours.OfType<VRCAvatarParameterDriver>().SelectMany(d => d.parameters)
                .Where(p => p.type == VRC_AvatarParameterDriver.ChangeType.Copy).ToArray();
            Assert.That(localCopies.Select(p => p.source), Is.EqualTo(Enumerable.Range(0, keyLength).Select(i => ParameterManager.GetSavedKeyName(i, key))));
            Assert.That(localCopies.Select(p => p.name), Is.EqualTo(Enumerable.Range(0, keyLength).Select(i => ParameterManager.GetKeyName(i, key))));

            foreach (AnimatorStateTransition t in demux.anyStateTransitions)
                Assert.That(t.conditions.Any(c => c.parameter == ParameterManager.GetIsLocalName() && c.mode == AnimatorConditionMode.IfNot), Is.True);
        }

        [Test]
        public void ManualEncrypt_WithBroadcastControl_InstallsMenuAndAddsLocalParameters()
        {
            Fixture fixture = CreateFixture("BroadcastMenu");
            SetSerializedField(fixture.Protector, "syncSize", 2);
            SetSerializedField(fixture.Protector, "enableBroadcastControl", true);
            UserKey key = fixture.Protector.GetUserKey();

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            ScriptableObject parameters = VrcExpressionParametersTestUtil.GetDescriptorParameters(encryptedAvatar.GetComponent<VRCAvatarDescriptor>());
            VrcExpressionParametersTestUtil.ParameterSnapshot[] snapshot = VrcExpressionParametersTestUtil.Read(parameters).ToArray();
            var broadcast = snapshot.Single(p => p.Name == ParameterManager.GetBroadcastKeyName(key));
            var burst = snapshot.Single(p => p.Name == ParameterManager.GetBurstKeyName(key));
            Assert.That(broadcast.NetworkSynced, Is.False);
            Assert.That(broadcast.Saved, Is.True);
            Assert.That(broadcast.DefaultValue, Is.EqualTo(1f));
            Assert.That(burst.NetworkSynced, Is.False);
            Assert.That(burst.Saved, Is.False);
            Assert.That(burst.DefaultValue, Is.EqualTo(0f));

            Transform menuObj = encryptedAvatar.transform.Find(KeyBroadcastMenu.InstallerObjectName);
            VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu rootMenu = null;
            if (menuObj != null)
            {
                Component installer = menuObj.GetComponent("ModularAvatarMenuInstaller");
                Assert.That(installer, Is.Not.Null);
                rootMenu = new SerializedObject(installer).FindProperty("menuToAppend").objectReferenceValue
                    as VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu;
                Assert.That(menuObj.GetComponent("ModularAvatarParameters"), Is.Not.Null,
                    "ModularAvatarParameters must be attached so MA FixupExpressionsMenuPass preserves menu parameters.");
            }
            else
            {
                rootMenu = encryptedAvatar.GetComponent<VRCAvatarDescriptor>().expressionsMenu;
            }

            Assert.That(rootMenu, Is.Not.Null);
            var subMenuControl = rootMenu.controls.Single(c => c.name == KeyBroadcastMenu.RootControlName);
            Assert.That(subMenuControl.subMenu, Is.Not.Null);
            Assert.That(subMenuControl.subMenu.controls.Select(c => c.parameter.name),
                Is.EqualTo(new[] { ParameterManager.GetBroadcastKeyName(key), ParameterManager.GetBurstKeyName(key) }));
        }

        [Test]
        public void ManualEncrypt_WithBroadcastMenuTarget_SetsInstallerTargetMenu()
        {
            Fixture fixture = CreateFixture("BroadcastMenuTarget");
            SetSerializedField(fixture.Protector, "syncSize", 2);
            SetSerializedField(fixture.Protector, "enableBroadcastControl", true);
            VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu tools = CreateMenuTree("BroadcastMenuTarget", fixture.Avatar);
            fixture.Protector.BroadcastMenuTarget = tools;

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Transform menuObj = encryptedAvatar.transform.Find(KeyBroadcastMenu.InstallerObjectName);
            Assert.That(menuObj, Is.Not.Null);
            Component installer = menuObj.GetComponent("ModularAvatarMenuInstaller");
            Assert.That(installer, Is.Not.Null);
            Assert.That(new SerializedObject(installer).FindProperty("installTargetMenu").objectReferenceValue, Is.SameAs(tools));
        }

        [Test]
        public void NdmfBuild_WithBroadcastMenuTarget_InstallsIntoChosenSubmenu()
        {
            Fixture fixture = CreateFixture("NdmfBroadcastMenuTarget");
            SetSerializedField(fixture.Protector, "syncSize", 2);
            SetSerializedField(fixture.Protector, "enableBroadcastControl", true);
            VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu tools = CreateMenuTree("NdmfBroadcastMenuTarget", fixture.Avatar);
            fixture.Protector.BroadcastMenuTarget = tools;

            var unrelated = ScriptableObject.CreateInstance<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu>();
            sceneObjects.Add(unrelated);
            Assert.That(KeyBroadcastMenu.IsMenuInAvatar(fixture.Avatar, tools), Is.True);
            Assert.That(KeyBroadcastMenu.IsMenuInAvatar(fixture.Avatar, unrelated), Is.False);

            nadena.dev.ndmf.AvatarProcessor.ProcessAvatar(fixture.Avatar);
            try
            {
                var rootMenu = fixture.Avatar.GetComponent<VRCAvatarDescriptor>().expressionsMenu;
                Assert.That(rootMenu.controls.Any(c => c.name == KeyBroadcastMenu.RootControlName), Is.False,
                    "The ShellProtector menu must not be installed into the root menu when a target is chosen.");
                var toolsControl = rootMenu.controls.Single(c => c.name == "Tools");
                Assert.That(toolsControl.subMenu, Is.Not.Null);
                var subMenuControl = toolsControl.subMenu.controls.SingleOrDefault(c => c.name == KeyBroadcastMenu.RootControlName);
                Assert.That(subMenuControl, Is.Not.Null, "The ShellProtector menu must be installed into the chosen submenu.");
                Assert.That(subMenuControl.subMenu.controls.Select(c => c.parameter.name),
                    Is.EqualTo(new[] { ParameterManager.GetBroadcastKeyName(fixture.Protector.GetUserKey()), ParameterManager.GetBurstKeyName(fixture.Protector.GetUserKey()) }));
            }
            finally
            {
                nadena.dev.ndmf.AvatarProcessor.CleanTemporaryAssets();
            }
        }

        // Root menu with a "Tools" submenu, set as the avatar's Expressions Menu. Returns the submenu.
        static VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu CreateMenuTree(string folder, GameObject avatar)
        {
            var tools = ScriptableObject.CreateInstance<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu>();
            tools.name = folder + "Tools";
            tools.controls = new List<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu.Control>();
            tools = AssetDatabase.LoadAssetAtPath<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu>(TestAssetScope.CreateAsset(tools, folder + "/tools_menu.asset"));

            var root = ScriptableObject.CreateInstance<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu>();
            root.name = folder + "Root";
            root.controls = new List<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu.Control>
            {
                new VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu.Control
                {
                    name = "Tools",
                    type = VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu.Control.ControlType.SubMenu,
                    subMenu = tools
                }
            };
            root = AssetDatabase.LoadAssetAtPath<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu>(TestAssetScope.CreateAsset(root, folder + "/root_menu.asset"));
            avatar.GetComponent<VRCAvatarDescriptor>().expressionsMenu = root;
            return tools;
        }

        [Test]
        public void NdmfBuild_WithBroadcastControl_PreservesMenuParameterNames()
        {
            Fixture fixture = CreateFixture("NdmfBroadcastMenu");
            SetSerializedField(fixture.Protector, "syncSize", 2);
            SetSerializedField(fixture.Protector, "enableBroadcastControl", true);
            UserKey key = fixture.Protector.GetUserKey();

            nadena.dev.ndmf.AvatarProcessor.ProcessAvatar(fixture.Avatar);
            try
            {
                var descriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
                Assert.That(descriptor.expressionsMenu, Is.Not.Null);
                var subMenuControl = descriptor.expressionsMenu.controls.FirstOrDefault(c => c.name == KeyBroadcastMenu.RootControlName);
                Assert.That(subMenuControl, Is.Not.Null, "ShellProtector submenu should be installed by MA.");
                Assert.That(subMenuControl.subMenu, Is.Not.Null);
                Assert.That(subMenuControl.subMenu.controls.Select(c => c.parameter.name),
                    Is.EqualTo(new[] { ParameterManager.GetBroadcastKeyName(key), ParameterManager.GetBurstKeyName(key) }),
                    "MA FixupExpressionsMenuPass must not wipe broadcast/burst parameter names.");

                VrcExpressionParametersTestUtil.ParameterSnapshot[] snapshot = VrcExpressionParametersTestUtil.Read(descriptor.expressionParameters).ToArray();
                Assert.That(snapshot.Count(p => p.Name == ParameterManager.GetBroadcastKeyName(key)), Is.EqualTo(1));
                Assert.That(snapshot.Count(p => p.Name == ParameterManager.GetBurstKeyName(key)), Is.EqualTo(1));
                Assert.That(snapshot.Single(p => p.Name == ParameterManager.GetBroadcastKeyName(key)).NetworkSynced, Is.False);
                Assert.That(snapshot.Single(p => p.Name == ParameterManager.GetBurstKeyName(key)).NetworkSynced, Is.False);
                Assert.That(snapshot.Single(p => p.Name == ParameterManager.GetBroadcastKeyName(key)).Saved, Is.True,
                    "Key Broadcast must keep the wearer's choice across avatar loads.");
                Assert.That(snapshot.Single(p => p.Name == ParameterManager.GetBurstKeyName(key)).Saved, Is.False);

                AnimatorController fx = descriptor.baseAnimationLayers[4].animatorController as AnimatorController;
                Assert.That(fx, Is.Not.Null);
                AnimatorControllerLayer muxLayer = fx.layers.Single(l => l.name == AnimatorManager.GetMuxLayerName(key));
                foreach (var state in muxLayer.stateMachine.states)
                {
                    foreach (var driver in state.state.behaviours.OfType<VRCAvatarParameterDriver>())
                        Assert.That(driver.localOnly, Is.True, "Mux driver in " + state.state.name + " must be localOnly so remote players do not clobber synced keys.");
                }
            }
            finally
            {
                nadena.dev.ndmf.AvatarProcessor.CleanTemporaryAssets();
            }
        }

        [Test]
        public void DeferredPass_BindsUv7SecretOnAnimationMaterialSwapTargetMesh()
        {
            Fixture fixture = CreateFixture("DeferredSwapTarget");
            SetSerializedField(fixture.Protector, "reorderVertices", true);
            var extraGo = new GameObject("SwapOnly");
            extraGo.transform.SetParent(fixture.Avatar.transform, false);
            var extraRenderer = extraGo.AddComponent<SkinnedMeshRenderer>();
            Mesh extraMesh = TestAssetScope.CreateBlendShapeQuadMesh();
            string extraMeshPath = TestAssetScope.CreateAsset(extraMesh, "DeferredSwapTarget/swap_mesh.asset");
            extraRenderer.sharedMesh = AssetDatabase.LoadAssetAtPath<Mesh>(extraMeshPath);
            Material plainMat = new Material(Shader.Find("Standard"));
            sceneObjects.Add(plainMat);
            extraRenderer.sharedMaterial = plainMat;

            var swapClip = new AnimationClip { name = "SwapToEncrypted" };
            AnimationUtility.SetObjectReferenceCurve(
                swapClip,
                EditorCurveBinding.PPtrCurve("SwapOnly", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]"),
                new[] { new ObjectReferenceKeyframe { time = 0f, value = fixture.Material } });
            string swapClipPath = TestAssetScope.CreateAsset(swapClip, "DeferredSwapTarget/swap_clip.anim");
            swapClip = AssetDatabase.LoadAssetAtPath<AnimationClip>(swapClipPath);
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            fx.AddLayer("SwapLayer");
            fx.layers[fx.layers.Length - 1].stateMachine.AddState("Swap").motion = swapClip;

            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            Assert.That(deferred, Is.Not.Null);
            deferred.Run(fixture.Avatar);

            Assert.That(MeshSecretBinder.ReadFromMesh(extraRenderer.sharedMesh), Is.Not.EqualTo(0u),
                "A mesh that only receives an encrypted material via animation swap must still receive the UV7 secret.");
            Assert.That(extraRenderer.sharedMesh.triangles, Is.Not.EqualTo(extraMesh.triangles));
        }

        [Test]
        public void DeferredPass_BindsUv7SecretEvenWhenOptimizerClonedMaterialAndMesh()
        {
            Fixture fixture = CreateFixture("DeferredClonedMat");
            DeferredPass deferred = fixture.Protector.EncryptWithoutObfuscation();
            Assert.That(deferred, Is.Not.Null);

            // Simulate an optimizer (e.g. AAO) cloning both the mesh and the encrypted material between Transforming and PlatformFinish.
            SkinnedMeshRenderer body = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Material clonedMat = Object.Instantiate(body.sharedMaterial);
            sceneObjects.Add(clonedMat);
            Mesh clonedMesh = Object.Instantiate(body.sharedMesh);
            sceneObjects.Add(clonedMesh);
            body.sharedMaterial = clonedMat;
            body.sharedMesh = clonedMesh;

            deferred.Run(fixture.Avatar);

            Assert.That(MeshSecretBinder.ReadFromMesh(body.sharedMesh), Is.Not.EqualTo(0u),
                "UV7 secret must still be bound when an optimizer cloned the encrypted material.");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ManualEncrypt_WithVertexEncryption_EncryptsTheMeshAndTheKeyRestoresIt(bool split)
        {
            Fixture fixture = CreateFixture("VertexManual");
            SetSerializedField(fixture.Protector, "reorderVertices", true);
            SetSerializedField(fixture.Protector, "splitBlendShapes", split);
            SetSerializedField(fixture.Protector, "encryptVertices", true);
            // Vertex encryption turns the mesh secret on by itself.
            SetSerializedField(fixture.Protector, "bindMeshSecret", false);
            var sourceRenderer = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            sourceRenderer.SetBlendShapeWeight(0, 100f);
            Mesh source = sourceRenderer.sharedMesh;
            Vector3[] original = source.vertices;
            Vector3[] originalDeltas = new Vector3[source.vertexCount];
            source.GetBlendShapeFrameVertices(0, 0, originalDeltas, null, null);
            byte[] keyBytes = fixture.Protector.GetUserKey().GetKeyBytes();

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            SkinnedMeshRenderer body = encryptedAvatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Assert.That(VertexEncryption.Decrypts(body.sharedMaterial), Is.True, "The encrypted material should decrypt vertices.");
            Mesh mesh = body.sharedMesh;
            Assert.That(mesh, Is.Not.SameAs(source));
            Assert.That(source.vertices, Is.EqualTo(original), "The source mesh must stay untouched.");

            var data = new List<Vector2>();
            mesh.GetUVs(VertexEncryption.UvChannel, data);
            Assert.That(data.Count, Is.EqualTo(mesh.vertexCount));
            Vector3[] vertices = mesh.vertices;
            Vector3[] normals = mesh.normals;
            Vector3[] deltas = new Vector3[mesh.vertexCount];
            Vector3[] deltaNormals = new Vector3[mesh.vertexCount];
            Assert.That(mesh.blendShapeCount, Is.InRange(split ? 2 : 1, split ? 3 : 1));
            var part = new Vector3[mesh.vertexCount];
            var partNormals = new Vector3[mesh.vertexCount];
            for (int shape = 0; shape < mesh.blendShapeCount; ++shape)
            {
                mesh.GetBlendShapeFrameVertices(shape, 0, part, partNormals, null);
                for (int i = 0; i < mesh.vertexCount; ++i)
                {
                    float scale = body.GetBlendShapeWeight(shape) / 100f;
                    deltas[i] += part[i] * scale;
                    deltaNormals[i] += partNormals[i] * scale;
                }
            }
            Assert.That(Enumerable.Range(0, original.Length).Any(i => (vertices[i] - original[i]).magnitude > 1e-5f), Is.True, "Some vertex should move.");

            uint meshSecret = MeshSecretBinder.ReadFromMesh(mesh);
            Assert.That(meshSecret, Is.Not.EqualTo(0u), "Vertex encryption needs a per-build mesh secret.");
            uint[] key = VertexEncryption.MakeKey(keyBytes, meshSecret);
            var originalIndices = source.triangles;
            var reorderedIndices = mesh.triangles;
            Assert.That(reorderedIndices, Is.Not.EqualTo(originalIndices));
            foreach (float weight in new[] { 0f, 1f })
            {
                for (int corner = 0; corner < originalIndices.Length; ++corner)
                {
                    int i = reorderedIndices[corner], src = originalIndices[corner];
                    Vector3 position = vertices[i] + weight * deltas[i];
                    Vector3 normal = normals[i] + weight * deltaNormals[i];
                    Vector4 tangent = Vector4.zero;
                    Assert.That(VertexEncryption.Decrypt(key, data[i], ref position, ref normal, ref tangent), Is.True);
                    Assert.That((position - (original[src] + weight * originalDeltas[src])).magnitude, Is.LessThan(1e-5f), "vertex {0} at weight {1}", i, weight);
                }
            }
        }

        [Test]
        public void DeferredReorder_UsesFinalMeshAndPreservesShapeWeightWithoutMeshBinding()
        {
            var fixture = CreateFixture("DeferredReorder");
            SetSerializedField(fixture.Protector, "reorderVertices", true);
            SetSerializedField(fixture.Protector, "repackUv", false);
            SetSerializedField(fixture.Protector, "bindMeshSecret", false);
            var renderer = fixture.Avatar.GetComponentInChildren<SkinnedMeshRenderer>();
            var source = renderer.sharedMesh;
            var pass = fixture.Protector.EncryptWithoutObfuscation();
            Assert.AreSame(source, renderer.sharedMesh);
            var patched = Object.Instantiate(source);
            sceneObjects.Add(patched);
            patched.vertices = source.vertices.Select(p => p * 2).ToArray();
            renderer.sharedMesh = patched;
            renderer.SetBlendShapeWeight(0, 42);
            pass.Run(fixture.Avatar);
            var result = renderer.sharedMesh;
            Assert.AreEqual(42f, renderer.GetBlendShapeWeight(0));
            Assert.AreEqual(0u, MeshSecretBinder.ReadFromMesh(result));
            Assert.That(result.vertices, Is.Not.EqualTo(patched.vertices));
            CollectionAssert.AreEqual(patched.triangles.Select(i => patched.vertices[i]), result.triangles.Select(i => result.vertices[i]));
            CollectionAssert.AreEqual(source.triangles, patched.triangles);
        }

        [Test]
        public void ManualEncrypt_WithoutVertexEncryption_LeavesTheVertices()
        {
            Fixture fixture = CreateFixture("VertexOff");
            Vector3[] original = fixture.Avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMesh.vertices;

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            SkinnedMeshRenderer body = encryptedAvatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Assert.That(VertexEncryption.Decrypts(body.sharedMaterial), Is.False);
            Assert.That(body.sharedMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord6), Is.False);
            Assert.That(body.sharedMesh.vertices, Is.EqualTo(original));
        }

        [Test]
        public void InPlaceEncrypt_RewritesAnimationsOfAnAvatarUnderAnotherObject()
        {
            Fixture fixture = CreateFixture("Nested");
            GameObject group = new GameObject("Group");
            sceneObjects.Add(group);
            fixture.Avatar.transform.SetParent(group.transform, false);
            AnimatorController fx = Pipeline.GetFx(fixture.Avatar);
            fx.AddLayer("Smile");
            fx.layers.Last().stateMachine.AddState("Smile").motion = CreateBlendShapeClip("Nested");
            AssetDatabase.SaveAssets();

            GameObject avatar = fixture.Protector.Encrypt(true);

            EditorCurveBinding[] bindings = Pipeline.GetFx(avatar).animationClips.SelectMany(AnimationUtility.GetCurveBindings)
                .Where(b => b.propertyName.StartsWith("material.") || b.propertyName.StartsWith("blendShape."))
                .ToArray();
            Assert.That(bindings.Any(b => b.propertyName.StartsWith("blendShape.")), Is.True);
            Assert.That(bindings.Select(b => b.path), Has.All.EqualTo("Body"));
            Assert.That(bindings.Any(b => b.propertyName == "blendShape.Smile"), Is.False);
        }

        [Test]
        public void ManualEncrypt_StopsBeforeCopyingAnAvatarWithoutFxController()
        {
            Fixture fixture = CreateFixture("NoFx");
            VRCAvatarDescriptor descriptor = fixture.Avatar.GetComponent<VRCAvatarDescriptor>();
            descriptor.baseAnimationLayers[4].animatorController = null;
            int objectCount = Object.FindObjectsOfType<Transform>(true).Length;

            LogAssert.Expect(LogType.Error, fixture.Avatar.name + ": can't find the FX animator controller!");
            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);

            Assert.That(encryptedAvatar, Is.Null);
            Assert.That(fixture.Avatar.activeSelf, Is.True);
            Assert.That(Object.FindObjectsOfType<Transform>(true).Length, Is.EqualTo(objectCount));
        }

        [Test]
        public void ManualEncrypt_GivesASmallMainTextureInAnotherSlotTheEncryptionFallback()
        {
            Fixture fixture = CreateFixture("SmallOutline");
            Texture2D small = TestAssetScope.CreatePatternTexture(64, 64, TextureFormat.RGBA32, true);
            small.name = "SmallOutlineTexture";
            small = AssetDatabase.LoadAssetAtPath<Texture2D>(TestAssetScope.CreateAsset(small, "SmallOutline/small.asset"));
            fixture.Material.mainTexture = small;
            fixture.Material.SetTexture("_OutlineTex", small);

            LogAssert.Expect(LogType.Error, "Failed to generate fallback texture: " + small.name);
            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = encryptedAvatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            Assert.That(encryptedMaterial.GetTexture("_OutlineTex").name, Is.EqualTo("encryption_fallback"));
        }

        [TestCase(false, ShellProtectorFallback.Size4)]
        [TestCase(true, ShellProtectorFallback.Size4)]
        [TestCase(true, ShellProtectorFallback.White)]
        [TestCase(true, ShellProtectorFallback.Black)]
        public void UvAtlas_OnlyReplacesLowResolutionPreviewsAfterPacking(bool repack, ShellProtectorFallback option)
        {
            var fixture = CreateFixture("AtlasPreview");
            var renderer = fixture.Avatar.GetComponentInChildren<SkinnedMeshRenderer>();
            var uv = renderer.sharedMesh.uv.Select(p => p * .25f + Vector2.one * .25f).ToArray();
            renderer.sharedMesh.uv = uv;
            SetSerializedField(fixture.Protector, "repackUv", repack);
            SetSerializedField(fixture.Protector, "fallback", (int)option);
            var pass = fixture.Protector.EncryptWithoutObfuscation();
            var before = renderer.sharedMaterial.mainTexture;
            Assert.IsNotNull(before);
            pass.Run(fixture.Avatar);
            var after = renderer.sharedMaterial.mainTexture;
            Assert.AreEqual(repack, !uv.SequenceEqual(renderer.sharedMesh.uv));
            if (option == ShellProtectorFallback.Size4)
            {
                Assert.AreEqual(4, before.width);
                Assert.AreEqual(repack ? 32 : 4, after.width);
            }
            if (!repack || option != ShellProtectorFallback.Size4) Assert.AreEqual(before, after);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public void UvAtlas_OnlyRewritesCompatibleUv0AndItsNormalMap(bool deferred, bool scrolling)
        {
            var fixture = CreateFixture("UvAtlas");
            var original = fixture.Avatar.GetComponentInChildren<SkinnedMeshRenderer>().sharedMesh;
            var uv = original.uv.Select(p => p * .25f + Vector2.one * .25f).ToArray();
            original.uv = uv;
            original.uv2 = uv.Select(p => p * .5f).ToArray();
            var normal = TestAssetScope.CreatePatternTexture(64, 64, TextureFormat.RGBA32, true);
            string normalPath = TestAssetScope.CreateAsset(normal, "UvAtlas/Normal.asset");
            fixture.Material.SetFloat("_UseBumpMap", 1);
            fixture.Material.SetTexture("_BumpMap", normal);
            if (scrolling) fixture.Material.SetVector("_MainTex_ScrollRotate", new Vector4(1, 0, 0, 0));
            SetSerializedField(fixture.Protector, "repackUv", true);

            GameObject built;
            if (deferred)
            {
                built = fixture.Avatar;
                fixture.Protector.EncryptWithoutObfuscation().Run(built);
            }
            else
            {
                built = fixture.Protector.Encrypt(false);
                sceneObjects.Add(built);
            }
            var renderer = built.GetComponentInChildren<SkinnedMeshRenderer>();
            var mesh = renderer.sharedMesh;
            var moved = (Texture2D)renderer.sharedMaterial.GetTexture("_BumpMap");
            Assert.That(original.uv, Is.EqualTo(uv));
            Assert.That(mesh.uv2, Is.EqualTo(original.uv2));
            Assert.That(mesh.uv6, Is.Empty);
            // Shader import can recreate the managed texture wrapper even for the same asset.
            normal = AssetDatabase.LoadAssetAtPath<Texture2D>(normalPath);
            Assert.That(AssetDatabase.GetAssetPath(fixture.Material.GetTexture("_BumpMap")), Is.EqualTo(normalPath));
            Assert.That(renderer.sharedMaterial.GetTexture(LilToonShaders.GetObfuscation().EncryptTexture0), Is.Not.Null);
            if (scrolling)
            {
                var preview = (Texture2D)renderer.sharedMaterial.mainTexture;
                Assert.AreEqual(32, preview.width);
                Assert.AreEqual(TextureFormat.DXT5, preview.format);
                Assert.That(mesh.uv, Is.EqualTo(uv));
                Assert.That(AssetDatabase.GetAssetPath(moved), Is.EqualTo(normalPath));
                return;
            }
            Assert.That(mesh.uv, Is.Not.EqualTo(uv));
            Assert.That(AssetDatabase.GetAssetPath(moved), Is.Not.EqualTo(normalPath));
            Assert.That(moved.format, Is.EqualTo(normal.format));
            for (int i = 0; i < uv.Length; i++)
                Assert.That(moved.GetPixelBilinear(mesh.uv[i].x, mesh.uv[i].y),
                    Is.EqualTo(normal.GetPixelBilinear(uv[i].x, uv[i].y)));
        }

        private Fixture CreateFixture(string name, string assetDir = TestAssetScope.GeneratedRoot)
        {
            Texture2D texture = TestAssetScope.CreatePatternTexture(128, 128, TextureFormat.RGBA32, true);
            texture.name = name + "Texture";
            string texturePath = TestAssetScope.CreateAsset(texture, name + "/texture.asset");
            texture = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath);

            Shader lilToon = AssetDatabase.LoadAssetAtPath<Shader>("Packages/jp.lilxyzw.liltoon/Shader/lts.shader");
            Assert.That(lilToon, Is.Not.Null, "lilToon lts.shader is required for the integration fixture.");

            Material material = new Material(lilToon);
            material.name = name + "Material";
            material.mainTexture = texture;
            string materialPath = TestAssetScope.CreateAsset(material, name + "/material.mat");
            material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);

            Mesh mesh = TestAssetScope.CreateBlendShapeQuadMesh();
            string meshPath = TestAssetScope.CreateAsset(mesh, name + "/mesh.asset");
            mesh = AssetDatabase.LoadAssetAtPath<Mesh>(meshPath);

            AnimationClip materialClip = CreateMaterialClip(name, material);
            AnimatorController fx = CreateFxController(name, materialClip);
            ScriptableObject parameters = CreateExpressionParameters(name);

            GameObject avatar = new GameObject(name + "Avatar");
            sceneObjects.Add(avatar);

            GameObject body = new GameObject("Body");
            body.transform.SetParent(avatar.transform, false);
            SkinnedMeshRenderer renderer = body.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = mesh;
            renderer.sharedMaterial = material;

            VRCAvatarDescriptor descriptor = avatar.AddComponent<VRCAvatarDescriptor>();
            VrcExpressionParametersTestUtil.SetDescriptorParameters(descriptor, parameters);
            descriptor.VisemeBlendShapes = Enumerable.Repeat(string.Empty, (int)VRC_AvatarDescriptor.Viseme.Count).ToArray();
            var eyeSettings = descriptor.customEyeLookSettings;
            eyeSettings.eyelidsBlendshapes = new int[0];
            descriptor.customEyeLookSettings = eyeSettings;
            descriptor.baseAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[5];
            descriptor.baseAnimationLayers[4] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.FX,
                isDefault = false,
                animatorController = fx
            };
            descriptor.specialAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[0];

            ShellProtector protector = avatar.AddComponent<ShellProtector>();
            protector.Descriptor = descriptor;
            if (assetDir != null)
                protector.AssetDir = assetDir;
            SetSerializedField(protector, "gameObjectList", new List<GameObject> { avatar });
            // Tests comparing UVs and shape deltas by source index opt into reordering separately.
            SetSerializedField(protector, "reorderVertices", false);
            SetSerializedField(protector, "algorithm", 1);
            SetSerializedField(protector, "filter", 0);
            SetSerializedField(protector, "fallback", 5);
            SetSerializedField(protector, "syncSize", 1);
            protector.Init();

            return new Fixture
            {
                Avatar = avatar,
                Protector = protector,
                Material = material
            };
        }

        private static AnimationClip CreateMaterialClip(string name, Material material, string fileName = "materialSwap")
        {
            AnimationClip clip = new AnimationClip();
            clip.name = name + fileName;
            EditorCurveBinding binding = EditorCurveBinding.PPtrCurve("Body", typeof(SkinnedMeshRenderer), "m_Materials.Array.data[0]");
            AnimationUtility.SetObjectReferenceCurve(clip, binding, new[]
            {
                new ObjectReferenceKeyframe { time = 0f, value = material }
            });
            string path = TestAssetScope.CreateAsset(clip, name + "/" + fileName + ".anim");
            return AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        }

        private static AnimationClip CreateBlendShapeClip(string name, string fileName = "blendShape")
        {
            AnimationClip clip = new AnimationClip();
            clip.name = name + "_" + fileName;
            EditorCurveBinding binding = new EditorCurveBinding
            {
                path = "Body",
                type = typeof(SkinnedMeshRenderer),
                propertyName = "blendShape.Smile"
            };
            AnimationUtility.SetEditorCurve(clip, binding, AnimationCurve.Constant(0f, 1f, 100f));
            string path = TestAssetScope.CreateAsset(clip, name + "/" + fileName + ".anim");
            return AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        }

        // Shape i is named "Shape{i}" and moves every vertex by i + 1 along y, so GetShapeId finds it after renaming and shuffling.
        private static Mesh CreateShapesMesh(string path, int shapeCount)
        {
            Mesh mesh = TestAssetScope.CreateBlendShapeQuadMesh();
            mesh.ClearBlendShapes();
            Vector3[] deltaVertices = new Vector3[mesh.vertexCount];
            Vector3[] deltaNormals = new Vector3[mesh.vertexCount];
            Vector3[] deltaTangents = new Vector3[mesh.vertexCount];
            for (int shape = 0; shape < shapeCount; ++shape)
            {
                for (int v = 0; v < deltaVertices.Length; ++v)
                    deltaVertices[v] = new Vector3(0f, shape + 1, 0f);
                mesh.AddBlendShapeFrame("Shape" + shape, 100f, deltaVertices, deltaNormals, deltaTangents);
            }
            string assetPath = TestAssetScope.CreateAsset(mesh, path);
            return AssetDatabase.LoadAssetAtPath<Mesh>(assetPath);
        }

        private static int GetShapeId(Mesh mesh, int shapeIndex)
        {
            Assert.That(shapeIndex, Is.InRange(0, mesh.blendShapeCount - 1));
            Vector3[] deltaVertices = new Vector3[mesh.vertexCount];
            mesh.GetBlendShapeFrameVertices(shapeIndex, 0, deltaVertices, null, null);
            Assert.That(deltaVertices, Has.All.EqualTo(deltaVertices[0]));
            return Mathf.RoundToInt(deltaVertices[0].y) - 1;
        }

        private static AnimatorController CreateBlendShapeController(string name, AnimationClip clip)
        {
            string path = TestAssetScope.GeneratedRoot + "/" + name + "/base.controller";
            TestAssetScope.EnsureFolder(TestAssetScope.GeneratedRoot + "/" + name);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            AnimatorControllerLayer layer = controller.layers[0];
            AnimatorState state = layer.stateMachine.AddState("BlendShape");
            state.motion = clip;
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
        }

        private static AnimationClip GetFirstClip(AnimatorController controller)
        {
            return controller.layers[0].stateMachine.states[0].state.motion as AnimationClip;
        }

        private static AnimatorController CreateFxController(string name, AnimationClip materialClip)
        {
            string path = TestAssetScope.GeneratedRoot + "/" + name + "/fx.controller";
            TestAssetScope.EnsureFolder(TestAssetScope.GeneratedRoot + "/" + name);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(path);
            AnimatorControllerLayer layer = controller.layers[0];
            AnimatorState state = layer.stateMachine.AddState("MaterialSwap");
            state.motion = materialClip;
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
        }

        private static ScriptableObject CreateExpressionParameters(string name)
        {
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
            string path = TestAssetScope.CreateAsset(parameters, name + "/params.asset");
            return AssetDatabase.LoadAssetAtPath<ScriptableObject>(path);
        }

        private static void AssertEncryptedRenderer(GameObject avatar, Material originalMaterial)
        {
            SkinnedMeshRenderer renderer = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
            Material encryptedMaterial = renderer.sharedMaterial;

            Assert.That(encryptedMaterial, Is.Not.Null);
            Assert.That(encryptedMaterial, Is.Not.SameAs(originalMaterial));
            Assert.That(encryptedMaterial.name, Does.Contain("_encrypted"));
            Assert.That(encryptedMaterial.mainTexture, Is.Not.SameAs(originalMaterial.mainTexture));
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Assert.That(encryptedMaterial.GetTexture(obf.EncryptTexture0), Is.Not.Null);
            Assert.That(encryptedMaterial.GetTexture(obf.MipTexture), Is.Not.Null);
            Assert.That(encryptedMaterial.HasProperty("_Key0"), Is.False, "Obfuscated shaders must not expose _Key0.");
            Assert.That(encryptedMaterial.HasProperty("_EncryptTex0"), Is.False, "Obfuscated shaders must not expose _EncryptTex0.");
            Assert.That(encryptedMaterial.GetTag("VRCFallback", false), Is.EqualTo("Unlit"));
            Assert.That(encryptedMaterial.IsKeywordEnabled("_SHELL_PROTECTOR_CHACHA"), Is.True);
            Assert.That(AssetDatabase.GetAssetPath(encryptedMaterial), Does.StartWith(TestAssetScope.GeneratedRoot));
        }

        private static void AssertGeneratedPaths(GameObject avatar, Material originalMaterial, string expectedRoot)
        {
            string avatarRoot = expectedRoot + "/" + avatar.name.Replace("_encrypted", "");
            Material encryptedMaterial = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Texture2D encryptedTexture = encryptedMaterial.GetTexture(obf.EncryptTexture0) as Texture2D;
            Texture2D mipTexture = encryptedMaterial.GetTexture(obf.MipTexture) as Texture2D;
            string materialPath = AssetDatabase.GetAssetPath(encryptedMaterial).Replace('\\', '/');
            string texturePath = AssetDatabase.GetAssetPath(encryptedTexture).Replace('\\', '/');
            string mipPath = AssetDatabase.GetAssetPath(mipTexture).Replace('\\', '/');

            Assert.That(materialPath, Does.StartWith(avatarRoot + "/Mat/"));
            Assert.That(texturePath, Does.StartWith(avatarRoot + "/Tex/"));
            Assert.That(mipPath, Does.StartWith(avatarRoot + "/Tex/"));
            Assert.That(materialPath, Does.Contain(originalMaterial.name));
            Assert.That(materialPath, Does.Not.Contain(originalMaterial.GetInstanceID().ToString()));
            Assert.That(materialPath, Does.Not.StartWith("Assets/ShellProtector/Runtime/"));
        }

        private static void AssertOutputFoldersHaveGuids(string root, string avatarName)
        {
            string avatarRoot = root + "/" + avatarName;
            foreach (string folderName in new[] { "Tex", "Mat", "Shader", "Anim", "Mesh" })
            {
                string folderPath = avatarRoot + "/" + folderName;
                string guid = AssetDatabase.AssetPathToGUID(folderPath);
                Assert.That(guid, Is.Not.Empty, folderPath);
                Assert.That(AssetDatabase.GUIDToAssetPath(guid).Replace('\\', '/'), Is.EqualTo(folderPath));
            }
        }

        private static void AssertFxController(GameObject avatar, UserKey key)
        {
            AnimatorController fx = Pipeline.GetFx(avatar);

            Assert.That(fx, Is.Not.Null);
            Assert.That(fx.layers.Select(l => l.name), Does.Contain(AnimatorManager.GetKeyLayerName(key)));
            Assert.That(fx.layers.Select(l => l.name), Does.Contain(AnimatorManager.GetDemuxLayerName(key)));
            Assert.That(fx.layers.Any(l => l.name.Contains("ShellProtector")), Is.False);
            Assert.That(fx.parameters.Select(p => p.name), Does.Contain(ParameterManager.GetKeyName(0, key)));
            Assert.That(fx.parameters.Select(p => p.name), Does.Contain(ParameterManager.GetSyncLockName(1, key)));
            Assert.That(fx.parameters.Select(p => p.name), Does.Contain(AnimatorManager.GetDecoyParamName(0, key)));
            Assert.That(fx.parameters.Any(p => p.name.StartsWith("SHELL_PROTECTOR_") || p.name == "encrypt_lock" || p.name == "pkey" || p.name == "key_weight"), Is.False);

            // Key layer Direct BlendTree mixes 16 real keys with 8 decoy trees.
            AnimatorControllerLayer keyLayer = fx.layers.Single(l => l.name == AnimatorManager.GetKeyLayerName(key));
            var rootTree = keyLayer.stateMachine.states.Single().state.motion as BlendTree;
            Assert.That(rootTree, Is.Not.Null);
            Assert.That(rootTree.children.Length, Is.EqualTo(ShellProtector.KeySize + ShaderObfuscation.DecoyCount));
        }

        private static void AssertExpressionParameters(GameObject avatar, UserKey key)
        {
            VRCAvatarDescriptor descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            ScriptableObject parameters = VrcExpressionParametersTestUtil.GetDescriptorParameters(descriptor);
            VrcExpressionParametersTestUtil.ParameterSnapshot[] snapshots = VrcExpressionParametersTestUtil.Read(parameters).ToArray();

            Assert.That(parameters, Is.Not.Null);
            Assert.That(snapshots.Select(p => p.Name), Does.Contain(ParameterManager.GetKeyName(11, key)));
            Assert.That(snapshots.Select(p => p.Name), Does.Contain(ParameterManager.GetSyncLockName(1, key)));
            Assert.That(snapshots.Select(p => p.Name), Does.Contain(key.SaltParameterName));
            Assert.That(snapshots.Any(p => p.Name.StartsWith("SHELL_PROTECTOR_") || p.Name == "encrypt_lock" || p.Name == "pkey"), Is.False);
            Assert.That(AssetDatabase.GetAssetPath(parameters), Does.StartWith(TestAssetScope.GeneratedRoot));
        }

        private static void AssertBlendShapeWasObfuscated(GameObject avatar)
        {
            SkinnedMeshRenderer renderer = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();

            Assert.That(renderer.sharedMesh.blendShapeCount, Is.EqualTo(1));
            Assert.That(renderer.sharedMesh.GetBlendShapeName(0), Is.Not.EqualTo("Smile"));
            Assert.That(MeshSecretBinder.ReadFromMesh(renderer.sharedMesh), Is.Not.EqualTo(0u));
            Assert.That(AssetDatabase.GetAssetPath(renderer.sharedMesh), Does.StartWith(TestAssetScope.GeneratedRoot));
        }

        private static void AssertAnimationMaterialWasRewritten(GameObject avatar, Material originalMaterial)
        {
            AnimatorController fx = Pipeline.GetFx(avatar);
            Material encryptedMaterial = avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>().sharedMaterial;
            List<AnimationClip> clips = new List<AnimationClip>();

            foreach (AnimatorControllerLayer layer in fx.layers)
                CollectClips(layer.stateMachine, clips);

            Assert.That(clips.Count, Is.GreaterThan(0));
            Assert.That(clips.Any(clip => AnimatorManager.IsMaterialInClip(clip, originalMaterial)), Is.False);
            Assert.That(clips.Any(clip => AnimatorManager.IsMaterialInClip(clip, encryptedMaterial)), Is.True);
        }

        private static void CollectClips(AnimatorStateMachine stateMachine, List<AnimationClip> clips)
        {
            foreach (ChildAnimatorState state in stateMachine.states)
            {
                if (state.state.motion is AnimationClip clip)
                    clips.Add(clip);
            }

            foreach (ChildAnimatorStateMachine child in stateMachine.stateMachines)
                CollectClips(child.stateMachine, clips);
        }

        private static void SetSerializedField<T>(ShellProtector protector, string fieldName, T value)
        {
            FieldInfo field = typeof(ShellProtector).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, fieldName);
            field.SetValue(protector, value);
        }

        private class Fixture
        {
            public GameObject Avatar;
            public ShellProtector Protector;
            public Material Material;
        }
    }
}
#endif
