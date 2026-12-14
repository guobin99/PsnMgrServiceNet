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
    /// <summary>出纳授权管理：维护 User_Type / Card_No / User_Moc，与 CS 互操作。</summary>
    [RoutePrefix("api/system/cashier-auths")]
    public class BsCashierAuthsController : ApiController
    {
        /// <summary>GET api/system/cashier-auths</summary>
        [HttpGet]
        [Route("")]
        [BsRequire("card:cashierAuth:view", "system:cashierAuth:view")]
        public async Task<IHttpActionResult> List(
            string keyword = null,
            bool onlyCashier = false,
            int page = 1,
            int pageSize = 10)
        {
            page = Math.Max(1, page);
            pageSize = BsOrg.ClampPageSize(pageSize, 10);

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var query = db.ST_UserInfo.AsNoTracking().AsQueryable();
                if (onlyCashier) query = query.Where(u => u.User_Type == 2);
                if (!string.IsNullOrWhiteSpace(keyword))
                {
                    var key = keyword.Trim();
                    query = query.Where(u => u.User_No.Contains(key) || u.User_Name.Contains(key) || u.Card_No.Contains(key));
                }

                var allRows = await query
                    .Where(u => u.Is_Del != true)
                    .OrderBy(u => u.User_No)
                    .ToListAsync();
                var total = allRows.Count;
                var rows = allRows.Skip((page - 1) * pageSize).Take(pageSize).ToList();

                var userNos = rows.Select(u => u.User_No).ToList();
                var mocCount = bs.BS_UserMOCRight.AsNoTracking()
                    .Where(r => userNos.Contains(r.User_No))
                    .ToList()
                    .GroupBy(r => r.User_No)
                    .ToDictionary(g => g.Key, g => g.Count());

                var items = new List<CashierListItemDto>();
                foreach (var u in rows)
                {
                    int count;
                    if (!mocCount.TryGetValue(u.User_No, out count))
                    {
                        count = u.User_Type == 2 ? BsOrg.SplitUserMoc(u.User_Moc).Count : 0;
                    }

                    items.Add(new CashierListItemDto
                    {
                        userNo = u.User_No,
                        userName = u.User_Name,
                        isCashier = u.User_Type == 2,
                        cardNo = u.User_Type == 2 ? u.Card_No : null,
                        mocCount = count,
                        status = u.Is_Del == true ? "deleted" : "normal"
                    });
                }

                return BsApi.Ok(new { total, items });
            }
        }

        /// <summary>GET api/system/cashier-auths/devices：可选出纳机清单。</summary>
        [HttpGet]
        [Route("devices")]
        [BsRequire("card:cashierAuth:view", "system:cashierAuth:view")]
        public async Task<IHttpActionResult> Devices()
        {
            using (var db = new PsnMgrEntities())
            {
                var items = await db.ST_MOC.AsNoTracking()
                    .Where(m => m.System_No == "SF" || m.System_No == "LH")
                    .OrderBy(m => m.System_No)
                    .ThenBy(m => m.MOC_No)
                    .Select(m => new DeviceDto
                    {
                        mocNo = m.MOC_No,
                        mocName = m.MOC_Name,
                        systemNo = m.System_No,
                        areaNo = m.Area_No,
                        mocType = m.MOC_Type
                    })
                    .ToListAsync();
                return BsApi.Ok(items);
            }
        }

        /// <summary>GET api/system/cashier-auths/{userNo}</summary>
        [HttpGet]
        [Route("{userNo}")]
        [BsRequire("card:cashierAuth:view", "system:cashierAuth:view")]
        public async Task<IHttpActionResult> Get(string userNo = null)
        {
            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.AsNoTracking().FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null) return BsApi.NotFound("操作员不存在");

                var mocNos = bs.BS_UserMOCRight.AsNoTracking()
                    .Where(r => r.User_No == userNo)
                    .OrderBy(r => r.MOC_No)
                    .Select(r => r.MOC_No)
                    .ToList();
                if (mocNos.Count == 0 && user.User_Type == 2)
                {
                    mocNos = BsOrg.SplitUserMoc(user.User_Moc);
                }

                return BsApi.Ok(new
                {
                    userNo,
                    userName = user.User_Name,
                    isCashier = user.User_Type == 2,
                    cardNo = user.Card_No,
                    mocNos,
                    remark = user.Remark
                });
            }
        }

        /// <summary>PUT api/system/cashier-auths/{userNo}：覆盖式保存，BS 不执行物理写卡。</summary>
        [HttpPut]
        [Route("{userNo}")]
        [BsRequire("card:cashierAuth:assign", "system:cashierAuth:assign")]
        public async Task<IHttpActionResult> Save(string userNo, CashierAuthSaveRequest request)
        {
            if (request == null) return BsApi.BadRequest("缺少出纳授权数据");

            using (var db = new PsnMgrEntities())
            using (var bs = new BsDbContext())
            {
                var user = await db.ST_UserInfo.FirstOrDefaultAsync(u => u.User_No == userNo);
                if (user == null || user.Is_Del == true) return BsApi.NotFound("操作员不存在或已注销");
                if (string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase) && request.Is_Cashier)
                {
                    return BsApi.StateConflict("Admin 账号不允许设置为出纳员");
                }

                var before = new { user.User_Type, user.Card_No, user.User_Moc };
                var mocNos = (request.Moc_Nos ?? new List<string>())
                    .Where(no => !string.IsNullOrWhiteSpace(no))
                    .Select(no => no.Trim())
                    .Distinct()
                    .ToList();

                if (request.Is_Cashier)
                {
                    var cardNo = request.Card_No == null ? string.Empty : request.Card_No.Trim();
                    if (cardNo.Length == 0 || cardNo.Length > 12)
                    {
                        return BsApi.BadRequest("出纳卡号为必填项且不超过 12 位");
                    }
                    if (mocNos.Count == 0) return BsApi.BadRequest("出纳员至少需要授权一台出纳机");

                    if (await db.ST_UserInfo.AnyAsync(u => u.Card_No == cardNo && u.User_No != userNo))
                    {
                        return BsApi.Conflict("出纳卡号已被其他操作员使用");
                    }
                    if (await db.ST_Person.AnyAsync(p => p.Card_No == cardNo && p.Is_Del == false))
                    {
                        return BsApi.Conflict("该卡号已分配给人员，不能作为出纳卡");
                    }
                    var validCount = await db.ST_MOC.CountAsync(m => mocNos.Contains(m.MOC_No)
                        && (m.System_No == "SF" || m.System_No == "LH"));
                    if (validCount != mocNos.Count) return BsApi.Conflict("存在无效或非出纳类机台");

                    user.User_Type = 2;
                    user.Card_No = cardNo;
                    user.User_Moc = BsOrg.ToCsMocString(mocNos);
                }
                else
                {
                    user.User_Type = string.Equals(userNo, "Admin", StringComparison.OrdinalIgnoreCase) ? (byte)1 : (byte)3;
                    user.Card_No = null;
                    user.User_Moc = string.Empty;
                    mocNos.Clear();
                }

                if (request.Remark != null) user.Remark = BsOrg.Truncate(request.Remark, 50);
                await db.SaveChangesAsync();

                var oldRights = bs.BS_UserMOCRight.Where(r => r.User_No == userNo).ToList();
                bs.BS_UserMOCRight.RemoveRange(oldRights);
                foreach (var no in mocNos)
                {
                    bs.BS_UserMOCRight.Add(new BS_UserMOCRight
                    {
                        User_No = userNo,
                        MOC_No = no,
                        Right_Level = 1,
                        Update_Time = DateTime.Now
                    });
                }
                var version = BsPermission.BumpVersion(bs);
                await bs.SaveChangesAsync();
                BsPermission.Invalidate();

                BsAudit.Log("cashierAuth", "save", "operator", userNo, before,
                    new { user.User_Type, user.Card_No, user.User_Moc, mocNos });

                return BsApi.Ok(new
                {
                    userNo,
                    userType = user.User_Type,
                    cardNo = user.Card_No,
                    mocNos,
                    version
                });
            }
        }
    }

    public class CashierListItemDto
    {
        public string userNo { get; set; }
        public string userName { get; set; }
        public bool isCashier { get; set; }
        public string cardNo { get; set; }
        public int mocCount { get; set; }
        public string status { get; set; }
    }

    public class CashierAuthSaveRequest
    {
        public bool Is_Cashier { get; set; }
        public string Card_No { get; set; }
        public List<string> Moc_Nos { get; set; }
        public string Remark { get; set; }
    }
}
