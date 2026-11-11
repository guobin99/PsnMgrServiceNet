using PsnMgr.Models;
using System;
using System.Configuration;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace PsnMgr.Services
{
    /// <summary>
    /// 微信推送双通道：
    /// ① 服务号模板消息（公众号 H5 用户，凭 ST_Person.OpenID + 模板ID，API: cgi-bin/message/template/send）
    /// ② 小程序订阅消息（小程序用户，凭 ST_Person.WX_MPOpenID + 订阅模板ID，API: cgi-bin/message/subscribe/send）
    /// 模板ID 在 Web.config 配置；未配置或用户未订阅时静默跳过
    /// </summary>
    public static class WeChatTemplateService
    {
        private static string MpAppId => ConfigurationManager.AppSettings["WxMpAppId"];
        private static string MpSecret => ConfigurationManager.AppSettings["WxMpAppSecret"];
        private static string GzhAppId => WeChatPayService.AppId;
        private static string GzhSecret => WeChatPayService.AppSecret;

        public static void PushTemplate(int personId, string type, string title, string content)
        {
            Task.Run(async () =>
            {
                try
                {
                    using (var db = new PsnMgrEntities())
                    {
                        var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == personId);
                        if (p == null) return;

                        // ① 服务号模板消息
                        if (!string.IsNullOrEmpty(p.OpenID))
                            await SendGzhTemplateAsync(p.OpenID, type, title, content);

                        // ② 小程序订阅消息
                        string mpOpenId = null;
                        try
                        {
                            //var col = db.Database.SqlQuery<string>("SELECT WX_MPOpenID FROM ST_Person WHERE Person_ID = @p0", personId).FirstOrDefault();                            
                            //mpOpenId = col;
                            mpOpenId = p.UnionID;
                        }
                        catch { }
                        if (!string.IsNullOrEmpty(mpOpenId))
                            await SendMpSubscribeAsync(mpOpenId, type, title, content);
                    }
                }
                catch { /* 推送失败不影响业务 */ }
            });
        }

        private static async Task SendGzhTemplateAsync(string openId, string type, string title, string content)
        {
            string tplId = ConfigurationManager.AppSettings["WxTpl_" + type];
            if (string.IsNullOrEmpty(tplId)) return;
            var token = await GetAccessTokenAsync(GzhAppId, GzhSecret);
            if (token == null) return;
            // 通用关键字结构（实际字段名需与公众平台模板一致，详见 README）
            var json = "{"
                + "\"touser\":\"" + openId + "\","
                + "\"template_id\":\"" + tplId + "\","
                + "\"url\":\"\","
                + "\"data\":{"
                + "\"first\":{\"value\":\"" + title + "\",\"color\":\"#173177\"},"
                + "\"keyword1\":{\"value\":\"" + title + "\"},"
                + "\"keyword2\":{\"value\":\"" + Escape(content) + "\"},"
                + "\"keyword3\":{\"value\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "\"},"
                + "\"remark\":{\"value\":\"详情可在应用内查看\",\"color\":\"#173177\"}"
                + "}}";
            using (var http = new HttpClient())
            {
                var resp = await http.PostAsync(
                    "https://api.weixin.qq.com/cgi-bin/message/template/send?access_token=" + token,
                    new StringContent(json, Encoding.UTF8, "application/json"));
                var body = await resp.Content.ReadAsStringAsync();
                DbApiLogger.Write("wechat.template.send", "POST", json, body, null, 0, body.Contains("\"errcode\":0"));
            }
        }

        private static async Task SendMpSubscribeAsync(string mpOpenId, string type, string title, string content)
        {
            string tplId = ConfigurationManager.AppSettings["WxSub_" + type];
            if (string.IsNullOrEmpty(tplId)) return;
            var token = await GetAccessTokenAsync(MpAppId, MpSecret);
            if (token == null) return;
            // 订阅消息字段（thing 类字段限20字符）
            var t = title.Length > 20 ? title.Substring(0, 20) : title;
            var c = content.Length > 20 ? content.Substring(0, 20) : content;
            var json = "{"
                + "\"touser\":\"" + mpOpenId + "\","
                + "\"template_id\":\"" + tplId + "\","
                + "\"page\":\"pages/home/home\","
                + "\"data\":{\"thing1\":{\"value\":\"" + Escape(t) + "\"},"
                + "\"thing2\":{\"value\":\"" + Escape(c) + "\"},"
                + "\"time3\":{\"value\":\"" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "\"}}"
                + "}";
            using (var http = new HttpClient())
            {
                var resp = await http.PostAsync(
                    "https://api.weixin.qq.com/cgi-bin/message/subscribe/send?access_token=" + token,
                    new StringContent(json, Encoding.UTF8, "application/json"));
                var body = await resp.Content.ReadAsStringAsync();
                DbApiLogger.Write("wechat.subscribe.send", "POST", json, body, null, 0, body.Contains("\"errcode\":0"));
            }
        }

        private static async Task<string> GetAccessTokenAsync(string appId, string secret)
        {
            if (string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(secret)) return null;
            using (var http = new HttpClient())
            {
                var json = await http.GetStringAsync(string.Format(
                    "https://api.weixin.qq.com/cgi-bin/token?grant_type=client_credential&appid={0}&secret={1}", appId, secret));
                dynamic r = Newtonsoft.Json.JsonConvert.DeserializeObject(json);
                return r != null && r.access_token != null ? (string)r.access_token : null;
            }
        }

        private static string Escape(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("\"", "'");
        }
    }
}
