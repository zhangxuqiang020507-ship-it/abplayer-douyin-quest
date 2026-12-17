// Ported from margbug01/MyDouyin (Apache-2.0): internal/sign/abogus.go and internal/sign/sm3.go
// (originally ported from Evil0ctal/Douyin_TikTok_Download_API, bdms.js 1.0.1.19-fix.01).
// Pure C# implementation with zero Unity runtime dependencies so offline unit tests can verify
// byte-for-byte parity against real browser a_bogus oracle vectors.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ABPlayer
{
    internal readonly struct DouyinCookieSession
    {
        public readonly string CookieHeader;
        public readonly string Uifid;
        public readonly string MsToken;
        public readonly string VerifyFp;
        public readonly string Ttwid;
        public readonly bool LoggedIn;

        public DouyinCookieSession(
            string cookieHeader,
            string uifid,
            string msToken,
            string verifyFp,
            string ttwid,
            bool loggedIn)
        {
            CookieHeader = cookieHeader ?? "";
            Uifid = uifid ?? "";
            MsToken = msToken ?? "";
            VerifyFp = verifyFp ?? "";
            Ttwid = ttwid ?? "";
            LoggedIn = loggedIn;
        }
    }

    internal sealed class DouyinABogus
    {
        public const string DefaultUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";

        public const string DefaultBrowserInfo =
            "1920|947|1920|1032|1920|1032|1920|1080|Win32";

        public const string BaseWebQuery =
            "device_platform=webapp&aid=6383&channel=channel_pc_web&pc_client_type=1" +
            "&version_code=190500&version_name=19.5.0&cookie_enabled=true" +
            "&screen_width=1920&screen_height=1080&browser_language=zh-CN" +
            "&browser_platform=Win32&browser_name=Chrome&browser_version=130.0.0.0" +
            "&browser_online=true&engine_name=Blink&engine_version=130.0.0.0" +
            "&os_name=Windows&os_version=10&cpu_core_num=8&device_memory=8&platform=PC";

        public const string LiveWebQuery =
            "aid=6383&app_name=douyin_web&live_id=1&device_platform=web&language=zh-CN";

        const string Salt = "dhzx";
        const byte PayloadKey = 0xD3;
        const int PageId = 6241;
        const int Aid = 6383;
        const long FortnightEpochMs = 1_721_836_800_000L;

        const string AlphabetS3 = "ckdp1h4ZKsUB80/Mfvw36XIgR25+WQAlEi7NLboqYTOPuzmFjJnryx9HVGDaStCe";
        const string AlphabetS4 = "Dkdpgh2ZmsQB80/MfvV36XI1R45-WUAlEixNLwoqYTOPuzKFjJnry79HbGcaStCe";
        const string AlnumChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        const string TokenChars = AlnumChars + "-_";

        static readonly byte[] NoiseMasks = { 0x91, 0x42, 0x2C };
        static readonly byte[] DataMasks = { 0x6E, 0xBD, 0xD3 };

        internal static readonly int[] FieldOrder =
        {
            34, 44, 56, 61, 73, 29, 70, 45, 35, 49, 38, 66, 51, 68, 28, 48, 64, 47, 30, 71,
            26, 55, 31, 69, 59, 40, 62, 63, 27, 72, 41, 74, 57, 52, 42, 39, 33, 67, 53, 43,
            65, 46, 36, 24, 60, 32, 79, 80, 84, 85,
        };

        readonly object gate = new();
        readonly Random rng;

        public string UserAgent { get; }
        public string BrowserInfo { get; set; }

        public DouyinABogus(string userAgent = DefaultUserAgent, string browserInfo = DefaultBrowserInfo)
        {
            UserAgent = string.IsNullOrEmpty(userAgent) ? DefaultUserAgent : userAgent;
            BrowserInfo = string.IsNullOrEmpty(browserInfo) ? DefaultBrowserInfo : browserInfo;
            rng = new Random(unchecked((int)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() ^ Environment.TickCount));
        }

        public string Sign(string query, string body = "")
        {
            return SignAt(query ?? "", body ?? "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        internal string SignAt(string query, string body, long nowMs)
        {
            lock (gate)
            {
                var f = ComputeFields(query ?? "", body ?? "", nowMs);
                var version = new List<byte>(8);
                AppendMaskPair(version, 1, 0, -1, -1);
                AppendMaskPair(version, 1, 0, ProbeNoise(), (rng.Next(255) & 0x4D) | 0xB2);

                byte checksum = 0;
                for (int i = 0; i < version.Count; i++) checksum ^= version[i];

                var infoBytes = JsBytes(BrowserInfo);
                var tailBytes = JsBytes(((int)((nowMs + 3) & 0xFF)).ToString(CultureInfo.InvariantCulture) + ",");
                var plain = new List<byte>(FieldOrder.Length + infoBytes.Length + tailBytes.Length + 1);
                for (int i = 0; i < FieldOrder.Length; i++)
                {
                    byte v = f.TryGetValue(FieldOrder[i], out byte found) ? found : (byte)0;
                    checksum ^= v;
                    plain.Add(v);
                }
                plain.AddRange(infoBytes);
                plain.AddRange(tailBytes);
                plain.Add(checksum);

                var header = new List<byte>(4);
                AppendMaskPair(header, 3, 82, -1, rng.Next(40));

                var frame = ExpandNoise(plain);
                var payload = new byte[version.Count + frame.Length];
                version.CopyTo(payload, 0);
                Buffer.BlockCopy(frame, 0, payload, version.Count, frame.Length);

                var sealedBytes = Rc4(new[] { PayloadKey }, payload);
                var combined = new byte[header.Count + sealedBytes.Length];
                header.CopyTo(combined, 0);
                Buffer.BlockCopy(sealedBytes, 0, combined, header.Count, sealedBytes.Length);
                return CustomBase64(combined, AlphabetS4);
            }
        }

        internal Dictionary<int, byte> ComputeFields(string query, string body, long nowMs)
        {
            byte[] qd = DigestTwice(query);
            byte[] bd = DigestTwice(body);
            string uaB64 = CustomBase64(Rc4(new byte[] { 0, 1, 14 }, JsBytes(UserAgent.Trim())), AlphabetS3);
            byte[] ud = Sm3(Encoding.UTF8.GetBytes(uaB64));

            byte[] infoBytes = JsBytes(BrowserInfo);
            byte[] tailBytes = JsBytes(((int)((nowMs + 3) & 0xFF)).ToString(CultureInfo.InvariantCulture) + ",");

            var f = new Dictionary<int, byte>(64)
            {
                [24] = 41,
                [26] = (byte)((nowMs - FortnightEpochMs) / (1000L * 60 * 60 * 24 * 14)),
                [27] = 6,
                [28] = 3,
                [35] = 1,
                [36] = 0,
                [38] = 0x21,
                [39] = 0,
                [66] = 3,
                [79] = (byte)(infoBytes.Length & 0xFF),
                [80] = (byte)((infoBytes.Length >> 8) & 0xFF),
                [84] = (byte)(tailBytes.Length & 0xFF),
                [85] = (byte)((tailBytes.Length >> 8) & 0xFF),
            };

            WriteLittleEndian(f, 29, nowMs, 6);
            WriteLittleEndian(f, 44, 14, 4);
            WriteLittleEndian(f, 40, 0, 4);
            WriteLittleEndian(f, 60, nowMs - 1, 6);
            WriteLittleEndian(f, 67, PageId, 4);
            WriteLittleEndian(f, 71, Aid, 4);

            WriteDigestChain(f, qd, 48, 49, 51, 9, 18, 3, 11, 12);
            WriteDigestChain(f, bd, 52, 53, 55, 10, 19, 4, 8, 9);
            WriteDigestChain(f, ud, 56, 57, 59, 11, 21, 5, 12, 13);
            return f;
        }

        public string BuildSignedWebQuery(string extraQuery, string body, DouyinCookieSession session)
        {
            var sb = new StringBuilder(BaseWebQuery.Length + (extraQuery?.Length ?? 0) + 320);
            sb.Append(BaseWebQuery);

            string fp = !string.IsNullOrEmpty(session.VerifyFp) ? session.VerifyFp : GenerateVerifyFp();
            sb.Append("&verifyFp=").Append(Uri.EscapeDataString(fp));
            sb.Append("&fp=").Append(Uri.EscapeDataString(fp));

            if (!string.IsNullOrEmpty(extraQuery))
                sb.Append('&').Append(extraQuery);

            string ms = !string.IsNullOrEmpty(session.MsToken) ? session.MsToken : RandomChars(107, TokenChars);
            sb.Append("&msToken=").Append(Uri.EscapeDataString(ms));

            string unsignedQuery = sb.ToString();
            string sig = Sign(unsignedQuery, body ?? "");
            sb.Append("&a_bogus=").Append(Uri.EscapeDataString(sig));
            return sb.ToString();
        }

        public string BuildSignedLiveQuery(string extraQuery)
        {
            string unsignedQuery = string.IsNullOrEmpty(extraQuery)
                ? LiveWebQuery
                : LiveWebQuery + "&" + extraQuery;
            string sig = Sign(unsignedQuery, "");
            return unsignedQuery + "&a_bogus=" + Uri.EscapeDataString(sig);
        }

        public static DouyinCookieSession ParseCookieHeader(string rawCookie)
        {
            if (string.IsNullOrWhiteSpace(rawCookie))
                return default;

            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            var order = new List<string>();
            string uifid = "";
            string msToken = "";
            string verifyFp = "";
            string ttwid = "";
            bool loggedIn = false;

            foreach (string rawPart in rawCookie.Split(';'))
            {
                string kv = rawPart.Trim();
                int eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                string name = kv.Substring(0, eq).Trim();
                string val = kv.Substring(eq + 1).Trim();
                if (name.Length == 0 || val.Length == 0) continue;

                if (!merged.ContainsKey(name))
                    order.Add(name);
                merged[name] = val;

                if (string.Equals(name, "UIFID", StringComparison.Ordinal))
                    uifid = val;
                else if (string.Equals(name, "msToken", StringComparison.Ordinal))
                    msToken = val;
                else if (string.Equals(name, "s_v_web_id", StringComparison.Ordinal))
                    verifyFp = val;
                else if (string.Equals(name, "ttwid", StringComparison.OrdinalIgnoreCase))
                    ttwid = val;

                string lower = name.ToLowerInvariant();
                if (lower == "sessionid" || lower == "sessionid_ss" || lower == "sid_tt" || lower == "uid_tt")
                    loggedIn = true;
            }

            if (order.Count == 0)
                return default;

            var sb = new StringBuilder(rawCookie.Length);
            for (int i = 0; i < order.Count; i++)
            {
                if (i > 0) sb.Append("; ");
                string name = order[i];
                sb.Append(name).Append('=').Append(merged[name]);
            }
            return new DouyinCookieSession(sb.ToString(), uifid, msToken, verifyFp, ttwid, loggedIn);
        }

        public static bool HasLoggedInOrTicketGuardCookie(string rawCookie)
        {
            if (string.IsNullOrWhiteSpace(rawCookie)) return false;
            foreach (string rawPart in rawCookie.Split(';'))
            {
                string kv = rawPart.Trim();
                int eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                string lower = kv.Substring(0, eq).Trim().ToLowerInvariant();
                if (lower == "sessionid" || lower == "sessionid_ss" || lower == "sid_tt" || lower == "uid_tt" ||
                    lower.StartsWith("bd_ticket_guard_", StringComparison.Ordinal) ||
                    lower.StartsWith("passport_", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public static string GenerateVerifyFp()
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return "verify_" + ToBase36(nowMs) + "_" +
                   RandomChars(8, AlnumChars) + "_" +
                   RandomChars(4, AlnumChars) + "_" +
                   RandomChars(4, AlnumChars) + "_" +
                   RandomChars(4, AlnumChars) + "_" +
                   RandomChars(12, AlnumChars);
        }

        static string ToBase36(long value)
        {
            const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
            if (value <= 0) return "0";
            var chars = new char[16];
            int idx = chars.Length;
            long v = value;
            while (v > 0 && idx > 0)
            {
                chars[--idx] = digits[(int)(v % 36)];
                v /= 36;
            }
            return new string(chars, idx, chars.Length - idx);
        }

        static string RandomChars(int count, string alphabet)
        {
            var buf = new byte[count];
            using (var crng = RandomNumberGenerator.Create())
                crng.GetBytes(buf);
            var chars = new char[count];
            for (int i = 0; i < count; i++)
                chars[i] = alphabet[buf[i] % alphabet.Length];
            return new string(chars);
        }

        static void WriteLittleEndian(Dictionary<int, byte> f, int first, long value, int count)
        {
            for (int i = 0; i < count; i++)
                f[first + i] = (byte)((value >> (8 * i)) & 0xFF);
        }

        static void WriteDigestChain(
            Dictionary<int, byte> f,
            byte[] d,
            int slot0,
            int slot1,
            int slot2,
            int idx0,
            int idx1,
            int canaryOffset,
            int canarySentinel,
            int canaryFallback)
        {
            f[slot0] = d[idx0];
            f[slot1] = d[idx1];
            f[slot2] = CanaryOf(d, canarySentinel, canaryOffset, canaryFallback);
        }

        static byte CanaryOf(byte[] d, int sentinel, int offset, int fallback)
        {
            for (int i = offset; i < d.Length; i++)
            {
                if (d[i] != sentinel)
                    return d[i];
            }
            return (byte)fallback;
        }

        static byte[] DigestTwice(string text)
        {
            byte[] first = Sm3(Encoding.UTF8.GetBytes((text ?? "") + Salt));
            return Sm3(first);
        }

        static byte[] JsBytes(string s)
        {
            if (string.IsNullOrEmpty(s)) return Array.Empty<byte>();
            var output = new List<byte>(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                ushort u = s[i];
                if ((u & 0xFF00) != 0)
                    output.Add((byte)(u >> 8));
                output.Add((byte)(u & 0xFF));
            }
            return output.ToArray();
        }

        byte ProbeNoise()
        {
            int v = rng.Next(240);
            if (v > 109)
                v += (v % 2) + 1;
            return (byte)v;
        }

        void AppendMaskPair(List<byte> dst, byte a, byte b, int low, int high)
        {
            int noise = rng.Next(65535);
            if (low < 0) low = noise & 0xFF;
            if (high < 0) high = (noise >> 8) & 0xFF;
            byte l = (byte)low;
            byte h = (byte)high;
            dst.Add((byte)((l & 0xAA) | (a & 0x55)));
            dst.Add((byte)((l & 0x55) | (a & 0xAA)));
            dst.Add((byte)((h & 0xAA) | (b & 0x55)));
            dst.Add((byte)((h & 0x55) | (b & 0xAA)));
        }

        byte[] ExpandNoise(List<byte> body)
        {
            var output = new List<byte>((body.Count / 3 + 1) * 4);
            for (int off = 0; off < body.Count; off += 3)
            {
                int rem = body.Count - off;
                if (rem < 3)
                {
                    output.Add(body[off]);
                    if (rem > 1 && body[off + 1] != 0)
                        output.Add(body[off + 1]);
                    continue;
                }
                byte noise = (byte)rng.Next(1000);
                byte g0 = body[off];
                byte g1 = body[off + 1];
                byte g2 = body[off + 2];
                output.Add((byte)((noise & NoiseMasks[0]) | (g0 & DataMasks[0])));
                output.Add((byte)((noise & NoiseMasks[1]) | (g1 & DataMasks[1])));
                output.Add((byte)((noise & NoiseMasks[2]) | (g2 & DataMasks[2])));
                output.Add((byte)((g0 & NoiseMasks[0]) | (g1 & NoiseMasks[1]) | (g2 & NoiseMasks[2])));
            }
            return output.ToArray();
        }

        internal static byte[] Rc4(byte[] key, byte[] data)
        {
            var box = new int[256];
            for (int i = 0; i < 256; i++)
                box[255 - i] = i;

            int j = 0;
            for (int i = 0; i < 256; i++)
            {
                j = (j * box[i] + j + key[i % key.Length]) % 256;
                int tmp = box[i];
                box[i] = box[j];
                box[j] = tmp;
            }

            var output = new byte[data.Length];
            int x = 0, y = 0;
            for (int n = 0; n < data.Length; n++)
            {
                x = (x + 1) % 256;
                y = (y + box[x]) % 256;
                int tmp = box[x];
                box[x] = box[y];
                box[y] = tmp;
                output[n] = (byte)(data[n] ^ (byte)box[(box[x] + box[y]) % 256]);
            }
            return output;
        }

        internal static string CustomBase64(byte[] data, string alphabet)
        {
            var sb = new StringBuilder(((data.Length + 2) / 3) * 4);
            for (int off = 0; off < data.Length; off += 3)
            {
                int count = Math.Min(3, data.Length - off);
                int b0 = data[off];
                int b1 = count > 1 ? data[off + 1] : 0;
                int b2 = count > 2 ? data[off + 2] : 0;
                int v = (b0 << 16) | (b1 << 8) | b2;
                sb.Append(alphabet[(v >> 18) & 0x3F]);
                sb.Append(alphabet[(v >> 12) & 0x3F]);
                if (count >= 2) sb.Append(alphabet[(v >> 6) & 0x3F]);
                if (count >= 3) sb.Append(alphabet[v & 0x3F]);
            }
            while (sb.Length % 4 != 0)
                sb.Append('=');
            return sb.ToString();
        }

        // GB/T 32905-2016 SM3 hash (256-bit).
        internal static byte[] Sm3(byte[] msg)
        {
            msg ??= Array.Empty<byte>();
            uint[] state =
            {
                0x7380166Fu, 0x4914B2B9u, 0x172442D7u, 0xDA8A0600u,
                0xA96F30BCu, 0x163138AAu, 0xE38DEE4Du, 0xB0FB0E4Eu,
            };

            int padZeroLen = (55 - (msg.Length % 64) + 64) % 64;
            var padded = new byte[msg.Length + 1 + padZeroLen + 8];
            Buffer.BlockCopy(msg, 0, padded, 0, msg.Length);
            padded[msg.Length] = 0x80;

            ulong bitLen = (ulong)msg.Length * 8UL;
            int lenPos = padded.Length - 8;
            for (int i = 0; i < 8; i++)
                padded[lenPos + i] = (byte)(bitLen >> (56 - i * 8));

            var w = new uint[68];
            unchecked
            {
                for (int off = 0; off < padded.Length; off += 64)
                {
                    for (int i = 0; i < 16; i++)
                    {
                        int p = off + (i * 4);
                        w[i] = ((uint)padded[p] << 24) | ((uint)padded[p + 1] << 16) |
                               ((uint)padded[p + 2] << 8) | padded[p + 3];
                    }
                    for (int j = 16; j < 68; j++)
                    {
                        uint x = w[j - 16] ^ w[j - 9] ^ RotL(w[j - 3], 15);
                        uint p1 = x ^ RotL(x, 15) ^ RotL(x, 23);
                        w[j] = p1 ^ RotL(w[j - 13], 7) ^ w[j - 6];
                    }

                    uint a = state[0], b = state[1], c = state[2], d = state[3];
                    uint e = state[4], f = state[5], g = state[6], h = state[7];

                    for (int j = 0; j < 64; j++)
                    {
                        uint t, ff, gg;
                        if (j < 16)
                        {
                            t = 0x79CC4519u;
                            ff = a ^ b ^ c;
                            gg = e ^ f ^ g;
                        }
                        else
                        {
                            t = 0x7A879D8Au;
                            ff = (a & b) | (a & c) | (b & c);
                            gg = (e & f) | (~e & g);
                        }
                        uint a12 = RotL(a, 12);
                        uint ss1 = RotL(a12 + e + RotL(t, j), 7);
                        uint ss2 = ss1 ^ a12;
                        uint tt1 = ff + d + ss2 + (w[j] ^ w[j + 4]);
                        uint tt2 = gg + h + ss1 + w[j];
                        d = c;
                        c = RotL(b, 9);
                        b = a;
                        a = tt1;
                        h = g;
                        g = RotL(f, 19);
                        f = e;
                        e = tt2 ^ RotL(tt2, 9) ^ RotL(tt2, 17);
                    }

                    state[0] ^= a; state[1] ^= b; state[2] ^= c; state[3] ^= d;
                    state[4] ^= e; state[5] ^= f; state[6] ^= g; state[7] ^= h;
                }
            }

            var digest = new byte[32];
            for (int i = 0; i < 8; i++)
            {
                uint v = state[i];
                digest[i * 4] = (byte)(v >> 24);
                digest[i * 4 + 1] = (byte)(v >> 16);
                digest[i * 4 + 2] = (byte)(v >> 8);
                digest[i * 4 + 3] = (byte)v;
            }
            return digest;
        }

        static uint RotL(uint x, int n)
        {
            n &= 31;
            return n == 0 ? x : (x << n) | (x >> (32 - n));
        }
    }
}
