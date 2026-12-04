using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Tez
{
    /// <summary>
    /// Mints Tez handshake tokens: HMAC-SHA256 over nonce|expiry — the exact
    /// layout tez-server's Authenticator verifies (48 bytes total).
    ///
    /// WARNING: minting client-side requires embedding the shared secret in
    /// the client, which is only acceptable for development and LAN play.
    /// Production deployments mint tokens on a trusted backend and pass the
    /// 48 bytes to the client.
    /// </summary>
    public static class TezTokenMinter
    {
        public const int TokenLength = 48;

        static long _counter;

        /// <summary>Mint a token for `key` expiring after `ttlSeconds`.</summary>
        public static byte[] Mint(string key, ulong ttlSeconds)
        {
            return Mint(Encoding.UTF8.GetBytes(key), ttlSeconds);
        }

        public static byte[] Mint(byte[] key, ulong ttlSeconds)
        {
            var head = new byte[16];
            ulong nonce = (ulong)Interlocked.Increment(ref _counter);
            WriteU64(head, 0, nonce);
            WriteU64(head, 8, (ulong)UnixNow() + ttlSeconds);

            using (var mac = new HMACSHA256(key))
            {
                var tag = mac.ComputeHash(head);
                var token = new byte[TokenLength];
                Buffer.BlockCopy(head, 0, token, 0, head.Length);
                Buffer.BlockCopy(tag, 0, token, head.Length, tag.Length);
                return token;
            }
        }

        static long UnixNow()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }

        static void WriteU64(byte[] b, int p, ulong v)
        {
            b[p] = (byte)v;
            b[p + 1] = (byte)(v >> 8);
            b[p + 2] = (byte)(v >> 16);
            b[p + 3] = (byte)(v >> 24);
            b[p + 4] = (byte)(v >> 32);
            b[p + 5] = (byte)(v >> 40);
            b[p + 6] = (byte)(v >> 48);
            b[p + 7] = (byte)(v >> 56);
        }
    }
}
