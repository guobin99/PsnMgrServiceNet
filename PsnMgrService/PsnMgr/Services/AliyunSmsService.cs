using System;
using System.Configuration;
using System.Data.SqlClient;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace PsnMgr.Services
{
    /// <summary>阿里云短信服务（附加2），Pop RPC 原生签名实现，无需额外 SDK</summary>
    public class AliyunSmsService
    {
        // Trim()：防止配置值首尾误带空格/换行导致 HMAC 签名不匹配（SignatureDoesNotMatch 的最常见原因）
        private static string AccessKeyId => (ConfigurationManager.AppSettings["AliAccessKeyId"] ?? "").Trim();
        private static string AccessKeySecret => (ConfigurationManager.AppSettings["AliAccessKeySecret"] ?? "").Trim();
        private static string SignName => (ConfigurationManager.AppSettings["AliSmsSignName"] ?? "").Trim();
        private static string TemplateCode => (ConfigurationManager.AppSettings["AliSmsTemplateCode"] ?? "").Trim();
        private static string Cs => new System.Data.Entity.Core.EntityClient.EntityConnectionStringBuilder(
            ConfigurationManager.ConnectionStrings["PsnMgrEntities"].ConnectionString).ProviderConnectionString;

        public static string NewCode()
        {
            var r = new Random(Guid.NewGuid().GetHashCode());
            return r.Next(100000, 999999).ToString();
        }

        /// <summary>短信发送结果（含阿里云业务码，便于排错）</summary>
        public class SmsSendResult
        {
            public bool Ok { get; set; }
            /// <summary>阿里云业务码：OK / isv.BUSINESS_LIMIT_CONTROL / SignatureDoesNotMatch 等</summary>
            public string Code { get; set; }
            public string Message { get; set; }
        }

        public static async Task<SmsSendResult> SendAsync(string mobile, string code)
        {
            // 关键：必须用 StringComparer.Ordinal（字节序）排序！
            // SortedDictionary 默认用 CurrentCulture 比较，在 zh-CN 下 "SignatureMethod" 会排在
            // "SignName" 之前（忽略大小写时 'a' < 'n'），导致待签名字符串与阿里云按 Ordinal
            // 重排的结果不一致 → SignatureDoesNotMatch。这是本接口此前所有短信失败的根因。
            var ps = new System.Collections.Generic.SortedDictionary<string, string>(System.StringComparer.Ordinal)
            {
                {"AccessKeyId", AccessKeyId}, {"Action", "SendSms"}, {"Format", "JSON"},
                {"PhoneNumbers", mobile}, {"RegionId", "cn-hangzhou"}, {"SignName", SignName},
                {"SignatureMethod", "HMAC-SHA1"}, {"SignatureNonce", Guid.NewGuid().ToString()},
                {"SignatureVersion", "1.0"}, {"TemplateCode", TemplateCode},
                {"TemplateParam", "{\"code\":\"" + code + "\"}"},
                {"Timestamp", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)}, {"Version", "2017-05-25"}
            };
            var sb = new StringBuilder();
            foreach (var kv in ps) sb.Append('&').Append(Percent(kv.Key)).Append('=').Append(Percent(kv.Value));
            var strToSign = "GET&%2F&" + Percent(sb.ToString().Substring(1));
            var hmac = new HMACSHA1(Encoding.UTF8.GetBytes((AccessKeySecret ?? "") + "&"));
            var sig = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(strToSign)));
            var url = "https://dysmsapi.aliyuncs.com/?Signature=" + Percent(sig) + sb;
            using (var http = new HttpClient())
            {
                string body;
                try
                {
                    // 400 也带业务错误报文（isv.* / SignatureDoesNotMatch 等），必须读出来，
                    // 不能用 GetStringAsync——它遇非200直接抛异常并丢弃响应体，导致无法排错
                    var resp = await http.GetAsync(url);
                    body = await resp.Content.ReadAsStringAsync();
                }
                catch (Exception ex)
                {
                    DbApiLogger.Write("aliyun.SendSms", "GET", mobile, "网络异常：" + ex.Message, null, 0, false);
                    return new SmsSendResult { Ok = false, Code = "NETWORK_ERROR", Message = "短信服务网络异常" };
                }
                string bizCode = null, bizMsg = null;
                try
                {
                    dynamic j = Newtonsoft.Json.JsonConvert.DeserializeObject(body);
                    bizCode = (string)j.Code;
                    bizMsg = (string)j.Message;
                }
                catch { /* 非JSON响应（如网关HTML错误页），保留原文入日志 */ }
                var ok = string.Equals(bizCode, "OK", StringComparison.OrdinalIgnoreCase);
                // 排查用：记录密钥长度与前8位SHA256指纹（不可反推），用于确认服务器实际加载的 Secret 是否正确
                string fp;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    fp = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(AccessKeySecret))).Replace("-", "").Substring(0, 8);
                DbApiLogger.Write("aliyun.SendSms", "GET", mobile, body + " [secretLen=" + AccessKeySecret.Length + " secretFP=" + fp + "]", null, 0, ok);
                return new SmsSendResult { Ok = ok, Code = bizCode ?? "UNKNOWN", Message = string.IsNullOrEmpty(bizMsg) ? body : bizMsg };
            }
        }

        public static void SaveCode(string mobile, string code, string scene, int minutes)
        {
            using (var cn = new SqlConnection(Cs))
            using (var cmd = new SqlCommand(
                "INSERT INTO WX_SmsCode(Mobile,Code,Scene,Expire_Time) VALUES(@m,@c,@s,DATEADD(mi,@mi,GETDATE()))", cn))
            {
                cmd.Parameters.AddWithValue("@m", mobile); cmd.Parameters.AddWithValue("@c", code);
                cmd.Parameters.AddWithValue("@s", scene); cmd.Parameters.AddWithValue("@mi", minutes);
                cn.Open(); cmd.ExecuteNonQuery();
            }
        }

        public static bool Verify(string mobile, string code, string scene)
        {
            using (var cn = new SqlConnection(Cs))
            using (var cmd = new SqlCommand(
                @"UPDATE TOP(1) WX_SmsCode SET Used=1
                  WHERE Mobile=@m AND Code=@c AND Scene=@s AND Used=0 AND Expire_Time>GETDATE();
                  SELECT @@ROWCOUNT", cn))
            {
                cmd.Parameters.AddWithValue("@m", mobile); cmd.Parameters.AddWithValue("@c", code);
                cmd.Parameters.AddWithValue("@s", scene);
                cn.Open(); return (int)cmd.ExecuteScalar() > 0;
            }
        }

        private static string Percent(string s)
        {
            var ub = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(s ?? ""))
            {
                if ("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.~".IndexOf((char)b) >= 0) ub.Append((char)b);
                else ub.Append('%').Append(b.ToString("X2"));
            }
            return ub.ToString();
        }
    }
}
