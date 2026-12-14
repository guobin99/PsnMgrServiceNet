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
    /// <summary>菜单与操作权限：CS 权限四表的 BS 管理入口，按子系统整体替换授权。</summary>
    [RoutePrefix("api/system")]
    public class BsMenuRightsController : ApiController
    {
        /// <summary>GET api/system/subsystems</summary>
        [HttpGet]
        [Route("subsystems")]
        [BsRequire("system:permission:view")]
        public async Task<IHttpActionResult> Subsystems()
        {
            using (var db = new PsnMgrEntities())
            {
                var items = await db.ST_SubSystem.AsNoTracking()
                    .OrderBy(s => s.Index_No)
                    .ThenBy(s => s.System_No)
                    .Select(s => new { systemNo = s.System_No, systemName = s.System_Name, indexNo = s.Index_No })
                    .ToListAsync();
                return BsApi.Ok(items);
            }
        }

        /// <summary>
        /// GET api/system/menus/tree?systemNo=BS
        /// 节点同时带回可分配位串与位名称，矩阵页面一次请求即可渲染，无需按菜单逐个查询。
        /// </summary>
        [HttpGet]
        [Route("menus/tree")]
        [BsRequire("system:permission:view")]
        public async Task<IHttpActionResult> MenuTree(string systemNo = "BS")
        {
            if (string.IsNullOrWhiteSpace(systemNo)) systemNo = "BS";

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var menus = await db.ST_MenuInfo.AsNoTracking()
                    .Where(m => m.System_No == systemNo)
                    .OrderBy(m => m.Menu_Index)
                    .ThenBy(m => m.Menu_ID)
                    .ToListAsync();
                var menuIds = menus.Select(m => m.Menu_ID).ToList();
                var rightInfos = await db.ST_RightInfo.AsNoTracking()
                    .Where(r => menuIds.Contains(r.Menu_ID))
                    .ToListAsync();
                var rightMap = rightInfos.GroupBy(r => r.Menu_ID).ToDictionary(g => g.Key, g => g.First());

                // ST_RightValue 主键为 (Right_ID, Form_Name)：同一编号在不同菜单下语义不同，
                // 必须按 Form_Name 取名称，不能按 Right_ID 全局取名。
                var formNames = rightMap.Values.Select(r => r.Form_Name).Where(f => f != null).Distinct().ToList();
                var rightValues = await db.ST_RightValue.AsNoTracking()
                    .Where(v => formNames.Contains(v.Form_Name))
                    .ToListAsync();
                var valueLookup = rightValues.ToLookup(v => v.Form_Name);
                var maps = bs.BS_RightCodeMap.AsNoTracking()
                    .Where(m => menuIds.Contains(m.Menu_ID))
                    .ToList();
                var mapLookup = maps.ToLookup(m => m.Menu_ID);

                var items = new List<MenuTreeNodeDto>();
                foreach (var menu in menus)
                {
                    ST_RightInfo info;
                    rightMap.TryGetValue(menu.Menu_ID, out info);
                    var available = (info == null ? string.Empty : (info.Right_Values ?? string.Empty)).Trim();
                    var rights = new List<RightDto>();
                    if (info != null && !string.IsNullOrEmpty(info.Form_Name))
                    {
                        foreach (var ch in available.Distinct())
                        {
                            var rightId = ch.ToString();
                            var value = valueLookup[info.Form_Name].FirstOrDefault(v => v.Right_ID == rightId);
                            if (value == null) continue;
                            var map = mapLookup[menu.Menu_ID].FirstOrDefault(x => x.Right_ID == rightId);
                            rights.Add(new RightDto
                            {
                                rightId = rightId,
                                rightName = value.Right_Name,
                                permissionCode = map == null ? null : map.Permission_Code
                            });
                        }
                    }

                    items.Add(new MenuTreeNodeDto
                    {
                        menuId = menu.Menu_ID,
                        systemNo = menu.System_No,
                        menuNo = menu.Menu_No,
                        menuName = menu.Menu_Name,
                        parentId = menu.Para_ID,
                        formName = menu.Form_Name,
                        index = menu.Menu_Index,
                        assignable = available.Length > 0,
                        rightValues = available,
                        rights = rights
                    });
                }

                return BsApi.Ok(items);
            }
        }

        /// <summary>GET api/system/menus/{menuId}/rights</summary>
        [HttpGet]
        [Route("menus/{menuId:int}/rights")]
        [BsRequire("system:permission:view")]
        public async Task<IHttpActionResult> MenuRights(int menuId)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var menu = await db.ST_MenuInfo.AsNoTracking().FirstOrDefaultAsync(m => m.Menu_ID == menuId);
                if (menu == null) return BsApi.NotFound("菜单不存在");

                var rightInfo = await db.ST_RightInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Menu_ID == menuId);
                if (rightInfo == null) return BsApi.Ok(new { menuId, rights = new List<RightDto>() });

                var ids = (rightInfo.Right_Values ?? string.Empty).Trim()
                    .ToCharArray().Select(c => c.ToString()).ToList();
                var values = await db.ST_RightValue.AsNoTracking()
                    .Where(v => v.Form_Name == rightInfo.Form_Name && ids.Contains(v.Right_ID))
                    .OrderBy(v => v.Right_ID)
                    .ToListAsync();
                var maps = bs.BS_RightCodeMap.AsNoTracking()
                    .Where(m => m.Menu_ID == menuId)
                    .ToList()
                    .ToDictionary(m => m.Right_ID, m => m.Permission_Code);

                var rights = new List<RightDto>();
                foreach (var value in values)
                {
                    string code;
                    if (!maps.TryGetValue(value.Right_ID, out code)) code = null;
                    rights.Add(new RightDto
                    {
                        rightId = value.Right_ID,
                        rightName = value.Right_Name,
                        permissionCode = code
                    });
                }

                return BsApi.Ok(new { menuId, rights });
            }
        }

        /// <summary>GET api/system/roles/{roleNo}/rights?systemNo=BS</summary>
        [HttpGet]
        [Route("roles/{roleNo}/rights")]
        [BsRequire("system:permission:view")]
        public async Task<IHttpActionResult> RoleRights(string roleNo = null, string systemNo = "BS")
        {
            if (string.IsNullOrWhiteSpace(systemNo)) systemNo = "BS";

            using (var db = new PsnMgrEntities())
            {
                var role = await db.ST_RoleInfo.AsNoTracking().FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (role == null) return BsApi.NotFound("角色不存在");

                var menuIds = await db.ST_MenuInfo.AsNoTracking()
                    .Where(m => m.System_No == systemNo)
                    .Select(m => m.Menu_ID)
                    .ToListAsync();
                var rights = await db.ST_RoleRight.AsNoTracking()
                    .Where(r => r.Role_No == roleNo && menuIds.Contains(r.Menu_ID))
                    .ToListAsync();

                var items = rights.Select(r => new RoleRightItemDto
                {
                    menuId = r.Menu_ID,
                    rightIds = (r.Right_Values ?? string.Empty).Trim()
                        .ToCharArray().Select(c => c.ToString()).ToList()
                }).ToList();

                return BsApi.Ok(new { systemNo, items });
            }
        }

        /// <summary>PUT api/system/roles/{roleNo}/rights：按子系统整体替换，失败关闭。</summary>
        [HttpPut]
        [Route("roles/{roleNo}/rights")]
        [BsRequire("system:permission:assign")]
        public async Task<IHttpActionResult> SaveRoleRights(string roleNo, RoleRightsSaveRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.System_No)) return BsApi.BadRequest("子系统编号不能为空");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var role = await db.ST_RoleInfo.FirstOrDefaultAsync(r => r.Role_No == roleNo);
                if (role == null) return BsApi.NotFound("角色不存在");

                var menuIds = await db.ST_MenuInfo.AsNoTracking()
                    .Where(m => m.System_No == request.System_No)
                    .Select(m => m.Menu_ID)
                    .ToListAsync();
                var menuIdSet = new HashSet<int>(menuIds);
                var rightInfos = await db.ST_RightInfo.AsNoTracking()
                    .Where(r => menuIds.Contains(r.Menu_ID))
                    .ToListAsync();
                var rightMap = rightInfos.GroupBy(r => r.Menu_ID)
                    .ToDictionary(g => g.Key, g => g.First().Right_Values ?? string.Empty);

                var saved = 0;
                var skipped = 0;
                var inserts = new List<ST_RoleRight>();
                var payload = request.Items ?? new List<RoleRightItemDto>();
                foreach (var item in payload)
                {
                    if (item == null) continue;
                    var requested = item.rightIds ?? new List<string>();
                    if (!menuIdSet.Contains(item.menuId))
                    {
                        skipped += requested.Count;
                        continue;
                    }

                    string allowed;
                    if (!rightMap.TryGetValue(item.menuId, out allowed)) allowed = string.Empty;
                    var normalized = BsOrg.NormalizeRightValues(string.Concat(requested), allowed);
                    skipped += requested.Count - normalized.Length;
                    if (normalized.Length == 0) continue;

                    inserts.Add(new ST_RoleRight
                    {
                        Role_No = roleNo,
                        Menu_ID = item.menuId,
                        Right_Values = normalized
                    });
                    saved++;
                }

                var transaction = db.Database.BeginTransaction();
                try
                {
                    var oldRights = db.ST_RoleRight.Where(r => r.Role_No == roleNo && menuIds.Contains(r.Menu_ID)).ToList();
                    db.ST_RoleRight.RemoveRange(oldRights);
                    foreach (var insert in inserts) db.ST_RoleRight.Add(insert);
                    await db.SaveChangesAsync();
                    transaction.Commit();
                }
                catch (Exception ex)
                {
                    try { transaction.Rollback(); } catch { /* 回滚失败时保留原始异常信息 */ }
                    log4net.LogManager.GetLogger("BsMenuRights").Error("保存角色授权失败：" + roleNo, ex);
                    return BsApi.ServerError("保存角色授权失败：" + ex.Message);
                }

                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("permission", "saveRoleRights", "role", roleNo, null,
                    new { saved, skipped, systemNo = request.System_No });

                return BsApi.Ok(new { savedCount = saved, skippedCount = skipped, version });
            }
        }

        /// <summary>GET api/system/permissions/me</summary>
        [HttpGet]
        [Route("permissions/me")]
        public IHttpActionResult MyPermissions()
        {
            var userNo = BsIdentity.UserNo(User);
            if (string.IsNullOrWhiteSpace(userNo)) return BsApi.Unauthorized(null);

            var permissions = BsPermission.GetPermissions(userNo);
            return BsApi.Ok(new { userNo, permissions, version = BsPermission.GetVersion() });
        }
    }

    public class MenuTreeNodeDto
    {
        public int menuId { get; set; }
        public string systemNo { get; set; }
        public string menuNo { get; set; }
        public string menuName { get; set; }
        public int? parentId { get; set; }
        public string formName { get; set; }
        public byte? index { get; set; }
        public bool assignable { get; set; }
        /// <summary>可分配位串，ST_RightInfo.Right_Values 的原值，如 "012345"</summary>
        public string rightValues { get; set; }
        /// <summary>该菜单的权限位明细，顺序与 rightValues 去重后的字符顺序一致</summary>
        public List<RightDto> rights { get; set; }
    }

    public class RightDto
    {
        public string rightId { get; set; }
        public string rightName { get; set; }
        public string permissionCode { get; set; }
    }

    public class RoleRightItemDto
    {
        public int menuId { get; set; }
        public List<string> rightIds { get; set; }
    }

    public class RoleRightsSaveRequest
    {
        public string System_No { get; set; }
        public List<RoleRightItemDto> Items { get; set; }
    }
}
