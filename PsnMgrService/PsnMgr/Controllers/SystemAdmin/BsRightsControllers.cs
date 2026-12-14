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
    /// <summary>机台列表：设备权限与出纳授权共用的候选设备来源。</summary>
    [RoutePrefix("api/system/devices")]
    public class BsDevicesController : ApiController
    {
        /// <summary>GET api/system/devices</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("system:deviceRight:view")]
        public async Task<IHttpActionResult> List(
            string systemNo = null,
            string areaNo = null,
            string mocType = null,
            string keyword = null,
            int page = 1,
            int pageSize = 20)
        {
            page = Math.Max(1, page);
            pageSize = BsOrg.ClampPageSize(pageSize, 20);

            using (var db = new PsnMgrEntities())
            {
                var query = db.ST_MOC.AsNoTracking().AsQueryable();
                if (!string.IsNullOrWhiteSpace(systemNo)) query = query.Where(m => m.System_No == systemNo);
                if (!string.IsNullOrWhiteSpace(areaNo)) query = query.Where(m => m.Area_No == areaNo);
                if (!string.IsNullOrWhiteSpace(mocType)) query = query.Where(m => m.MOC_Type == mocType);
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    var key = keyword.Trim();
                    query = query.Where(m => m.MOC_No.Contains(key) || m.MOC_Name.Contains(key));
                }

                var allItems = await query
                    .OrderBy(m => m.System_No)
                    .ThenBy(m => m.MOC_No)
                    .Select(m => new DeviceDto
                    {
                        mocNo = m.MOC_No,
                        mocName = m.MOC_Name,
                        systemNo = m.System_No,
                        areaNo = m.Area_No,
                        mocType = m.MOC_Type,
                        commStatus = m.Comm_Status,
                        downloadStatus = m.Download_Status
                    })
                    .ToListAsync();

                var total = allItems.Count;
                var items = allItems.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                return BsApi.Ok(new { total, items });
            }
        }
    }

    /// <summary>设备权限：BS_UserMOCRight 扩展授权；出纳机与 ST_UserInfo.User_Moc 双向同步。</summary>
    [RoutePrefix("api/system/device-rights")]
    public class BsDeviceRightsController : ApiController
    {
        /// <summary>GET api/system/device-rights/{userNo}</summary>
        [HttpGet]
        [Route("{userNo}")]
        [BsRequire("system:deviceRight:view")]
        public async Task<IHttpActionResult> Get(string userNo = null)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                var rights = bs.BS_UserMOCRight.AsNoTracking()
                    .Where(r => r.User_No == userNo)
                    .OrderBy(r => r.MOC_No)
                    .ToList();

                return BsApi.Ok(new
                {
                    userNo,
                    isCashier = user.User_Type == 2,
                    userMoc = user.User_Moc,
                    items = rights.Select(r => new DeviceRightItemDto
                    {
                        mocNo = r.MOC_No,
                        rightLevel = r.Right_Level
                    }).ToList()
                });
            }
        }

        /// <summary>PUT api/system/device-rights/{userNo}：整体替换；出纳员同步 User_Moc。</summary>
        [HttpPut]
        [Route("{userNo}")]
        [BsRequire("system:deviceRight:assign")]
        public async Task<IHttpActionResult> Save(string userNo, DeviceRightsSaveRequest request)
        {
            if (request == null || request.Items == null) return BsApi.BadRequest("缺少设备授权数据");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null || user.Is_Del == true) return BsApi.NotFound("操作员不存在或已注销");

                var requestedNos = request.Items
                    .Where(i => i != null && !string.IsNullOrWhiteSpace(i.Moc_No))
                    .Select(i => i.Moc_No.Trim())
                    .Distinct()
                    .ToList();
                var devices = await db.ST_MOC.AsNoTracking()
                    .Where(m => requestedNos.Contains(m.MOC_No))
                    .Select(m => m.MOC_No)
                    .ToListAsync();
                if (devices.Count != requestedNos.Count) return BsApi.Conflict("存在无效或已删除的机台");

                var old = bs.BS_UserMOCRight.Where(r => r.User_No == userNo).ToList();
                bs.BS_UserMOCRight.RemoveRange(old);
                foreach (var item in request.Items.Where(i => i != null && !string.IsNullOrWhiteSpace(i.Moc_No)))
                {
                    var level = item.Right_Level;
                    bs.BS_UserMOCRight.Add(new BS_UserMOCRight
                    {
                        User_No = userNo,
                        MOC_No = item.Moc_No.Trim(),
                        Right_Level = level == 1 || level == 2 ? level.Value : (byte)1,
                        Update_Time = DateTime.Now
                    });
                }

                if (user.User_Type == 2)
                {
                    user.User_Moc = BsOrg.ToCsMocString(requestedNos);
                    await db.SaveChangesAsync();
                }
                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("deviceRight", "save", "operator", userNo, new { oldCount = old.Count },
                    new { savedCount = requestedNos.Count, userMoc = user.User_Moc });

                return BsApi.Ok(new { savedCount = requestedNos.Count, userMoc = user.User_Moc, version });
            }
        }

        /// <summary>POST api/system/device-rights/batch：同一批机台授予多个操作员。</summary>
        [HttpPost]
        [Route("batch")]
        [BsRequire("system:deviceRight:assign")]
        public async Task<IHttpActionResult> Batch(DeviceRightsBatchRequest request)
        {
            if (request == null || request.User_Nos == null || request.Items == null || request.User_Nos.Count == 0)
            {
                return BsApi.BadRequest("请指定操作员与设备授权");
            }

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var users = await db.ST_UserInfo
                    .Where(u => request.User_Nos.Contains(u.User_No) && u.Is_Del != true)
                    .ToListAsync();
                if (users.Count != request.User_Nos.Count) return BsApi.Conflict("存在无效操作员");

                var requestedNos = request.Items
                    .Where(i => i != null && !string.IsNullOrWhiteSpace(i.Moc_No))
                    .Select(i => i.Moc_No.Trim())
                    .Distinct()
                    .ToList();
                var exists = await db.ST_MOC.AsNoTracking().CountAsync(m => requestedNos.Contains(m.MOC_No));
                if (exists != requestedNos.Count) return BsApi.Conflict("存在无效机台");

                foreach (var user in users)
                {
                    var old = bs.BS_UserMOCRight.Where(r => r.User_No == user.User_No).ToList();
                    bs.BS_UserMOCRight.RemoveRange(old);
                    foreach (var item in request.Items.Where(i => i != null && !string.IsNullOrWhiteSpace(i.Moc_No)))
                    {
                        var level = item.Right_Level;
                        bs.BS_UserMOCRight.Add(new BS_UserMOCRight
                        {
                            User_No = user.User_No,
                            MOC_No = item.Moc_No.Trim(),
                            Right_Level = level == 1 || level == 2 ? level.Value : (byte)1,
                            Update_Time = DateTime.Now
                        });
                    }
                    if (user.User_Type == 2) user.User_Moc = BsOrg.ToCsMocString(requestedNos);
                }

                await db.SaveChangesAsync();
                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("deviceRight", "batchSave", "batch", null, null,
                    new { userCount = users.Count, deviceCount = requestedNos.Count });

                return BsApi.Ok(new { userCount = users.Count, deviceCount = requestedNos.Count, version });
            }
        }
    }

    /// <summary>子系统权限：操作员级授权存 BS_UserSubSysRight，人员级 ST_SubSysRight 只读。</summary>
    [RoutePrefix("api/system/subsystem-rights")]
    public class BsSubsystemRightsController : ApiController
    {
        /// <summary>GET api/system/subsystem-rights/options</summary>
        [HttpGet]
        [Route("options")]
        [BsRequire("system:subsystemRight:view")]
        public async Task<IHttpActionResult> Options(string roleNo = null)
        {
            using (var db = new PsnMgrEntities())
            {
                var subsystems = await db.ST_SubSystem.AsNoTracking()
                    .OrderBy(s => s.Index_No)
                    .ThenBy(s => s.System_No)
                    .ToListAsync();

                var menuCounts = new Dictionary<string, int>();
                if (!string.IsNullOrWhiteSpace(roleNo))
                {
                    var menuIds = await db.ST_RoleRight.AsNoTracking()
                        .Where(r => r.Role_No == roleNo)
                        .Select(r => r.Menu_ID)
                        .ToListAsync();
                    var systems = await db.ST_MenuInfo.AsNoTracking()
                        .Where(m => menuIds.Contains(m.Menu_ID))
                        .Select(m => m.System_No)
                        .ToListAsync();
                    menuCounts = systems.GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
                }

                var items = new List<SubsystemOptionDto>();
                foreach (var subsystem in subsystems)
                {
                    int count;
                    if (!menuCounts.TryGetValue(subsystem.System_No, out count)) count = 0;
                    items.Add(new SubsystemOptionDto
                    {
                        systemNo = subsystem.System_No,
                        systemName = subsystem.System_Name,
                        roleMenuCount = count
                    });
                }

                return BsApi.Ok(items);
            }
        }

        /// <summary>GET api/system/subsystem-rights/{userNo}</summary>
        [HttpGet]
        [Route("{userNo}")]
        [BsRequire("system:subsystemRight:view")]
        public async Task<IHttpActionResult> Get(string userNo = null)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                var isAdministrator = string.Equals(user.Role_No, "Administrators", StringComparison.OrdinalIgnoreCase);
                List<string> allowed;
                if (isAdministrator)
                {
                    allowed = await db.ST_SubSystem.AsNoTracking().Select(s => s.System_No).ToListAsync();
                }
                else
                {
                    allowed = bs.BS_UserSubSysRight.AsNoTracking()
                        .Where(r => r.User_No == userNo && r.Is_Allow)
                        .Select(r => r.System_No)
                        .ToList();
                }

                return BsApi.Ok(new { userNo, systemNos = allowed, unrestricted = isAdministrator });
            }
        }

        /// <summary>PUT api/system/subsystem-rights/{userNo}：整体替换；与角色菜单权限取交集生效。</summary>
        [HttpPut]
        [Route("{userNo}")]
        [BsRequire("system:subsystemRight:assign")]
        public async Task<IHttpActionResult> Save(string userNo, SubsystemRightsSaveRequest request)
        {
            if (request == null || request.System_Nos == null) return BsApi.BadRequest("缺少子系统授权数据");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null || user.Is_Del == true) return BsApi.NotFound("操作员不存在或已注销");

                var systems = request.System_Nos
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct()
                    .ToList();
                var knownSystems = await db.ST_SubSystem.AsNoTracking()
                    .Where(s => systems.Contains(s.System_No))
                    .Select(s => s.System_No)
                    .ToListAsync();
                if (knownSystems.Count != systems.Count) return BsApi.Conflict("存在无效子系统");

                var roleMenuIds = await db.ST_RoleRight.AsNoTracking()
                    .Where(r => r.Role_No == user.Role_No)
                    .Select(r => r.Menu_ID)
                    .ToListAsync();
                var roleMenuSystems = await db.ST_MenuInfo.AsNoTracking()
                    .Where(m => roleMenuIds.Contains(m.Menu_ID))
                    .Select(m => m.System_No)
                    .Distinct()
                    .ToListAsync();
                var conflictCount = systems.Count(s => !roleMenuSystems.Contains(s));

                var old = bs.BS_UserSubSysRight.Where(r => r.User_No == userNo).ToList();
                bs.BS_UserSubSysRight.RemoveRange(old);
                foreach (var systemNo in knownSystems)
                {
                    bs.BS_UserSubSysRight.Add(new BS_UserSubSysRight
                    {
                        User_No = userNo,
                        System_No = systemNo,
                        Is_Allow = true,
                        Update_Time = DateTime.Now
                    });
                }

                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("subsystemRight", "save", "operator", userNo, new { oldCount = old.Count },
                    new { savedCount = knownSystems.Count, conflictCount });

                return BsApi.Ok(new { savedCount = knownSystems.Count, conflictCount, version });
            }
        }
    }

    public class DeviceDto
    {
        public string mocNo { get; set; }
        public string mocName { get; set; }
        public string systemNo { get; set; }
        public string areaNo { get; set; }
        public string mocType { get; set; }
        public byte? commStatus { get; set; }
        public byte? downloadStatus { get; set; }
    }

    public class DeviceRightItemDto
    {
        public string mocNo { get; set; }
        public byte rightLevel { get; set; }
    }

    public class DeviceRightSaveItem
    {
        public string Moc_No { get; set; }
        public byte? Right_Level { get; set; }
    }

    public class DeviceRightsSaveRequest
    {
        public List<DeviceRightSaveItem> Items { get; set; }
    }

    public class DeviceRightsBatchRequest
    {
        public List<string> User_Nos { get; set; }
        public List<DeviceRightSaveItem> Items { get; set; }
    }

    public class SubsystemOptionDto
    {
        public string systemNo { get; set; }
        public string systemName { get; set; }
        public int roleMenuCount { get; set; }
    }

    public class SubsystemRightsSaveRequest
    {
        public List<string> System_Nos { get; set; }
    }
}
