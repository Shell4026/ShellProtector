using System;
using System.Runtime.CompilerServices;

namespace Shell.Protector
{
    public class Chacha20 : IEncryptor
    {
        const int Rounds = 6;

        public static uint[] StandardConstants => new uint[] { 0x61707865, 0x3320646e, 0x79622d32, 0x6b206574 };

        public string Keyword => ShaderProperties.ChachaKeyword;
        public byte[] Nonce { get; } = new byte[12];
        // The four constant words of the state. A shader that bakes in other ones (ShaderSecrets) needs textures encrypted with them.
        public uint[] Constants { get; set; } = StandardConstants;
        public uint CounterBase { get; set; } = 1u;
        public int[] KeyRow1Order { get; set; } = { 0, 1, 2, 3 };
        public int[] KeyRow2Order { get; set; } = { 0, 1, 2, 3 };
        public int[] Rotations { get; set; } = { 16, 12, 8, 7 };
        public bool DiagonalFirst { get; set; }
        public int DiagShift { get; set; }
        public int StreamXor { get; set; }
        public int StreamAdd { get; set; }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static uint Rotl32(uint x, int n)
        {
            return x << n | (x >> (32 - n));
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d, int r0, int r1, int r2, int r3)
        {
            a += b; d = Rotl32(d ^ a, r0);
            c += d; b = Rotl32(b ^ c, r1);
            a += b; d = Rotl32(d ^ a, r2);
            c += d; b = Rotl32(b ^ c, r3);
        }

        uint NonceWord(int i)
        {
            return (uint)(Nonce[i * 4] | (Nonce[i * 4 + 1] << 8) | (Nonce[i * 4 + 2] << 16) | (Nonce[i * 4 + 3] << 24));
        }

        // XORs the keystream into data in place without allocating; the block counter starts at CounterBase.
        // Polymorphic parameters must match Chacha.cginc (emitted by ShaderSecrets.ToDefines).
        // Only reads the key, Nonce and polymorphic settings, so it is safe to call from several threads.
        public void XorKeyStream(Span<uint> data, uint[] key)
        {
            int[] row1 = KeyRow1Order;
            int[] row2 = KeyRow2Order;
            int[] rot = Rotations;
            int r0 = rot[0], r1 = rot[1], r2 = rot[2], r3 = rot[3];

            uint k1_0 = key[row1[0]], k1_1 = key[row1[1]], k1_2 = key[row1[2]], k1_3 = key[row1[3]];
            uint k2_0 = key[row2[0]], k2_1 = key[row2[1]], k2_2 = key[row2[2]], k2_3 = key[row2[3]];
            uint n0 = NonceWord(0), n1 = NonceWord(1), n2 = NonceWord(2);
            uint c0 = Constants[0], c1 = Constants[1], c2 = Constants[2], c3 = Constants[3];
            bool diagFirst = DiagonalFirst;
            int diagShift = DiagShift;
            int sXor = StreamXor;
            int sAdd = StreamAdd;
            Span<uint> raw = stackalloc uint[16];

            uint counter = CounterBase;
            for (int offset = 0; offset < data.Length; offset += 16, ++counter)
            {
                uint x0 = c0, x1 = c1, x2 = c2, x3 = c3;
                uint x4 = k1_0, x5 = k1_1, x6 = k1_2, x7 = k1_3;
                uint x8 = k2_0, x9 = k2_1, x10 = k2_2, x11 = k2_3;
                uint x12 = counter, x13 = n0, x14 = n1, x15 = n2;

                for (int i = 0; i < Rounds; i += 2)
                {
                    if (!diagFirst)
                    {
                        QuarterRound(ref x0, ref x4, ref x8, ref x12, r0, r1, r2, r3);
                        QuarterRound(ref x1, ref x5, ref x9, ref x13, r0, r1, r2, r3);
                        QuarterRound(ref x2, ref x6, ref x10, ref x14, r0, r1, r2, r3);
                        QuarterRound(ref x3, ref x7, ref x11, ref x15, r0, r1, r2, r3);
                    }

                    if (diagShift == 1)
                    {
                        QuarterRound(ref x0, ref x7, ref x10, ref x13, r0, r1, r2, r3);
                        QuarterRound(ref x1, ref x4, ref x11, ref x14, r0, r1, r2, r3);
                        QuarterRound(ref x2, ref x5, ref x8, ref x15, r0, r1, r2, r3);
                        QuarterRound(ref x3, ref x6, ref x9, ref x12, r0, r1, r2, r3);
                    }
                    else
                    {
                        QuarterRound(ref x0, ref x5, ref x10, ref x15, r0, r1, r2, r3);
                        QuarterRound(ref x1, ref x6, ref x11, ref x12, r0, r1, r2, r3);
                        QuarterRound(ref x2, ref x7, ref x8, ref x13, r0, r1, r2, r3);
                        QuarterRound(ref x3, ref x4, ref x9, ref x14, r0, r1, r2, r3);
                    }

                    if (diagFirst)
                    {
                        QuarterRound(ref x0, ref x4, ref x8, ref x12, r0, r1, r2, r3);
                        QuarterRound(ref x1, ref x5, ref x9, ref x13, r0, r1, r2, r3);
                        QuarterRound(ref x2, ref x6, ref x10, ref x14, r0, r1, r2, r3);
                        QuarterRound(ref x3, ref x7, ref x11, ref x15, r0, r1, r2, r3);
                    }
                }

                raw[0] = x0 + c0; raw[1] = x1 + c1; raw[2] = x2 + c2; raw[3] = x3 + c3;
                raw[4] = x4 + k1_0; raw[5] = x5 + k1_1; raw[6] = x6 + k1_2; raw[7] = x7 + k1_3;
                raw[8] = x8 + k2_0; raw[9] = x9 + k2_1; raw[10] = x10 + k2_2; raw[11] = x11 + k2_3;
                raw[12] = x12 + counter; raw[13] = x13 + n0; raw[14] = x14 + n1; raw[15] = x15 + n2;

                int count = Math.Min(16, data.Length - offset);
                for (int i = 0; i < count; ++i)
                    data[offset + i] ^= raw[((i ^ sXor) + sAdd) & 15];
            }
        }

        public uint[] Encrypt(uint[] data, uint[] key)
        {
            uint[] result = (uint[])data.Clone();
            XorKeyStream(result, key);
            return result;
        }
        public uint[] Decrypt(uint[] data, uint[] key)
        {
            return Encrypt(data, key);
        }

        public uint[] GetNonceUint3()
        {
            return new[] { NonceWord(0), NonceWord(1), NonceWord(2) };
        }
    }
}
