using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Formatting;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Http;
using System.Web.Http.Controllers;
using System.Web.Http.Filters;
using log4net;
using Newtonsoft.Json;
using PsnMgr.Models;

namespace PsnMgr.Bs
{
    /// <summary>统一响应结构：HTTP 状态码表达类别，业务码表达具体结果。</summary>
    public class BsEnvelope
    {
        [JsonProperty("code")]
        public string Code { get; set; }

        [JsonProperty("message")]
        public string Message { get; set; }

        [JsonProperty("data")]
        public object Data { get; set; }

        [JsonProperty("traceId")]
        public string TraceId { get; set; }

        [JsonProperty("warning")]
        public string Warning { get; set; }

        public BsEnvelope()
        {
            Code = "0";
            Message = "ok";
        }
    }

    /// <summary>把统一响应体写成 JSON，供 IHttpActionResult 与过滤器共用。</summary>
    internal static class BsJson
    {
        internal static readonly JsonMediaTypeFormatter Formatter = new JsonMediaTypeFormatter
        {
            SerializerSettings = new JsonSerializerSettings
            {
                NullValueHandling = NullValueHandling.Include
            }
        };

        internal static HttpResponseMessage Create(HttpStatusCode status, BsEnvelope body)
        {
            return new HttpResponseMessage(status)
            {
                Content = new ObjectContent<BsEnvelope>(body, Formatter)
            };
        }
    }

    public class BsJsonResult : IHttpActionResult
    {
        private readonly HttpStatusCode _status;
        private readonly BsEnvelope _body;

        public BsJsonResult(HttpStatusCode status, BsEnvelope body)
        {
            _status = status;
            _body = body;
        }

        public Task<HttpResponseMessage> ExecuteAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(BsJson.Create(_status, _body));
        }
    }

    /// <summary>BS 接口统一返回入口，错误码与 NetCore 版保持一致。</summary>
    public static class BsApi
    {
        public static IHttpActionResult Ok(object data, string message)
        {
            return new BsJsonResult(HttpStatusCode.OK, new BsEnvelope
            {
                Code = "0",
                Message = message ?? "ok",
                Data = data
            });
        }

        public static IHttpActionResult Ok(object data)
        {
            return Ok(data, "ok");
        }

        public static IHttpActionResult Fail(HttpStatusCode status, string code, string message)
        {
            return new BsJsonResult(status, new BsEnvelope { Code = code, Message = message });
        }

        public static IHttpActionResult BadRequest(string message)
        {
            return Fail(HttpStatusCode.BadRequest, "40001", message);
        }

        public static IHttpActionResult Unauthorized(string message)
        {
            return Fail(HttpStatusCode.Unauthorized, "40101", message ?? "未登录或令牌已过期");
        }

        public static IHttpActionResult Forbidden(string message)
        {
            return Fail(HttpStatusCode.Forbidden, "40301", message ?? "无功能权限");
        }

        public static IHttpActionResult OutOfScope(string message)
        {
            return Fail(HttpStatusCode.Forbidden, "40302", message ?? "超出数据范围");
        }

        public static IHttpActionResult NotFound(string message)
        {
            return Fail(HttpStatusCode.NotFound, "40401", message ?? "对象不存在");
        }

        public static IHttpActionResult Conflict(string message)
        {
            return Fail(HttpStatusCode.Conflict, "40901", message);
        }

        public static IHttpActionResult StateConflict(string message)
        {
            return Fail(HttpStatusCode.Conflict, "40902", message);
        }

        public static IHttpActionResult ServerError(string message)
        {
            return Fail(HttpStatusCode.InternalServerError, "50001", message ?? "未预期异常");
        }

        /// <summary>过滤器里需要用原始 HttpResponseMessage 短路请求。</summary>
        public static HttpResponseMessage Response(HttpStatusCode status, string code, string message)
        {
            return BsJson.Create(status, new BsEnvelope { Code = code, Message = message });
        }
    }

    /// <summary>当前登录操作员识别：优先读自定义 UserNo 声明。</summary>
    public static class BsIdentity
    {
        public static string UserNo(IPrincipal principal)
        {
            var claimsPrincipal = principal as ClaimsPrincipal;
            if (claimsPrincipal != null)
            {
                var claim = claimsPrincipal.Claims.FirstOrDefault(c => c.Type == "UserNo");
                if (claim != null && !string.IsNullOrWhiteSpace(claim.Value)) return claim.Value;
            }

            return principal != null && principal.Identity != null ? principal.Identity.Name : null;
        }

        public static string CurrentUserNo()
        {
            return UserNo(HttpContext.Current == null ? null : HttpContext.Current.User);
        }

        public static string TokenId(IPrincipal principal)
        {
            var claimsPrincipal = principal as ClaimsPrincipal;
            if (claimsPrincipal == null) return null;
            var claim = claimsPrincipal.Claims.FirstOrDefault(c => c.Type == "TokenId");
            return claim == null ? null : claim.Value;
        }
    }

    /// <summary>组织层级与权限位工具。Dept_No 仍是层级权威来源，两位编码一级。</summary>
    public static class BsOrg
    {
        public static int GetLevel(string deptNo)
        {
            var no = (deptNo ?? string.Empty).Trim();
            if (no.Length == 0) return 0;
            return Math.Max(0, (no.Length - 2) / 2);
        }

        public static string GetParentNo(string deptNo)
        {
            var no = (deptNo ?? string.Empty).Trim();
            if (no.Length <= 2) return null;
            return no.Substring(0, no.Length - 2);
        }

        public static IEnumerable<string> GetAncestorNos(string deptNo)
        {
            var no = (deptNo ?? string.Empty).Trim();
            for (var length = no.Length - 2; length >= 2; length -= 2)
            {
                yield return no.Substring(0, length);
            }
        }

        /// <summary>只保留权限位字符串中允许出现的位，去重并按字母序输出。</summary>
        public static string NormalizeRightValues(string value, string allowed)
        {
            if (string.IsNullOrWhiteSpace(value) || string.IsNullOrEmpty(allowed)) return string.Empty;
            var chars = value.Where(c => allowed.IndexOf(c) >= 0).Distinct().OrderBy(c => c).ToArray();
            return new string(chars);
        }

        public static bool IsStrongPassword(string password, string userNo)
        {
            if (string.IsNullOrEmpty(password)) return false;
            if (password.Length < 8 || password.Length > 20) return false;
            if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit)) return false;
            if (!string.IsNullOrEmpty(userNo) && password.IndexOf(userNo, StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        /// <summary>CS 出纳机串格式：升序、逗号分隔、末尾带逗号。</summary>
        public static string ToCsMocString(IEnumerable<string> mocNos)
        {
            var nos = (mocNos ?? Enumerable.Empty<string>())
                .Where(no => !string.IsNullOrWhiteSpace(no))
                .Select(no => no.Trim())
                .Distinct()
                .OrderBy(no => no, StringComparer.Ordinal)
                .ToList();
            return nos.Count == 0 ? string.Empty : string.Join(",", nos) + ",";
        }

        public static List<string> SplitUserMoc(string userMoc)
        {
            return (userMoc ?? string.Empty)
                .Split(',')
                .Select(no => no.Trim())
                .Where(no => no.Length > 0)
                .Distinct()
                .ToList();
        }

        public static byte ClampScopeType(int value)
        {
            if (value < 1) return 1;
            if (value > 3) return 3;
            return (byte)value;
        }

        public static int ClampPageSize(int value, int fallback)
        {
            var size = value <= 0 ? fallback : value;
            if (size < 1) return 1;
            if (size > 100) return 100;
            return size;
        }

        public static string Truncate(string value, int maxLength)
        {
            if (value == null) return null;
            return value.Length <= maxLength ? value : value.Substring(0, maxLength);
        }
    }

    /// <summary>权限码缓存与鉴权服务；缓存键为“角色 + 权限版本”，授权变更后版本自增。</summary>
    public static class BsPermission
    {
        private static readonly ILog Logger = LogManager.GetLogger("BsPermission");
        private const string VersionKey = "Permission.Version";

        public static string[] GetPermissions(string userNo)
        {
            if (string.IsNullOrWhiteSpace(userNo)) return new string[0];

            using (var db = new PsnMgrEntities())
            {
                var account = db.ST_UserInfo.AsNoTracking()
                    .FirstOrDefault(u => u.User_No == userNo && u.Is_Del != true);
                if (account == null) return new string[0];

                if (string.Equals(account.Role_No, "Administrators", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(account.User_No, "Admin", StringComparison.OrdinalIgnoreCase))
                {
                    return new[] { "*" };
                }

                var version = GetVersion();
                var cacheKey = "bs:perm:" + account.Role_No + ":" + version;
                var cache = HttpRuntime.Cache;
                var cached = cache == null ? null : cache[cacheKey] as string[];
                if (cached != null) return cached;

                var rights = db.ST_RoleRight.AsNoTracking()
                    .Where(r => r.Role_No == account.Role_No)
                    .ToList();
                var menuIds = rights.Select(r => r.Menu_ID).Distinct().ToList();

                List<BS_RightCodeMap> maps;
                using (var bs = new BsDbContext())
                {
                    maps = bs.BS_RightCodeMap.AsNoTracking()
                        .Where(m => menuIds.Contains(m.Menu_ID))
                        .ToList();
                }

                var codes = new List<string>();
                foreach (var right in rights)
                {
                    var values = (right.Right_Values ?? string.Empty).Trim();
                    if (values.Length == 0) continue;
                    codes.AddRange(maps
                        .Where(m => m.Menu_ID == right.Menu_ID && values.IndexOf(m.Right_ID, StringComparison.Ordinal) >= 0)
                        .Select(m => m.Permission_Code));
                }

                var result = codes.Where(c => !string.IsNullOrEmpty(c))
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(c => c, StringComparer.Ordinal)
                    .ToArray();
                if (cache != null) cache.Insert(cacheKey, result, null, DateTime.Now.AddMinutes(5), TimeSpan.Zero);
                return result;
            }
        }

        public static bool Has(string userNo, string permission)
        {
            if (string.IsNullOrWhiteSpace(userNo) || string.IsNullOrWhiteSpace(permission)) return false;
            var permissions = GetPermissions(userNo);
            if (permissions.Any(p => p == "*")) return true;
            if (permissions.Any(p => string.Equals(p, permission, StringComparison.Ordinal))) return true;
            if (permission.IndexOf(':') < 0) return false;
            var prefix = permission.Substring(0, permission.LastIndexOf(':') + 1);
            return permissions.Any(p => string.Equals(p, prefix + "*", StringComparison.Ordinal));
        }

        public static int GetVersion()
        {
            using (var bs = new BsDbContext())
            {
                var row = bs.BS_SysConfig.AsNoTracking().FirstOrDefault(c => c.Config_Key == VersionKey);
                int version;
                if (row == null || !int.TryParse(row.Config_Value, out version)) return 1;
                return version <= 0 ? 1 : version;
            }
        }

        /// <summary>授权变更后自增权限版本，使缓存自然失效。</summary>
        public static int BumpVersion(BsDbContext bs)
        {
            var row = bs.BS_SysConfig.FirstOrDefault(c => c.Config_Key == VersionKey);
            if (row == null)
            {
                bs.BS_SysConfig.Add(new BS_SysConfig
                {
                    Config_Key = VersionKey,
                    Config_Value = "2",
                    Remark = "权限版本",
                    Update_Time = DateTime.Now
                });
                return 2;
            }

            int current;
            if (!int.TryParse(row.Config_Value, out current)) current = 1;
            current++;
            row.Config_Value = current.ToString();
            row.Update_Time = DateTime.Now;
            return current;
        }

        /// <summary>权限变更后清理缓存，无需等待版本过期。</summary>
        public static void Invalidate()
        {
            try
            {
                var cache = HttpRuntime.Cache;
                if (cache == null) return;
                var enumerator = cache.GetEnumerator();
                var keys = new List<string>();
                while (enumerator.MoveNext())
                {
                    var key = enumerator.Key as string;
                    if (key != null && key.StartsWith("bs:perm:", StringComparison.Ordinal)) keys.Add(key);
                }
                foreach (var key in keys) cache.Remove(key);
            }
            catch (Exception ex)
            {
                Logger.Warn("清理权限缓存失败", ex);
            }
        }
    }

    /// <summary>
    /// ST_UserInfo 的 BS 扩展列写入工具。
    /// BS_UserExt 只映射了主键与 BS_ 列，若用 Add 会向 ST_UserInfo 插入重复主键，
    /// 因此扩展列一律用定位 UPDATE 写入，绝不新增 CS 主记录。
    /// </summary>
    public static class BsUserExtStore
    {
        public static int SetDept(BsDbContext bs, string userNo, int? deptId)
        {
            return bs.Database.ExecuteSqlCommand(
                "UPDATE dbo.ST_UserInfo SET BS_Dept_ID = @p0 WHERE User_No = @p1",
                new SqlParameter("@p0", (object)deptId ?? DBNull.Value),
                new SqlParameter("@p1", userNo));
        }

        public static int SetPasswordUpdateTime(BsDbContext bs, string userNo, DateTime? time)
        {
            return bs.Database.ExecuteSqlCommand(
                "UPDATE dbo.ST_UserInfo SET BS_Pwd_Update_Time = @p0 WHERE User_No = @p1",
                new SqlParameter("@p0", (object)time ?? DBNull.Value),
                new SqlParameter("@p1", userNo));
        }

        public static int ResetLock(BsDbContext bs, string userNo)
        {
            return bs.Database.ExecuteSqlCommand(
                "UPDATE dbo.ST_UserInfo SET BS_Fail_Count = 0, BS_Lock_Until = NULL WHERE User_No = @p0",
                new SqlParameter("@p0", userNo));
        }

        /// <summary>登录成功：清零失败计数、解除锁定并记录来源 IP。</summary>
        public static int MarkLoginSuccess(BsDbContext bs, string userNo, string ip)
        {
            return bs.Database.ExecuteSqlCommand(
                "UPDATE dbo.ST_UserInfo SET BS_Fail_Count = 0, BS_Lock_Until = NULL, BS_Last_Login_IP = @p0 WHERE User_No = @p1",
                new SqlParameter("@p0", (object)ip ?? DBNull.Value),
                new SqlParameter("@p1", userNo));
        }

        /// <summary>登录失败：计数自增，达到 5 次锁定 30 分钟。返回累计失败次数。</summary>
        public static int IncreaseFailCount(BsDbContext bs, string userNo)
        {
            bs.Database.ExecuteSqlCommand(
                "UPDATE dbo.ST_UserInfo SET BS_Fail_Count = ISNULL(BS_Fail_Count, 0) + 1 WHERE User_No = @p0",
                new SqlParameter("@p0", userNo));

            var count = bs.Database.SqlQuery<short>(
                "SELECT ISNULL(BS_Fail_Count, 0) FROM dbo.ST_UserInfo WHERE User_No = @p0",
                new SqlParameter("@p0", userNo)).FirstOrDefault();

            if (count >= 5)
            {
                bs.Database.ExecuteSqlCommand(
                    "UPDATE dbo.ST_UserInfo SET BS_Lock_Until = @p0 WHERE User_No = @p1",
                    new SqlParameter("@p0", DateTime.Now.AddMinutes(30)),
                    new SqlParameter("@p1", userNo));
            }

            return count;
        }
    }

    /// <summary>审计写入：失败不阻断主业务，仅记录日志。</summary>
    public static class BsAudit
    {
        private static readonly ILog Logger = LogManager.GetLogger("BsAudit");

        public static void Log(string module, string action, string target, string targetKey, object before, object after)
        {
            Log(module, action, target, targetKey, before, after, true, null);
        }

        public static void Log(
            string module,
            string action,
            string target,
            string targetKey,
            object before,
            object after,
            bool success,
            string message)
        {
            try
            {
                var context = HttpContext.Current;
                string ip = null;
                string userAgent = null;
                if (context != null && context.Request != null)
                {
                    ip = context.Request.UserHostAddress;
                    userAgent = context.Request.UserAgent;
                }

                using (var bs = new BsDbContext())
                {
                    bs.BS_OperLog.Add(new BS_OperLog
                    {
                        User_No = BsIdentity.CurrentUserNo(),
                        Module = module,
                        Action = action,
                        Target = BsOrg.Truncate(target, 100),
                        Target_Key = BsOrg.Truncate(targetKey, 50),
                        Before_Value = before == null ? null : JsonConvert.SerializeObject(before),
                        After_Value = after == null ? null : JsonConvert.SerializeObject(after),
                        IP = ip,
                        User_Agent = BsOrg.Truncate(userAgent, 200),
                        Result = success ? (byte)0 : (byte)1,
                        Message = BsOrg.Truncate(message, 500),
                        Trace_ID = Guid.NewGuid().ToString("N"),
                        Opt_Time = DateTime.Now
                    });
                    bs.SaveChanges();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("写操作审计失败：" + module + "/" + action, ex);
            }
        }
    }

    /// <summary>接口功能权限过滤器：声明在 Action 上，缺省不放行。</summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false)]
    /// <summary>
    /// 接口功能权限过滤器。支持多权限码「任一命中即放行」，用于出纳授权这类
    /// card 域与 system 域共存的兼容场景。
    /// </summary>
    public class BsRequireAttribute : AuthorizationFilterAttribute
    {
        private readonly string[] _permissions;

        public BsRequireAttribute(params string[] permissions)
        {
            _permissions = permissions ?? new string[0];
        }

        public override void OnAuthorization(HttpActionContext actionContext)
        {
            var principal = actionContext.RequestContext.Principal;
            var userNo = BsIdentity.UserNo(principal);
            if (string.IsNullOrWhiteSpace(userNo))
            {
                actionContext.Response = BsApi.Response(HttpStatusCode.Unauthorized, "40101", "未登录或令牌已过期");
                return;
            }

            bool allowed = false;
            try
            {
                foreach (var permission in _permissions)
                {
                    if (string.IsNullOrWhiteSpace(permission)) continue;
                    if (BsPermission.Has(userNo, permission)) { allowed = true; break; }
                }
            }
            catch (Exception ex)
            {
                LogManager.GetLogger("BsRequire").Error("权限校验失败：" + string.Join(",", _permissions), ex);
                actionContext.Response = BsApi.Response(HttpStatusCode.InternalServerError, "50001", "权限校验失败");
                return;
            }

            if (!allowed)
            {
                actionContext.Response = BsApi.Response(HttpStatusCode.Forbidden, "40301", "缺少权限：" + string.Join(" 或 ", _permissions));
            }
        }
    }
}
