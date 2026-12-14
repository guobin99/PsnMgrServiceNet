using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Web.Http;
using PsnMgr.Bs;
using PsnMgr.Models;

namespace PsnMgr.Controllers.SystemAdmin
{
    /// <summary>
    /// 黑名单管理。权威表仍是 ST_BlackPerson；BS 只补人员关联、卡状态同步与审计列，
    /// 释放采用物理删除（与 CS 一致），历史通过 BS_OperLog 追溯。
    /// </summary>
    [RoutePrefix("api/system/blacklist")]
    public class BsBlacklistController : ApiController
    {
        private const int DefaultRetainDays = 182;

        /// <summary>ST_CardInfo 全表只允许一条记录；独立取 TOP 1，不与其它表按字段关联。</summary>
        private const string RetainDaysExpr = "(SELECT TOP 1 ISNULL(Day_DelSysBlack, 182) FROM dbo.ST_CardInfo)";

        private const string BaseSelect = @"
            SELECT b.ID_KEY AS id, b.Person_ID AS personId, b.Card_No AS cardNo,
                   p.Person_No AS personNo, p.Person_Name AS personName, d.Dept_Name AS deptName,
                   b.Del_Date AS delDate, b.Del_Sign AS delSign, b.Remark AS remark,
                   CAST(c.Card_State AS VARCHAR(4)) AS cardState,
                   " + RetainDaysExpr + @" AS retainDays,
                   CASE WHEN b.Del_Sign = 1 THEN DATEADD(day, 0, b.Del_Date)
                        ELSE DATEADD(day, " + RetainDaysExpr + @", b.Del_Date) END AS releaseableTime,
                   CASE WHEN b.Del_Sign = 1 THEN 1
                        WHEN GETDATE() >= DATEADD(day, " + RetainDaysExpr + @", b.Del_Date) THEN 1
                        ELSE 0 END AS releaseable,
                   b.BS_User_No AS addUser,
                   CASE WHEN b.Del_Sign = 1 THEN 'system' WHEN b.BS_User_No IS NULL THEN 'cs' ELSE 'manual' END AS source
              FROM dbo.ST_BlackPerson b
              LEFT JOIN dbo.ST_Person p ON p.Person_ID = b.Person_ID
              LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
              LEFT JOIN dbo.ST_Card c ON c.Person_ID = b.Person_ID";

        /// <summary>GET api/system/blacklist</summary>
        [HttpGet]
        // GET 与 POST 不能共用 [Route("")]，否则 POST 挤掉 GET → 405；列表改走 list 子路径。
        [Route("list")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult List(string cardNo = null, string personNo = null, string personName = null, int? deptId = null,
            DateTime? begin = null, DateTime? end = null, string source = null, bool? releaseable = null, int page = 1, int pageSize = 20)
        {
            if (page < 1) page = 1;
            pageSize = ClampInt(pageSize <= 0 ? 20 : pageSize, 1, 100);

            using (var db = SqlAccess.Open())
            {
                var sql = BaseSelect + " WHERE 1 = 1";
                var parameters = new List<SqlParameter>();
                if (!string.IsNullOrWhiteSpace(cardNo))
                {
                    sql += " AND b.Card_No LIKE @card";
                    parameters.Add(SqlSession.P("@card", "%" + cardNo.Trim() + "%"));
                }
                if (!string.IsNullOrWhiteSpace(personNo))
                {
                    sql += " AND p.Person_No = @personNo";
                    parameters.Add(SqlSession.P("@personNo", personNo.Trim()));
                }
                if (!string.IsNullOrWhiteSpace(personName))
                {
                    sql += " AND p.Person_Name LIKE @name";
                    parameters.Add(SqlSession.P("@name", "%" + personName.Trim() + "%"));
                }
                if (deptId.HasValue && deptId.Value > 0)
                {
                    sql += @" AND p.Dept_ID IN (SELECT Dept_ID FROM dbo.ST_Department
                                                 WHERE Dept_No = (SELECT Dept_No FROM dbo.ST_Department WHERE Dept_ID = @dept)
                                                    OR Dept_No LIKE (SELECT Dept_No FROM dbo.ST_Department WHERE Dept_ID = @dept) + '%')";
                    parameters.Add(SqlSession.P("@dept", deptId.Value));
                }
                if (begin.HasValue)
                {
                    sql += " AND b.Del_Date >= @begin";
                    parameters.Add(SqlSession.P("@begin", begin.Value));
                }
                if (end.HasValue)
                {
                    sql += " AND b.Del_Date < @end";
                    parameters.Add(SqlSession.P("@end", end.Value.Date.AddDays(1)));
                }
                if (!string.IsNullOrWhiteSpace(source))
                {
                    switch (source.Trim().ToLowerInvariant())
                    {
                        case "system":
                            sql += " AND b.Del_Sign = 1";
                            break;
                        case "manual":
                            sql += " AND b.Del_Sign = 0 AND b.BS_User_No IS NOT NULL";
                            break;
                        case "cs":
                            sql += " AND b.Del_Sign = 0 AND b.BS_User_No IS NULL";
                            break;
                    }
                }
                sql += " ORDER BY b.Del_Date DESC, b.ID_KEY DESC";

                var all = db.Query<BlacklistItemDto>(sql, parameters.ToArray());
                if (releaseable.HasValue) all = all.Where(i => i.releaseable == releaseable.Value).ToList();
                return BsApi.Ok(new { total = all.Count, items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList() });
            }
        }

        /// <summary>GET api/system/blacklist/{id}</summary>
        [HttpGet]
        [Route("{id:int}")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult Get(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<BlacklistItemDto>(BaseSelect + " WHERE b.ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("黑名单记录不存在");
                return BsApi.Ok(row);
            }
        }

        /// <summary>GET api/system/blacklist/card/{cardNo}：按卡号反查人员与卡状态。</summary>
        [HttpGet]
        [Route("card/{cardNo}")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult CardLookup(string cardNo = null)
        {
            var no = (cardNo ?? string.Empty).Trim();
            if (no.Length == 0) return BsApi.BadRequest("请输入卡号");

            using (var db = SqlAccess.Open())
            {
                var person = db.QuerySingle<CardLookupDto>(
                    @"SELECT @card AS cardNo, p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
                             d.Dept_Name AS deptName, CAST(c.Card_State AS VARCHAR(4)) AS cardState, c.Card_ValidDate AS validDate,
                             " + RetainDaysExpr + @" AS retainDays
                        FROM dbo.ST_Person p
                        LEFT JOIN dbo.ST_Department d ON d.Dept_ID = p.Dept_ID
                        LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
                       WHERE p.Card_No = @card AND ISNULL(p.Is_Del, 0) = 0",
                    SqlSession.P("@card", no));

                if (person == null)
                    return BsApi.Ok(new { exists = false, cardNo = no, message = "该卡号未登记，仍可加入黑名单" });

                person.exists = true;
                person.inBlacklist = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_BlackPerson WHERE Card_No = @card",
                    SqlSession.P("@card", no)) > 0;
                return BsApi.Ok(person);
            }
        }

        /// <summary>POST api/system/blacklist：加入黑名单并同步卡状态。</summary>
        [HttpPost]
        [Route("")]
        [BsRequire("system:blacklist:create", "card:blacklist:edit")]
        public IHttpActionResult Add([FromBody] BlacklistAddRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            var cardNo = (request.Card_No ?? string.Empty).Trim();
            if (cardNo.Length == 0) return BsApi.BadRequest("卡号不能为空");
            if (cardNo.Length > 12) return BsApi.BadRequest("卡号长度不得超过 12 位");
            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length == 0) return BsApi.BadRequest("请填写加入原因");

            using (var db = SqlAccess.Open())
            {
                var duplicate = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_BlackPerson WHERE Card_No = @card",
                    SqlSession.P("@card", cardNo));
                if (duplicate > 0) return BsApi.StateConflict("该卡号已在黑名单中");

                var person = db.QuerySingle<CardLookupDto>(
                    @"SELECT p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName,
                             CAST(c.Card_State AS VARCHAR(4)) AS cardState
                        FROM dbo.ST_Person p LEFT JOIN dbo.ST_Card c ON c.Person_ID = p.Person_ID
                       WHERE p.Card_No = @card AND ISNULL(p.Is_Del, 0) = 0",
                    SqlSession.P("@card", cardNo));

                var personId = person != null && person.personId.HasValue ? person.personId : request.Person_ID;
                var delSign = request.Del_Sign ?? false;

                db.Begin();
                try
                {
                    db.Exec(
                        @"INSERT INTO dbo.ST_BlackPerson (Person_ID, Card_No, Del_Date, Del_Sign, Remark, BS_User_No, BS_Add_Time)
                          VALUES (@pid, @card, GETDATE(), @sign, @remark, @user, GETDATE())",
                        SqlSession.P("@pid", (object)personId ?? DBNull.Value), SqlSession.P("@card", cardNo),
                        SqlSession.P("@sign", delSign), SqlSession.P("@remark", Truncate(reason, 50)),
                        SqlSession.P("@user", BsIdentity.CurrentUserNo()));

                    var id = Convert.ToInt32(db.Scalar(
                        "SELECT MAX(ID_KEY) FROM dbo.ST_BlackPerson WHERE Card_No = @card", SqlSession.P("@card", cardNo)));

                    // 卡状态置 9：person_id 为空时匹配不到任何行，属于预期（卡未登记）
                    var cardUpdated = 0;
                    if (personId.HasValue && personId.Value > 0)
                    {
                        cardUpdated = db.Exec(
                            "UPDATE dbo.ST_Card SET Card_State = '9' WHERE Person_ID = @pid AND Card_State = '0'",
                            SqlSession.P("@pid", personId.Value));
                    }

                    var syncCreated = false;
                    if (request.SyncNow == true)
                    {
                        db.Exec(
                            @"INSERT INTO dbo.BS_SyncLog (Task_Code, Sync_Type, Direction, Target, Target_Key, Status, Message, Trace_ID, Create_Time)
                              VALUES ('PERSON_NAME_DOWN', 'person', 'down', 'MOC_API', @card, 0, N'黑名单变更触发名单下发', @trace, GETDATE())",
                            SqlSession.P("@card", cardNo), SqlSession.P("@trace", Guid.NewGuid().ToString("N")));
                        syncCreated = true;
                    }

                    db.Commit();
                    ConfigAudit.Write("blacklist", "add", "blackPerson", id.ToString(CultureInfo.InvariantCulture),
                        null, new { cardNo, personId, reason, delSign, syncNow = syncCreated });
                    return BsApi.Ok(new
                    {
                        id,
                        cardNo,
                        personId,
                        cardState = cardUpdated > 0 ? "9" : (person == null ? null : person.cardState),
                        syncTaskCreated = syncCreated
                    });
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>POST api/system/blacklist/import：按卡号批量加入。</summary>
        [HttpPost]
        [Route("import")]
        [BsRequire("system:blacklist:create", "card:blacklist:edit")]
        public IHttpActionResult Import([FromBody] BlacklistImportRequest request)
        {
            if (request == null || request.Items == null || request.Items.Count == 0) return BsApi.BadRequest("导入内容为空");
            var added = 0;
            var skipped = 0;
            var errors = new List<string>();

            using (var db = SqlAccess.Open())
            {
                foreach (var item in request.Items)
                {
                    var cardNo = (item.cardNo ?? string.Empty).Trim();
                    if (cardNo.Length == 0) { skipped++; continue; }
                    if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_BlackPerson WHERE Card_No = @card", SqlSession.P("@card", cardNo)) > 0)
                    {
                        skipped++;
                        errors.Add(cardNo + " 已在黑名单");
                        continue;
                    }
                    var personId = db.Scalar("SELECT TOP 1 Person_ID FROM dbo.ST_Person WHERE Card_No = @card AND ISNULL(Is_Del,0) = 0",
                        SqlSession.P("@card", cardNo));
                    db.Exec(
                        @"INSERT INTO dbo.ST_BlackPerson (Person_ID, Card_No, Del_Date, Del_Sign, Remark, BS_User_No, BS_Add_Time)
                          VALUES (@pid, @card, GETDATE(), 0, @remark, @user, GETDATE())",
                        SqlSession.P("@pid", personId), SqlSession.P("@card", cardNo),
                        SqlSession.P("@remark", Truncate(item.reason ?? "批量导入", 50)),
                        SqlSession.P("@user", BsIdentity.CurrentUserNo()));
                    added++;
                }

                ConfigAudit.Write("blacklist", "import", "blackPerson", null, null, new { added, skipped });
                return BsApi.Ok(new { added, skipped, errors }, "新增 " + added + " 条，跳过 " + skipped + " 条");
            }
        }

        /// <summary>DELETE api/system/blacklist/{id}：释放（物理删除），并按规则恢复卡状态。</summary>
        [HttpDelete]
        [Route("{id:int}")]
        [BsRequire("system:blacklist:delete", "card:blacklist:edit")]
        public IHttpActionResult Release(int id, [FromBody] BlacklistReleaseRequest request, string reasonText = null)
        {
            var reason = (request == null ? reasonText : request.Reason ?? reasonText) ?? string.Empty;
            reason = reason.Trim();
            if (reason.Length == 0) return BsApi.BadRequest("请填写释放原因");

            using (var db = SqlAccess.Open())
            {
                var row = db.QuerySingle<BlacklistItemDto>(BaseSelect + " WHERE b.ID_KEY = @id", SqlSession.P("@id", id));
                if (row == null) return BsApi.NotFound("黑名单记录不存在");
                if (!row.releaseable)
                {
                    var remain = row.releaseableTime.HasValue
                        ? Math.Max(0, (int)Math.Ceiling((row.releaseableTime.Value - DateTime.Now).TotalDays))
                        : 0;
                    return BsApi.StateConflict("该记录为人工加入，保留期未到，还需 " + remain + " 天");
                }

                db.Begin();
                try
                {
                    db.Exec("DELETE FROM dbo.ST_BlackPerson WHERE ID_KEY = @id", SqlSession.P("@id", id));

                    var newState = row.cardState;
                    if (row.personId.HasValue && row.personId.Value > 0)
                    {
                        var other = db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_BlackPerson WHERE Person_ID = @pid",
                            SqlSession.P("@pid", row.personId.Value));
                        if (other == 0)
                        {
                            var restored = db.Exec(
                                @"UPDATE dbo.ST_Card SET Card_State = '0'
                                   WHERE Person_ID = @pid AND Card_State = '9'
                                     AND (Card_ValidDate IS NULL OR Card_ValidDate >= GETDATE())",
                                SqlSession.P("@pid", row.personId.Value));
                            if (restored > 0) newState = "0";
                        }
                    }

                    db.Commit();
                    ConfigAudit.Write("blacklist", "release", "blackPerson", id.ToString(CultureInfo.InvariantCulture),
                        new { row.cardNo, row.personId, row.delDate, row.remark, row.delSign }, new { reason, cardState = newState });
                    return BsApi.Ok(new { id, cardNo = row.cardNo, cardState = newState, released = true });
                }
                catch
                {
                    db.Rollback();
                    throw;
                }
            }
        }

        /// <summary>GET api/system/blacklist/export</summary>
        [HttpGet]
        [Route("export")]
        [BsRequire("system:blacklist:export", "card:blacklist:view")]
        public IHttpActionResult Export(string cardNo = null, string personName = null)
        {
            using (var db = SqlAccess.Open())
            {
                var sql = BaseSelect + " WHERE 1 = 1";
                var parameters = new List<SqlParameter>();
                if (!string.IsNullOrWhiteSpace(cardNo))
                {
                    sql += " AND b.Card_No LIKE @card";
                    parameters.Add(SqlSession.P("@card", "%" + cardNo.Trim() + "%"));
                }
                if (!string.IsNullOrWhiteSpace(personName))
                {
                    sql += " AND p.Person_Name LIKE @name";
                    parameters.Add(SqlSession.P("@name", "%" + personName.Trim() + "%"));
                }
                sql += " ORDER BY b.Del_Date DESC";

                var rows = db.Query<BlacklistItemDto>(sql, parameters.ToArray());
                var sb = new StringBuilder();
                sb.AppendLine("卡号,人员编号,姓名,部门,加入时间,来源,原因,状态,可释放时间");
                foreach (var row in rows)
                {
                    sb.AppendLine(string.Join(",",
                        Escape(row.cardNo), Escape(row.personNo), Escape(row.personName), Escape(row.deptName),
                        row.delDate.HasValue ? row.delDate.Value.ToString("yyyy-MM-dd HH:mm:ss") : string.Empty,
                        row.source == "system" ? "系统自动" : (row.source == "cs" ? "CS 写入" : "人工"),
                        Escape(row.remark), row.cardState ?? string.Empty,
                        row.releaseableTime.HasValue ? row.releaseableTime.Value.ToString("yyyy-MM-dd") : string.Empty));
                }

                ConfigAudit.Write("blacklist", "export", "blackPerson", null, null, new { itemCount = rows.Count });
                return BsApi.Ok(new
                {
                    fileName = "blacklist-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".csv",
                    content = sb.ToString(),
                    itemCount = rows.Count
                });
            }
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static string Escape(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text.Contains(',') || text.Contains('"') ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }

        private static string Truncate(string value, int max)
        {
            if (value == null) return string.Empty;
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }
}
