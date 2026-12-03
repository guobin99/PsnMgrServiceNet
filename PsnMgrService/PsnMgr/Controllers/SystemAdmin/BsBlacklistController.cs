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
        [Route("")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult List(string cardNo, string personNo, string personName, int? deptId,
            DateTime? begin, DateTime? end, string source, bool? releaseable, int page = 1, int pageSize = 20)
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
                // 操作历史（含已释放记录）从 BS_BlacklistLog 读取，按卡号聚合
                row.history = LoadHistory(db, row.cardNo);
                return BsApi.Ok(row);
            }
        }

        /// <summary>GET api/system/blacklist/{id}/history：单条记录的操作留痕。</summary>
        [HttpGet]
        [Route("{id:int}/history")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult History(int id)
        {
            using (var db = SqlAccess.Open())
            {
                var value = db.Scalar("SELECT Card_No FROM dbo.ST_BlackPerson WHERE ID_KEY = @id",
                    SqlSession.P("@id", id));
                if (value == null) return BsApi.NotFound("黑名单记录不存在");
                var cardNo = value.ToString();
                return BsApi.Ok(new { cardNo = cardNo, items = LoadHistory(db, cardNo) });
            }
        }

        /// <summary>GET api/system/blacklist/logs：全部操作留痕（分页）。</summary>
        [HttpGet]
        [Route("logs")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult Logs(string cardNo, string action, DateTime? begin, DateTime? end,
            int page = 1, int pageSize = 20)
        {
            page = Math.Max(1, page);
            if (pageSize <= 0) pageSize = 20;
            if (pageSize > 100) pageSize = 100;

            using (var db = SqlAccess.Open())
            {
                if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_BlacklistLog', 'U') IS NULL THEN 0 ELSE 1 END") == 0)
                    return BsApi.Ok(new { total = 0, items = new List<object>() });

                var sql = new StringBuilder(
                    "SELECT ID_KEY, Card_No, Person_ID, Action, Reason, Batch_No, Op_User, Op_Time FROM dbo.BS_BlacklistLog WHERE 1 = 1");
                var parameters = new List<SqlParameter>();
                if (!string.IsNullOrWhiteSpace(cardNo))
                {
                    sql.Append(" AND Card_No LIKE @card");
                    parameters.Add(SqlSession.P("@card", "%" + cardNo.Trim() + "%"));
                }
                if (!string.IsNullOrWhiteSpace(action))
                {
                    sql.Append(" AND Action = @action");
                    parameters.Add(SqlSession.P("@action", action.Trim().ToUpperInvariant()));
                }
                if (begin.HasValue)
                {
                    sql.Append(" AND Op_Time >= @begin");
                    parameters.Add(SqlSession.P("@begin", begin.Value.Date));
                }
                if (end.HasValue)
                {
                    sql.Append(" AND Op_Time < @end");
                    parameters.Add(SqlSession.P("@end", end.Value.Date.AddDays(1)));
                }
                sql.Append(" ORDER BY ID_KEY DESC");

                var all = db.Query<BlacklistLogRow>(sql.ToString(), parameters.ToArray());
                var items = all.Skip((page - 1) * pageSize).Take(pageSize).Select(r => new
                {
                    id = r.ID_KEY,
                    cardNo = r.Card_No,
                    personId = r.Person_ID,
                    action = r.Action,
                    actionText = ActionText(r.Action),
                    reason = r.Reason,
                    batchNo = r.Batch_No,
                    opUser = r.Op_User,
                    opTime = r.Op_Time.HasValue ? r.Op_Time.Value.ToString("yyyy-MM-dd HH:mm:ss") : null,
                }).ToList();
                return BsApi.Ok(new { total = all.Count, items = items });
            }
        }

        /// <summary>GET api/system/blacklist/card/{cardNo}：按卡号反查人员与卡状态。</summary>
        [HttpGet]
        [Route("card/{cardNo}")]
        [BsRequire("system:blacklist:view", "card:blacklist:view")]
        public IHttpActionResult CardLookup(string cardNo)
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
        [BsRequire("system:blacklist:create", "card:blacklist:create")]
        public IHttpActionResult Add([FromBody] BlacklistAddRequest request)
        {
            if (request == null) return BsApi.BadRequest("请求体不能为空");
            var cardNo = (request.Card_No ?? string.Empty).Trim();
            if (cardNo.Length == 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40008", "卡号不能为空");
            if (cardNo.Length > 12) return BsApi.Fail(HttpStatusCode.BadRequest, "40008", "卡号长度必须在 1 至 12 位之间");
            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length == 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40018", "请填写加入原因");

            using (var db = SqlAccess.Open())
            {
                if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_BlackPerson WHERE Card_No = @card",
                        SqlSession.P("@card", cardNo)) > 0)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40932", "卡号 " + cardNo + " 已在黑名单中");

                // 卡号仍被在用人员持有：直接拉黑会让该人员无法交易，须先销户或换卡（BS 比 CS 收紧）
                var holder = db.QuerySingle<CardHolder>(
                    @"SELECT TOP 1 p.Person_ID AS personId, p.Person_No AS personNo, p.Person_Name AS personName
                        FROM dbo.ST_Person p WHERE p.Card_No = @card AND ISNULL(p.Is_Del, 0) = 0",
                    SqlSession.P("@card", cardNo));
                if (holder != null)
                    return BsApi.Fail(HttpStatusCode.Conflict, "40933",
                        "该卡号仍在使用（" + holder.personName + "／" + holder.personNo + "），请先销户或换卡后再加入黑名单");

                if (request.Person_ID.HasValue && request.Person_ID.Value > 0)
                {
                    var alive = db.ScalarInt(
                        "SELECT COUNT(1) FROM dbo.ST_Person WHERE Person_ID = @pid AND ISNULL(Is_Del, 0) = 0",
                        SqlSession.P("@pid", request.Person_ID.Value));
                    if (alive == 0) return BsApi.Fail((HttpStatusCode)422, "42201", "指定的人员不存在或已注销");
                }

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

                    WriteLog(db, cardNo, personId, "CREATE", reason, null);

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
        [BsRequire("system:blacklist:create", "card:blacklist:create")]
        public IHttpActionResult Import([FromBody] BlacklistImportRequest request)
        {
            if (request == null || request.Items == null || request.Items.Count == 0)
                return BsApi.BadRequest("导入内容为空");
            if (request.Items.Count > 1000)
                return BsApi.Fail(HttpStatusCode.BadRequest, "40008",
                    "单次导入不能超过 1000 条（当前 " + request.Items.Count + " 条）");

            var added = 0;
            var duplicate = 0;
            var failed = 0;
            var errors = new List<object>();
            var batchNo = "BL" + DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            var userNo = BsIdentity.CurrentUserNo();

            using (var db = SqlAccess.Open())
            {
                db.Begin();
                try
                {
                    for (var i = 0; i < request.Items.Count; i++)
                    {
                        var item = request.Items[i];
                        var line = i + 2;   // 首行为表头
                        var cardNo = (item.cardNo ?? string.Empty).Trim();
                        if (cardNo.Length == 0 || cardNo.Length > 12)
                        {
                            failed++;
                            errors.Add(new { line = line, cardNo = cardNo, message = "卡号为空或长度超过 12 位" });
                            continue;
                        }
                        if (db.ScalarInt("SELECT COUNT(1) FROM dbo.ST_BlackPerson WHERE Card_No = @card",
                                SqlSession.P("@card", cardNo)) > 0)
                        {
                            duplicate++;
                            errors.Add(new { line = line, cardNo = cardNo, message = "该卡号已在黑名单，已跳过" });
                            continue;
                        }

                        var holder = db.ScalarInt(
                            "SELECT COUNT(1) FROM dbo.ST_Person WHERE Card_No = @card AND ISNULL(Is_Del, 0) = 0",
                            SqlSession.P("@card", cardNo));
                        if (holder > 0)
                        {
                            failed++;
                            errors.Add(new { line = line, cardNo = cardNo, message = "该卡号仍在使用，请先销户或换卡" });
                            continue;
                        }

                        db.Exec(
                            @"INSERT INTO dbo.ST_BlackPerson (Person_ID, Card_No, Del_Date, Del_Sign, Remark, BS_User_No, BS_Add_Time)
                              VALUES (NULL, @card, GETDATE(), 0, @remark, @user, GETDATE())",
                            SqlSession.P("@card", cardNo),
                            SqlSession.P("@remark", Truncate(item.reason ?? "批量导入", 50)),
                            SqlSession.P("@user", userNo));
                        WriteLog(db, cardNo, null, "IMPORT", item.reason ?? "批量导入", batchNo);
                        added++;
                    }

                    db.Commit();
                }
                catch
                {
                    db.Rollback();
                    throw;
                }

                ConfigAudit.Write("blacklist", "import", "blackPerson", batchNo, null,
                    new { added = added, duplicate = duplicate, failed = failed, total = request.Items.Count });
                return BsApi.Ok(new
                {
                    batchNo = batchNo,
                    total = request.Items.Count,
                    added = added,
                    duplicate = duplicate,
                    skipped = duplicate,
                    failed = failed,
                    errors = errors,
                }, "新增 " + added + " 条，重复 " + duplicate + " 条，失败 " + failed + " 条");
            }
        }

        /// <summary>DELETE api/system/blacklist/{id}：释放（物理删除），并按规则恢复卡状态。</summary>
        [HttpDelete]
        [Route("{id:int}")]
        [BsRequire("system:blacklist:delete", "card:blacklist:delete")]
        public IHttpActionResult Release(int id, [FromBody] BlacklistReleaseRequest request, string reasonText = null)
        {
            var reason = (request == null ? reasonText : request.Reason ?? reasonText) ?? string.Empty;
            reason = reason.Trim();
            if (reason.Length == 0) return BsApi.Fail(HttpStatusCode.BadRequest, "40018", "释放黑名单必须填写释放原因");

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
                    WriteLog(db, row.cardNo, row.personId, "RELEASE", reason, null);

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
        [BsRequire("system:blacklist:export", "card:blacklist:export")]
        public IHttpActionResult Export(string cardNo, string personName)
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


        private sealed class CardHolder
        {
            public int personId { get; set; }
            public string personNo { get; set; }
            public string personName { get; set; }
        }

        private sealed class BlacklistLogRow
        {
            public long ID_KEY { get; set; }
            public string Card_No { get; set; }
            public int? Person_ID { get; set; }
            public string Action { get; set; }
            public string Reason { get; set; }
            public string Batch_No { get; set; }
            public string Op_User { get; set; }
            public DateTime? Op_Time { get; set; }
        }

        private static string ActionText(string action)
        {
            switch (action)
            {
                case "CREATE": return "加入黑名单";
                case "IMPORT": return "批量导入";
                case "RELEASE": return "释放";
                default: return action;
            }
        }

        /// <summary>写黑名单操作留痕。追加写，不改动 ST_BlackPerson。</summary>
        private static void WriteLog(SqlSession db, string cardNo, int? personId, string action,
            string reason, string batchNo)
        {
            if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_BlacklistLog', 'U') IS NULL THEN 0 ELSE 1 END") == 0)
                return;
            db.Exec(
                @"INSERT INTO dbo.BS_BlacklistLog (Card_No, Person_ID, Action, Reason, Batch_No, Op_User, Op_Time)
                  VALUES (@card, @pid, @action, @reason, @batch, @user, GETDATE())",
                SqlSession.P("@card", Truncate(cardNo, 12)), SqlSession.P("@pid", (object)personId ?? DBNull.Value),
                SqlSession.P("@action", Truncate(action, 20)), SqlSession.P("@reason", Truncate(reason ?? string.Empty, 200)),
                SqlSession.P("@batch", string.IsNullOrWhiteSpace(batchNo) ? (object)DBNull.Value : Truncate(batchNo, 30)),
                SqlSession.P("@user", Truncate(BsIdentity.CurrentUserNo() ?? "system", 20)));
        }

        private static List<object> LoadHistory(SqlSession db, string cardNo)
        {
            if (db.ScalarInt("SELECT CASE WHEN OBJECT_ID('dbo.BS_BlacklistLog', 'U') IS NULL THEN 0 ELSE 1 END") == 0)
                return new List<object>();

            var rows = db.Query<BlacklistLogRow>(
                @"SELECT TOP 100 ID_KEY, Card_No, Person_ID, Action, Reason, Batch_No, Op_User, Op_Time
                    FROM dbo.BS_BlacklistLog WHERE Card_No = @card ORDER BY ID_KEY DESC",
                SqlSession.P("@card", cardNo));

            return rows.Select(r => (object)new
            {
                id = r.ID_KEY,
                action = r.Action,
                actionText = ActionText(r.Action),
                reason = r.Reason,
                batchNo = r.Batch_No,
                opUser = r.Op_User,
                opTime = r.Op_Time.HasValue ? r.Op_Time.Value.ToString("yyyy-MM-dd HH:mm:ss") : null,
            }).ToList();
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
