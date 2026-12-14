using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>角色管理：CS 单角色模型，角色是功能权限的唯一载体。</summary>
    [RoutePrefix("api/system/roles")]
    public class BsRolesController : ApiController
    {
        private static readonly Regex RoleNoRegex = new Regex("^[A-Za-z0-9_]{2,20}$", RegexOptions.Compiled);

        /// <summary>GET api/system/roles</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("system:role:view")]
        public async Task<IHttpActionResult> List(string keyword = null)
        {
            using (var db = new PsnMgrEntities())
            {
                var query = db.ST_RoleInfo.AsNoTracking().AsQueryable();
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    var key = keyword.Trim();
                    query = query.Where(r => r.Role_No.Contains(key) || r.Role_Name.Contains(key));
                }

                var roles = await query.OrderBy(r => r.Role_No).ToListAsync();
                var members = await db.ST_UserInfo.AsNoTracking()
                    .Where(u => u.Is_Del != true && u.Role_No != null)
                    .Select(u => u.Role_No)
                    .ToListAsync();
                var memberCounts = members.GroupBy(r => r).ToDictionary(g => g.Key, g => g.Count());

                var rights = await db.ST_RoleRight.AsNoTracking().ToListAsync();
                var permissionCounts = rights.GroupBy(r => r.Role_No).ToDictionary(g => g.Key, g => g.Count());

                var items = new List<RoleListItemDto>();
                foreach (var role in roles)
                {
                    int memberCount;
                    if (!memberCounts.TryGetValue(role.Role_No, out memberCount)) memberCount = 0;
                    int permissionCount;
                    if (!permissionCounts.TryGetValue(role.Role_No, out permissionCount)) permissionCount = 0;

                    items.Add(new RoleListItemDto
                    {
                        roleNo = role.Role_No,
                        roleName = role.Role_Name,
                        remark = role.Remark,
                        builtIn = IsBuiltIn(role.Role_No),
                        memberCount = memberCount,
                        permissionCount = permissionCount
                    });
                }

                return BsApi.Ok(items);
            }
        }

        /// <summary>GET api/system/roles/{roleNo}</summary>
        [HttpGet]
        [Route("{roleNo}")]
        [BsRequire("system:role:view")]
        public async Task<IHttpActionResult> Get(string roleNo = null)
        {
            using (var db = new PsnMgrEntities())
            {
                var role = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (role == null) return BsApi.NotFound("角色不存在");

                var memberCount = await db.ST_UserInfo.CountAsync(u => u.Is_Del != true && u.Role_No == roleNo);
                var permissionCount = await db.ST_RoleRight.CountAsync(r => r.Role_No == roleNo);

                return BsApi.Ok(new RoleListItemDto
                {
                    roleNo = role.Role_No,
                    roleName = role.Role_Name,
                    remark = role.Remark,
                    builtIn = IsBuiltIn(role.Role_No),
                    memberCount = memberCount,
                    permissionCount = permissionCount
                });
            }
        }

        /// <summary>POST api/system/roles</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("system:role:create")]
        public async Task<IHttpActionResult> Create(RoleSaveRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Role_No) || string.IsNullOrWhiteSpace(request.Role_Name))
            {
                return BsApi.BadRequest("角色编号与名称为必填项");
            }

            var roleNo = request.Role_No.Trim();
            if (!RoleNoRegex.IsMatch(roleNo)) return BsApi.BadRequest("角色编号需为 2-20 位字母、数字或下划线");
            var roleName = request.Role_Name.Trim();
            if (roleName.Length < 1 || roleName.Length > 20) return BsApi.BadRequest("角色名称需为 1-20 个字符");

            using (var db = new PsnMgrEntities())
            {
                if (await db.ST_RoleInfo.AnyAsync(r => r.Role_No == roleNo)) return BsApi.Conflict("角色编号已存在");
                if (await db.ST_RoleInfo.AnyAsync(r => r.Role_Name == roleName)) return BsApi.Conflict("角色名称已存在");

                var role = new ST_RoleInfo
                {
                    Role_No = roleNo,
                    Role_Name = roleName,
                    Remark = BsOrg.Truncate(request.Remark, 50)
                };
                db.ST_RoleInfo.Add(role);
                await db.SaveChangesAsync();

                BsAudit.Log("role", "create", "role", roleNo, null, new { roleNo, roleName });
                return BsApi.Ok(new { roleNo });
            }
        }

        /// <summary>PUT api/system/roles/{roleNo}</summary>
        [HttpPut]
        [Route("{roleNo}")]
        [BsRequire("system:role:update")]
        public async Task<IHttpActionResult> Update(string roleNo, RoleSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("缺少角色数据");

            using (var db = new PsnMgrEntities())
            {
                var role = await db.ST_RoleInfo.FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (role == null) return BsApi.NotFound("角色不存在");

                if (IsBuiltIn(roleNo))
                {
                    var newName = request.Role_Name == null ? null : request.Role_Name.Trim();
                    if (!string.Equals(role.Role_Name, newName, StringComparison.Ordinal))
                    {
                        return BsApi.StateConflict("系统内置角色不允许改名");
                    }
                }
                else if (!string.IsNullOrWhiteSpace(request.Role_Name))
                {
                    var roleName = request.Role_Name.Trim();
                    if (await db.ST_RoleInfo.AnyAsync(r => r.Role_Name == roleName && r.Role_No != roleNo))
                    {
                        return BsApi.Conflict("角色名称已存在");
                    }
                    role.Role_Name = roleName;
                }

                if (request.Remark != null) role.Remark = BsOrg.Truncate(request.Remark, 50);
                await db.SaveChangesAsync();

                BsAudit.Log("role", "update", "role", roleNo, null, new { role.Role_Name, role.Remark });
                return BsApi.Ok(new { roleNo });
            }
        }

        /// <summary>DELETE api/system/roles/{roleNo}：无成员时物理删除角色与授权记录。</summary>
        [HttpDelete]
        [Route("{roleNo}")]
        [BsRequire("system:role:delete")]
        public async Task<IHttpActionResult> Delete(string roleNo)
        {
            if (IsBuiltIn(roleNo)) return BsApi.StateConflict("Administrators 为系统内置角色，不允许删除");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var role = await db.ST_RoleInfo.FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (role == null) return BsApi.NotFound("角色不存在");

                var members = await db.ST_UserInfo.AsNoTracking()
                    .Where(u => u.Role_No == roleNo && u.Is_Del != true)
                    .OrderBy(u => u.User_No)
                    .Take(10)
                    .Select(u => u.User_No)
                    .ToListAsync();
                if (members.Count > 0)
                {
                    return BsApi.StateConflict("该角色仍有操作员引用：" + string.Join("、", members));
                }

                var rights = db.ST_RoleRight.Where(r => r.Role_No == roleNo).ToList();
                db.ST_RoleRight.RemoveRange(rights);
                db.ST_RoleInfo.Remove(role);
                BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                await db.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("role", "delete", "role", roleNo, new { rights = rights.Count }, null);
                return BsApi.Ok(new { roleNo, deleted = true });
            }
        }

        /// <summary>POST api/system/roles/{roleNo}/copy</summary>
        [HttpPost]
        [Route("{roleNo}/copy")]
        [BsRequire("system:role:copy")]
        public async Task<IHttpActionResult> Copy(string roleNo, RoleCopyRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.NewRole_No) || string.IsNullOrWhiteSpace(request.NewRole_Name))
            {
                return BsApi.BadRequest("新角色编号与名称为必填项");
            }

            using (var db = new PsnMgrEntities())
            {
                var source = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (source == null) return BsApi.NotFound("源角色不存在");

                var newRoleNo = request.NewRole_No.Trim();
                var newRoleName = request.NewRole_Name.Trim();
                if (!RoleNoRegex.IsMatch(newRoleNo)) return BsApi.BadRequest("角色编号需为 2-20 位字母、数字或下划线");
                if (await db.ST_RoleInfo.AnyAsync(r => r.Role_No == newRoleNo)) return BsApi.Conflict("新角色编号已存在");
                if (await db.ST_RoleInfo.AnyAsync(r => r.Role_Name == newRoleName)) return BsApi.Conflict("新角色名称已存在");

                var rights = await db.ST_RoleRight.AsNoTracking().Where(r => r.Role_No == roleNo).ToListAsync();
                var newRole = new ST_RoleInfo
                {
                    Role_No = newRoleNo,
                    Role_Name = newRoleName,
                    Remark = string.IsNullOrWhiteSpace(request.Remark) ? source.Remark : BsOrg.Truncate(request.Remark, 50)
                };
                db.ST_RoleInfo.Add(newRole);
                foreach (var right in rights)
                {
                    db.ST_RoleRight.Add(new ST_RoleRight
                    {
                        Role_No = newRoleNo,
                        Menu_ID = right.Menu_ID,
                        Right_Values = right.Right_Values
                    });
                }
                await db.SaveChangesAsync();

                BsAudit.Log("role", "copy", "role", roleNo, null, new { roleNo = newRoleNo, copiedRightCount = rights.Count });
                return BsApi.Ok(new { roleNo = newRoleNo, copiedRightCount = rights.Count });
            }
        }

        /// <summary>GET api/system/roles/{roleNo}/members</summary>
        [HttpGet]
        [Route("{roleNo}/members")]
        [BsRequire("system:role:view")]
        public async Task<IHttpActionResult> Members(string roleNo = null)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var role = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (role == null) return BsApi.NotFound("角色不存在");

                var names = await db.ST_UserInfo.AsNoTracking()
                    .Where(u => u.Role_No == roleNo && u.Is_Del != true)
                    .OrderBy(u => u.User_No)
                    .Select(u => new { u.User_No, u.User_Name })
                    .ToListAsync();
                var members = names.Select(u => u.User_No).ToList();
                var extMap = bs.BS_UserExt.AsNoTracking()
                    .Where(e => members.Contains(e.User_No))
                    .ToList()
                    .ToDictionary(e => e.User_No, e => e.BS_Dept_ID);

                var items = names.Select(u =>
                {
                    int? deptId;
                    if (!extMap.TryGetValue(u.User_No, out deptId)) deptId = null;
                    return new { u.User_No, u.User_Name, deptId };
                }).ToList();

                return BsApi.Ok(new { roleNo, members = items });
            }
        }

        private static bool IsBuiltIn(string roleNo)
        {
            return string.Equals(roleNo, "Administrators", StringComparison.OrdinalIgnoreCase);
        }
    }

    public class RoleListItemDto
    {
        public string roleNo { get; set; }
        public string roleName { get; set; }
        public string remark { get; set; }
        public bool builtIn { get; set; }
        public int memberCount { get; set; }
        public int permissionCount { get; set; }
    }

    public class RoleSaveRequest
    {
        public string Role_No { get; set; }
        public string Role_Name { get; set; }
        public string Remark { get; set; }
    }

    public class RoleCopyRequest
    {
        public string NewRole_No { get; set; }
        public string NewRole_Name { get; set; }
        public string Remark { get; set; }
    }
}
