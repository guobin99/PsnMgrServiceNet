using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>操作员管理：ST_UserInfo 全生命周期维护，BS 扩展列单独写入。</summary>
    [RoutePrefix("api/system/operators")]
    public class BsOperatorsController : ApiController
    {
        private static readonly TimeSpan CsOnlineWindow = TimeSpan.FromHours(24);
        private static readonly Regex UserNoRegex = new Regex("^[A-Za-z0-9_]{2,20}$", RegexOptions.Compiled);

        /// <summary>GET api/system/operators</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("system:operator:view")]
        public async Task<IHttpActionResult> List(
            string keyword = null,
            string roleNo = null,
            int? deptId = null,
            byte? userType = null,
            string status = null,
            int page = 1,
            int pageSize = 10)
        {
            page = Math.Max(1, page);
            pageSize = BsOrg.ClampPageSize(pageSize, 10);

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var query = db.ST_UserInfo.AsNoTracking().AsQueryable();
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    var key = keyword.Trim();
                    query = query.Where(u => u.User_No.Contains(key) || u.User_Name.Contains(key));
                }
                if (!string.IsNullOrWhiteSpace(roleNo)) query = query.Where(u => u.Role_No == roleNo);
                if (userType.HasValue) query = query.Where(u => u.User_Type == userType);

                if (string.Equals(status, "deleted", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(u => u.Is_Del == true);
                }
                else if (!string.Equals(status, "all", StringComparison.OrdinalIgnoreCase))
                {
                    query = query.Where(u => u.Is_Del != true);
                }

                if (deptId.HasValue)
                {
                    var selectedDept = await db.ST_Department.AsNoTracking()
                        .FirstOrDefaultAsync(d => d.Dept_ID == deptId.Value);
                    if (selectedDept == null || string.IsNullOrWhiteSpace(selectedDept.Dept_No))
                    {
                        return BsApi.NotFound("选择的部门不存在");
                    }

                    var deptNo = selectedDept.Dept_No.Trim();
                    var deptIds = await db.ST_Department.AsNoTracking()
                        .Where(d => d.Is_Del != true && d.Dept_No != null && d.Dept_No.StartsWith(deptNo))
                        .Select(d => d.Dept_ID)
                        .ToListAsync();
                    var deptUserNos = bs.BS_UserExt.AsNoTracking()
                        .Where(e => e.BS_Dept_ID != null && deptIds.Contains(e.BS_Dept_ID.Value))
                        .Select(e => e.User_No)
                        .ToList();
                    query = query.Where(u => deptUserNos.Contains(u.User_No));
                }

                var allRows = await query.OrderBy(u => u.User_No).ToListAsync();
                var total = allRows.Count;
                var rows = allRows.Skip((page - 1) * pageSize).Take(pageSize).ToList();

                var userNos = rows.Select(u => u.User_No).ToList();
                var extMap = bs.BS_UserExt.AsNoTracking()
                    .Where(e => userNos.Contains(e.User_No))
                    .ToList()
                    .ToDictionary(e => e.User_No, e => e);

                var roleNos = rows.Select(u => u.Role_No).Where(r => r != null).Distinct().ToList();
                var roles = await db.ST_RoleInfo.AsNoTracking()
                    .Where(r => roleNos.Contains(r.Role_No))
                    .ToListAsync();
                var roleMap = roles.GroupBy(r => r.Role_No).ToDictionary(g => g.Key, g => g.First().Role_Name);

                var deptIds2 = extMap.Values
                    .Where(e => e.BS_Dept_ID.HasValue)
                    .Select(e => e.BS_Dept_ID.Value)
                    .Distinct()
                    .ToList();
                var depts = await db.ST_Department.AsNoTracking()
                    .Where(d => deptIds2.Contains(d.Dept_ID))
                    .ToListAsync();
                var deptMap = depts.GroupBy(d => d.Dept_ID).ToDictionary(g => g.Key, g => g.First().Dept_Name);

                var items = new List<OperatorListItemDto>();
                foreach (var u in rows)
                {
                    BS_UserExt ext;
                    extMap.TryGetValue(u.User_No, out ext);
                    var bsDeptId = ext == null ? (int?)null : ext.BS_Dept_ID;

                    string roleName;
                    if (u.Role_No == null || !roleMap.TryGetValue(u.Role_No, out roleName)) roleName = null;

                    string deptName;
                    if (bsDeptId == null || !deptMap.TryGetValue(bsDeptId.Value, out deptName)) deptName = null;

                    items.Add(new OperatorListItemDto
                    {
                        userNo = u.User_No,
                        userName = u.User_Name,
                        roleNo = u.Role_No,
                        roleName = roleName,
                        deptId = bsDeptId,
                        deptName = deptName,
                        userType = u.User_Type,
                        status = u.Is_Del == true ? "deleted" : "normal",
                        csOnline = IsCsOnline(u),
                        computerName = u.Computer_Name,
                        recentLogin = u.Login_Time,
                        remark = u.Remark
                    });
                }

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/system/operators/{userNo}</summary>
        [HttpGet]
        [Route("{userNo}")]
        [BsRequire("system:operator:view")]
        public async Task<IHttpActionResult> Get(string userNo = null)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == userNo);
                var deptId = ext == null ? (int?)null : ext.BS_Dept_ID;

                var role = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == user.Role_No);
                string deptName = null;
                if (deptId.HasValue)
                {
                    var dept = await db.ST_Department.AsNoTracking().FirstOrDefaultAsync(d => d.Dept_ID == deptId.Value);
                    if (dept != null) deptName = dept.Dept_Name;
                }

                var scope = bs.BS_UserDataScope.AsNoTracking().FirstOrDefault(s => s.User_No == userNo);
                var subsystems = bs.BS_UserSubSysRight.AsNoTracking()
                    .Where(s => s.User_No == userNo && s.Is_Allow)
                    .Select(s => s.System_No)
                    .ToList();

                return BsApi.Ok(new OperatorDetailDto
                {
                    userNo = user.User_No,
                    userName = user.User_Name,
                    roleNo = user.Role_No,
                    roleName = role == null ? null : role.Role_Name,
                    deptId = deptId,
                    deptName = deptName,
                    userType = user.User_Type,
                    status = user.Is_Del == true ? "deleted" : "normal",
                    csOnline = IsCsOnline(user),
                    computerName = user.Computer_Name,
                    recentLogin = user.Login_Time,
                    remark = user.Remark,
                    dataScopeType = scope == null ? (byte)3 : scope.Scope_Type,
                    dataScopeSummary = scope == null ? null : scope.Summary,
                    subsystems = subsystems
                });
            }
        }

        /// <summary>POST api/system/operators</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("system:operator:create")]
        public async Task<IHttpActionResult> Create(OperatorSaveRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.User_No)
                || string.IsNullOrWhiteSpace(request.User_Name) || string.IsNullOrWhiteSpace(request.Password))
            {
                return BsApi.BadRequest("编号、姓名与初始密码为必填项");
            }

            var userNo = request.User_No.Trim();
            if (!UserNoRegex.IsMatch(userNo)) return BsApi.BadRequest("编号需为 2-20 位字母、数字或下划线");
            var userName = request.User_Name.Trim();
            if (userName.Length < 1 || userName.Length > 20) return BsApi.BadRequest("姓名需为 1-20 个字符");
            if (!BsOrg.IsStrongPassword(request.Password, userNo))
            {
                return BsApi.BadRequest("初始密码需为 8-20 位且同时包含字母与数字");
            }
            if (request.Dept_ID == null) return BsApi.BadRequest("归属部门为必填项");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var role = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == request.Role_No);
                if (role == null) return BsApi.Conflict("所选角色不存在");

                var dept = await db.ST_Department.AsNoTracking()
                    .FirstOrDefaultAsync(d => d.Dept_ID == request.Dept_ID.Value && d.Is_Del != true);
                if (dept == null) return BsApi.Conflict("所选归属部门不存在或已停用");
                if (await db.ST_UserInfo.AnyAsync(u => u.User_No == userNo)) return BsApi.Conflict("操作员编号已存在");

                var cipher = new EncryptDB().EncryptStr(request.Password);
                var user = new ST_UserInfo
                {
                    User_No = userNo,
                    User_Name = userName,
                    User_Pwd = cipher,
                    User_Type = request.User_Type ?? 3,
                    Role_No = request.Role_No,
                    Is_Del = request.Is_Del ?? false,
                    Current_Menu = "ST",
                    Remark = request.Remark
                };
                db.ST_UserInfo.Add(user);
                await db.SaveChangesAsync();

                // 扩展列写入同一张 ST_UserInfo，用定位 UPDATE 避免重复主键
                BsUserExtStore.SetDept(bs, userNo, request.Dept_ID);
                BsUserExtStore.SetPasswordUpdateTime(bs, userNo, DateTime.Now);
                bs.BS_PwdHistory.Add(new BS_PwdHistory
                {
                    User_No = userNo,
                    Pwd_Cipher = cipher,
                    Create_Time = DateTime.Now
                });
                await bs.SaveChangesAsync();

                BsAudit.Log("operator", "create", "operator", userNo, null,
                    new { userNo, userName, request.Role_No, request.Dept_ID });

                return BsApi.Ok(new { userNo });
            }
        }

        /// <summary>PUT api/system/operators/{userNo}</summary>
        [HttpPut]
        [Route("{userNo}")]
        [BsRequire("system:operator:update")]
        public async Task<IHttpActionResult> Update(string userNo, OperatorSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("缺少操作员数据");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");
                if (user.Is_Del == true) return BsApi.StateConflict("已注销操作员不能编辑，请先恢复");

                var ext = bs.BS_UserExt.FirstOrDefault(e => e.User_No == userNo);
                var before = new { user.User_Name, user.Role_No, deptId = ext == null ? null : ext.BS_Dept_ID, user.User_Type, user.Remark };

                if (!string.IsNullOrWhiteSpace(request.User_Name)) user.User_Name = request.User_Name.Trim();

                if (!string.IsNullOrWhiteSpace(request.Role_No))
                {
                    if (string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(user.Role_No, request.Role_No, StringComparison.Ordinal))
                    {
                        return BsApi.StateConflict("Admin 账号不允许修改角色");
                    }
                    if (!await db.ST_RoleInfo.AnyAsync(r => r.Role_No == request.Role_No))
                    {
                        return BsApi.Conflict("所选角色不存在");
                    }
                    user.Role_No = request.Role_No;
                }

                if (request.Dept_ID.HasValue)
                {
                    var dept = await db.ST_Department.AsNoTracking()
                        .FirstOrDefaultAsync(d => d.Dept_ID == request.Dept_ID.Value && d.Is_Del != true);
                    if (dept == null) return BsApi.Conflict("所选归属部门不存在或已停用");
                    BsUserExtStore.SetDept(bs, userNo, request.Dept_ID);
                    if (ext != null) ext.BS_Dept_ID = request.Dept_ID;
                }

                if (request.User_Type.HasValue && user.User_Type != request.User_Type)
                {
                    if (user.User_Type == 2 || request.User_Type == 2)
                    {
                        return BsApi.StateConflict("出纳员类型请在出纳授权管理中维护");
                    }
                    user.User_Type = request.User_Type;
                }

                if (request.Remark != null) user.Remark = BsOrg.Truncate(request.Remark, 50);
                if (request.Is_Del.HasValue && !string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase))
                {
                    user.Is_Del = request.Is_Del;
                }

                await db.SaveChangesAsync();
                await bs.SaveChangesAsync();

                BsAudit.Log("operator", "update", "operator", userNo, before,
                    new { user.User_Name, user.Role_No, deptId = ext == null ? null : ext.BS_Dept_ID, user.User_Type, user.Remark });

                return BsApi.Ok(new { userNo });
            }
        }

        /// <summary>DELETE api/system/operators/{userNo}：逻辑注销并清理授权、吊销令牌。</summary>
        [HttpDelete]
        [Route("{userNo}")]
        [BsRequire("system:operator:delete")]
        public async Task<IHttpActionResult> Delete(string userNo)
        {
            var currentUserNo = BsIdentity.CurrentUserNo();
            if (string.Equals(currentUserNo, userNo, StringComparison.OrdinalIgnoreCase))
            {
                return BsApi.StateConflict("不能注销当前登录账号");
            }
            if (string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase))
            {
                return BsApi.StateConflict("Admin 为内置保护账号，不允许注销");
            }

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");
                if (user.Is_Del == true) return BsApi.StateConflict("操作员已注销");

                user.Is_Del = true;
                var deptRights = db.ST_DeptRight.Where(r => r.User_No == userNo).ToList();
                db.ST_DeptRight.RemoveRange(deptRights);
                await db.SaveChangesAsync();

                var subSys = bs.BS_UserSubSysRight.Where(r => r.User_No == userNo).ToList();
                bs.BS_UserSubSysRight.RemoveRange(subSys);
                var mocs = bs.BS_UserMOCRight.Where(r => r.User_No == userNo).ToList();
                bs.BS_UserMOCRight.RemoveRange(mocs);
                var scopes = bs.BS_UserDataScope.Where(r => r.User_No == userNo).ToList();
                bs.BS_UserDataScope.RemoveRange(scopes);
                var tokens = bs.BS_AuthToken.Where(t => t.User_No == userNo).ToList();
                foreach (var token in tokens) token.Revoked = true;
                await bs.SaveChangesAsync();

                BsAudit.Log("operator", "delete", "operator", userNo, new { isDel = false }, new { isDel = true });
                return BsApi.Ok(new { userNo, isDeleted = true });
            }
        }

        /// <summary>POST api/system/operators/{userNo}/restore</summary>
        [HttpPost]
        [Route("{userNo}/restore")]
        [BsRequire("system:operator:delete")]
        public async Task<IHttpActionResult> Restore(string userNo)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");
                if (user.Is_Del != true) return BsApi.StateConflict("操作员未注销");

                var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == userNo);
                if (ext != null && ext.BS_Dept_ID.HasValue)
                {
                    var deptId = ext.BS_Dept_ID.Value;
                    if (!await db.ST_Department.AnyAsync(d => d.Dept_ID == deptId && d.Is_Del != true))
                    {
                        return BsApi.StateConflict("原归属部门已停用，请先调整归属部门");
                    }
                }

                user.Is_Del = false;
                await db.SaveChangesAsync();
                BsAudit.Log("operator", "restore", "operator", userNo, new { isDel = true }, new { isDel = false });
                return BsApi.Ok(new { userNo, isDeleted = false });
            }
        }

        /// <summary>POST api/system/operators/{userNo}/reset-password</summary>
        [HttpPost]
        [Route("{userNo}/reset-password")]
        [BsRequire("system:operator:resetPwd")]
        public async Task<IHttpActionResult> ResetPassword(string userNo)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null || user.Is_Del == true) return BsApi.NotFound("操作员不存在或已注销");

                var tempPassword = GenerateTemporaryPassword();
                var cipher = new EncryptDB().EncryptStr(tempPassword);
                user.User_Pwd = cipher;
                await db.SaveChangesAsync();

                BsUserExtStore.SetPasswordUpdateTime(bs, userNo, null);
                BsUserExtStore.ResetLock(bs, userNo);

                bs.BS_PwdHistory.Add(new BS_PwdHistory
                {
                    User_No = userNo,
                    Pwd_Cipher = cipher,
                    Create_Time = DateTime.Now
                });
                var tokens = bs.BS_AuthToken.Where(t => t.User_No == userNo).ToList();
                foreach (var token in tokens) token.Revoked = true;
                await bs.SaveChangesAsync();
                BsAudit.Log("operator", "resetPassword", "operator", userNo, null, null);
                return BsApi.Ok(new { userNo, tempPassword, mustChangePassword = true });
            }
        }

        /// <summary>POST api/system/operators/{userNo}/unlock</summary>
        [HttpPost]
        [Route("{userNo}/unlock")]
        [BsRequire("system:operator:resetPwd")]
        public async Task<IHttpActionResult> Unlock(string userNo)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                BsUserExtStore.ResetLock(bs, userNo);

                BsAudit.Log("operator", "unlock", "operator", userNo, null, null);
                return BsApi.Ok(new { userNo, unlocked = true });
            }
        }

        /// <summary>PUT api/system/operators/{userNo}/status</summary>
        [HttpPut]
        [Route("{userNo}/status")]
        [BsRequire("system:operator:status")]
        public async Task<IHttpActionResult> ChangeStatus(string userNo, OperatorStatusRequest request)
        {
            if (request == null) return BsApi.BadRequest("缺少启用状态");
            if (string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase))
            {
                return BsApi.StateConflict("Admin 账号不允许停用");
            }

            using (var db = new PsnMgrEntities())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");
                user.Is_Del = !request.Enabled;
                await db.SaveChangesAsync();
                BsAudit.Log("operator", "changeStatus", "operator", userNo, null, new { enabled = request.Enabled });
                return BsApi.Ok(new { userNo, enabled = request.Enabled });
            }
        }

        /// <summary>GET api/system/operators/export：创建导出任务标识，实际导出由任务中心生成文件。</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("system:operator:view")]
        public IHttpActionResult Export()
        {
            var exportId = string.Format("OPR-{0:yyyyMMddHHmmss}-{1}", DateTime.Now, new Random().Next(1000, 9999));
            BsAudit.Log("operator", "export", "export", exportId, null, null);
            return BsApi.Ok(new { exportId, async = true });
        }

        private static bool IsCsOnline(ST_UserInfo user)
        {
            return user.Is_Using == true
                && !string.IsNullOrWhiteSpace(user.Computer_Name)
                && user.Login_Time.HasValue
                && user.Login_Time.Value >= DateTime.Now - CsOnlineWindow;
        }

        /// <summary>12 位临时密码，去掉易混淆字符。</summary>
        private static string GenerateTemporaryPassword()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghjkmnpqrstuvwxyz23456789";
            var bytes = new byte[12];
            var values = new char[12];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            for (var i = 0; i < values.Length; i++) values[i] = chars[bytes[i] % chars.Length];
            return new string(values);
        }
    }

    public class OperatorListItemDto
    {
        public string userNo { get; set; }
        public string userName { get; set; }
        public string roleNo { get; set; }
        public string roleName { get; set; }
        public int? deptId { get; set; }
        public string deptName { get; set; }
        public byte? userType { get; set; }
        public string status { get; set; }
        public bool csOnline { get; set; }
        public string computerName { get; set; }
        public DateTime? recentLogin { get; set; }
        public string remark { get; set; }
    }

    public class OperatorDetailDto : OperatorListItemDto
    {
        public byte dataScopeType { get; set; }
        public string dataScopeSummary { get; set; }
        public List<string> subsystems { get; set; }
    }

    public class OperatorSaveRequest
    {
        public string User_No { get; set; }
        public string User_Name { get; set; }
        public string Role_No { get; set; }
        public int? Dept_ID { get; set; }
        public byte? User_Type { get; set; }
        public string Password { get; set; }
        public bool? Is_Del { get; set; }
        public string Remark { get; set; }
    }

    public class OperatorStatusRequest
    {
        public bool Enabled { get; set; }
    }
}
