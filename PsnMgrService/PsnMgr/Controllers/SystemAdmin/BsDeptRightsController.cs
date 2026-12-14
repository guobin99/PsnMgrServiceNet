using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>部门数据权限：ST_DeptRight 为存储，Check_State=0 显式授权，1 祖先占位。</summary>
    [RoutePrefix("api/system/dept-rights")]
    public class BsDeptRightsController : ApiController
    {
        /// <summary>GET api/system/dept-rights/{userNo}</summary>
        [HttpGet]
        [Route("{userNo}")]
        [BsRequire("system:deptRight:view")]
        public async Task<IHttpActionResult> Get(string userNo = null)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == userNo);
                var ownerDeptId = ext == null ? (int?)null : ext.BS_Dept_ID;

                if (IsAdminAccount(user))
                {
                    var allCount = await db.ST_Department.CountAsync(d => d.Is_Del != true);
                    return BsApi.Ok(new DeptRightDto
                    {
                        scopeType = 1,
                        ownerDeptId = ownerDeptId,
                        deptIds = new List<int>(),
                        coveredCount = allCount,
                        readonlyScope = true
                    });
                }

                var scope = bs.BS_UserDataScope.AsNoTracking().FirstOrDefault(s => s.User_No == userNo);
                var explicitDepts = await db.ST_DeptRight.AsNoTracking()
                    .Where(r => r.User_No == userNo && r.Check_State == 0)
                    .Select(r => r.Dept_ID)
                    .ToListAsync();

                return BsApi.Ok(new DeptRightDto
                {
                    scopeType = scope == null ? (byte)3 : scope.Scope_Type,
                    ownerDeptId = scope == null || !scope.Owner_Dept_ID.HasValue ? ownerDeptId : scope.Owner_Dept_ID,
                    deptIds = explicitDepts,
                    coveredCount = await CountCoveredDepartmentsAsync(db, explicitDepts),
                    summary = scope == null ? null : scope.Summary,
                    updatedTime = scope == null ? (DateTime?)null : scope.Update_Time,
                    readonlyScope = false
                });
            }
        }

        /// <summary>PUT api/system/dept-rights/{userNo}：整体替换 + 祖先补齐，同一事务。</summary>
        [HttpPut]
        [Route("{userNo}")]
        [BsRequire("system:deptRight:assign")]
        public async Task<IHttpActionResult> Save(string userNo, DeptRightSaveRequest request)
        {
            if (request == null || request.Scope_Type < 1 || request.Scope_Type > 3)
            {
                return BsApi.BadRequest("数据范围模式不合法");
            }

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");
                if (user.Is_Del == true) return BsApi.StateConflict("操作员已注销");
                if (IsAdminAccount(user)) return BsApi.OutOfScope("Admin 账号的部门权限由系统维护，不允许修改");

                var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == userNo);
                var ownerDeptId = ext == null ? (int?)null : ext.BS_Dept_ID;

                var departments = await db.ST_Department.AsNoTracking().Where(d => d.Is_Del != true).ToListAsync();
                List<ST_Department> explicitDepts;
                if (request.Scope_Type == 1)
                {
                    explicitDepts = departments.ToList();
                }
                else if (request.Scope_Type == 2)
                {
                    explicitDepts = ownerDeptId.HasValue
                        ? departments.Where(d => d.Dept_ID == ownerDeptId.Value).ToList()
                        : new List<ST_Department>();
                }
                else
                {
                    var ids = request.Dept_IDs ?? new List<int>();
                    explicitDepts = departments.Where(d => ids.Contains(d.Dept_ID)).ToList();
                }

                if (request.Scope_Type == 2 && explicitDepts.Count == 0)
                {
                    return BsApi.StateConflict("操作员未设置归属部门，无法使用“本部门及下级”");
                }
                if (request.Scope_Type == 3 && explicitDepts.Count == 0)
                {
                    return BsApi.BadRequest("指定部门模式下至少选择一个部门");
                }

                var records = BuildDeptRightRecords(userNo, explicitDepts, departments);
                var coveredCount = CountCovered(explicitDepts, departments);
                string summary;
                if (request.Scope_Type == 1) summary = "全部部门";
                else if (request.Scope_Type == 2) summary = "本部门及下级（覆盖 " + coveredCount + " 个部门）";
                else summary = "指定部门（覆盖 " + coveredCount + " 个部门）";

                var transaction = db.Database.BeginTransaction();
                try
                {
                    var old = db.ST_DeptRight.Where(r => r.User_No == userNo).ToList();
                    db.ST_DeptRight.RemoveRange(old);
                    foreach (var record in records) db.ST_DeptRight.Add(record);
                    await db.SaveChangesAsync();
                    transaction.Commit();
                }
                catch (Exception ex)
                {
                    try { transaction.Rollback(); } catch { /* 回滚失败时保留原始异常信息 */ }
                    log4net.LogManager.GetLogger("BsDeptRights").Error("保存部门数据权限失败：" + userNo, ex);
                    return BsApi.ServerError("保存部门数据权限失败：" + ex.Message);
                }

                var scope = bs.BS_UserDataScope.FirstOrDefault(s => s.User_No == userNo);
                if (scope == null)
                {
                    scope = new BS_UserDataScope { User_No = userNo };
                    bs.BS_UserDataScope.Add(scope);
                }
                scope.Scope_Type = request.Scope_Type;
                scope.Owner_Dept_ID = ownerDeptId;
                scope.Summary = BsOrg.Truncate(summary, 200);
                scope.Update_Time = DateTime.Now;
                scope.Update_User = BsIdentity.CurrentUserNo();
                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("deptRight", "save", "operator", userNo, null,
                    new { scopeType = request.Scope_Type, savedCount = records.Count, coveredCount });

                return BsApi.Ok(new { savedCount = records.Count, coveredCount, summary, version });
            }
        }

        /// <summary>GET api/system/dept-rights/{userNo}/preview?scopeType=3&amp;deptIds=1,2</summary>
        [HttpGet]
        [Route("{userNo}/preview")]
        [BsRequire("system:deptRight:view")]
        public async Task<IHttpActionResult> Preview(string userNo = null, byte scopeType = 3, string deptIds = null)
        {
            if (scopeType < 1 || scopeType > 3) scopeType = 3;
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == userNo);
                var ownerDeptId = ext == null ? (int?)null : ext.BS_Dept_ID;

                var departments = await db.ST_Department.AsNoTracking().Where(d => d.Is_Del != true).ToListAsync();
                var ids = new List<int>();
                if (!string.IsNullOrWhiteSpace(deptIds))
                {
                    foreach (var text in deptIds.Split(','))
                    {
                        int id;
                        if (int.TryParse(text.Trim(), out id)) ids.Add(id);
                    }
                }

                List<ST_Department> explicitDepts;
                if (scopeType == 1) explicitDepts = departments.ToList();
                else if (scopeType == 2) explicitDepts = departments.Where(d => ownerDeptId.HasValue && d.Dept_ID == ownerDeptId.Value).ToList();
                else explicitDepts = departments.Where(d => ids.Contains(d.Dept_ID)).ToList();

                var covered = CountCovered(explicitDepts, departments);
                var personCount = await CountCoveredPersonsAsync(db, explicitDepts);
                return BsApi.Ok(new { coveredCount = covered, personCount });
            }
        }

        /// <summary>POST api/system/dept-rights/recalc：按保存的模式批量重算授权。</summary>
        [HttpPost]
        [Route("recalc")]
        [BsRequire("system:deptRight:assign")]
        public async Task<IHttpActionResult> Recalculate(DeptRightRecalcRequest request)
        {
            if (request == null || request.User_Nos == null || request.User_Nos.Count == 0)
            {
                return BsApi.BadRequest("请指定要重算的操作员");
            }

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var departments = await db.ST_Department.AsNoTracking().Where(d => d.Is_Del != true).ToListAsync();
                var success = 0;
                var failed = 0;

                foreach (var userNo in request.User_Nos)
                {
                    var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo && u.Is_Del != true);
                    var scope = bs.BS_UserDataScope.AsNoTracking().FirstOrDefault(s => s.User_No == userNo);
                    if (user == null || scope == null || IsAdminAccount(user))
                    {
                        failed++;
                        continue;
                    }

                    var ext = bs.BS_UserExt.AsNoTracking().FirstOrDefault(e => e.User_No == userNo);
                    var ownerDeptId = ext == null ? (int?)null : ext.BS_Dept_ID;

                    List<ST_Department> explicitDepts;
                    if (scope.Scope_Type == 1)
                    {
                        explicitDepts = departments.ToList();
                    }
                    else if (scope.Scope_Type == 2)
                    {
                        explicitDepts = departments.Where(d => ownerDeptId.HasValue && d.Dept_ID == ownerDeptId.Value).ToList();
                    }
                    else
                    {
                        var explicitIds = await db.ST_DeptRight.AsNoTracking()
                            .Where(r => r.User_No == userNo && r.Check_State == 0)
                            .Select(r => r.Dept_ID)
                            .ToListAsync();
                        explicitDepts = departments.Where(d => explicitIds.Contains(d.Dept_ID)).ToList();
                    }

                    var old = db.ST_DeptRight.Where(r => r.User_No == userNo).ToList();
                    db.ST_DeptRight.RemoveRange(old);
                    foreach (var record in BuildDeptRightRecords(userNo, explicitDepts, departments))
                    {
                        db.ST_DeptRight.Add(record);
                    }
                    success++;
                }

                await db.SaveChangesAsync();
                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("deptRight", "recalc", "batch", null, null, new { success, failed });
                return BsApi.Ok(new { success, failed, version });
            }
        }

        private static bool IsAdminAccount(ST_UserInfo user)
        {
            return string.Equals(user.User_No, "Admin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(user.Role_No, "Administrators", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>显式授权写 Check_State=0，祖先占位写 Check_State=1。</summary>
        private static List<ST_DeptRight> BuildDeptRightRecords(
            string userNo,
            List<ST_Department> explicitDepts,
            List<ST_Department> departments)
        {
            var explicitIds = new HashSet<int>(explicitDepts.Select(d => d.Dept_ID));
            var byNo = departments
                .Where(d => !string.IsNullOrWhiteSpace(d.Dept_No))
                .GroupBy(d => d.Dept_No.Trim())
                .ToDictionary(g => g.Key, g => g.First());

            var result = new Dictionary<int, ST_DeptRight>();
            foreach (var dept in explicitDepts)
            {
                result[dept.Dept_ID] = new ST_DeptRight { User_No = userNo, Dept_ID = dept.Dept_ID, Check_State = 0 };
            }

            foreach (var dept in explicitDepts)
            {
                foreach (var ancestorNo in BsOrg.GetAncestorNos(dept.Dept_No))
                {
                    ST_Department ancestor;
                    if (!byNo.TryGetValue(ancestorNo, out ancestor)) continue;
                    if (explicitIds.Contains(ancestor.Dept_ID)) continue;
                    if (result.ContainsKey(ancestor.Dept_ID)) continue;
                    result[ancestor.Dept_ID] = new ST_DeptRight { User_No = userNo, Dept_ID = ancestor.Dept_ID, Check_State = 1 };
                }
            }

            return result.Values.ToList();
        }

        private static int CountCovered(List<ST_Department> explicitDepts, List<ST_Department> departments)
        {
            var prefixes = explicitDepts
                .Where(d => !string.IsNullOrWhiteSpace(d.Dept_No))
                .Select(d => d.Dept_No.Trim())
                .Distinct()
                .ToList();
            if (prefixes.Count == 0) return 0;

            return departments.Count(d => d.Dept_No != null
                && prefixes.Any(prefix => d.Dept_No.StartsWith(prefix, StringComparison.Ordinal)));
        }

        private static async Task<int> CountCoveredDepartmentsAsync(PsnMgrEntities db, List<int> explicitDeptIds)
        {
            if (explicitDeptIds.Count == 0) return 0;

            var prefixes = await db.ST_Department.AsNoTracking()
                .Where(d => explicitDeptIds.Contains(d.Dept_ID) && d.Is_Del != true)
                .Select(d => d.Dept_No)
                .ToListAsync();
            if (prefixes.Count == 0) return 0;

            var allNos = await db.ST_Department.AsNoTracking()
                .Where(d => d.Is_Del != true)
                .Select(d => d.Dept_No)
                .ToListAsync();
            return allNos.Count(no => no != null && prefixes.Any(p => p != null && no.StartsWith(p, StringComparison.Ordinal)));
        }

        private static async Task<int> CountCoveredPersonsAsync(PsnMgrEntities db, List<ST_Department> explicitDepts)
        {
            var prefixes = explicitDepts
                .Where(d => !string.IsNullOrWhiteSpace(d.Dept_No))
                .Select(d => d.Dept_No.Trim())
                .Distinct()
                .ToList();
            if (prefixes.Count == 0) return 0;

            var allDepts = await db.ST_Department.AsNoTracking()
                .Where(d => d.Is_Del != true)
                .Select(d => new { d.Dept_ID, d.Dept_No })
                .ToListAsync();
            var matchedDeptIds = allDepts
                .Where(d => d.Dept_No != null && prefixes.Any(p => d.Dept_No.StartsWith(p, StringComparison.Ordinal)))
                .Select(d => d.Dept_ID)
                .ToList();
            if (matchedDeptIds.Count == 0) return 0;

            return await db.ST_Person
                .CountAsync(p => p.Is_Del == false && p.Dept_ID != null && matchedDeptIds.Contains(p.Dept_ID.Value));
        }
    }

    public class DeptRightDto
    {
        public byte scopeType { get; set; }
        public int? ownerDeptId { get; set; }
        public List<int> deptIds { get; set; }
        public int coveredCount { get; set; }
        public string summary { get; set; }
        public DateTime? updatedTime { get; set; }
        public bool readonlyScope { get; set; }
    }

    public class DeptRightSaveRequest
    {
        public byte Scope_Type { get; set; }
        public List<int> Dept_IDs { get; set; }
        public string Remark { get; set; }
    }

    public class DeptRightRecalcRequest
    {
        public List<string> User_Nos { get; set; }
    }
}
