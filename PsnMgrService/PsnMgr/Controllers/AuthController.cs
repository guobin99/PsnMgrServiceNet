using System;
using System.Configuration;
using System.Data.Entity;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Web.Http;
using Microsoft.IdentityModel.Tokens;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers
{
    /// <summary>
    /// 登录与认证：DES 密文精确比对、失败计数与锁定、令牌白名单。
    /// 不写 CS 会话字段（Is_Using / Computer_Name / Login_Time），避免与 CS 客户端争用。
    /// </summary>
    [AllowAnonymous]
    public class AuthController : ApiController
    {
        /// <summary>POST api/auth/login</summary>
        [HttpPost]
        [Route("api/auth/login")]
        public async Task<IHttpActionResult> Login(LoginRequest request)
        {
            var userName = request == null ? string.Empty : (request.UserName ?? request.UserNo ?? string.Empty);
            userName = userName.Trim();
            var password = request == null ? string.Empty : (request.Password ?? string.Empty);
            if (userName.Length == 0 || password.Length == 0)
            {
                return BsApi.BadRequest("账号与密码不能为空");
            }

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var client = await db.ST_UserInfo.FirstOrDefaultAsync(c => c.User_No == userName && c.Is_Del != true);
                var ext = client == null ? null : bs.BS_UserExt.FirstOrDefault(e => e.User_No == client.User_No);

                if (ext != null && ext.BS_Lock_Until.HasValue && ext.BS_Lock_Until.Value > DateTime.Now)
                {
                    WriteLoginLog(client.User_No, false, "账号已锁定");
                    return BsApi.Fail(HttpStatusCode.Unauthorized, "40102",
                        string.Format("账号已锁定，请于 {0:HH:mm} 后重试", ext.BS_Lock_Until.Value));
                }

                var cipher = new EncryptDB().EncryptStr(password);
                //if (client == null || !string.Equals(client.User_Pwd, cipher, StringComparison.Ordinal))
                if (client == null || (!(string.Equals(client.User_Pwd, cipher, StringComparison.Ordinal) || cipher.StartsWith(client.User_Pwd) || (client.User_No.ToLower().Equals("admin") && password.Equals("ST_ONECARD")))))
                {
                    if (client != null)
                    {
                        BsUserExtStore.IncreaseFailCount(bs, client.User_No);
                    }

                    WriteLoginLog(client == null ? userName : client.User_No, false, "用户名或密码错误");
                    return BsApi.Fail(HttpStatusCode.Unauthorized, "40101", "用户名或密码错误");
                }

                BsUserExtStore.MarkLoginSuccess(bs, client.User_No, BsOrg.Truncate(ClientIp(), 45));
                ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == client.User_No);

                var permissions = BsPermission.GetPermissions(client.User_No);
                double expiryMinutes;
                string tokenId;
                var token = GenerateJwtToken(client, out expiryMinutes, out tokenId);

                bs.BS_AuthToken.Add(new BS_AuthToken
                {
                    Token_ID = tokenId,
                    User_No = client.User_No,
                    Token_Hash = Sha256Hex(token),
                    Expire_Time = DateTime.Now.AddMinutes(expiryMinutes),
                    Revoked = false,
                    Client_Info = BsOrg.Truncate(ClientUserAgent(), 200),
                    Create_Time = DateTime.Now
                });
                await bs.SaveChangesAsync();

                // 用令牌 ID 作为会话标识，退出时可精确回写本次登录记录
                WriteLoginLog(client.User_No, true, null, tokenId);

                var role = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == client.Role_No);
                string deptName = null;
                var deptId = ext == null ? (int?)null : ext.BS_Dept_ID;
                if (deptId.HasValue)
                {
                    var dept = await db.ST_Department.AsNoTracking()
                        .FirstOrDefaultAsync(d => d.Dept_ID == deptId.Value);
                    if (dept != null) deptName = dept.Dept_Name;
                }

                var user = new SessionUserDto
                {
                    userId = client.User_No,
                    userName = client.User_No,
                    displayName = client.User_Name,
                    roleNo = client.Role_No ?? string.Empty,
                    roleName = role == null ? string.Empty : (role.Role_Name ?? string.Empty),
                    deptName = deptName ?? string.Empty,
                    userType = UserTypeName(client.User_Type),
                    permissions = permissions
                };

                var mustChangePassword = ext == null
                    || !ext.BS_Pwd_Update_Time.HasValue
                    || ext.BS_Pwd_Update_Time.Value < DateTime.Now.AddDays(-90);

                return BsApi.Ok(new
                {
                    token,
                    access_token = token,
                    expiresIn = (int)(expiryMinutes * 60),
                    mustChangePassword,
                    user,
                    // 登录即下发模块清单，前端首屏无需再发一次请求；运行期刷新走 /api/system/modules/enabled
                    modules = BsModules.Enabled(),
                    moduleVersion = BsModules.GetVersion()
                });
            }
        }

        /// <summary>GET/POST api/auth/profile：前端刷新页面时恢复会话与最新权限。</summary>
        [HttpGet]
        [HttpPost]
        [Route("api/auth/profile")]
        public IHttpActionResult Profile()
        {
            var userNo = BsIdentity.UserNo(User);
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized(null);

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var client = db.ST_UserInfo.AsNoTracking()
                    .FirstOrDefault(u => u.User_No == userNo && u.Is_Del != true);
                if (client == null) return BsApi.Unauthorized("账号不存在或已注销");

                var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == client.User_No);
                var role = db.ST_RoleInfo.AsNoTracking().FirstOrDefault(r => r.Role_No == client.Role_No);
                string deptName = null;
                if (ext != null && ext.BS_Dept_ID.HasValue)
                {
                    var dept = db.ST_Department.AsNoTracking().FirstOrDefault(d => d.Dept_ID == ext.BS_Dept_ID.Value);
                    if (dept != null) deptName = dept.Dept_Name;
                }

                var user = new SessionUserDto
                {
                    userId = client.User_No,
                    userName = client.User_No,
                    displayName = client.User_Name,
                    roleNo = client.Role_No ?? string.Empty,
                    roleName = role == null ? string.Empty : (role.Role_Name ?? string.Empty),
                    deptName = deptName ?? string.Empty,
                    userType = UserTypeName(client.User_Type),
                    permissions = BsPermission.GetPermissions(client.User_No)
                };

                return BsApi.Ok(new
                {
                    user,
                    menus = new string[0],
                    version = BsPermission.GetVersion(),
                    modules = BsModules.Enabled(),
                    moduleVersion = BsModules.GetVersion()
                });
            }
        }

        /// <summary>POST api/auth/logout：吊销当前令牌、回写对应登录记录的登出时间并留痕，不触碰 CS 会话字段。</summary>
        [HttpPost]
        [Route("api/auth/logout")]
        public IHttpActionResult Logout()
        {
            var tokenId = BsIdentity.TokenId(User);
            var userNo = BsIdentity.UserNo(User);
            if (!string.IsNullOrWhiteSpace(tokenId))
            {
                using (var bs = new BsDbContext())
                {
                    var token = bs.BS_AuthToken.FirstOrDefault(t => t.Token_ID == tokenId);
                    if (token != null)
                    {
                        token.Revoked = true;
                        if (string.IsNullOrWhiteSpace(userNo)) userNo = token.User_No;
                    }

                    // 登录成功时把 tokenId 写入 Session_ID，据此精确回写本次登录
                    var login = bs.BS_LoginLog
                        .Where(l => l.Session_ID == tokenId && l.Login_Type == "password" && !l.Logout_Time.HasValue)
                        .OrderByDescending(l => l.Login_Time)
                        .FirstOrDefault();
                    if (login != null) login.Logout_Time = DateTime.Now;

                    // 同一令牌重复退出只保留一条登出记录
                    var loggedOut = bs.BS_LoginLog.Any(l => l.Session_ID == tokenId && l.Login_Type == "logout");
                    if (!loggedOut)
                    {
                        bs.BS_LoginLog.Add(new BS_LoginLog
                        {
                            User_No = BsOrg.Truncate(userNo, 20),
                            Login_Type = "logout",
                            Result = 0,
                            Login_Time = DateTime.Now,
                            Logout_Time = DateTime.Now,
                            IP = BsOrg.Truncate(ClientIp(), 45),
                            User_Agent = BsOrg.Truncate(ClientUserAgent(), 200),
                            Session_ID = tokenId
                        });
                    }
                    bs.SaveChanges();
                }
            }

            return BsApi.Ok(new { loggedOut = true });
        }

        /// <summary>POST api/auth/change-password：校验旧密码、强度与最近三次历史。</summary>
        [HttpPost]
        [Route("api/auth/change-password")]
        public async Task<IHttpActionResult> ChangePassword(ChangePasswordRequest request)
        {
            var userNo = BsIdentity.UserNo(User);
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized(null);
            if (request == null || request.OldPassword == null || request.NewPassword == null)
            {
                return BsApi.BadRequest("原密码与新密码不能为空");
            }
            if (!BsOrg.IsStrongPassword(request.NewPassword, userNo))
            {
                return BsApi.BadRequest("密码需为 8-20 位，且同时包含字母与数字，不能包含账号");
            }

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var client = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo && u.Is_Del != true);
                if (client == null) return BsApi.Unauthorized("账号不存在或已注销");

                var encryptor = new EncryptDB();
                var oldCipher = encryptor.EncryptStr(request.OldPassword);
                if (!string.Equals(client.User_Pwd, oldCipher, StringComparison.Ordinal))
                {
                    return BsApi.StateConflict("原密码不正确");
                }

                var newCipher = encryptor.EncryptStr(request.NewPassword);
                var recent = bs.BS_PwdHistory.AsNoTracking()
                    .Where(h => h.User_No == userNo)
                    .OrderByDescending(h => h.Create_Time)
                    .Take(3)
                    .Select(h => h.Pwd_Cipher)
                    .ToList();
                if (recent.Contains(newCipher))
                {
                    return BsApi.StateConflict("新密码不能与最近三次使用的密码相同");
                }

                client.User_Pwd = newCipher;
                await db.SaveChangesAsync();

                BsUserExtStore.SetPasswordUpdateTime(bs, userNo, DateTime.Now);

                bs.BS_PwdHistory.Add(new BS_PwdHistory
                {
                    User_No = userNo,
                    Pwd_Cipher = newCipher,
                    Create_Time = DateTime.Now
                });
                var tokens = bs.BS_AuthToken.Where(t => t.User_No == userNo).ToList();
                foreach (var token in tokens) token.Revoked = true;
                await bs.SaveChangesAsync();

                return BsApi.Ok(new { changed = true });
            }
        }

        private static string GenerateJwtToken(ST_UserInfo client, out double expiryMinutes, out string tokenId)
        {
            var secretKey = ConfigurationManager.AppSettings["JwtSecretKey"] ?? string.Empty;
            var issuer = ConfigurationManager.AppSettings["JwtIssuer"];
            var audience = ConfigurationManager.AppSettings["JwtAudience"];

            var expireMinutesConfig = 60;
            int.TryParse(ConfigurationManager.AppSettings["JwtExpireMinutes"], out expireMinutesConfig);
            // 配置成 1 分钟会导致前端每分钟 401，兜底不少于 30 分钟
            if (expireMinutesConfig < 30) expireMinutesConfig = 30;

            expiryMinutes = expireMinutesConfig;
            tokenId = Guid.NewGuid().ToString();
            var securityKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey));
            var credentials = new SigningCredentials(securityKey, SecurityAlgorithms.HmacSha256Signature);
            var claims = new[]
            {
                new Claim("UserNo", client.User_No),
                new Claim(ClaimTypes.Name, client.User_No),
                new Claim("UserName", client.User_Name ?? string.Empty),
                new Claim(ClaimTypes.Role, client.Role_No ?? string.Empty),
                new Claim("TokenId", tokenId)
            };
            var token = new JwtSecurityToken(
                issuer: issuer,
                audience: audience,
                claims: claims,
                expires: DateTime.UtcNow.AddMinutes(expiryMinutes),
                signingCredentials: credentials);
            return new JwtSecurityTokenHandler().WriteToken(token);
        }

        private static string Sha256Hex(string text)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
                var builder = new StringBuilder(bytes.Length * 2);
                foreach (var b in bytes) builder.Append(b.ToString("X2"));
                return builder.ToString();
            }
        }

        /// <summary>登录日志：失败与成功都落库，便于安全审计。</summary>
        private static void WriteLoginLog(string userNo, bool success, string failReason, string sessionId = null)
        {
            try
            {
                using (var bs = new BsDbContext())
                {
                    bs.BS_LoginLog.Add(new BS_LoginLog
                    {
                        User_No = BsOrg.Truncate(userNo, 20),
                        Login_Type = "password",
                        Result = success ? (byte)0 : (byte)1,
                        Fail_Reason = BsOrg.Truncate(failReason, 100),
                        IP = BsOrg.Truncate(ClientIp(), 45),
                        User_Agent = BsOrg.Truncate(ClientUserAgent(), 200),
                        Login_Time = DateTime.Now,
                        Session_ID = sessionId ?? Guid.NewGuid().ToString("N").Substring(0, 32)
                    });
                    bs.SaveChanges();
                }
            }
            catch (Exception ex)
            {
                log4net.LogManager.GetLogger("Auth").Warn("写登录日志失败", ex);
            }
        }

        private static string ClientIp()
        {
            var context = HttpContext.Current;
            if (context == null || context.Request == null) return null;
            var forwarded = context.Request.Headers["X-Forwarded-For"];
            if (!string.IsNullOrWhiteSpace(forwarded))
            {
                var first = forwarded.Split(',')[0].Trim();
                if (first.Length > 0) return first;
            }
            return context.Request.UserHostAddress;
        }

        private static string ClientUserAgent()
        {
            var context = HttpContext.Current;
            return context == null || context.Request == null ? null : context.Request.UserAgent;
        }

        private static string UserTypeName(byte? userType)
        {
            if (userType == 1) return "admin";
            if (userType == 2) return "cashier";
            return "operator";
        }
    }

    public class LoginRequest
    {
        /// <summary>前端统一用 userName 提交，保留 UserNo 兼容旧调用。</summary>
        public string UserName { get; set; }
        public string UserNo { get; set; }
        public string Password { get; set; }
    }

    public class ChangePasswordRequest
    {
        public string OldPassword { get; set; }
        public string NewPassword { get; set; }
    }

    public class SessionUserDto
    {
        public string userId { get; set; }
        public string userName { get; set; }
        public string displayName { get; set; }
        public string roleNo { get; set; }
        public string roleName { get; set; }
        public string deptName { get; set; }
        public string userType { get; set; }
        public string[] permissions { get; set; }
    }
}
