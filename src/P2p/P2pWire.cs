using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace SecurityWin.P2p
{
    /// <summary>
    /// Cifra TEA (32 voltas, blocos de 8 bytes, palavras little-endian) usada nas mensagens do
    /// servidor P2P. A chave de 16 bytes é o próprio cabeçalho da mensagem (os 16 primeiros bytes).
    /// </summary>
    internal static class Tea
    {
        const uint Delta = 0x9e3779b9;

        public static void Encrypt(byte[] buf, int off, int len, byte[] key, int keyOff)
        {
            uint k0 = Wire.U32(key, keyOff), k1 = Wire.U32(key, keyOff + 4);
            uint k2 = Wire.U32(key, keyOff + 8), k3 = Wire.U32(key, keyOff + 12);
            for (int i = off; i + 8 <= off + len; i += 8)
            {
                uint v0 = Wire.U32(buf, i), v1 = Wire.U32(buf, i + 4), sum = 0;
                for (int r = 0; r < 32; r++)
                {
                    sum += Delta;
                    v0 += ((v1 << 4) + k0) ^ (v1 + sum) ^ ((v1 >> 5) + k1);
                    v1 += ((v0 << 4) + k2) ^ (v0 + sum) ^ ((v0 >> 5) + k3);
                }
                Wire.PutU32(buf, i, v0);
                Wire.PutU32(buf, i + 4, v1);
            }
        }

        public static void Decrypt(byte[] buf, int off, int len, byte[] key, int keyOff)
        {
            uint k0 = Wire.U32(key, keyOff), k1 = Wire.U32(key, keyOff + 4);
            uint k2 = Wire.U32(key, keyOff + 8), k3 = Wire.U32(key, keyOff + 12);
            for (int i = off; i + 8 <= off + len; i += 8)
            {
                uint v0 = Wire.U32(buf, i), v1 = Wire.U32(buf, i + 4), sum = unchecked(Delta * 32);
                for (int r = 0; r < 32; r++)
                {
                    v1 -= ((v0 << 4) + k2) ^ (v0 + sum) ^ ((v0 >> 5) + k3);
                    v0 -= ((v1 << 4) + k0) ^ (v1 + sum) ^ ((v1 >> 5) + k1);
                    sum -= Delta;
                }
                Wire.PutU32(buf, i, v0);
                Wire.PutU32(buf, i + 4, v1);
            }
        }
    }

    /// <summary>Leitura/escrita de campos nos pacotes (LE = little-endian, BE = ordem de rede).</summary>
    internal static class Wire
    {
        /// <summary>Assinatura das mensagens de controle (servidor e aparelho): 0x2012 em LE.</summary>
        public const ushort Magic = 0x2012;
        /// <summary>Versão do protocolo anunciada pelo cliente original (T2uClient: 121).</summary>
        public const uint Version = 121;

        public static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
        public static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
        public static uint U32BE(byte[] b, int o) => BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(o));
        public static ushort U16BE(byte[] b, int o) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(o));
        public static void PutU32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
        public static void PutU16(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), v);
        public static void PutU32BE(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(o), v);
        public static void PutU16BE(byte[] b, int o, ushort v) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(o), v);

        /// <summary>Cabeçalho das mensagens de controle: 0x2012 + id da mensagem.</summary>
        public static void PutHeader(byte[] b, ushort msg)
        {
            PutU16(b, 0, Magic);
            PutU16(b, 2, msg);
        }

        /// <summary>Id da mensagem de controle, ou -1 se o pacote não for uma.</summary>
        public static int MsgId(byte[] b, int len) => len >= 4 && U16(b, 0) == Magic ? U16(b, 2) : -1;

        /// <summary>Grava uma string C (ASCII, terminada em zero) num campo de tamanho fixo.</summary>
        public static void PutStr(byte[] b, int o, int size, string s)
        {
            int n = Math.Min(Encoding.ASCII.GetByteCount(s), size - 1);
            Encoding.ASCII.GetBytes(s, 0, Math.Min(s.Length, n), b, o);
            b[o + n] = 0;
        }

        /// <summary>Lê uma string C de um campo de tamanho fixo.</summary>
        public static string Str(byte[] b, int o, int size)
        {
            size = Math.Max(0, Math.Min(size, b.Length - o));
            int end = Array.IndexOf(b, (byte)0, o, size);
            if (end < 0) end = o + size;
            return Encoding.ASCII.GetString(b, o, end - o);
        }

        /// <summary>Segundos desde 1970 (campo "time" das mensagens).</summary>
        public static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>Microssegundos do segundo atual (campo "usec").</summary>
        public static uint Usec() => (uint)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() % 1000 * 1000);

        public static uint Random32() => (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);

        /// <summary>MD5 em hexadecimal minúsculo (a senha do canal vai assim no pedido de conexão).</summary>
        public static string Md5Hex(string s)
        {
            byte[] h = MD5.HashData(Encoding.ASCII.GetBytes(s));
            return Convert.ToHexString(h).ToLowerInvariant();
        }

        /// <summary>Identificador do cliente: 32 dígitos hexadecimais aleatórios (novo a cada execução).</summary>
        public static string NewUuid() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }
}
