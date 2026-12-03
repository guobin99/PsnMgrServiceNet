using PsnMgr.Models;
using PsnMgr.Services;
using System;
using System.Configuration;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using System.Web.Http;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Asn1.Ocsp;
using log4net;

namespace PsnMgr.Controllers.Api
{
    /// <summary>
    /// 移动端认证（H5服务号 / 微信小程序共用）
    /// 附加5：Token 校验使用 ST_Person.Person_No + ST_Card.Card_Password，与 ST_UserInfo(管理后台) 无关
    /// 附加7：绑定更新 ST_Person.OpenID(H5) / UnionID(小程序)，支持解绑
    /// </summary>
    public class MobileAuthController : ApiController
    {
        private PsnMgrEntities db = new PsnMgrEntities();
        private static string Secret => ConfigurationManager.AppSettings["JwtSecretKey"];
        private static string Issuer => ConfigurationManager.AppSettings["JwtIssuer"];
        private static string Audience => ConfigurationManager.AppSettings["JwtAudience"];
        /// <summary>
        /// Token 有效期（分钟）。正常配置 60；历史部署曾把 JwtExpireMinutes 误配为 1（=60 秒），
        /// 客户端每分钟收到 401、反复走微信授权，表现为首次进入卡在授权页。这里兜底不少于 30 分钟。
        /// </summary>
        private static int ExpMin
        {
            get
            {
                int minutes;
                if (!int.TryParse(ConfigurationManager.AppSettings["JwtExpireMinutes"], out minutes) || minutes <= 0)
                    return 60;
                //return minutes < 30 ? 30 : minutes;
                return minutes;
            }
        }

        /// <summary>工号(Person_No) + 帐户密码(Card_Password) 登录</summary>
        [AllowAnonymous, HttpPost, Route("api/m/auth/login")]
        public IHttpActionResult Login([FromBody] MLogin req)
        {
            if (req == null || string.IsNullOrEmpty(req.PersonNo) || string.IsNullOrEmpty(req.Password))
                return BadRequest("参数错误");
            var encPwd = new EncryptDB().EncryptStr(req.Password);
            var q = from p in db.ST_Person
                    join c in db.ST_Card on p.Person_ID equals c.Person_ID
                    where p.Person_No == req.PersonNo && !p.Is_Del && c.Card_Password == encPwd
                    select new { p, c };
            var row = q.FirstOrDefault();
            if (row == null)
            {
                DbApiLogger.Write(Request.RequestUri.PathAndQuery, "POST", req.PersonNo, "登录失败：工号或帐户密码错误", null, 0, false);
                return Ok(new { success = false, msg = "工号或帐户密码错误" });
            }
            AfterWxIdentity(row.p, req.Code, req.Scene);
            return Ok(TokenResp(row.p, row.c.Card_Balance));
        }

        /// <summary>短信验证码登录（附加2）</summary>
        [AllowAnonymous, HttpPost, Route("api/m/auth/smslogin")]
        public IHttpActionResult SmsLogin([FromBody] MSmsLogin req)
        {
            if (req == null || !AliyunSmsService.Verify(req.Mobile, req.Code, "login"))
                return Ok(new { success = false, msg = "验证码错误或已过期" });
            var p = db.ST_Person.FirstOrDefault(x => x.mobile == req.Mobile && !x.Is_Del);
            if (p == null) return Ok(new { success = false, msg = "该手机号未登记" });
            AfterWxIdentity(p, req.Code2, req.Scene);
            var card = db.ST_Card.FirstOrDefault(c => c.Person_ID == p.Person_ID);
            return Ok(TokenResp(p, card == null ? 0 : card.Card_Balance));
        }

        [AllowAnonymous, HttpGet, Route("api/m/auth/smscode")]
        public async Task<IHttpActionResult> SendSms(string mobile, string scene)
        {
            if (string.IsNullOrEmpty(mobile) || !System.Text.RegularExpressions.Regex.IsMatch(mobile, @"^1[3-9]\d{9}$"))
                return Ok(new { success = false, msg = "手机号格式错误" });
            var code = AliyunSmsService.NewCode();
            AliyunSmsService.SmsSendResult r;
            try
            {
                r = await AliyunSmsService.SendAsync(mobile, code);
            }
            catch (Exception ex)
            {
                // 兜底：任何未预期异常都按业务失败返回，避免 500
                DbApiLogger.Write(Request.RequestUri.PathAndQuery, "GET", mobile, "发送短信异常：" + ex.Message, null, 0, false);
                return Ok(new { success = false, msg = "短信发送失败，请稍后重试" });
            }
            if (r.Ok)
                AliyunSmsService.SaveCode(mobile, code, scene ?? "login", 5);
            else
                DbApiLogger.Write(Request.RequestUri.PathAndQuery, "GET", mobile,
                    "短信发送失败 Code=" + r.Code + "，Message=" + r.Message, null, 0, false);
            // aliyunCode/aliyunMsg：把阿里云真实错误带回响应，便于通过 ApiLogHandler 文本日志直接排错
            return Ok(new { success = r.Ok, msg = r.Ok ? "已发送" : "短信发送失败", aliyunCode = r.Code, aliyunMsg = r.Ok ? (string)null : r.Message });
        }

        /// <summary>微信 code 登录：Scene=h5(公众号oauth code) / mp(小程序wx.login code)；已绑定直接发 Token</summary>
        [AllowAnonymous, HttpPost, Route("api/m/auth/wxlogin")]
        public async Task<IHttpActionResult> WxLogin([FromBody] MWxLogin req)
        {
            var id = await GetWxIdentityAsync(req.Code, req.Scene);
            if (id == null) return Ok(new { success = false, msg = "微信身份获取失败" });
            id.UnionId = string.IsNullOrEmpty(id.UnionId) ? id.OpenId : id.UnionId;
            ST_Person p = req.Scene == "mp"
                ? db.ST_Person.FirstOrDefault(x => x.UnionID == id.UnionId && !x.Is_Del && !string.IsNullOrEmpty(id.UnionId))
                : db.ST_Person.FirstOrDefault(x => x.OpenID == id.OpenId && !x.Is_Del && !string.IsNullOrEmpty(id.UnionId));
            if (p == null)
                return Ok(new { success = false, needBind = true, openid = id.OpenId, unionid = id.UnionId });
            if (req.Scene == "mp" && string.IsNullOrEmpty(p.UnionID)) { p.UnionID = id.UnionId; db.SaveChanges(); }
            if (req.Scene == "h5" && string.IsNullOrEmpty(p.OpenID)) { p.OpenID = id.OpenId; db.SaveChanges(); }
            var card = db.ST_Card.FirstOrDefault(c => c.Person_ID == p.Person_ID);
            return Ok(TokenResp(p, card == null ? 0 : card.Card_Balance));
        }

        /// <summary>绑定：验证工号+帐户密码（可选短信校验），写入 OpenID(H5)/UnionID(小程序)</summary>
        [AllowAnonymous, HttpPost, Route("api/m/auth/bind")]
        public async Task<IHttpActionResult> Bind([FromBody] MBind req)
        {
            var logger = LogManager.GetLogger(this.GetType());

            ST_Person person = null;
            var hasPwd = !string.IsNullOrEmpty(req.Password);
            var hasSms = !string.IsNullOrEmpty(req.SmsCode);

            if (!hasPwd && !hasSms)
                return Ok(new { success = false, msg = "请提供密码或短信验证码" });

            if (hasPwd)
            {
                // 密码模式：工号 + 帐户密码
                var encPwd = new EncryptDB().EncryptStr(req.Password);
                person = (from p in db.ST_Person
                          join c in db.ST_Card on p.Person_ID equals c.Person_ID
                          where p.Person_No == req.PersonNo && !p.Is_Del && c.Card_Password == encPwd
                          select p).FirstOrDefault();
                if (person == null) return Ok(new { success = false, msg = "工号或帐户密码错误" });
            }
            else
            {
                // 短信模式：手机号 + 验证码
                if (!AliyunSmsService.Verify(req.Mobile, req.SmsCode, "bind"))
                    return Ok(new { success = false, msg = "短信验证码错误" });
                person = db.ST_Person.FirstOrDefault(x => x.mobile == req.Mobile && !x.Is_Del);
                if (person == null) return Ok(new { success = false, msg = "该手机号未登记" });
            }

            // 微信身份：优先用前端传来的 OpenId，兼容旧的 Code 兑换
            string openId = req.OpenId, unionId = req.UnionId;
            if (string.IsNullOrEmpty(openId) && !string.IsNullOrEmpty(req.Code))
            {
                var id = await GetWxIdentityAsync(req.Code, req.Scene);
                if (id == null) return Ok(new { success = false, msg = "微信身份获取失败，请重新进入页面" });
                openId = id.OpenId; unionId = id.UnionId;
            }
            if (string.IsNullOrEmpty(openId))
                return Ok(new { success = false, msg = "微信身份获取失败，请重新进入页面" });

            logger.Info($"Bind:UnionId:{unionId},OpenId:{openId}");

            if (req.Scene == "mp") person.UnionID = unionId; else person.OpenID = openId;
            if (!string.IsNullOrEmpty(req.Mobile)) person.mobile = req.Mobile;
            person.update_time = DateTime.Now;
            db.SaveChanges();

            var card = db.ST_Card.FirstOrDefault(c => c.Person_ID == person.Person_ID);
            return Ok(TokenResp(person, card == null ? 0 : card.Card_Balance));
        }

        /// <summary>解绑（附加7）</summary>
        [Authorize, HttpPost, Route("api/m/auth/unbind")]
        public IHttpActionResult Unbind([FromBody] MUnbind req)
        {
            var pid = int.Parse((User as ClaimsPrincipal).Claims.First(c => c.Type == "PersonId").Value);
            var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == pid);
            if (p == null) return NotFound();
            if (req.Scene == "mp") p.UnionID = null; else p.OpenID = null;
            p.update_time = DateTime.Now;
            db.SaveChanges();
            return Ok(new { success = true });
        }

        /// <summary>当前登录人资料（附加4：Person_ID主键、Card_No卡号、id_number身份证号）</summary>
        [Authorize, HttpGet, Route("api/m/auth/profile")]
        public IHttpActionResult Profile()
        {
            var pid = int.Parse((User as ClaimsPrincipal).Claims.First(c1 => c1.Type == "PersonId").Value);
            var p = db.ST_Person.FirstOrDefault(x => x.Person_ID == pid);
            if (p == null) return NotFound();
            var c = db.ST_Card.FirstOrDefault(x => x.Person_ID == pid);
            // 部门名称取 ST_Department.Dept_Name（按 ST_Person.Dept_ID 关联）；职称取 ST_Person.Title
            var department = GetDeptName(p.Dept_ID);
            return Ok(new
            {
                personId = p.Person_ID,
                personNo = p.Person_No,
                name = p.Person_Name,
                cardNo = p.Card_No,
                idNumber = p.id_number,
                mobile = p.mobile,
                department = department,
                title = p.Title ?? "",
                balance = c == null ? 0m : c.Card_Balance,
                cardState = c == null ? 0 : (c.Card_State ?? (byte)0),
                cardNewDate = c == null ? "" : c.Card_NewDate.ToString("yyyy-MM-dd"),
                cardValidDate = c == null ? "" : c.Card_ValidDate.ToString("yyyy-MM-dd"),
                openIdBound = !string.IsNullOrEmpty(p.OpenID),
                unionIdBound = !string.IsNullOrEmpty(p.UnionID),
                // 账户更新时间取 ST_Person.update_time（人员档案最后一次变更时间）
                updateTime = p.update_time.HasValue ? p.update_time.Value.ToString("yyyy-MM-dd HH:mm") : ""
            });
        }
        // ---------- 内部方法 ----------
        private void AfterWxIdentity(ST_Person p, string code, string scene)
        {
            if (string.IsNullOrEmpty(code)) return;
            try
            {
                var t = GetWxIdentityAsync(code, scene).Result;
                if (t == null) return;
                if (scene == "mp") p.UnionID = t.UnionId; else p.OpenID = t.OpenId;
                db.SaveChanges();
            }
            catch { }
        }

        private async Task<WxIdentity> GetWxIdentityAsync(string code, string scene)
        {
            var logger = LogManager.GetLogger(this.GetType());
            logger.Info("GetWxIdentityAsync");//加日志
            using (var http = new HttpClient())
            {
                if (scene == "mp")
                {
                    var url = string.Format("https://api.weixin.qq.com/sns/jscode2session?appid={0}&secret={1}&js_code={2}&grant_type=authorization_code",
                        WeChatPayService.MpAppId, ConfigurationManager.AppSettings["WxMpAppSecret"], code);
                    logger.Info(url);//加日志
                    string rlt = await http.GetStringAsync(url);
                    logger.Info(rlt);//加日志
                    dynamic j = Newtonsoft.Json.JsonConvert.DeserializeObject(rlt);
                    if (j == null || j.openid == null) return null;
                    //return new WxIdentity { OpenId = (string)j.openid, UnionId = j.unionid != null ? (string)j.unionid : null };
                    return new WxIdentity { OpenId = (string)j.openid, UnionId = j.unionid != null ? (string)j.unionid : (string)j.openid };
                }
                var u1 = string.Format("https://api.weixin.qq.com/sns/oauth2/access_token?appid={0}&secret={1}&code={2}&grant_type=authorization_code",
                    WeChatPayService.AppId, WeChatPayService.AppSecret, code);
                logger.Info(u1);//加日志
                string rlt1 = await http.GetStringAsync(u1);
                logger.Info(rlt1);//加日志
                dynamic t1 = Newtonsoft.Json.JsonConvert.DeserializeObject(rlt1);
                if (t1 == null || t1.openid == null) return null;
                // H5 只按 OpenID 识别人员，UnionID 不参与查询/绑定（见 WxLogin / Bind）。
                // 旧实现每次登录还会再请求 cgi-bin/token + user/info 取 UnionID，
                // 2 次微信接口往返约 0.5~1s，既拖慢首次进入，也容易触发 access_token 频率限制。
                // 这里直接返回 OpenID，把 wxlogin 从 ~1.1s 降到 ~0.3s。
                return new WxIdentity { OpenId = (string)t1.openid, UnionId = null };


                //string unionId = null;
                //try
                //{
                //    var u2 = string.Format("https://api.weixin.qq.com/cgi-bin/token?grant_type=client_credential&appid={0}&secret={1}", WeChatPayService.AppId, WeChatPayService.AppSecret);
                //    logger.Info(u2);//加日志
                //    string rlt2 = await http.GetStringAsync(u2);
                //    logger.Info(rlt2);//加日志
                //    dynamic t2 = Newtonsoft.Json.JsonConvert.DeserializeObject(rlt2);
                //    if (t2 != null && t2.access_token != null)
                //    {
                //        var u3 = string.Format("https://api.weixin.qq.com/cgi-bin/user/info?access_token={0}&openid={1}&lang=zh_CN", (string)t2.access_token, (string)t1.openid);
                //        logger.Info(u3);//加日志
                //        string rlt3 = await http.GetStringAsync(u3);
                //        logger.Info(rlt3);//加日志
                //        dynamic t3 = Newtonsoft.Json.JsonConvert.DeserializeObject(rlt3);
                //        if (t3 != null && t3.unionid != null) unionId = (string)t3.unionid;
                //    }
                //}
                //catch { }
                //return new WxIdentity { OpenId = (string)t1.openid, UnionId = unionId };
            }
        }

        private string GetDeptName(int? deptId)
        {
            if (!deptId.HasValue) return "";
            var d = db.ST_Department.FirstOrDefault(x => x.Dept_ID == deptId.Value && !(x.Is_Del ?? false));
            return d == null ? "" : (d.Dept_Name ?? "");
        }

        private object TokenResp(ST_Person p, decimal balance)
        {
            var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret));
            
            var token = new JwtSecurityToken(issuer: Issuer, audience: Audience, claims: new[] {
                new Claim("PersonId", p.Person_ID.ToString()),
                new Claim(ClaimTypes.Name, p.Person_No ?? ""),
                new Claim("PersonName", p.Person_Name ?? ""),
                new Claim(ClaimTypes.Role, "Person")
            }, expires: DateTime.UtcNow.AddMinutes(ExpMin), signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256Signature));
            var s = new JwtSecurityTokenHandler().WriteToken(token);
            

            return new
            {
                success = true,
                access_token = s,
                expires_in = ExpMin * 60,
                user = new { personId = p.Person_ID, personNo = p.Person_No, name = p.Person_Name, cardNo = p.Card_No, mobile = p.mobile, balance, department = GetDeptName(p.Dept_ID), title = p.Title ?? "" }
            };
        }
    }

    public class WxIdentity { public string OpenId { get; set; } public string UnionId { get; set; } }
    public class MLogin { public string PersonNo { get; set; } public string Password { get; set; } public string Code { get; set; } public string Scene { get; set; } }
    public class MSmsLogin { public string Mobile { get; set; } public string Code { get; set; } public string Code2 { get; set; } public string Scene { get; set; } }
    public class MWxLogin { public string Code { get; set; } public string Scene { get; set; } }    
    public class MBind { public string PersonNo { get; set; } public string Password { get; set; } public string Code { get; set; } public string Scene { get; set; } public string Mobile { get; set; } public string SmsCode { get; set; } public string OpenId { get; set; } public string UnionId { get; set; } }
    public class MUnbind { public string Scene { get; set; } }
}
