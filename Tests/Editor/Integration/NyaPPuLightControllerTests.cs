#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using nadena.dev.ndmf;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using Object = UnityEngine.Object;
using S = Shell.Protector.Tests.Integration.SupportedShaderRenderingTests;

namespace Shell.Protector.Tests.Integration
{
    public class NyaPPuLightControllerTests
    {
        const string ShaderName = ".poiyomi/Poiyomi Toon";
        const string ComponentType = "nyappu.lightcontroller.LightController";
        const string AnimatedProperty = "_LightingAdditiveLimit";
        const string NyaPPuGeneratedRoot = "Assets/NyaPPu__Generated";
        const int TextureSize = 128;

        readonly List<Object> sceneObjects = new List<Object>();
        bool hadNyaPPuGenerated;

        [SetUp]
        public void SetUp()
        {
            TestAssetScope.Reset();
            hadNyaPPuGenerated = AssetDatabase.IsValidFolder(NyaPPuGeneratedRoot);
        }

        [TearDown]
        public void TearDown()
        {
            TestAssetScope.DestroyObjects(sceneObjects);
            AvatarProcessor.CleanTemporaryAssets();
            TestAssetScope.DeleteGeneratedRoot();
            TestAssetScope.DeleteDefaultGeneratedRoot();
            if (!hadNyaPPuGenerated && AssetDatabase.IsValidFolder(NyaPPuGeneratedRoot))
                AssetDatabase.DeleteAsset(NyaPPuGeneratedRoot);
            SaltRegistry.FileOverride = null;
        }

        [TestCase(false, TestName = "NyaPPuLightController_NdmfBuild_IsEncrypted(objectList)")]
        [TestCase(true, TestName = "NyaPPuLightController_NdmfBuild_IsEncrypted(materialList)")]
        public void NyaPPuLightController_NdmfBuild_IsEncrypted(bool listedByHand)
        {
            Type component = FindComponentType();
            Material material = CreateLockedMaterial("NlcBuild" + listedByHand);

            GameObject referenceAvatar = CreateAvatar("NlcRef" + listedByHand, material, component);
            AvatarProcessor.ProcessAvatar(referenceAvatar);
            Material reference = Body(referenceAvatar).sharedMaterial;
            Assert.That(reference, Is.Not.EqualTo(material), "NyaPPu.LightController should replace the material with its copy.");
            Color32[] expected = S.RenderMaterial(reference);

            GameObject avatar = CreateAvatar("NlcEnc" + listedByHand, material, component);
            ShellProtector protector = AddProtector(avatar, material, listedByHand);
            SetOption(protector, material, new ShellProtector.MatOption { Filter = (int)ShellProtectorTextureFilter.Point });
            AvatarProcessor.ProcessAvatar(avatar);

            Material encrypted = Body(avatar).sharedMaterial;
            AssertEncryptedCopy(encrypted, Body(avatar).sharedMesh, protector, expected);
            AssertNoTempLockFolder();
        }

        [Test]
        public void InactiveMaterial_NyaPPuLightController_IsNotEncrypted()
        {
            Type component = FindComponentType();
            Material material = CreateLockedMaterial("NlcInactive");
            GameObject avatar = CreateAvatar("NlcInactive", material, component);
            ShellProtector protector = AddProtector(avatar, material, false);
            SetOption(protector, material, new ShellProtector.MatOption { Active = false });

            AvatarProcessor.ProcessAvatar(avatar);

            Material result = Body(avatar).sharedMaterial;
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Assert.That(result.HasProperty(obf.EncryptTexture0) && result.GetTexture(obf.EncryptTexture0) != null, Is.False,
                "The copy of an inactive material should not be encrypted.");
        }

        [Test]
        public void InMemoryUnlockedPoiyomi_IsLockedViaTempAssetAndEncrypted()
        {
            Shader shader = S.FindSupportedShader(ShaderName);
            Texture2D texture = S.CreateSrgbPatternTexture(TextureSize, TextureSize, true);
            texture.name = "InMemoryPoiTex";
            texture = AssetDatabase.LoadAssetAtPath<Texture2D>(TestAssetScope.CreateAsset(texture, "InMemoryPoi/texture.asset"));

            Material inMemory = new Material(shader) { name = "InMemoryPoiMat", mainTexture = texture };
            inMemory.SetColor("_Color", Color.white);
            inMemory.SetOverrideTag(AnimatedProperty + "Animated", "true");
            Assert.That(AssetDatabase.GetAssetPath(inMemory), Is.Empty);

            Color32[] expected = S.RenderMaterial(inMemory);
            GameObject avatar = CreateAvatar("InMemoryPoi", inMemory, null);
            ShellProtector protector = AddProtector(avatar, inMemory, false);
            SetOption(protector, inMemory, new ShellProtector.MatOption { Filter = (int)ShellProtectorTextureFilter.Point });

            var deferred = protector.EncryptWithoutObfuscation(NdmfPlugin.OriginalOf);
            Assert.That(deferred, Is.Not.Null);
            deferred.Run(avatar);

            AssertEncryptedCopy(Body(avatar).sharedMaterial, Body(avatar).sharedMesh, protector, expected);
            AssertNoTempLockFolder();
        }

        [Test]
        public void MaterialSnapshot_IgnoresStandaloneDiskAssetSwap()
        {
            Shader shader = S.FindSupportedShader(ShaderName);
            Material original = new Material(shader) { name = "SnapOriginal" };
            original = AssetDatabase.LoadAssetAtPath<Material>(TestAssetScope.CreateAsset(original, "Snap/original.mat"));
            Material otherDisk = new Material(shader) { name = "SnapOtherDisk" };
            otherDisk = AssetDatabase.LoadAssetAtPath<Material>(TestAssetScope.CreateAsset(otherDisk, "Snap/other.mat"));
            Material inMemoryCopy = new Material(original) { name = "SnapInMemoryCopy" };

            GameObject avatar = CreateAvatar("Snap", original, null);
            SkinnedMeshRenderer body = Body(avatar);
            body.sharedMaterials = new[] { original, original };

            MaterialSnapshot snapshot = MaterialCopies.Capture(avatar);
            body.sharedMaterials = new[] { otherDisk, inMemoryCopy };

            Dictionary<Material, Material> inferred = snapshot.InferOriginals(avatar, _ => null);
            Assert.That(inferred.ContainsKey(otherDisk), Is.False, "Standalone disk asset swap must not be treated as a generated copy.");
            Assert.That(inferred.TryGetValue(inMemoryCopy, out Material resolved) && resolved == original, Is.True,
                "In-memory replacement should resolve back to the snapshotted original.");
        }

        static void AssertEncryptedCopy(Material encrypted, Mesh encryptedMesh, ShellProtector protector, Color32[] expected)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Assert.That(encrypted.HasProperty(obf.EncryptTexture0) && encrypted.GetTexture(obf.EncryptTexture0) != null, Is.True,
                "The copy on the renderer should be encrypted: " + encrypted.name);
            Assert.That(encrypted.shader.isSupported, Is.True, "Encrypted shader should compile: " + encrypted.shader.name);
            S.AssertPoiyomiShaderWasInjected(encrypted.shader);
            Assert.That(AssetManager.GetInstance().IsLockPoiyomi(encrypted), Is.True, "The encrypted material must stay locked.");
            Assert.That(encrypted.IsKeywordEnabled(ShaderProperties.PointKeyword), Is.True, "The copy should inherit the original's options.");

            // Simulates Thry's LockMaterialsOnUpload running after NDMF: an already-locked encrypted shader must stay untouched.
            AssetManager.GetInstance().LockShader(encrypted);
            Assert.That(encrypted.shader.isSupported, Is.True, "Encrypted shader should remain valid after LockMaterials.");

            // Animated properties marked with "true" by NyaPPu.LightController must remain uniforms after locking.
            Assert.That(encrypted.GetTag(AnimatedProperty + "Animated", false, ""), Is.Not.Empty);
            string shaderData = File.ReadAllText(AssetDatabase.GetAssetPath(encrypted.shader));
            Assert.That(Regex.IsMatch(shaderData, @"\b(?:float|half)\s+" + AnimatedProperty + @"\s*;"), Is.True,
                AnimatedProperty + " should stay a uniform.");

            S.ApplyUserKey(encrypted, protector);
            S.AssertRenderedRgbClose(expected, S.RenderMaterial(encrypted, encryptedMesh), "Poiyomi with NyaPPu.LightController");
        }

        static void AssertNoTempLockFolder()
        {
            if (!Directory.Exists(TestAssetScope.GeneratedRoot))
                return;
            string[] tempFolders = Directory.GetDirectories(TestAssetScope.GeneratedRoot, "_LockTemp", SearchOption.AllDirectories);
            Assert.That(tempFolders, Is.Empty, "Temporary lock assets should be deleted after encryption.");
        }

        static Type FindComponentType()
        {
            Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(ComponentType)).FirstOrDefault(t => t != null);
            if (type == null)
                Assert.Ignore("NyaPPu.LightController is not installed.");
            return type;
        }

        static Material CreateLockedMaterial(string name)
        {
            Shader shader = S.FindSupportedShader(ShaderName);
            Texture2D texture = S.CreateSrgbPatternTexture(TextureSize, TextureSize, true);
            texture.name = name + "Texture";
            texture = AssetDatabase.LoadAssetAtPath<Texture2D>(TestAssetScope.CreateAsset(texture, name + "/texture.asset"));

            Material material = new Material(shader) { name = name + "Material", mainTexture = texture };
            material.SetColor("_Color", Color.white);
            material = AssetDatabase.LoadAssetAtPath<Material>(TestAssetScope.CreateAsset(material, name + "/material.mat"));

            AssetManager.GetInstance().LockShader(material);
            Assume.That(AssetManager.GetInstance().IsLockPoiyomi(material), Is.True, "Thry should lock the material: " + material.shader.name);
            return material;
        }

        GameObject CreateAvatar(string name, Material material, Type lightControllerType)
        {
            Mesh mesh = TestAssetScope.CreateBlendShapeQuadMesh();
            mesh = AssetDatabase.LoadAssetAtPath<Mesh>(TestAssetScope.CreateAsset(mesh, name + "/mesh.asset"));

            GameObject avatar = new GameObject(name + "Avatar");
            sceneObjects.Add(avatar);

            GameObject body = new GameObject("Body");
            body.transform.SetParent(avatar.transform, false);
            SkinnedMeshRenderer renderer = body.AddComponent<SkinnedMeshRenderer>();
            renderer.sharedMesh = mesh;
            renderer.sharedMaterial = material;

            VRCAvatarDescriptor descriptor = avatar.AddComponent<VRCAvatarDescriptor>();
            VrcExpressionParametersTestUtil.SetDescriptorParameters(descriptor, S.CreateExpressionParameters(name));
            descriptor.expressionsMenu = ScriptableObject.CreateInstance<VRC.SDK3.Avatars.ScriptableObjects.VRCExpressionsMenu>();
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
                new VRCAvatarDescriptor.CustomAnimLayer
                {
                    type = VRCAvatarDescriptor.AnimLayerType.FX,
                    isDefault = false,
                    animatorController = S.CreateFxController(name)
                }
            };
            descriptor.specialAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[0];

            if (lightControllerType != null)
            {
                GameObject lcObj = new GameObject("LightController");
                lcObj.transform.SetParent(avatar.transform, false);
                lcObj.AddComponent(lightControllerType);
            }
            return avatar;
        }

        static ShellProtector AddProtector(GameObject avatar, Material material, bool listedByHand)
        {
            ShellProtector protector = avatar.AddComponent<ShellProtector>();
            protector.Descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            protector.AssetDir = TestAssetScope.GeneratedRoot;
            SetField(protector, "algorithm", (int)ShellProtectorAlgorithm.Chacha);
            SetField(protector, "filter", (int)ShellProtectorTextureFilter.Bilinear);
            SetField(protector, "fallback", (int)ShellProtectorFallback.Size32);
            SetField(protector, "syncSize", 1);
            protector.Init();
            if (listedByHand)
            {
                SetField(protector, "gameObjectList", new List<GameObject>());
                SetField(protector, "materialList", new List<Material> { material });
            }
            else
            {
                SetField(protector, "gameObjectList", new List<GameObject> { avatar });
            }
            return protector;
        }

        static void SetOption(ShellProtector protector, Material material, ShellProtector.MatOption option)
        {
            protector.materialOptions[material] = option;
            protector.SaveMatOption();
        }

        static SkinnedMeshRenderer Body(GameObject avatar)
        {
            return avatar.transform.Find("Body").GetComponent<SkinnedMeshRenderer>();
        }

        static void SetField<T>(ShellProtector protector, string name, T value)
        {
            FieldInfo field = typeof(ShellProtector).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null, name);
            field.SetValue(protector, value);
        }
    }
}
#endif
