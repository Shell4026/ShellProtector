#if UNITY_EDITOR
using System;
using System.Collections;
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
    // Light Limit Changer replaces the avatar's Poiyomi materials with unlocked copies before Modular Avatar and tags
    // the properties it animates after it. 2.14 runs only once its password is entered, so most tests make the copy
    // the way it does instead of running it.
    public class LightLimitChangerTests
    {
        const string ShaderName = ".poiyomi/Poiyomi Toon";
        const string PluginName = "io.github.azukimochi.light-limit-changer";
        const string ComponentType = "io.github.azukimochi.LightLimitChangerComponent";
        // Light Limit Changer animates it (Max Brightness), and unlike _LightingCap the shader doesn't mark it [DoNotLock].
        const string AnimatedProperty = "_LightingAdditiveLimit";
        const int TextureSize = 128;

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

        [TestCase(false, TestName = "LightLimitChangerCopy_IsLockedAndEncrypted(objectList)")]
        [TestCase(true, TestName = "LightLimitChangerCopy_IsLockedAndEncrypted(materialList)")]
        public void LightLimitChangerCopy_IsLockedAndEncrypted(bool listedByHand)
        {
            Material material = CreateLockedMaterial("LlcCopy" + listedByHand);
            GameObject avatar = CreateAvatar("LlcCopy" + listedByHand, material, null);
            ShellProtector protector = AddProtector(avatar, material, listedByHand);
            SetOption(protector, material, new ShellProtector.MatOption { Filter = (int)ShellProtectorTextureFilter.Point });

            Material encrypted;
            Color32[] expected;
            using (new ObjectRegistryScope(new ObjectRegistry(avatar.transform)))
            {
                Material copy = CopyLikeLightLimitChanger(material, "LlcCopy" + listedByHand);
                Body(avatar).sharedMaterial = copy;
                expected = S.RenderMaterial(copy);

                var deferred = protector.EncryptWithoutObfuscation(NdmfPlugin.OriginalOf);
                Assert.That(deferred, Is.Not.Null);
                deferred.Run(avatar);
                encrypted = Body(avatar).sharedMaterial;
            }

            AssertEncryptedCopy(encrypted, Body(avatar).sharedMesh, protector, expected);
        }

        [Test]
        public void InactiveMaterial_LightLimitChangerCopy_IsNotEncrypted()
        {
            Material material = CreateLockedMaterial("LlcInactive");
            GameObject avatar = CreateAvatar("LlcInactive", material, null);
            ShellProtector protector = AddProtector(avatar, material, false);
            SetOption(protector, material, new ShellProtector.MatOption { Active = false });

            using (new ObjectRegistryScope(new ObjectRegistry(avatar.transform)))
            {
                Material copy = CopyLikeLightLimitChanger(material, "LlcInactive");
                Body(avatar).sharedMaterial = copy;
                protector.EncryptWithoutObfuscation(NdmfPlugin.OriginalOf);
                Assert.That(Body(avatar).sharedMaterial, Is.EqualTo(copy), "The copy of an inactive material should stay as it is.");
            }
        }

        // Resolving the order runs only the plugins' Configure, not their passes.
        [Test]
        public void Encryption_RunsAfterLightLimitChanger()
        {
            FindComponentType();
            List<(string plugin, string pass)> passes = TransformingPasses();
            string shellProtector = typeof(NdmfPlugin).FullName;
            int encryption = passes.FindIndex(p => p.plugin == shellProtector);
            int lastLightLimitChanger = passes.FindLastIndex(p => p.plugin == PluginName);

            Assert.That(encryption, Is.GreaterThanOrEqualTo(0), "ShellProtector's pass is missing.");
            Assert.That(lastLightLimitChanger, Is.GreaterThanOrEqualTo(0), "Light Limit Changer's passes are missing.");
            Assert.That(encryption, Is.GreaterThan(lastLightLimitChanger),
                "Order: " + string.Join(", ", passes.Select(p => p.plugin + ":" + p.pass)));
        }

        // The whole NDMF build with Light Limit Changer itself, when it is verified in this editor.
        [Test]
        public void LightLimitChanger_NdmfBuild_IsEncrypted()
        {
            Type component = FindComponentType();
            if (!IsVerified())
                Assert.Ignore("Light Limit Changer is not verified in this editor.");
            Material material = CreateLockedMaterial("LlcBuild");

            GameObject referenceAvatar = CreateAvatar("LlcBuildReference", material, component);
            AvatarProcessor.ProcessAvatar(referenceAvatar);
            Material reference = Body(referenceAvatar).sharedMaterial;
            Assert.That(reference, Is.Not.EqualTo(material), "Light Limit Changer should have replaced the material with its copy.");
            Color32[] expected = S.RenderMaterial(reference);

            GameObject avatar = CreateAvatar("LlcBuild", material, component);
            ShellProtector protector = AddProtector(avatar, material, true);
            SetOption(protector, material, new ShellProtector.MatOption { Filter = (int)ShellProtectorTextureFilter.Point });
            AvatarProcessor.ProcessAvatar(avatar);

            AssertEncryptedCopy(Body(avatar).sharedMaterial, Body(avatar).sharedMesh, protector, expected);
        }

        static void AssertEncryptedCopy(Material encrypted, Mesh encryptedMesh, ShellProtector protector, Color32[] expected)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Assert.That(encrypted.GetTexture(obf.EncryptTexture0), Is.Not.Null, "The copy on the renderer should be encrypted: " + encrypted.name);
            Assert.That(encrypted.shader.isSupported, Is.True, "Encrypted shader should compile: " + encrypted.shader.name);
            S.AssertPoiyomiShaderWasInjected(encrypted.shader);
            Assert.That(AssetManager.GetInstance().IsLockPoiyomi(encrypted), Is.True, "The encryption locks the copy again.");
            Assert.That(encrypted.IsKeywordEnabled(ShaderProperties.PointKeyword), Is.True, "The copy should get the original's options.");

            // A property Light Limit Changer animates must not be baked by the lock, or its menu does nothing.
            Assert.That(encrypted.GetTag(AnimatedProperty + "Animated", false, ""), Is.Not.Empty);
            string shaderData = File.ReadAllText(AssetDatabase.GetAssetPath(encrypted.shader));
            Assert.That(Regex.IsMatch(shaderData, @"\b(?:float|half)\s+" + AnimatedProperty + @"\s*;"), Is.True, AnimatedProperty + " should stay a uniform.");

            S.ApplyUserKey(encrypted, protector);
            S.AssertRenderedRgbClose(expected, S.RenderMaterial(encrypted, encryptedMesh), "Poiyomi with Light Limit Changer");
        }

        // What Light Limit Changer's CloneMaterials and NormalizeMaterials do to a Poiyomi material.
        static Material CopyLikeLightLimitChanger(Material original, string name)
        {
            Material copy = new Material(original) { name = original.name + "(LLC Clone)" };
            copy = AssetDatabase.LoadAssetAtPath<Material>(TestAssetScope.CreateAsset(copy, name + "/copy.mat"));
            ObjectRegistry.RegisterReplacedObject(original, copy);

            UnlockWithThry(copy);
            Assume.That(AssetManager.GetInstance().IsLockPoiyomi(copy), Is.False, "Thry should unlock the copy: " + copy.shader.name);

            copy.SetOverrideTag(AnimatedProperty + "Animated", "1");
            copy.SetFloat(AnimatedProperty, 0.8f);
            EditorUtility.SetDirty(copy);
            AssetDatabase.SaveAssets();
            return copy;
        }

        static void UnlockWithThry(Material material)
        {
            Type optimizer = Type.GetType("Thry.ThryEditor.ShaderOptimizer, ThryAssemblyDefinition") ?? Type.GetType("Thry.ShaderOptimizer, ThryAssemblyDefinition");
            if (optimizer == null)
                Assert.Ignore("Thry's ShaderOptimizer was not found.");

            MethodInfo unlock = optimizer.GetMethod("UnlockMaterials", BindingFlags.Public | BindingFlags.Static);
            if (unlock != null)
            {
                Type progress = unlock.GetParameters()[1].ParameterType;
                unlock.Invoke(null, new object[] { new[] { material }, progress.IsEnum ? Enum.ToObject(progress, 0) : (object)0 });
                return;
            }
            MethodInfo setLocked = optimizer.GetMethod("SetLockedForAllMaterials", BindingFlags.Public | BindingFlags.Static);
            Assume.That(setLocked, Is.Not.Null, "Thry has no unlock method.");
            setLocked.Invoke(null, new object[] { new[] { material }, 0, false, false, false, null });
        }

        static List<(string plugin, string pass)> TransformingPasses()
        {
            Type resolverType = Type.GetType("nadena.dev.ndmf.PluginResolver, nadena.dev.ndmf");
            Assume.That(resolverType, Is.Not.Null, "NDMF's PluginResolver was not found.");
            ConstructorInfo constructor = resolverType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(c => c.GetParameters().All(p => p.IsOptional));
            Assume.That(constructor, Is.Not.Null, "NDMF's PluginResolver has no constructor without arguments.");
            object resolver = constructor.Invoke(constructor.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray());

            var result = new List<(string, string)>();
            foreach (object phase in (IEnumerable)Member(resolver, "Passes"))
            {
                if (!Equals(Member(phase, "Item1"), BuildPhase.Transforming))
                    continue;
                foreach (object pass in (IEnumerable)Member(phase, "Item2"))
                {
                    object instantiated = Member(pass, "InstantiatedPass");
                    result.Add((Member(Member(pass, "Plugin"), "QualifiedName") as string, Member(instantiated, "QualifiedName") as string));
                }
            }
            return result;
        }

        static object Member(object target, string name)
        {
            if (target == null)
                return null;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            Type type = target.GetType();
            PropertyInfo property = type.GetProperty(name, flags);
            if (property != null)
                return property.GetValue(target);
            return type.GetField(name, flags)?.GetValue(target);
        }

        static Type FindComponentType()
        {
            Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(ComponentType)).FirstOrDefault(t => t != null);
            if (type == null)
                Assert.Ignore("Light Limit Changer is not installed.");
            return type;
        }

        static bool IsVerified()
        {
            Type authenticator = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("io.github.azukimochi.Authenticator")).FirstOrDefault(t => t != null);
            return !(authenticator?.GetProperty("Verified", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null) is false);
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

        GameObject CreateAvatar(string name, Material material, Type lightLimitChanger)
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
            descriptor.VisemeBlendShapes = Enumerable.Repeat(string.Empty, (int)VRC_AvatarDescriptor.Viseme.Count).ToArray();
            var eyeSettings = descriptor.customEyeLookSettings;
            eyeSettings.eyelidsBlendshapes = new int[0];
            descriptor.customEyeLookSettings = eyeSettings;
            descriptor.customizeAnimationLayers = true;
            descriptor.baseAnimationLayers = new VRCAvatarDescriptor.CustomAnimLayer[5];
            descriptor.baseAnimationLayers[4] = new VRCAvatarDescriptor.CustomAnimLayer
            {
                type = VRCAvatarDescriptor.AnimLayerType.FX,
                isDefault = false,
                animatorController = S.CreateFxController(name)
            };

            if (lightLimitChanger != null)
            {
                GameObject llc = new GameObject("LightLimitChanger");
                llc.transform.SetParent(avatar.transform, false);
                llc.AddComponent(lightLimitChanger);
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
            // Init adds the Body object, which would take the renderer's material without the list.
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
