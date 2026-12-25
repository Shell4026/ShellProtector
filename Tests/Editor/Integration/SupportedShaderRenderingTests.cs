#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Shell.Protector;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using Object = UnityEngine.Object;

namespace Shell.Protector.Tests.Integration
{
    public class SupportedShaderRenderingTests
    {
        private const int TextureSize = 128;
        private const int RenderSize = TextureSize;
        private const int RenderLayer = 30;
        private const byte ChannelTolerance = 16;
        private const double AverageChannelTolerance = 5.0;
        private const double CorruptedAverageChannelDifference = 20.0;
        private readonly List<Object> sceneObjects = new List<Object>();

        [SetUp]
        public void SetUp()
        {
            TestAssetScope.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            TestAssetScope.DestroyObjects(sceneObjects);
            TestAssetScope.DeleteGeneratedRoot();
            TestAssetScope.DeleteDefaultGeneratedRoot();
            SaltRegistry.FileOverride = null;
        }

        [TestCase("lilToon", false)]
        [TestCase("lilToon", true)]
        [TestCase(".poiyomi/Poiyomi Toon", false)]
        public void UvAtlas_SplitEdgesRenderWithVertexEncryption(string shaderName, bool deferred)
        {
            var fixture = CreateFixture("Cut", FindSupportedShader(shaderName));
            Mesh original = GetBodyMesh(fixture.Avatar);
            Unit.UvAtlasSplitTests.MakeStrip(original);
            if (deferred) original.uv = original.uv.Select(v => v * .5f + Vector2.one * .25f).ToArray();
            var delta = original.vertices.Select(v => new Vector3(0, v.x * .02f, 0)).ToArray();
            original.AddBlendShapeFrame("Smile", 100, delta, null, null);
            fixture.Avatar.GetComponentInChildren<SkinnedMeshRenderer>().SetBlendShapeWeight(0, 47);
            EditorUtility.SetDirty(original);

            const int side = 512;
            var texture = new Texture2D(side, side, TextureFormat.RGBA32, true, false);
            var pixels = new Color32[side * side];
            for (int i = 0; i < pixels.Length; i++)
            {
                int x = i % side, y = i / side;
                pixels[i] = new Color32((byte)(128 + 100 * Mathf.Sin(.05f * x)), (byte)(y / 2), (byte)(x / 2), 255);
            }
            texture.SetPixels32(pixels);
            texture.Apply();
            TestAssetScope.CreateAsset(texture, "Cut/main.asset");
            fixture.Material.mainTexture = texture;
            EditorUtility.SetDirty(fixture.Material);
            AssetDatabase.SaveAssets();
            SetSerializedField(fixture.Protector, "repackUv", true);
            SetSerializedField(fixture.Protector, "encryptVertices", true);
            var reference = RenderMaterial(fixture.Material, geometry: original);
            var userKey = fixture.Protector.GetKeyBytes();
            GameObject avatar;
            if (deferred)
            {
                avatar = fixture.Avatar;
                var pass = fixture.Protector.EncryptWithoutObfuscation();
                var renderer = avatar.GetComponentInChildren<SkinnedMeshRenderer>();
                var clone = new Material(renderer.sharedMaterial);
                sceneObjects.Add(clone);
                renderer.sharedMaterial = clone;
                pass.Run(avatar);
            }
            else
            {
                avatar = fixture.Protector.Encrypt(false);
                sceneObjects.Add(avatar);
            }
            var mesh = GetBodyMesh(avatar);
            var material = GetBodyMaterial(avatar);
            Assert.That(mesh.vertexCount, Is.GreaterThan(original.vertexCount));
            Assert.That(mesh.uv7.Length, Is.EqualTo(mesh.vertexCount));
            Assert.That(mesh.blendShapeCount, Is.EqualTo(1));
            Assert.That(avatar.GetComponentInChildren<SkinnedMeshRenderer>().GetBlendShapeWeight(0), Is.EqualTo(47f));
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            for (int i = 0; i < 16; i++)
                material.SetFloat(obf.GetKeyProperty(i), obf.EncodeKeyValue(i, userKey[i]));
            AssertRenderedRgbClose(reference, RenderMaterial(material, geometry: mesh), shaderName + " split UV");
        }

        [TestCase("lilToon")]
        [TestCase("Hidden/lilToonOutline")]
        [TestCase(".poiyomi/Poiyomi Toon")]
        [TestCase(".poiyomi/Old Versions/10.0/Poiyomi Toon")]
        [TestCase(".poiyomi/Old Versions/9.3/Poiyomi Toon")]
        public void UvAtlas_RespectsMapCoordinatesAndProceduralEffects(string shaderName)
        {
            var source = new Material(FindSupportedShader(shaderName));
            var target = new Material(source);
            var normal = new Texture2D(64, 64);
            var live = new RenderTexture(64, 64, 0);
            sceneObjects.AddRange(new Object[] { source, target, normal, live });
            var pipeline = new Pipeline(null, new BuildSettings());
            var collect = typeof(Pipeline).GetMethod("CollectAtlasMaps", BindingFlags.Instance | BindingFlags.NonPublic);
            var names = new List<string>();
            var mesh = TestAssetScope.CreateBlendShapeQuadMesh();
            mesh.uv2 = mesh.uv;
            mesh.uv3 = mesh.uv;
            sceneObjects.Add(mesh);
            var meshes = new List<Mesh> { mesh };
            bool CanPack()
            {
                names.Clear();
                return (bool)collect.Invoke(pipeline, new object[] { source, target, new HashSet<Texture2D>(), names, meshes });
            }
            void Set(string property, float value)
            {
                Assert.That(source.HasProperty(property), Is.True, property);
                source.SetFloat(property, value);
                target.SetFloat(property, value);
            }

            bool lil = shaderName.Contains("lilToon");
            string map = lil ? "_Bump2ndMap" : "_BumpMap";
            string mode = map + (lil ? "_UVMode" : "UV");
            source.SetTexture(map, normal);
            target.SetTexture(map, normal);
            Assert.That(CanPack(), Is.True);
            Assert.That(names, Does.Contain(map));
            target.SetTextureOffset(map, Vector2.one * .25f);
            Assert.That(CanPack(), Is.False, "Offset introduced after encryption");
            target.SetTextureOffset(map, Vector2.zero);
            target.SetTexture(map, live);
            Assert.That(CanPack(), Is.False, "Optimizer replaced a UV0 map");
            source.SetTexture(map, live);
            Assert.That(CanPack(), Is.False, "UV0 RenderTexture");
            Set(mode, 1);
            Assert.That(CanPack(), Is.True, "Independent UV1");
            Assert.That(names, Does.Not.Contain(map));
            var missing = TestAssetScope.CreateBlendShapeQuadMesh();
            sceneObjects.Add(missing);
            meshes.Add(missing);
            Assert.That(CanPack(), Is.False, "A shared material cannot use independent UV1 and fallback UV0 together");
            meshes.Remove(mesh);
            Assert.That(CanPack(), Is.False, "RenderTexture on missing UV1 follows UV0");
            source.SetTexture(map, normal);
            target.SetTexture(map, normal);
            Assert.That(CanPack(), Is.True);
            Assert.That(names, Does.Contain(map));
            meshes[0] = mesh;
            target.SetFloat(mode, 0);
            Assert.That(CanPack(), Is.False, "Optimizer switched UV1 to UV0");
            Set(mode, 1);
            Set(lil ? "_UseGlitter" : "_GlitterEnable", 1);
            string glitter = lil ? "_GlitterUVMode" : "_GlitterUV";
            Set(glitter, 0);
            Assert.That(CanPack(), Is.False, "Procedural glitter on UV0");
            Set(glitter, 1);
            Assert.That(CanPack(), Is.True, "Procedural glitter on UV1");
            if (lil)
            {
                Set("_UseAudioLink", 1);
                Set("_AudioLinkUVMode", 2);
                Assert.That(CanPack(), Is.False, "AudioLink fragment UV0");
                Set("_AudioLinkUVMode", 1);
                Set("_AudioLink2Vertex", 1);
                Set("_AudioLinkVertexUVMode", 2);
                Assert.That(CanPack(), Is.False, "AudioLink vertex UV0");
                Set("_AudioLink2Vertex", 0);
                Assert.That(CanPack(), Is.True);
                foreach (string property in new[] { "_DissolveParams", "_Main2ndDissolveParams", "_Main3rdDissolveParams" })
                {
                    source.SetVector(property, new Vector4(2, 0, .5f, .1f));
                    Assert.That(CanPack(), Is.False, property);
                    source.SetVector(property, new Vector4(3, 0, .5f, .1f));
                    Assert.That(CanPack(), Is.True, "Object-space dissolve");
                }
                source.SetTexture("_Main2ndTex", normal);
                target.SetTexture("_Main2ndTex", normal);
                Set("_Main2ndTexShouldCopy", 1);
                Assert.That(CanPack(), Is.False, "Mirrored UV0");
                Set("_Main2ndTexShouldCopy", 0);
                source.SetVector("_Main2ndTexDecalAnimation", new Vector4(2, 2, 4, 30));
                Assert.That(CanPack(), Is.False, "Animated decal");
                Set("_Main2ndTex_UVMode", 2);
                Assert.That(CanPack(), Is.True, "Independent UV2");
                Assert.That(names, Does.Not.Contain("_Main2ndTex"));
            }
            else
            {
                source.SetTexture(map, normal);
                target.SetTexture(map, normal);
                Set(mode, 6);
                Assert.That(CanPack(), Is.False, "Polar");
                Set(mode, 7);
                Assert.That(CanPack(), Is.False, "Distorted");
                Set(mode, 2);
                Assert.That(CanPack(), Is.True);
                Assert.That(names, Does.Not.Contain(map));
                Set("_DecalEnabled3", 1);
                Assert.That(CanPack(), Is.False, "Fourth decal");
                Set("_DecalEnabled3", 0);
                if (!source.HasProperty("_DissolveP2PUV")) return;
                Set("_EnableDissolve", 1);
                Set("_DissolveType", 2);
                Set("_DissolveP2PWorldLocal", 3);
                Set("_DissolveP2PUV", 0);
                Assert.That(CanPack(), Is.False, "UV0 point-to-point dissolve");
                Set("_DissolveP2PUV", 1);
                Assert.That(CanPack(), Is.True, "UV1 point-to-point dissolve");
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UvAtlas_PoiyomiFaceSdfFollowsTheFinalMesh(bool hasUv1)
        {
            var fixture = CreateFixture("Sdf", FindSupportedShader(".poiyomi/Poiyomi Toon"));
            var original = GetBodyMesh(fixture.Avatar);
            Unit.UvAtlasSplitTests.MakeStrip(original);
            original.uv = original.uv.Select(v => v * .5f + Vector2.one * .25f).ToArray();
            if (hasUv1) original.uv2 = original.uv.Select(v => new Vector2(1 - v.x, v.y)).ToArray();
            EditorUtility.SetDirty(original);

            var source = fixture.Material;
            var main = (Texture2D)source.mainTexture;
            main.SetPixels32(Enumerable.Repeat(new Color32(255, 255, 255, 255), TextureSize * TextureSize).ToArray());
            main.Apply();
            EditorUtility.SetDirty(main);
            var sdf = new Texture2D(TextureSize, TextureSize, TextureFormat.RGBA32, true, true);
            sdf.SetPixels32(Enumerable.Range(0, TextureSize * TextureSize).Select(i =>
            {
                byte r = (byte)(2 * (i % TextureSize));
                return new Color32(r, (byte)(255 - r), 0, 255);
            }).ToArray());
            sdf.Apply();
            TestAssetScope.CreateAsset(sdf, "Sdf/Mask.asset");
            const string slot = "_LightDataSDFMap";
            source.SetTexture(slot, sdf);
            source.EnableKeyword("PROP_LIGHTDATASDFMAP");
            source.SetFloat(slot + "UV", 1);
            source.SetFloat("_LightingMapMode", 4);
            source.SetFloat("_LightingMode", 1);
            source.EnableKeyword("_LIGHTINGMODE_MULTILAYER_MATH");
            source.SetColor("_ShadowColor", Color.black);
            source.SetFloat("_LightingDirectionMode", 2);
            source.SetVector("_LightngForcedDirection", new Vector4(1, 0, 0, 0));
            EditorUtility.SetDirty(source);
            AssetDatabase.SaveAssets();

            var reference = RenderMaterial(source, geometry: original);
            SetSerializedField(fixture.Protector, "repackUv", true);
            var avatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(avatar);
            var mesh = GetBodyMesh(avatar);
            var material = GetBodyMaterial(avatar);
            AssertRepackedUvs(original, mesh);
            Assert.AreEqual(hasUv1, mesh.HasVertexAttribute(VertexAttribute.TexCoord1));
            var packed = material.GetTexture(slot);
            Assert.That(packed, Is.Not.Null);
            Assert.AreEqual(hasUv1, packed == source.GetTexture(slot));
            ApplyUserKey(material, fixture.Protector);
            var result = RenderMaterial(material, geometry: mesh);
            AssertRenderedRgbClose(reference, result, "Poiyomi face SDF");
            if (!hasUv1)
            {
                // Reproduce the previous mismatch, so a disabled SDF cannot pass the comparison.
                var probe = new Material(material);
                sceneObjects.Add(probe);
                probe.SetTexture(slot, source.GetTexture(slot));
                Assert.Greater(CalculateAverageRgbDifference(result, RenderMaterial(probe, geometry: mesh)), 1.0);
            }
        }

        [TestCase("lilToon", false, false)]
        [TestCase("Hidden/lilToonOutline", false, false)]
        [TestCase(".poiyomi/Poiyomi Toon", true, false)]
        [TestCase(".poiyomi/Poiyomi Toon", false, true)]
        public void UvAtlas_UpdatesOptimizerCloneAndItsFallback(string shaderName, bool registered, bool deepCopy)
        {
            var fixture = CreateFixture("Opt", FindSupportedShader(shaderName));
            if (shaderName.Contains("lilToon"))
            {
                foreach (string name in new[] { "_BaseMap", "_BaseColorMap", "_RimColorTex", "_RimShadeMask", "_OutlineTex" })
                    fixture.Material.SetTexture(name, fixture.Material.mainTexture);
                EditorUtility.SetDirty(fixture.Material);
                AssetDatabase.SaveAssets();
            }
            var avatar = fixture.Avatar;
            var original = GetBodyMesh(avatar);
            original.uv = original.uv.Select(v => v * .5f + Vector2.one * .25f).ToArray();
            original.RecalculateTangents();
            var reference = RenderMaterial(fixture.Material, geometry: original);
            var userKey = fixture.Protector.GetKeyBytes();
            SetSerializedField(fixture.Protector, "repackUv", true);
            SetSerializedField(fixture.Protector, "obfuscateAssets", true);
            var pass = fixture.Protector.EncryptWithoutObfuscation();
            var first = GetBodyMaterial(avatar);
            var fallback = (Texture2D)first.mainTexture;
            var locked = RenderMaterial(first, geometry: original);
            var clone = new Material(first) { renderQueue = 2007 };
            sceneObjects.Add(clone);
            var obf = LilToonShaders.GetObfuscation();
            if (deepCopy)
            {
                // VRCFury copies the generated textures too, so neither reference survives.
                foreach (string name in new[] { "_MainTex", obf.EncryptTexture0 })
                {
                    var copy = Object.Instantiate(first.GetTexture(name));
                    TestAssetScope.CreateAsset(copy, "Opt/" + name + ".asset");
                    clone.SetTexture(name, copy);
                    Assert.That(clone.GetTexture(name), Is.Not.SameAs(first.GetTexture(name)));
                }
            }
            avatar.GetComponentInChildren<SkinnedMeshRenderer>().sharedMaterial = clone;

            pass.Run(avatar, mat => registered && mat == clone ? first : null);

            var mesh = GetBodyMesh(avatar);
            Assert.That(GetBodyMaterial(avatar), Is.SameAs(clone));
            Assert.That(clone.renderQueue, Is.EqualTo(2007));
            AssertRepackedUvs(original, mesh);
            var packed = (Texture2D)clone.mainTexture;
            Assert.That(first.mainTexture, Is.SameAs(packed));
            if (shaderName.Contains("lilToon"))
            {
                Assert.AreEqual(clone.GetTexture(obf.EncryptTexture0), clone.GetTexture("_RimColorTex"));
                foreach (string name in new[] { "_BaseMap", "_BaseColorMap", "_RimShadeMask", "_OutlineTex" })
                {
                    Assert.AreEqual(fixture.Material.mainTexture, fixture.Material.GetTexture(name));
                    Assert.AreEqual(packed, first.GetTexture(name));
                    Assert.AreEqual(packed, clone.GetTexture(name));
                }
            }
            Assert.That(first.GetTexture(obf.EncryptTexture0), Is.SameAs(clone.GetTexture(obf.EncryptTexture0)));
            Assert.That(packed.width, Is.EqualTo(fallback.width));
            Assert.AreNotEqual(fallback, packed);
            Assert.AreEqual(FilterMode.Point, packed.filterMode);
            Assert.AreEqual(1, packed.mipmapCount);
            AssertRenderedRgbClose(locked, RenderMaterial(clone, geometry: mesh), shaderName + " locked fallback clone");
            for (int i = 0; i < 16; i++)
                clone.SetFloat(obf.GetKeyProperty(i), obf.EncodeKeyValue(i, userKey[i]));
            AssertRenderedRgbClose(reference, RenderMaterial(clone, geometry: mesh), shaderName + " optimizer clone");
        }

        [TestCase("lilToon", TextureFormat.RGBA32)]
        [TestCase("lilToon", TextureFormat.BC7)]
        [TestCase(".poiyomi/Poiyomi Toon", TextureFormat.RGBA32)]
        [TestCase(".poiyomi/Old Versions/10.0/Poiyomi Toon", TextureFormat.RGBA32)]
        public void UvAtlas_RendersRepackedMeshAndTexture(string shaderName, TextureFormat format)
        {
            // Thry includes the full shader name in the locked shader path, which can exceed MAX_PATH.
            var fixture = CreateFixture("UV", FindSupportedShader(shaderName), format);
            Mesh original = GetBodyMesh(fixture.Avatar);
            original.uv = original.uv.Select(v => v * .5f + Vector2.one * .25f).ToArray();
            original.RecalculateTangents();
            var reference = RenderMaterial(fixture.Material, geometry: original);
            Assert.That(reference.Any(c => c.r != reference[0].r || c.g != reference[0].g), Is.True);
            SetSerializedField(fixture.Protector, "repackUv", true);
            var avatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(avatar);
            var material = GetBodyMaterial(avatar);
            var mesh = GetBodyMesh(avatar);
            AssertRepackedUvs(original, mesh);
            ApplyUserKey(material, fixture.Protector);
            AssertRenderedRgbClose(reference, RenderMaterial(material, geometry: mesh), "UV atlas " + format);
        }

        [TestCase("lilToon", false)]
        [TestCase(".poiyomi/Poiyomi Toon", true)]
        public void Noise_UsesTheCurrentKeyWithoutSamplingAPreview(string shaderName, bool perMaterial)
        {
            var fixture = CreateFixture("Noise", FindSupportedShader(shaderName));
            if (perMaterial)
            {
                fixture.Protector.materialOptions[fixture.Material] = new ShellProtector.MatOption
                {
                    Filter = (int)ShellProtectorTextureFilter.Bilinear,
                    Fallback = (int)ShellProtectorFallback.Noise
                };
                fixture.Protector.SaveMatOption();
            }
            else
                SetSerializedField(fixture.Protector, "fallback", (int)ShellProtectorFallback.Noise);

            Color32[] reference = RenderMaterial(fixture.Material);
            var avatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(avatar);
            var material = GetBodyMaterial(avatar);
            var mesh = GetBodyMesh(avatar);
            var props = LilToonShaders.GetObfuscation();
            Assert.That(material.GetInteger(ShaderProperties.Noise), Is.EqualTo(1));
            Assert.That(material.mainTexture, Is.SameAs(material.GetTexture(props.EncryptTexture0)));
            Assert.That(Directory.GetFiles(TestAssetScope.GeneratedRoot, "*_fallback.asset", SearchOption.AllDirectories), Is.Empty);

            ApplyUserKey(material, fixture.Protector);
            material.SetInteger(props.PasswordHash, material.GetInteger(props.PasswordHash) ^ 1);
            AssertRenderedRgbClose(reference, RenderMaterial(material, mesh), shaderName + " noise with correct key");

            byte key = fixture.Protector.GetKeyBytes()[0];
            material.SetFloat(props.GetKeyProperty(0), props.EncodeKeyValue(0, (byte)(key ^ 1)));
            var noise = RenderMaterial(material, mesh);
            AssertRenderedRgbDifferent(reference, noise, shaderName + " noise with wrong key");
            material.mainTexture = Texture2D.blackTexture;
            AssertRenderedRgbClose(noise, RenderMaterial(material, mesh), shaderName + " ignores the fallback slot");
        }

        [Test]
        public void LilToonEncryptedMaterial_RendersLikeOriginal()
        {
            Shader shader = FindSupportedShader("lilToon");
            Fixture fixture = CreateFixture("LilToonSmoke", shader);
            Color32[] reference = RenderMaterial(fixture.Material);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            Mesh encryptedMesh = GetBodyMesh(encryptedAvatar);
            AssertEncryptedMaterial(encryptedMaterial);
            Assert.That(MeshSecretBinder.ReadFromMesh(encryptedMesh), Is.Not.EqualTo(0u), "Encrypted mesh must carry a UV7 mesh secret.");
            Assert.That(AssetDatabase.GetAssetPath(encryptedMaterial.shader).Replace('\\', '/'), Does.StartWith(LilToonShaders.Folder + "/"));

            ApplyUserKey(encryptedMaterial, fixture.Protector);
            Color32[] actual = RenderMaterial(encryptedMaterial, encryptedMesh);
            AssertRenderedRgbClose(reference, actual, "lilToon");
        }

        [Test]
        public void LilToonEncryptedMaterial_WithTamperedKey_RendersCorruptedOutput()
        {
            Shader shader = FindSupportedShader("lilToon");
            Fixture fixture = CreateFixture("LilToonTamperedKey", shader);
            Color32[] reference = RenderMaterial(fixture.Material);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            Mesh encryptedMesh = GetBodyMesh(encryptedAvatar);
            AssertEncryptedMaterial(encryptedMaterial);
            Assert.That(AssetDatabase.GetAssetPath(encryptedMaterial.shader).Replace('\\', '/'), Does.StartWith(LilToonShaders.Folder + "/"));

            AssertTamperedKeyRendersCorruptedOutput(encryptedMaterial, encryptedMesh, reference, "lilToon", LilToonShaders.GetSecrets());
        }

        [TestCase(".poiyomi/Poiyomi Toon", -1)]
        [TestCase(".poiyomi/Poiyomi Toon", 1)]
        [TestCase(".poiyomi/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/10.0/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/8.0/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/8.1/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/9.0/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/9.1/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/9.2/Poiyomi Toon", 2)]
        [TestCase(".poiyomi/Old Versions/9.3/Poiyomi Toon", 2)]
        public void PoiyomiEncryptedMaterial_RendersLikeOriginal(string shaderName, int lightingMode)
        {
            Shader shader = FindSupportedShader(shaderName);
            Fixture fixture = CreateFixture("PoiyomiSmoke", shader);
            if (lightingMode >= 0)
            {
                fixture.Material.SetFloat("_LightingMode", lightingMode);
                foreach (string keyword in fixture.Material.shaderKeywords)
                {
                    if (keyword.StartsWith("_LIGHTINGMODE_"))
                        fixture.Material.DisableKeyword(keyword);
                }
                fixture.Material.EnableKeyword(lightingMode == 2 ? "_LIGHTINGMODE_WRAPPED" : "_LIGHTINGMODE_MULTILAYER_MATH");
                fixture.Material.SetFloat("_ShadingEnabled", 1f);
                fixture.Material.EnableKeyword("VIGNETTE_MASKED");
                EditorUtility.SetDirty(fixture.Material);
                AssetDatabase.SaveAssets();
            }
            Color32[] reference = RenderMaterial(fixture.Material);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            Mesh encryptedMesh = GetBodyMesh(encryptedAvatar);
            AssertEncryptedMaterial(encryptedMaterial);
            AssertPoiyomiShaderWasInjected(encryptedMaterial.shader);
            AssertMaterialWasObfuscated(encryptedMaterial, lightingMode >= 0);

            // The material obfuscation (on by default) reset the values the locked shader baked in, so this also checks
            // that the shader reads none of them.
            ApplyUserKey(encryptedMaterial, fixture.Protector);
            Color32[] actual = RenderMaterial(encryptedMaterial, encryptedMesh);
            AssertRenderedRgbClose(reference, actual, "Poiyomi");
        }

        // _LightingMode is baked into the locked shader, so the obfuscation resets it to the shader's default.
        private static void AssertMaterialWasObfuscated(Material material, bool lightingModeChanged)
        {
            Assert.That(material.GetTag("OriginalShader", false, ""), Is.Not.Empty, "Thry and ShellProtector tell a locked material by this tag.");
            Assert.That(material.GetTag("OriginalKeywords", false, ""), Is.Empty);
            int index = material.shader.FindPropertyIndex("_LightingMode");
            if (lightingModeChanged && index >= 0)
                Assert.That(material.GetFloat("_LightingMode"), Is.EqualTo(material.shader.GetPropertyDefaultFloatValue(index)));
        }

        // A rim texture that is the main texture holds the encrypted texture on the encrypted material, so the injected
        // shader must take the decrypted main color instead of sampling it. 10.0+ declares the rim colors as half4, and
        // 11.0 samples them outside frag, where mainTexture is out of scope.
        [TestCase(".poiyomi/Poiyomi Toon")]
        [TestCase(".poiyomi/Old Versions/10.0/Poiyomi Toon")]
        public void PoiyomiRimTextureSharingMainTexture_UsesDecryptedMainColor(string shaderName)
        {
            Shader shader = FindSupportedShader(shaderName);
            Fixture fixture = CreateFixture("PoiyomiRim", shader);
            Material material = fixture.Material;
            material.SetFloat("_EnableRimLighting", 1f);
            material.SetFloat("_RimStyle", 0f);
            material.SetFloat("_EnableRim2Lighting", 1f);
            material.SetFloat("_Rim2Style", 0f);
            foreach (string keyword in new[] { "_GLOSSYREFLECTIONS_OFF", "_RIMSTYLE_POIYOMI", "POI_RIM2", "_RIM2STYLE_POIYOMI" })
                material.EnableKeyword(keyword);
            material.SetTexture("_RimTex", material.mainTexture);
            material.SetTexture("_Rim2Tex", material.mainTexture);
            EditorUtility.SetDirty(material);
            AssetDatabase.SaveAssets();

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            AssertEncryptedMaterial(encryptedMaterial);
            AssertPoiyomiShaderWasInjected(encryptedMaterial.shader);
            Assert.That(encryptedMaterial.shader.isSupported, Is.True, "Encrypted shader should compile: " + encryptedMaterial.shader.name);

            string shaderData = File.ReadAllText(AssetDatabase.GetAssetPath(encryptedMaterial.shader));
            Assert.That(shaderData, Does.Contain("rimColor = _ShellMainColor;"));
            Assert.That(shaderData, Does.Contain("rim2Color = _ShellMainColor;"));
            Assert.That(Regex.IsMatch(shaderData, @"rim2?Color = [^;\r\n]*_Rim2?Tex\b"), Is.False, "The rim textures must not be sampled.");
        }

        [Test]
        public void PoiyomiInjectedShader_IsReusedOnlyWithTheSameFilter()
        {
            Fixture fixture = CreateFixture("PoiyomiFilterReuse", FindSupportedShader(".poiyomi/Poiyomi Toon"));
            AssetManager.GetInstance().LockShader(fixture.Material);

            Shader Encrypt(ShellProtectorTextureFilter filter)
            {
                fixture.Protector.materialOptions[fixture.Material] = new ShellProtector.MatOption { Filter = (int)filter };
                fixture.Protector.SaveMatOption();
                GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
                sceneObjects.Add(encryptedAvatar);
                Shader injected = GetBodyMaterial(encryptedAvatar).shader;
                bool bilinear = File.ReadAllText(AssetDatabase.GetAssetPath(injected)).Contains("= DecryptTextureBilinear(");
                Assert.That(bilinear, Is.EqualTo(filter == ShellProtectorTextureFilter.Bilinear), "The shader must use the chosen filter: " + filter);
                return injected;
            }

            Encrypt(ShellProtectorTextureFilter.Bilinear);
            Shader point = Encrypt(ShellProtectorTextureFilter.Point);
            Assert.That(fixture.Protector.FindInjectedShader(fixture.Material, (int)ShellProtectorTextureFilter.Point), Is.EqualTo(point));
            Assert.That(fixture.Protector.FindInjectedShader(fixture.Material, (int)ShellProtectorTextureFilter.Bilinear), Is.Null);

            // A reused file isn't written again.
            string path = AssetDatabase.GetAssetPath(point);
            System.DateTime written = File.GetLastWriteTimeUtc(path);
            string unused = Path.GetDirectoryName(Path.GetDirectoryName(path)).Replace('\\', '/') + "/Unused";
            TestAssetScope.EnsureFolder(unused);
            Assert.That(AssetDatabase.GetAssetPath(Encrypt(ShellProtectorTextureFilter.Point)), Is.EqualTo(path));
            Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(written), "The same filter should reuse the shader.");
            Assert.That(AssetDatabase.IsValidFolder(unused), Is.False, "Cleaning the output folder should delete the shaders the build doesn't use.");
        }

        [Test]
        public void PoiyomiEncryptedMaterial_WithTamperedKey_RendersCorruptedOutput()
        {
            Shader shader = FindSupportedShader(".poiyomi/Poiyomi Toon");
            Fixture fixture = CreateFixture("PoiyomiTamperedKey", shader);
            Color32[] reference = RenderMaterial(fixture.Material);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            Mesh encryptedMesh = GetBodyMesh(encryptedAvatar);
            AssertEncryptedMaterial(encryptedMaterial);
            AssertPoiyomiShaderWasInjected(encryptedMaterial.shader);

            EncryptedHistory history = AssetDatabase.LoadAssetAtPath<EncryptedHistory>(OutputPaths.HistoryPath(TestAssetScope.GeneratedRoot));
            ShaderSecrets secrets = history.GetTextureSecrets((Texture2D)fixture.Material.mainTexture);
            AssertTamperedKeyRendersCorruptedOutput(encryptedMaterial, encryptedMesh, reference, "Poiyomi", secrets);
        }

        [TestCase("lilToon")]
        [TestCase(".poiyomi/Poiyomi Toon")]
        public void EncryptedMaterial_WithoutMeshUv7Secret_FailsToDecryptOnPlainQuad(string shaderName)
        {
            Shader shader = FindSupportedShader(shaderName);
            Fixture fixture = CreateFixture("MeshSecretCheck", shader);
            // Force a solid black fallback so failed UV7 verification is unmistakably distinct from the pattern texture.
            SetSerializedField(fixture.Protector, "fallback", (int)ShellProtectorFallback.Black);
            Color32[] reference = RenderMaterial(fixture.Material);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            Mesh encryptedMesh = GetBodyMesh(encryptedAvatar);
            ApplyUserKey(encryptedMaterial, fixture.Protector);

            Color32[] withMesh = RenderMaterial(encryptedMaterial, encryptedMesh);
            Color32[] onPlainQuad = RenderMaterial(encryptedMaterial, null);

            AssertRenderedRgbClose(reference, withMesh, shaderName + " with avatar UV7 mesh");
            AssertRenderedRgbDifferent(reference, onPlainQuad, shaderName + " on plain quad without UV7 secret");
        }

        [TestCase("lilToon", ShellProtectorTextureFilter.Point)]
        [TestCase("lilToon", ShellProtectorTextureFilter.Bilinear)]
        [TestCase(".poiyomi/Poiyomi Toon", ShellProtectorTextureFilter.Point)]
        [TestCase(".poiyomi/Poiyomi Toon", ShellProtectorTextureFilter.Bilinear)]
        public void Bc7EncryptedMaterial_RendersLikeOriginal(string shaderName, ShellProtectorTextureFilter filter)
        {
            Shader shader = FindSupportedShader(shaderName);
            Fixture fixture = CreateFixture("Bc7Smoke", shader, TextureFormat.BC7);
            SetSerializedField(fixture.Protector, "filter", (int)filter);
            fixture.Material.mainTexture.filterMode = filter == ShellProtectorTextureFilter.Point ? FilterMode.Point : FilterMode.Bilinear;
            Color32[] reference = RenderMaterial(fixture.Material);

            GameObject encryptedAvatar = fixture.Protector.Encrypt(false);
            sceneObjects.Add(encryptedAvatar);

            Material encryptedMaterial = GetBodyMaterial(encryptedAvatar);
            Assert.That(encryptedMaterial.shader.isSupported, Is.True, "Encrypted shader should be supported: " + encryptedMaterial.shader.name);
            Assert.That(encryptedMaterial.IsKeywordEnabled(ShaderProperties.ChachaKeyword), Is.True);
            Assert.That(encryptedMaterial.IsKeywordEnabled(ShaderProperties.Format0Keyword), Is.True, "BC7 enables both format keywords.");
            Assert.That(encryptedMaterial.IsKeywordEnabled(ShaderProperties.Format1Keyword), Is.True, "BC7 enables both format keywords.");
            Assert.That(encryptedMaterial.IsKeywordEnabled(ShaderProperties.PointKeyword), Is.EqualTo(filter == ShellProtectorTextureFilter.Point));
            Assert.That(encryptedMaterial.GetVector(ShaderProperties.SourceTexelSize).z, Is.EqualTo(TextureSize), "The BC7 layout must be stored in the material.");
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            var atlas = (Texture2D)encryptedMaterial.GetTexture(obf.EncryptTexture0);
            Assert.That(atlas.GetRawTextureData().Length, Is.LessThan(TextureSize * TextureSize * 4), "The atlas must stay smaller than RGBA32.");

            Mesh encryptedMesh = GetBodyMesh(encryptedAvatar);
            ApplyUserKey(encryptedMaterial, fixture.Protector);
            Color32[] actual = RenderMaterial(encryptedMaterial, encryptedMesh);
            AssertRenderedRgbClose(reference, actual, "BC7 " + shaderName + " " + filter);
        }

        private Fixture CreateFixture(string name, Shader shader, TextureFormat format = TextureFormat.RGBA32)
        {
            Texture2D texture = CreateSrgbPatternTexture(TextureSize, TextureSize, true);
            if (format == TextureFormat.BC7)
            {
                EditorUtility.CompressTexture(texture, TextureFormat.BC7, TextureCompressionQuality.Normal);
                texture.Apply(false, false);
            }
            texture.name = name + "Texture";
            string texturePath = TestAssetScope.CreateAsset(texture, name + "/texture.asset");
            texture = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath);

            Material material = new Material(shader);
            material.name = name + "Material";
            material.mainTexture = texture;
            if (material.HasProperty("_Color"))
                material.SetColor("_Color", Color.white);

            string materialPath = TestAssetScope.CreateAsset(material, name + "/material.mat");
            material = AssetDatabase.LoadAssetAtPath<Material>(materialPath);

            Mesh mesh = TestAssetScope.CreateBlendShapeQuadMesh();
            string meshPath = TestAssetScope.CreateAsset(mesh, name + "/mesh.asset");
            mesh = AssetDatabase.LoadAssetAtPath<Mesh>(meshPath);

            AnimatorController fx = CreateFxController(name);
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

            ShellProtector protector = avatar.AddComponent<ShellProtector>();
            protector.Descriptor = descriptor;
            protector.AssetDir = TestAssetScope.GeneratedRoot;
            SetSerializedField(protector, "gameObjectList", new List<GameObject> { avatar });
            SetSerializedField(protector, "algorithm", (int)ShellProtectorAlgorithm.Chacha);
            SetSerializedField(protector, "filter", (int)ShellProtectorTextureFilter.Bilinear);
            SetSerializedField(protector, "fallback", (int)ShellProtectorFallback.Size32);
            SetSerializedField(protector, "syncSize", 1);
            protector.Init();

            return new Fixture
            {
                Avatar = avatar,
                Protector = protector,
                Material = material
            };
        }

        internal static Shader FindSupportedShader(string shaderName)
        {
            Shader shader = Shader.Find(shaderName);
            if (shader == null)
                Assert.Ignore(shaderName + " shader was not found.");
            if (!shader.isSupported)
                Assert.Ignore(shaderName + " shader is not supported or failed to compile.");
            return shader;
        }

        internal static Texture2D CreateSrgbPatternTexture(int width, int height, bool alpha)
        {
            Texture2D texture = new Texture2D(width, height, TextureFormat.RGBA32, true, false);
            Color32[] pixels = new Color32[width * height];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    byte r = (byte)((x * 17 + y * 3) & 0xFF);
                    byte g = (byte)((x * 5 + y * 29) & 0xFF);
                    byte b = (byte)((x * 11 + y * 7 + 31) & 0xFF);
                    byte a = alpha ? (byte)(64 + ((x * 13 + y * 19) & 0x7F)) : (byte)255;
                    pixels[y * width + x] = new Color32(r, g, b, a);
                }
            }

            texture.SetPixels32(pixels);
            texture.Apply(true, false);
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapMode = TextureWrapMode.Repeat;
            return texture;
        }

        internal static AnimatorController CreateFxController(string name)
        {
            string dir = TestAssetScope.GeneratedRoot + "/" + name;
            TestAssetScope.EnsureFolder(dir);
            AnimatorController controller = AnimatorController.CreateAnimatorControllerAtPath(dir + "/fx.controller");
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            return AssetDatabase.LoadAssetAtPath<AnimatorController>(dir + "/fx.controller");
        }

        internal static ScriptableObject CreateExpressionParameters(string name)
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

        private static Material GetBodyMaterial(GameObject avatar)
        {
            Assert.That(avatar, Is.Not.Null);
            Transform body = avatar.transform.Find("Body");
            Assert.That(body, Is.Not.Null);
            SkinnedMeshRenderer renderer = body.GetComponent<SkinnedMeshRenderer>();
            Assert.That(renderer, Is.Not.Null);
            Assert.That(renderer.sharedMaterial, Is.Not.Null);
            return renderer.sharedMaterial;
        }

        static void AssertRepackedUvs(Mesh original, Mesh mesh)
        {
            // A changed vertex order alone would also change mesh.uv.
            var before = original.uv;
            var after = mesh.uv;
            CollectionAssert.AreNotEqual(original.triangles.Select(i => before[i]), mesh.triangles.Select(i => after[i]));
        }

        private static Mesh GetBodyMesh(GameObject avatar)
        {
            Transform body = avatar.transform.Find("Body");
            Assert.That(body, Is.Not.Null);
            SkinnedMeshRenderer renderer = body.GetComponent<SkinnedMeshRenderer>();
            Assert.That(renderer, Is.Not.Null);
            Assert.That(renderer.sharedMesh, Is.Not.Null);
            return renderer.sharedMesh;
        }

        private static void AssertEncryptedMaterial(Material material)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Assert.That(material, Is.Not.Null);
            Assert.That(material.shader, Is.Not.Null);
            Assert.That(material.shader.isSupported, Is.True, "Encrypted shader should be supported: " + material.shader.name);
            Assert.That(material.GetTexture(obf.EncryptTexture0), Is.Not.Null);
            Assert.That(material.GetTexture(obf.MipTexture), Is.Not.Null);
            Assert.That(material.HasProperty(ShaderProperties.KeyPrefix + "0"), Is.False);
            Assert.That(material.IsKeywordEnabled(ShaderProperties.ChachaKeyword), Is.True, "Encrypted material should enable Chacha keyword.");
            Assert.That(material.IsKeywordEnabled(ShaderProperties.Format1Keyword), Is.True, "Encrypted material should enable RGBA format keyword.");
            Assert.That(material.IsKeywordEnabled(ShaderProperties.Format0Keyword), Is.False, "Encrypted material should not enable RGB format keyword.");
        }

        internal static void AssertPoiyomiShaderWasInjected(Shader shader)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            string path = AssetDatabase.GetAssetPath(shader).Replace('\\', '/');
            Assert.That(path, Does.StartWith(TestAssetScope.GeneratedRoot));
            string shaderData = File.ReadAllText(path);
            Assert.That(shaderData, Does.Contain("//ShellProtect"));
            Assert.That(shaderData, Does.Contain("Protector.cginc"));
            Assert.That(shaderData, Does.Contain("#define _SHELL_PROTECTOR_SECRETS"));
            Assert.That(shaderData, Does.Contain("#define _SHELL_PROTECTOR_OBFUSCATION"));
            Assert.That(shaderData, Does.Contain(obf.EncryptTexture0));
            Assert.That(shaderData, Does.Contain(obf.MipTexture));
        }

        private static void AssertTamperedKeyRendersCorruptedOutput(Material encryptedMaterial, Mesh encryptedMesh, Color32[] reference, string label, ShaderSecrets secrets)
        {
            Material fallbackProbe = null;
            Material tamperedProbe = null;

            try
            {
                fallbackProbe = CreateFallbackProbe(encryptedMaterial);
                tamperedProbe = CreateTamperedKeyProbe(encryptedMaterial, MeshSecretBinder.ReadFromMesh(encryptedMesh), secrets);

                Color32[] fallback = RenderMaterial(fallbackProbe, encryptedMesh);
                Color32[] tampered = RenderMaterial(tamperedProbe, encryptedMesh);

                AssertRenderedRgbDifferent(reference, tampered, label + " tampered output should differ from the original");
                AssertRenderedRgbDifferent(fallback, tampered, label + " tampered output should differ from fallback");
            }
            finally
            {
                if (fallbackProbe != null)
                    Object.DestroyImmediate(fallbackProbe);
                if (tamperedProbe != null)
                    Object.DestroyImmediate(tamperedProbe);
            }
        }

        private static Material CreateFallbackProbe(Material encryptedMaterial)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            Material fallbackProbe = new Material(encryptedMaterial);
            fallbackProbe.name = encryptedMaterial.name + "FallbackProbe";
            fallbackProbe.SetInteger(obf.PasswordHash, fallbackProbe.GetInteger(obf.PasswordHash) ^ 0x5A5A5A5A);
            return fallbackProbe;
        }

        private static Material CreateTamperedKeyProbe(Material encryptedMaterial, uint meshSecret, ShaderSecrets secrets)
        {
            Material tamperedProbe = new Material(encryptedMaterial);
            tamperedProbe.name = encryptedMaterial.name + "TamperedKeyProbe";

            byte[] key = ReadKeyBytes(tamperedProbe);
            key[0] = (byte)(key[0] ^ 0x5A);
            ApplyKeyBytes(tamperedProbe, key, meshSecret, secrets);
            return tamperedProbe;
        }

        // The encrypted material stores only the fixed key bytes. In game the OSC program sets the user key bytes
        // through the animator, and in the editor ShellProtectorTester does, so the test does the same.
        internal static void ApplyUserKey(Material material, ShellProtector protector)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            byte[] key = protector.GetKeyBytes();
            for (int i = 16 - ShellProtector.KeySize; i < 16; i++)
                material.SetFloat(obf.GetKeyProperty(i), obf.EncodeKeyValue(i, key[i]));
        }

        private static byte[] ReadKeyBytes(Material material)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            byte[] key = new byte[16];
            for (int i = 0; i < key.Length; i++)
                key[i] = obf.DecodeKeyValue(i, material.GetFloat(obf.GetKeyProperty(i)));
            return key;
        }

        private static void ApplyKeyBytes(Material material, byte[] key, uint meshSecret, ShaderSecrets secrets)
        {
            ShaderObfuscation obf = LilToonShaders.GetObfuscation();
            for (int i = 0; i < key.Length; i++)
                material.SetFloat(obf.GetKeyProperty(i), obf.EncodeKeyValue(i, key[i]));

            uint hashMagic = unchecked((uint)material.GetInteger(obf.HashMagic));
            uint passwordHash = KeyGenerator.SimpleHash(MeshSecretBinder.MixKey(key, meshSecret), hashMagic, secrets);
            material.SetInteger(obf.PasswordHash, unchecked((int)passwordHash));
        }

        internal static Color32[] RenderMaterial(Material material, Mesh secretMesh = null, Mesh geometry = null)
        {
            GameObject subject = null;
            Mesh quadCopy = null;
            GameObject cameraObject = null;
            GameObject lightObject = null;
            Camera camera = null;
            RenderTexture target = null;
            Texture2D readback = null;
            RenderTexture previous = RenderTexture.active;
            AmbientMode previousAmbientMode = RenderSettings.ambientMode;
            Color previousAmbientLight = RenderSettings.ambientLight;
            bool previousAsync = ShaderUtil.allowAsyncCompilation;

            try
            {
                // A variant that is still compiling renders with Unity's cyan placeholder, so a shader generated by the test
                // has to be compiled before the first draw.
                ShaderUtil.allowAsyncCompilation = false;
                subject = GameObject.CreatePrimitive(PrimitiveType.Quad);
                subject.layer = RenderLayer;
                subject.transform.position = Vector3.zero;
                subject.transform.localScale = new Vector3(1.1f, 1.1f, 1f);
                Object.DestroyImmediate(subject.GetComponent<Collider>());
                if (geometry != null) subject.GetComponent<MeshFilter>().sharedMesh = geometry;
                if (secretMesh != null)
                {
                    uint meshSecret = MeshSecretBinder.ReadFromMesh(secretMesh);
                    MeshFilter filter = subject.GetComponent<MeshFilter>();
                    quadCopy = Object.Instantiate(filter.sharedMesh);
                    MeshSecretBinder.ApplyToMesh(quadCopy, meshSecret);
                    filter.sharedMesh = quadCopy;
                }
                MeshRenderer renderer = subject.GetComponent<MeshRenderer>();
                renderer.sharedMaterial = material;

                cameraObject = new GameObject("ShellProtectorRenderCamera");
                camera = cameraObject.AddComponent<Camera>();
                cameraObject.transform.position = new Vector3(0f, 0f, -2f);
                cameraObject.transform.rotation = Quaternion.identity;
                camera.orthographic = true;
                camera.orthographicSize = 0.55f;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.cullingMask = 1 << RenderLayer;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 10f;

                lightObject = new GameObject("ShellProtectorRenderLight");
                lightObject.layer = RenderLayer;
                Light light = lightObject.AddComponent<Light>();
                light.type = LightType.Directional;
                light.color = Color.white;
                light.intensity = 1f;
                light.cullingMask = 1 << RenderLayer;
                lightObject.transform.rotation = Quaternion.Euler(35f, 30f, 0f);

                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = Color.white;

                target = new RenderTexture(RenderSize, RenderSize, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                target.Create();
                camera.targetTexture = target;
                camera.Render();

                RenderTexture.active = target;
                readback = new Texture2D(RenderSize, RenderSize, TextureFormat.RGBA32, false, true);
                readback.ReadPixels(new Rect(0, 0, RenderSize, RenderSize), 0, 0);
                readback.Apply(false, false);
                return readback.GetPixels32();
            }
            finally
            {
                RenderSettings.ambientMode = previousAmbientMode;
                RenderSettings.ambientLight = previousAmbientLight;
                ShaderUtil.allowAsyncCompilation = previousAsync;
                RenderTexture.active = previous;

                if (camera != null)
                    camera.targetTexture = null;
                if (target != null)
                    target.Release();
                if (target != null)
                    Object.DestroyImmediate(target);
                if (readback != null)
                    Object.DestroyImmediate(readback);
                if (subject != null)
                    Object.DestroyImmediate(subject);
                if (quadCopy != null)
                    Object.DestroyImmediate(quadCopy);
                if (cameraObject != null)
                    Object.DestroyImmediate(cameraObject);
                if (lightObject != null)
                    Object.DestroyImmediate(lightObject);
            }
        }

        internal static void AssertRenderedRgbClose(Color32[] expected, Color32[] actual, string label)
        {
            Assert.That(actual.Length, Is.EqualTo(expected.Length));

            int compared = 0;
            long totalDifference = 0;
            for (int y = 8; y < RenderSize - 8; y++)
            {
                for (int x = 8; x < RenderSize - 8; x++)
                {
                    int i = y * RenderSize + x;
                    AssertChannelClose(expected[i].r, actual[i].r, label, i, "r");
                    AssertChannelClose(expected[i].g, actual[i].g, label, i, "g");
                    AssertChannelClose(expected[i].b, actual[i].b, label, i, "b");
                    totalDifference += AbsDiff(expected[i].r, actual[i].r);
                    totalDifference += AbsDiff(expected[i].g, actual[i].g);
                    totalDifference += AbsDiff(expected[i].b, actual[i].b);
                    compared += 3;
                }
            }

            double averageDifference = (double)totalDifference / compared;
            Assert.That(averageDifference, Is.LessThanOrEqualTo(AverageChannelTolerance), label + " average RGB difference");
        }

        private static void AssertRenderedRgbDifferent(Color32[] expected, Color32[] actual, string label)
        {
            Assert.That(actual.Length, Is.EqualTo(expected.Length));
            double averageDifference = CalculateAverageRgbDifference(expected, actual);
            Assert.That(averageDifference, Is.GreaterThanOrEqualTo(CorruptedAverageChannelDifference), label + " average RGB difference");
        }

        private static double CalculateAverageRgbDifference(Color32[] expected, Color32[] actual)
        {
            long totalDifference = 0;
            int compared = 0;
            for (int y = 8; y < RenderSize - 8; y++)
            {
                for (int x = 8; x < RenderSize - 8; x++)
                {
                    int i = y * RenderSize + x;
                    totalDifference += AbsDiff(expected[i].r, actual[i].r);
                    totalDifference += AbsDiff(expected[i].g, actual[i].g);
                    totalDifference += AbsDiff(expected[i].b, actual[i].b);
                    compared += 3;
                }
            }

            return (double)totalDifference / compared;
        }

        private static void AssertChannelClose(byte expected, byte actual, string label, int pixel, string channel)
        {
            int difference = AbsDiff(expected, actual);
            if (difference > ChannelTolerance)
                Assert.Fail("{0} pixel {1} channel {2} differs. Expected {3}, Actual {4}, Difference {5}", label, pixel, channel, expected, actual, difference);
        }

        private static int AbsDiff(byte a, byte b)
        {
            return a > b ? a - b : b - a;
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
