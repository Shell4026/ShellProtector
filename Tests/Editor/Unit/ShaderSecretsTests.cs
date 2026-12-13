#if UNITY_EDITOR
using System.Linq;
using NUnit.Framework;
using UnityEngine;

namespace Shell.Protector.Tests.Unit
{
    public class ShaderSecretsTests
    {
        [Test]
        public void None_LeavesKeyAndChachaConstantsUnchanged()
        {
            ShaderSecrets none = ShaderSecrets.None;

            Assert.That(none.MaskKey(TestKeys.Default), Is.EqualTo(TestKeys.Default));
            Assert.That(none.ChachaConstants, Is.EqualTo(Chacha20.StandardConstants));
        }

        [Test]
        public void MaskKey_XorsTheMaskAsLittleEndianWords()
        {
            byte[] masked = TestKeys.Secrets.MaskKey(new byte[16]);

            Assert.That(TestKeys.ToHex(masked), Is.EqualTo("b979379e157c4a7fbb49d09491f44525"));
        }

        [Test]
        public void ToDefines_WritesGuardedMacros()
        {
            Assert.That(TestKeys.Secrets.ToDefines(), Is.EqualTo(
                "#ifndef _SHELL_PROTECTOR_SECRETS\n" +
                "#define _SHELL_PROTECTOR_SECRETS\n" +
                "#define _SHELL_PROTECTOR_KEY_MASK0 0x9e3779b9u\n" +
                "#define _SHELL_PROTECTOR_KEY_MASK1 0x7f4a7c15u\n" +
                "#define _SHELL_PROTECTOR_KEY_MASK2 0x94d049bbu\n" +
                "#define _SHELL_PROTECTOR_KEY_MASK3 0x2545f491u\n" +
                "#define _SHELL_PROTECTOR_CHACHA_C0 0x1b873593u\n" +
                "#define _SHELL_PROTECTOR_CHACHA_C1 0xcc9e2d51u\n" +
                "#define _SHELL_PROTECTOR_CHACHA_C2 0x85ebca6bu\n" +
                "#define _SHELL_PROTECTOR_CHACHA_C3 0xc2b2ae35u\n" +
                "#endif\n"));
        }

        [Test]
        public void Generate_ReturnsDifferentValidSecrets()
        {
            ShaderSecrets first = ShaderSecrets.Generate();
            ShaderSecrets second = ShaderSecrets.Generate();

            Assert.That(first.IsValid, Is.True);
            Assert.That(first.ChachaConstants.Distinct().Count(), Is.EqualTo(ShaderSecrets.WordCount));
            Assert.That(first.Matches(second), Is.False);
        }

        [Test]
        public void Matches_ComparesValues()
        {
            Assert.That(TestKeys.Secrets.Matches(TestKeys.Secrets), Is.True);
            Assert.That(TestKeys.Secrets.Matches(ShaderSecrets.None), Is.False);
            Assert.That(TestKeys.Secrets.Matches(null), Is.False);
        }

        [Test]
        public void JsonRoundTrip_KeepsValues()
        {
            ShaderSecrets loaded = JsonUtility.FromJson<ShaderSecrets>(JsonUtility.ToJson(TestKeys.Secrets));

            Assert.That(loaded.Matches(TestKeys.Secrets), Is.True);
        }

        [Test]
        public void Chacha20_WithOtherConstants_ChangesKeystreamAndRoundTrips()
        {
            uint[] key = { 1, 2, 3, 4 };
            uint[] data = Enumerable.Range(0, 32).Select(i => (uint)i).ToArray();
            var standard = new Chacha20();
            var custom = new Chacha20 { Constants = TestKeys.Secrets.ChachaConstants };

            uint[] encrypted = custom.Encrypt(data, key);

            Assert.That(encrypted, Is.Not.EqualTo(standard.Encrypt(data, key)));
            Assert.That(custom.Decrypt(encrypted, key), Is.EqualTo(data));
        }

        [Test]
        public void SimpleHash_MixesSecretsAndPreservesNoneVector()
        {
            uint plain = KeyGenerator.SimpleHash(TestKeys.Default, 0x12345678u);
            uint none = KeyGenerator.SimpleHash(TestKeys.Default, 0x12345678u, ShaderSecrets.None);
            uint secret = KeyGenerator.SimpleHash(TestKeys.Default, 0x12345678u, TestKeys.Secrets);

            Assert.That(none, Is.EqualTo(plain));
            Assert.That(secret, Is.Not.EqualTo(plain));
        }

        [Test]
        public void ShaderObfuscation_GeneratesUniqueNamesPermutationAndJsonRoundTrips()
        {
            ShaderObfuscation obf = ShaderObfuscation.Generate();

            Assert.That(obf.IsValid, Is.True);
            var keyNames = Enumerable.Range(0, ShaderObfuscation.KeyCount).Select(obf.GetKeyProperty).ToArray();
            var decoyNames = Enumerable.Range(0, ShaderObfuscation.DecoyCount).Select(obf.GetDecoyKeyProperty).ToArray();
            Assert.That(keyNames.Distinct().Count(), Is.EqualTo(ShaderObfuscation.KeyCount));
            Assert.That(decoyNames.Distinct().Count(), Is.EqualTo(ShaderObfuscation.DecoyCount));
            Assert.That(keyNames.Intersect(decoyNames), Is.Empty);
            Assert.That(keyNames.Any(n => n.StartsWith("_Key")), Is.False);

            ShaderObfuscation loaded = JsonUtility.FromJson<ShaderObfuscation>(JsonUtility.ToJson(obf));
            Assert.That(loaded.Matches(obf), Is.True);
        }

        [Test]
        public void PolymorphicSecrets_GenerateDistinctCipherAndRoundTripJson()
        {
            ShaderSecrets poly = ShaderSecrets.Generate();
            Assert.That(poly.IsValid, Is.True);
            Assert.That(poly.IsPolymorphic, Is.True);
            Assert.That(poly.ToDefines(), Does.Contain("#define _SHELL_PROTECTOR_POLY"));
            Assert.That(poly.ToDefines(), Does.Contain("#define _SHELL_CHACHA_COUNTER"));

            ShaderSecrets loaded = JsonUtility.FromJson<ShaderSecrets>(JsonUtility.ToJson(poly));
            Assert.That(loaded.Matches(poly), Is.True);

            uint[] key = { 1, 2, 3, 4 };
            uint[] data = Enumerable.Range(0, 32).Select(i => (uint)(i * 17 + 3)).ToArray();
            var standard = new Chacha20();
            var polymorphic = new Chacha20();
            poly.ConfigureChacha(polymorphic);

            uint[] encrypted = polymorphic.Encrypt(data, key);
            Assert.That(encrypted, Is.Not.EqualTo(standard.Encrypt(data, key)));
            Assert.That(polymorphic.Decrypt(encrypted, key), Is.EqualTo(data));
        }

        [Test]
        public void MeshSecretBinder_RoundTripsUv7AndMixesKey()
        {
            uint secret = MeshSecretBinder.GenerateSecret();
            Assert.That(secret, Is.Not.EqualTo(0u));
            Assert.That(MeshSecretBinder.DecodeUv(MeshSecretBinder.EncodeUv(secret)), Is.EqualTo(secret));

            byte[] mixed = MeshSecretBinder.MixKey(TestKeys.Default, secret);
            Assert.That(mixed, Is.Not.EqualTo(TestKeys.Default));
            Assert.That(MeshSecretBinder.MixKey(mixed, secret), Is.EqualTo(TestKeys.Default));
            Assert.That(MeshSecretBinder.MixKey(TestKeys.Default, 0u), Is.EqualTo(TestKeys.Default));
        }
    }
}
#endif
