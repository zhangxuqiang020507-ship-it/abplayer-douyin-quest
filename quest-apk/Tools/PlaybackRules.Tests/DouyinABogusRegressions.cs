using System;
using System.Collections.Generic;
using System.Text;
using ABPlayer;
using Xunit;

namespace PlaybackRules.Tests
{
    public sealed class DouyinABogusRegressions
    {
        const string AlphabetS4 = "Dkdpgh2ZmsQB80/MfvV36XI1R45-WUAlEixNLwoqYTOPuzKFjJnry79HbGcaStCe";
        static readonly byte[] NoiseMasks = { 0x91, 0x42, 0x2C };
        static readonly byte[] DataMasks = { 0x6E, 0xBD, 0xD3 };

        static (byte a, byte b) UnmaskPair(byte[] c, int off)
            => ((byte)((c[off] & 0x55) | (c[off + 1] & 0xAA)), (byte)((c[off + 2] & 0x55) | (c[off + 3] & 0xAA)));

        static byte[] Unb64(string s, string alphabet)
        {
            var output = new List<byte>();
            string body = s.TrimEnd('=');
            for (int off = 0; off < body.Length; off += 4)
            {
                int len = Math.Min(4, body.Length - off);
                int blk = 0;
                for (int i = 0; i < len; i++)
                {
                    int idx = alphabet.IndexOf(body[off + i]);
                    Assert.True(idx >= 0, $"Character '{body[off + i]}' not in alphabet");
                    blk = (blk << 6) | idx;
                }
                blk <<= 6 * (4 - len);
                if (len >= 2) output.Add((byte)((blk >> 16) & 0xFF));
                if (len >= 3) output.Add((byte)((blk >> 8) & 0xFF));
                if (len >= 4) output.Add((byte)(blk & 0xFF));
            }
            return output.ToArray();
        }

        static (Dictionary<int, byte> fields, string browserInfo, long nowMs) DecodeABogus(string v)
        {
            byte[] p = Unb64(v, AlphabetS4);
            var (h0, h1) = UnmaskPair(p, 0);
            Assert.Equal((byte)3, h0);
            Assert.Equal((byte)82, h1);

            var sealedBody = new byte[p.Length - 4];
            Buffer.BlockCopy(p, 4, sealedBody, 0, sealedBody.Length);
            byte[] plain = DouyinABogus.Rc4(new byte[] { 0xD3 }, sealedBody);

            var un = new List<byte>();
            for (int off = 8; off + 4 <= plain.Length; off += 4)
            {
                for (int i = 0; i < 3; i++)
                    un.Add((byte)((plain[off + i] & DataMasks[i]) | (plain[off + 3] & NoiseMasks[i])));
            }

            var fields = new Dictionary<int, byte>();
            for (int i = 0; i < DouyinABogus.FieldOrder.Length; i++)
                fields[DouyinABogus.FieldOrder[i]] = un[i];

            int infoLen = fields[79] | (fields[80] << 8);
            int tailLen = fields[84] | (fields[85] << 8);
            int end = DouyinABogus.FieldOrder.Length + infoLen + tailLen;

            byte sum = 0;
            for (int i = 0; i < 8; i++) sum ^= plain[i];
            foreach (int n in DouyinABogus.FieldOrder) sum ^= fields[n];
            Assert.Equal(sum, un[end]);

            long nowMs = 0;
            for (int i = 0; i < 6; i++)
                nowMs |= (long)fields[29 + i] << (8 * i);

            string info = Encoding.ASCII.GetString(un.GetRange(DouyinABogus.FieldOrder.Length, infoLen).ToArray());
            return (fields, info, nowMs);
        }

        [Fact]
        public void Sm3_MatchesGbStandardVector()
        {
            byte[] digest = DouyinABogus.Sm3(Encoding.ASCII.GetBytes("abc"));
            string hex = Convert.ToHexString(digest).ToLowerInvariant();
            Assert.Equal("66c7f0f462eeedd9d1f2d46bdc10e4e24167c4875cf2f7a2297da02b8f4ba8e0", hex);
        }

        [Theory]
        [InlineData("QyUVhFWEmq5nFd/tmcJuHtnlDFgMNTSySTi2WjKPyOu8LheY58Pe/PGbaxLLshEybbBzho372xMAYEdcpUUhp9HpLmkkuBGSCGVc960Lhqw4G0kQLHb0euvzowMxUcGqaAV4ilU6gUrogfxAkHdm/dl9yKoK5bWBPZOWk/ucE9sg1MyAgpnePpbdOhPxUJOf")]
        [InlineData("d6UnDHtLd2AbCdFSYcJmHtrlhF9lNP8ySTidWGOPtOK0yqFYCWPr/OGbnxLwsZjybbpzhFV70xM/YddcpsXkpCHkFmkfuQsjctV59X8LMqq4TFiQEqbkewvzuw0nU5sqlQ5GiAWI2Uro6fnAkqdE/BAyeKoeQc8BFZxSkMYbO9BhZFyAgZc1PQtdxXTYUCcj")]
        [InlineData("Ey05hH7wQNR5cVKGYCJDHSrlhFL/NsuybGTQWbPT9OK0LwlYc8P-/Otcbxo74hEybbpThqVHhxMlbdncq0UwpH9kwmkfuQ4yctV596moMqqRT0kQgNjzewvzuwMn0bTql/5Ui1WI/UJogjnAirdE/p5yyKLeQcuBFZObkMzbP9BXZFgADZnlPQbDTXTz06dy")]
        public void ABogus_MatchesRealBrowserOracleVectors(string browserSample)
        {
            const string query =
                "device_platform=webapp&aid=6383&channel=channel_pc_web&aweme_id=7372484719365098803" +
                "&pc_client_type=1&version_code=190500&version_name=19.5.0&cookie_enabled=true" +
                "&screen_width=1920&screen_height=1080&browser_language=zh-CN&browser_platform=Win32" +
                "&browser_name=Chrome&browser_version=130.0.0.0&browser_online=true&engine_name=Blink" +
                "&engine_version=130.0.0.0&os_name=Windows&os_version=10&cpu_core_num=8&device_memory=8&platform=PC";
            const string ua =
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/146.0.0.0 Safari/537.36";

            var (browserFields, browserInfo, nowMs) = DecodeABogus(browserSample);
            Assert.Equal(DouyinABogus.DefaultBrowserInfo, browserInfo);

            var signer = new DouyinABogus(ua, browserInfo);
            var mine = signer.ComputeFields(query, "", nowMs);
            foreach (int n in DouyinABogus.FieldOrder)
            {
                if (n >= 60 && n <= 65) continue;
                Assert.True(mine[n] == browserFields[n], $"Field L{n} mismatch: mine={mine[n]} browser={browserFields[n]}");
            }

            string signed = signer.SignAt(query, "", nowMs);
            var (ours, oursInfo, oursNow) = DecodeABogus(signed);
            Assert.Equal(browserInfo, oursInfo);
            Assert.Equal(nowMs, oursNow);
            foreach (int n in DouyinABogus.FieldOrder)
                Assert.Equal(mine[n], ours[n]);
        }

        [Fact]
        public void CookieParser_ExtractsSessionTokensAndFlags()
        {
            var anon = DouyinABogus.ParseCookieHeader("ttwid=abc123; s_v_web_id=verify_xyz");
            Assert.False(anon.LoggedIn);
            Assert.Equal("abc123", anon.Ttwid);
            Assert.Equal("verify_xyz", anon.VerifyFp);
            Assert.False(DouyinABogus.HasLoggedInOrTicketGuardCookie(anon.CookieHeader));

            var authed = DouyinABogus.ParseCookieHeader("ttwid=abc123; UIFID=u1; msToken=m1; sessionid=s1; bd_ticket_guard_client_data=x");
            Assert.True(authed.LoggedIn);
            Assert.Equal("u1", authed.Uifid);
            Assert.Equal("m1", authed.MsToken);
            Assert.True(DouyinABogus.HasLoggedInOrTicketGuardCookie(authed.CookieHeader));
        }

        [Fact]
        public void BuildSignedQueries_IncludeSignatureAndRequiredParams()
        {
            var signer = new DouyinABogus();
            var session = DouyinABogus.ParseCookieHeader("ttwid=tw1; s_v_web_id=verify_1; msToken=ms1");
            string webQ = signer.BuildSignedWebQuery("count=10&refresh_index=1", "", session);
            Assert.Contains("verifyFp=verify_1", webQ);
            Assert.Contains("msToken=ms1", webQ);
            Assert.Contains("&a_bogus=", webQ);

            string liveQ = signer.BuildSignedLiveQuery("web_rid=123456");
            Assert.Contains("aid=6383", liveQ);
            Assert.Contains("web_rid=123456", liveQ);
            Assert.Contains("&a_bogus=", liveQ);
        }
    }
}
