#if UNITY_EDITOR
using System;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Shell.Protector
{
    // Values compiled into a generated shader instead of stored in its materials: a mask XORed into the four key words
    // and the four ChaCha constant words. The material and the captured key parameters are then not enough to decrypt
    // a texture offline; the values have to be dug out of each shader's bytecode.
    // Protector.cginc reads them from the macros that ToDefines writes. A shader without them uses None.
    [Serializable]
    public sealed class ShaderSecrets
    {
        public const int WordCount = 4;

        static readonly int[][] RotationSets =
        {
            new[] { 16, 12, 8, 7 },
            new[] { 16, 11, 8, 7 },
            new[] { 16, 13, 9, 7 },
            new[] { 15, 12, 8, 7 },
            new[] { 17, 12, 9, 7 },
            new[] { 16, 12, 9, 7 },
            new[] { 15, 11, 8, 7 },
            new[] { 16, 13, 8, 6 }
        };

        [SerializeField] uint[] keyMask;
        [SerializeField] uint[] chachaConstants;
        // Polymorphic ChaCha structure parameters. Zero/empty in legacy serialized data means standard ChaCha6.
        [SerializeField] bool polymorphic;
        [SerializeField] uint counterBase = 1u;
        [SerializeField] int[] keyRow1Order;
        [SerializeField] int[] keyRow2Order;
        [SerializeField] int[] rotations;
        [SerializeField] bool diagonalFirst;
        [SerializeField] int diagShift;
        [SerializeField] int streamXor;
        [SerializeField] int streamAdd;

        // For Unity's serializer and JsonUtility.
        ShaderSecrets()
        {
        }

        public ShaderSecrets(uint[] keyMask, uint[] chachaConstants)
        {
            if (keyMask == null || keyMask.Length != WordCount)
                throw new ArgumentException("The key mask must have " + WordCount + " words.", nameof(keyMask));
            if (chachaConstants == null || chachaConstants.Length != WordCount)
                throw new ArgumentException("The ChaCha constants must have " + WordCount + " words.", nameof(chachaConstants));

            this.keyMask = (uint[])keyMask.Clone();
            this.chachaConstants = (uint[])chachaConstants.Clone();
            counterBase = 1u;
        }

        public static ShaderSecrets None => new ShaderSecrets(new uint[WordCount], Chacha20.StandardConstants);

        // False for a field that Unity deserialized from data saved before it existed.
        public bool IsValid => keyMask != null && keyMask.Length == WordCount && chachaConstants != null && chachaConstants.Length == WordCount
            && (!polymorphic || (keyRow1Order != null && keyRow1Order.Length == WordCount
                && keyRow2Order != null && keyRow2Order.Length == WordCount
                && rotations != null && rotations.Length == WordCount));

        public uint[] KeyMask => (uint[])keyMask.Clone();
        public uint[] ChachaConstants => (uint[])chachaConstants.Clone();
        public bool IsPolymorphic => polymorphic;

        public void ConfigureChacha(Chacha20 chacha)
        {
            chacha.Constants = ChachaConstants;
            if (!polymorphic)
            {
                chacha.CounterBase = 1u;
                chacha.KeyRow1Order = new[] { 0, 1, 2, 3 };
                chacha.KeyRow2Order = new[] { 0, 1, 2, 3 };
                chacha.Rotations = new[] { 16, 12, 8, 7 };
                chacha.DiagonalFirst = false;
                chacha.DiagShift = 0;
                chacha.StreamXor = 0;
                chacha.StreamAdd = 0;
                return;
            }

            chacha.CounterBase = counterBase;
            chacha.KeyRow1Order = (int[])keyRow1Order.Clone();
            chacha.KeyRow2Order = (int[])keyRow2Order.Clone();
            chacha.Rotations = (int[])rotations.Clone();
            chacha.DiagonalFirst = diagonalFirst;
            chacha.DiagShift = diagShift;
            chacha.StreamXor = streamXor;
            chacha.StreamAdd = streamAdd;
        }

        public static ShaderSecrets Generate()
        {
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            {
                uint[] mask = RandomWords(random);
                uint[] constants;
                // Distinct constants keep the four columns of the ChaCha state from starting out equal.
                do
                    constants = RandomWords(random);
                while (HasDuplicate(constants));

                var secrets = new ShaderSecrets(mask, constants)
                {
                    polymorphic = true,
                    counterBase = RandomUInt(random) | 1u,
                    keyRow1Order = RandomPermutation4(random),
                    keyRow2Order = RandomPermutation4(random),
                    rotations = (int[])RotationSets[RandomInt(random, RotationSets.Length)].Clone(),
                    diagonalFirst = RandomInt(random, 2) == 1,
                    diagShift = RandomInt(random, 2),
                    streamXor = RandomInt(random, 16),
                    streamAdd = RandomInt(random, 16)
                };
                return secrets;
            }
        }

        // Key words are little-endian, so masking the key bytes equals XORing the mask into the key words in the shader.
        public byte[] MaskKey(byte[] key)
        {
            byte[] masked = (byte[])key.Clone();
            for (int i = 0; i < masked.Length && i < WordCount * 4; ++i)
                masked[i] ^= (byte)(keyMask[i / 4] >> (i % 4 * 8));
            return masked;
        }

        public bool Matches(ShaderSecrets other)
        {
            if (other == null || !IsValid || !other.IsValid)
                return false;
            if (polymorphic != other.polymorphic)
                return false;
            for (int i = 0; i < WordCount; ++i)
            {
                if (keyMask[i] != other.keyMask[i] || chachaConstants[i] != other.chachaConstants[i])
                    return false;
            }
            if (!polymorphic)
                return true;
            if (counterBase != other.counterBase || diagonalFirst != other.diagonalFirst ||
                diagShift != other.diagShift || streamXor != other.streamXor || streamAdd != other.streamAdd)
                return false;
            for (int i = 0; i < WordCount; ++i)
            {
                if (keyRow1Order[i] != other.keyRow1Order[i] || keyRow2Order[i] != other.keyRow2Order[i] || rotations[i] != other.rotations[i])
                    return false;
            }
            return true;
        }

        // Guarded so a shader that includes it once per pass, or next to another copy, still compiles.
        public string ToDefines()
        {
            var builder = new StringBuilder();
            builder.Append("#ifndef _SHELL_PROTECTOR_SECRETS\n");
            builder.Append("#define _SHELL_PROTECTOR_SECRETS\n");
            for (int i = 0; i < WordCount; ++i)
                builder.AppendFormat("#define _SHELL_PROTECTOR_KEY_MASK{0} 0x{1:x8}u\n", i, keyMask[i]);
            for (int i = 0; i < WordCount; ++i)
                builder.AppendFormat("#define _SHELL_PROTECTOR_CHACHA_C{0} 0x{1:x8}u\n", i, chachaConstants[i]);
            if (polymorphic)
            {
                builder.Append("#define _SHELL_PROTECTOR_POLY\n");
                builder.AppendFormat("#define _SHELL_CHACHA_COUNTER 0x{0:x8}u\n", counterBase);
                for (int i = 0; i < WordCount; ++i)
                    builder.AppendFormat("#define _SHELL_CHACHA_R{0} {1}u\n", i, rotations[i]);
                for (int i = 0; i < WordCount; ++i)
                    builder.AppendFormat("#define _SHELL_CHACHA_K1_{0} {1}\n", i, keyRow1Order[i]);
                for (int i = 0; i < WordCount; ++i)
                    builder.AppendFormat("#define _SHELL_CHACHA_K2_{0} {1}\n", i, keyRow2Order[i]);
                builder.AppendFormat("#define _SHELL_CHACHA_DIAG_FIRST {0}\n", diagonalFirst ? 1 : 0);
                builder.AppendFormat("#define _SHELL_CHACHA_DIAG_SHIFT {0}\n", diagShift);
                for (int i = 0; i < 16; ++i)
                    builder.AppendFormat("#define _SHELL_CHACHA_S{0} {1}\n", i, ((i ^ streamXor) + streamAdd) & 15);
            }
            builder.Append("#endif\n");
            return builder.ToString();
        }

        static uint RandomUInt(RandomNumberGenerator random)
        {
            byte[] bytes = new byte[4];
            random.GetBytes(bytes);
            return BitConverter.ToUInt32(bytes, 0);
        }

        static int RandomInt(RandomNumberGenerator random, int maxExclusive)
        {
            return (int)(RandomUInt(random) % (uint)maxExclusive);
        }

        static int[] RandomPermutation4(RandomNumberGenerator random)
        {
            int[] perm = { 0, 1, 2, 3 };
            for (int i = perm.Length - 1; i > 0; --i)
            {
                int j = RandomInt(random, i + 1);
                int tmp = perm[i];
                perm[i] = perm[j];
                perm[j] = tmp;
            }
            return perm;
        }

        static uint[] RandomWords(RandomNumberGenerator random)
        {
            byte[] bytes = new byte[WordCount * 4];
            random.GetBytes(bytes);
            uint[] words = new uint[WordCount];
            for (int i = 0; i < WordCount; ++i)
                words[i] = BitConverter.ToUInt32(bytes, i * 4);
            return words;
        }

        static bool HasDuplicate(uint[] words)
        {
            for (int i = 0; i < words.Length; ++i)
            {
                for (int j = i + 1; j < words.Length; ++j)
                {
                    if (words[i] == words[j])
                        return true;
                }
            }
            return false;
        }
    }
}
#endif
